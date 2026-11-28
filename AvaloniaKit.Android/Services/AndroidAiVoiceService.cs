using Android.App;
using Android.Content.PM;
using Android.Media;
using Android.OS;
using Android.Speech.Tts;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using AvaloniaKit.Services;
using SherpaOnnx;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaKit.Android.Services;

/// <summary>
/// Android 端 AI 语音服务实现：
/// · TTS：原生 TextToSpeech（支持 3 种音色预设与 UtteranceProgressListener 完成回调）
/// · STT：Android 原生 AudioRecord (16kHz Mono PCM) 录音 + GitHub 开源 sherpa-onnx (Paraformer-zh-small) 本地离线中文识别，
///        完全不依赖 Google 服务，国产安卓手机直接高精度可用。
/// </summary>
public sealed class AndroidAiVoiceService : IAiVoiceService, IDisposable
{
    private const int SampleRate = 16000;
    private const int RequestCodeAudio = 2008;

    private static readonly IReadOnlyList<AiVoiceOption> Voices =
    [
        new("MSTTS_V110_zhCN_HuihuiM", "慧慧 · 温柔女声", "标准中文女声（默认）", "zh-CN"),
        new("MSTTS_V110_zhCN_YaoyaoM", "瑶瑶 · 甜美女声", "清亮活泼中文女声", "zh-CN"),
        new("MSTTS_V110_zhCN_KangkangM", "康康 · 沉稳男声", "低沉稳重中文男声", "zh-CN"),
    ];

    private readonly Func<Activity> _getActivity;
    private readonly Handler _mainHandler = new(Looper.MainLooper!);
    private readonly object _sttLock = new();
    private readonly object _decodeLock = new();
    private readonly SemaphoreSlim _recognizerInitGate = new(1, 1);

    private TextToSpeech? _tts;
    private bool _ttsReady;
    private TaskCompletionSource<bool>? _ttsInitTcs;
    private TaskCompletionSource<bool>? _speakTcs;

    private OfflineRecognizer? _recognizer;
    private CancellationTokenSource? _recordCts;
    private volatile bool _stopRequested;
    private volatile bool _disposed;
    private long _stopDrainUntilTick;
    private bool _sttCancelled;

    public AndroidAiVoiceService(Func<Activity> activityProvider)
    {
        _getActivity = activityProvider;
    }

    public string CurrentVoiceId { get; set; } = Voices[0].Id;
    public bool IsSpeaking { get; private set; }
    public bool IsListening { get; private set; }
    public bool SupportsSpeechRecognition => true;

    public event EventHandler? SpeakCompleted;
    public event EventHandler<string>? PartialSpeechRecognized;
    public event EventHandler<double>? InputLevelChanged;
    public event EventHandler<string>? SpeechError;
    public event EventHandler<string>? StatusMessage;

    public IReadOnlyList<AiVoiceOption> GetAvailableVoices() => Voices;

    public void WarmUp()
    {
        _ = EnsureTtsReadyAsync();
        _ = Task.Run(async () =>
        {
            try { await EnsureRecognizerAsync(notifyStatus: false, CancellationToken.None); }
            catch { }
        });
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  TTS 朗读
    // ══════════════════════════════════════════════════════════════════════════
    public async Task SpeakAsync(string text, string? voiceId = null, CancellationToken ct = default)
    {
        StopSpeaking();

        var cleanText = AiSpeechTextSanitizer.Sanitize(text);
        if (string.IsNullOrWhiteSpace(cleanText))
        {
            SpeakCompleted?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (!await EnsureTtsReadyAsync())
        {
            SpeakCompleted?.Invoke(this, EventArgs.Empty);
            return;
        }

        var selectedVoice = string.IsNullOrWhiteSpace(voiceId) ? CurrentVoiceId : voiceId;
        var speakTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _speakTcs = speakTcs;
        IsSpeaking = true;

        using var reg = ct.Register(StopSpeaking);

        _mainHandler.Post(() =>
        {
            if (_tts == null)
            {
                IsSpeaking = false;
                speakTcs.TrySetResult(false);
                return;
            }

            try
            {
                ApplyVoicePreset(_tts, selectedVoice);
                var utteranceId = "ak_utt_" + Guid.NewGuid().ToString("N");
                _tts.Speak(cleanText, QueueMode.Flush, null, utteranceId);
            }
            catch
            {
                IsSpeaking = false;
                speakTcs.TrySetResult(false);
            }
        });

        await speakTcs.Task;
    }

    public void StopSpeaking()
    {
        IsSpeaking = false;
        _mainHandler.Post(() =>
        {
            try { _tts?.Stop(); } catch { }
        });
        _speakTcs?.TrySetResult(false);
        _speakTcs = null;
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  STT 语音识别（AudioRecord 16kHz PCM + sherpa-onnx Paraformer 离线解码）
    // ══════════════════════════════════════════════════════════════════════════
    public async Task<string?> ListenOnceAsync(bool autoStopOnSilence = false, CancellationToken ct = default)
    {
        CancelListening();

        var activity = _getActivity();
        if (ContextCompat.CheckSelfPermission(activity, global::Android.Manifest.Permission.RecordAudio)
            != Permission.Granted)
        {
            ActivityCompat.RequestPermissions(
                activity,
                [global::Android.Manifest.Permission.RecordAudio],
                RequestCodeAudio);
            SpeechError?.Invoke(this, "请在系统弹窗中允许麦克风权限后再次按住说话");
            return null;
        }

        var modelPrepTask = EnsureRecognizerAsync(notifyStatus: true, ct);

        CancellationTokenSource recordCts;
        lock (_sttLock)
        {
            _sttCancelled = false;
            _stopRequested = false;
            _stopDrainUntilTick = 0;
            recordCts = _recordCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            IsListening = true;
        }

        using var cancelReg = ct.Register(CancelListening);
        using var liveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var samples = new List<float>(SampleRate * 8);
        var samplesLock = new object();
        string? lastPreviewText = null;

        var recordTask = Task.Run(
            () => RecordPcmSamples(samples, samplesLock, autoStopOnSilence, recordCts.Token),
            CancellationToken.None);
        var liveTask = Task.Run(
            () => RunLivePreviewLoopAsync(samples, samplesLock, modelPrepTask, text => lastPreviewText = text, liveCts.Token),
            CancellationToken.None);

        try
        {
            await recordTask;
        }
        catch (Exception ex)
        {
            SpeechError?.Invoke(this, $"麦克风采集失败：{ex.Message}");
            return null;
        }
        finally
        {
            liveCts.Cancel();
            lock (_sttLock)
            {
                IsListening = false;
                if (ReferenceEquals(_recordCts, recordCts))
                    _recordCts = null;
            }
            recordCts.Dispose();
            try { await liveTask; } catch { }
            InputLevelChanged?.Invoke(this, 0);
        }

        float[] audioData;
        lock (samplesLock)
        {
            audioData = samples.ToArray();
        }

        bool cancelled;
        lock (_sttLock) { cancelled = _sttCancelled; }

        if (cancelled || ct.IsCancellationRequested || audioData.Length < SampleRate / 8 || !HasEffectiveSpeech(audioData))
            return null;

        try
        {
            var recognizer = await modelPrepTask;
            if (recognizer == null || ct.IsCancellationRequested)
                return null;

            var text = await Task.Run(() =>
            {
                lock (_decodeLock)
                {
                    if (_disposed || _recognizer == null)
                        return null;
                    return DecodeAudio(recognizer, audioData, padSeconds: 0.25f);
                }
            }, ct);

            if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(lastPreviewText))
                text = lastPreviewText;

            if (!string.IsNullOrEmpty(text))
                PartialSpeechRecognized?.Invoke(this, text);
            return text;
        }
        catch (global::System.OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            SpeechError?.Invoke(this, $"离线识别失败：{ex.Message}");
            return null;
        }
    }

    private async Task RunLivePreviewLoopAsync(
        List<float> samples,
        object samplesLock,
        Task<OfflineRecognizer?> modelPrepTask,
        Action<string> onPreviewUpdated,
        CancellationToken liveToken)
    {
        const int maxPreviewSamples = SampleRate * 20;
        var lastDecodedCount = 0;
        var lastPreview = "";
        var intervalMs = 380;
        var sw = new global::System.Diagnostics.Stopwatch();

        try
        {
            while (!liveToken.IsCancellationRequested)
            {
                await Task.Delay(intervalMs, liveToken);

                if (!modelPrepTask.IsCompletedSuccessfully || modelPrepTask.Result is not { } recognizer)
                    continue;

                bool stillListening;
                lock (_sttLock) { stillListening = !_sttCancelled && IsListening; }
                if (!stillListening)
                    break;

                float[]? snapshot = null;
                lock (samplesLock)
                {
                    var currentCount = samples.Count;
                    if (currentCount >= SampleRate * 4 / 10 &&
                        currentCount - lastDecodedCount >= SampleRate * 3 / 10)
                    {
                        var startIdx = currentCount > maxPreviewSamples ? currentCount - maxPreviewSamples : 0;
                        var len = currentCount - startIdx;
                        snapshot = new float[len];
                        samples.CopyTo(startIdx, snapshot, 0, len);
                        lastDecodedCount = currentCount;
                    }
                }

                if (snapshot == null || !HasEffectiveSpeech(snapshot))
                    continue;

                sw.Restart();
                string? preview;
                lock (_decodeLock)
                {
                    if (_disposed || _recognizer == null || liveToken.IsCancellationRequested)
                        break;
                    preview = DecodeAudio(recognizer, snapshot, padSeconds: 0.15f);
                }
                sw.Stop();
                intervalMs = Math.Clamp((int)sw.ElapsedMilliseconds + 250, 380, 900);

                if (liveToken.IsCancellationRequested)
                    break;

                lock (_sttLock) { stillListening = !_sttCancelled && IsListening; }
                if (!stillListening)
                    break;

                if (!string.IsNullOrWhiteSpace(preview) && !string.Equals(preview, lastPreview, StringComparison.Ordinal))
                {
                    lastPreview = preview;
                    onPreviewUpdated(preview);
                    PartialSpeechRecognized?.Invoke(this, preview);
                }
            }
        }
        catch (global::System.OperationCanceledException) { }
        catch { }
    }

    public void StopListening()
    {
        lock (_sttLock)
        {
            if (!IsListening || _stopRequested) return;
            _stopRequested = true;
            // 松手后多采集约 120ms 尾音，避免末尾音节被截断
            _stopDrainUntilTick = SystemClock.UptimeMillis() + 120;
        }
    }

    public void CancelListening()
    {
        CancellationTokenSource? cts;
        lock (_sttLock)
        {
            _sttCancelled = true;
            _stopRequested = false;
            IsListening = false;
            cts = _recordCts;
            _recordCts = null;
        }
        try { cts?.Cancel(); } catch { }
        InputLevelChanged?.Invoke(this, 0);
    }

    private static AudioRecord CreateBestAudioRecord(int bufferBytes)
    {
        try
        {
            var vr = new AudioRecord(
                AudioSource.VoiceRecognition,
                SampleRate,
                ChannelIn.Mono,
                global::Android.Media.Encoding.Pcm16bit,
                bufferBytes);
            if (vr.State == State.Initialized)
                return vr;
            try { vr.Release(); } catch { }
            vr.Dispose();
        }
        catch { }

        return new AudioRecord(
            AudioSource.Mic,
            SampleRate,
            ChannelIn.Mono,
            global::Android.Media.Encoding.Pcm16bit,
            bufferBytes);
    }

    private void RecordPcmSamples(
        List<float> samples,
        object samplesLock,
        bool autoStopOnSilence,
        CancellationToken token)
    {
        var minBufBytes = AudioRecord.GetMinBufferSize(
            SampleRate,
            ChannelIn.Mono,
            global::Android.Media.Encoding.Pcm16bit);

        var bufBytes = Math.Max(minBufBytes, 3200);
        // 用较小读取步长（约 40ms），既能实时推送波形又能缩短松手响应
        var shortLen = Math.Max(640, Math.Min(bufBytes / 2, 1024));
        var shortBuf = new short[shortLen];
        var floatBuf = new float[shortLen];

        AudioRecord? recorder = null;
        try
        {
            recorder = CreateBestAudioRecord(bufBytes * 2);

            if (recorder.State != State.Initialized)
                throw new InvalidOperationException("AudioRecord 初始化失败");

            recorder.StartRecording();

            var hasSpoken = false;
            var lastSpeechTick = SystemClock.UptimeMillis();
            var startTick = lastSpeechTick;

            while (!token.IsCancellationRequested)
            {
                var nowLoop = SystemClock.UptimeMillis();
                if (_stopRequested && nowLoop >= _stopDrainUntilTick)
                    break;

                var read = recorder.Read(shortBuf, 0, shortBuf.Length);
                if (read <= 0)
                {
                    if (read < 0) break;
                    continue;
                }

                double sumSq = 0;
                for (int i = 0; i < read; i++)
                {
                    float f = shortBuf[i] / 32768f;
                    floatBuf[i] = f;
                    sumSq += f * f;
                }

                lock (samplesLock)
                {
                    for (int i = 0; i < read; i++)
                        samples.Add(floatBuf[i]);
                }

                var rms = Math.Sqrt(sumSq / read);
                InputLevelChanged?.Invoke(this, Math.Clamp(rms * 8.0, 0, 1));

                if (autoStopOnSilence)
                {
                    var now = SystemClock.UptimeMillis();
                    if (rms >= 0.015)
                    {
                        hasSpoken = true;
                        lastSpeechTick = now;
                    }
                    else if ((hasSpoken && now - lastSpeechTick >= 1250) || now - startTick >= 20_000)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            if (recorder != null)
            {
                try
                {
                    if (recorder.RecordingState == RecordState.Recording)
                        recorder.Stop();
                }
                catch { }
                try { recorder.Release(); } catch { }
                recorder.Dispose();
            }
        }
    }

    private async Task<OfflineRecognizer?> EnsureRecognizerAsync(bool notifyStatus, CancellationToken ct)
    {
        if (_recognizer != null)
            return _recognizer;

        await _recognizerInitGate.WaitAsync(ct);
        try
        {
            if (_recognizer != null)
                return _recognizer;

            var modelRoot = _getActivity().FilesDir!.AbsolutePath;
            var needDownload = !SherpaModelManager.IsModelReady(modelRoot);

            var (modelPath, tokensPath) = await SherpaModelManager.EnsureParaformerModelAsync(
                modelRoot,
                msg =>
                {
                    if (notifyStatus)
                        StatusMessage?.Invoke(this, msg);
                },
                ct);

            if (notifyStatus && needDownload)
                StatusMessage?.Invoke(this, "正在初始化离线中文语音引擎…");

            var config = new OfflineRecognizerConfig();
            config.ModelConfig.Paraformer.Model = modelPath;
            config.ModelConfig.Tokens = tokensPath;
            config.ModelConfig.NumThreads = Math.Clamp(global::System.Environment.ProcessorCount / 2, 2, 4);
            config.ModelConfig.Provider = "cpu";
            config.ModelConfig.Debug = 0;

            var rec = new OfflineRecognizer(config);
            _recognizer = rec;

            if (notifyStatus && needDownload)
                StatusMessage?.Invoke(this, "离线中文语音引擎已就绪");

            return rec;
        }
        catch (Exception ex) when (ex is not global::System.OperationCanceledException)
        {
            if (notifyStatus)
                SpeechError?.Invoke(this, $"语音模型准备失败：{ex.Message}");
            return null;
        }
        finally
        {
            _recognizerInitGate.Release();
        }
    }

    private static bool HasEffectiveSpeech(float[] samples)
    {
        float peak = 0;
        double sumSq = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            var abs = Math.Abs(samples[i]);
            if (abs > peak) peak = abs;
            sumSq += samples[i] * samples[i];
        }
        var rms = Math.Sqrt(sumSq / Math.Max(1, samples.Length));
        return peak >= 0.008f || rms >= 0.0025;
    }

    private static float[] PreprocessSamples(float[] raw, float padSeconds = 0.25f)
    {
        if (raw.Length == 0) return raw;

        // 1. 去除麦克风直流偏置
        double sum = 0;
        for (int i = 0; i < raw.Length; i++) sum += raw[i];
        float mean = (float)(sum / raw.Length);

        float peak = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            var v = Math.Abs(raw[i] - mean);
            if (v > peak) peak = v;
        }

        // 2. 自动增益归一化（针对手机远程拾音声音偏小问题，最高 10 倍增益）
        float gain = peak > 0.002f ? Math.Clamp(0.75f / peak, 1.0f, 10.0f) : 1.0f;

        // 3. 前后补静音，帮助 Paraformer 稳定捕捉首尾音节
        int pad = Math.Max(0, (int)(SampleRate * padSeconds));
        var output = new float[raw.Length + pad * 2];
        for (int i = 0; i < raw.Length; i++)
        {
            var amplified = (raw[i] - mean) * gain;
            output[pad + i] = Math.Clamp(amplified, -1.0f, 1.0f);
        }
        return output;
    }

    private static string? DecodeAudio(OfflineRecognizer recognizer, float[] samples, float padSeconds = 0.25f)
    {
        var processed = PreprocessSamples(samples, padSeconds);
        using var stream = recognizer.CreateStream();
        stream.AcceptWaveform(SampleRate, processed);
        recognizer.Decode(stream);
        var text = stream.Result.Text?.Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private Task<bool> EnsureTtsReadyAsync()
    {
        if (_ttsReady && _tts != null)
            return Task.FromResult(true);

        if (_ttsInitTcs != null)
            return _ttsInitTcs.Task;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ttsInitTcs = tcs;

        _mainHandler.Post(() =>
        {
            try
            {
                _tts = new TextToSpeech(_getActivity(), new TtsInitListener(this, tcs));
            }
            catch
            {
                tcs.TrySetResult(false);
            }
        });

        return tcs.Task;
    }

    private static void ApplyVoicePreset(TextToSpeech tts, string voiceId)
    {
        var (pitch, rate) = voiceId switch
        {
            "MSTTS_V110_zhCN_YaoyaoM" => (1.20f, 1.04f),
            "MSTTS_V110_zhCN_KangkangM" => (0.78f, 0.96f),
            _ => (1.02f, 1.00f),
        };
        tts.SetPitch(pitch);
        tts.SetSpeechRate(rate);
    }

    public void Dispose()
    {
        _disposed = true;
        StopSpeaking();
        CancelListening();
        _mainHandler.Post(() =>
        {
            try { _tts?.Shutdown(); } catch { }
            _tts = null;
        });
        lock (_decodeLock)
        {
            try { _recognizer?.Dispose(); } catch { }
            _recognizer = null;
        }
        _recognizerInitGate.Dispose();
    }

    private sealed class TtsInitListener(AndroidAiVoiceService owner, TaskCompletionSource<bool> tcs)
        : Java.Lang.Object, TextToSpeech.IOnInitListener
    {
        public void OnInit(OperationResult status)
        {
            if (status == OperationResult.Success && owner._tts != null)
            {
                try
                {
                    owner._tts.SetLanguage(Java.Util.Locale.SimplifiedChinese);
                    owner._tts.SetOnUtteranceProgressListener(new TtsProgressListener(owner));
                    owner._ttsReady = true;
                    tcs.TrySetResult(true);
                    return;
                }
                catch { }
            }
            tcs.TrySetResult(false);
        }
    }

    private sealed class TtsProgressListener(AndroidAiVoiceService owner) : UtteranceProgressListener
    {
        public override void OnStart(string? utteranceId) { }

        public override void OnDone(string? utteranceId)
        {
            owner.IsSpeaking = false;
            owner._speakTcs?.TrySetResult(true);
            owner._speakTcs = null;
            owner.SpeakCompleted?.Invoke(owner, EventArgs.Empty);
        }

        [Obsolete("deprecated")]
        public override void OnError(string? utteranceId)
        {
            owner.IsSpeaking = false;
            owner._speakTcs?.TrySetResult(false);
            owner._speakTcs = null;
        }
    }
}
