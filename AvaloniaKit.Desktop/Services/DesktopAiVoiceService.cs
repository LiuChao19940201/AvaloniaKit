using AvaloniaKit.Services;
using NAudio.Wave;
using SherpaOnnx;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaKit.Desktop.Services;

/// <summary>
/// Desktop 端 AI 语音服务实现：
/// · TTS：Windows 使用 WinRT OneCore（慧慧 / 瑶瑶 / 康康三音色）合成 WAV + NAudio 播放，失败自动回退 System.Speech；
///        macOS 使用 say，Linux 使用 espeak-ng。
/// · STT：NAudio WaveInEvent（16kHz Mono PCM）实时录音 + GitHub 开源 sherpa-onnx (Paraformer-zh-small) 离线高精度中文识别。
/// </summary>
public sealed class DesktopAiVoiceService : IAiVoiceService, IDisposable
{
    private const int SampleRate = 16000;

    private static readonly IReadOnlyList<AiVoiceOption> WindowsVoices =
    [
        new("MSTTS_V110_zhCN_HuihuiM", "慧慧 · 温柔女声", "OneCore 标准普通话女声", "zh-CN"),
        new("MSTTS_V110_zhCN_YaoyaoM", "瑶瑶 · 甜美女声", "OneCore 轻快中文女声", "zh-CN"),
        new("MSTTS_V110_zhCN_KangkangM", "康康 · 沉稳男声", "OneCore 清晰中文男声", "zh-CN"),
    ];

    private static readonly IReadOnlyList<AiVoiceOption> UnixVoices =
    [
        new("default", "系统默认中文音色", "使用操作系统内置语音引擎", "zh-CN"),
    ];

    private readonly string _modelRootDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AvaloniaKit");

    private readonly object _ttsLock = new();
    private readonly object _sttLock = new();
    private readonly object _decodeLock = new();
    private readonly SemaphoreSlim _recognizerInitGate = new(1, 1);

    private Process? _ttsSynthProc;
    private WaveOut? _waveOut;
    private WaveFileReader? _waveReader;
    private string? _ttsTempWav;
    private bool _manualStopTts;
    private CancellationTokenSource? _ttsCts;
    private TaskCompletionSource<bool>? _speakDoneTcs;

    private OfflineRecognizer? _recognizer;
    private WaveIn? _waveIn;
    private List<float>? _pcmSamples;
    private TaskCompletionSource<bool>? _recordStopTcs;
    private bool _sttCancelled;
    private bool _disposed;

    public string CurrentVoiceId { get; set; } = OperatingSystem.IsWindows()
        ? WindowsVoices[0].Id
        : UnixVoices[0].Id;

    public bool IsSpeaking { get; private set; }
    public bool IsListening { get; private set; }
    public bool SupportsSpeechRecognition => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    public event EventHandler? SpeakCompleted;
    public event EventHandler<string>? PartialSpeechRecognized;
    public event EventHandler<double>? InputLevelChanged;
    public event EventHandler<string>? SpeechError;
    public event EventHandler<string>? StatusMessage;

    public IReadOnlyList<AiVoiceOption> GetAvailableVoices() =>
        OperatingSystem.IsWindows() ? WindowsVoices : UnixVoices;

    public void WarmUp()
    {
        if (_disposed) return;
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

        if (cleanText.Length > 1800)
            cleanText = cleanText[..1800];

        var selectedVoice = string.IsNullOrWhiteSpace(voiceId) ? CurrentVoiceId : voiceId;

        if (!OperatingSystem.IsWindows())
        {
            await SpeakUnixAsync(cleanText, ct);
            return;
        }

        var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var doneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? txtFile = null;
        string? ps1File = null;
        string? wavFile = null;

        lock (_ttsLock)
        {
            _ttsCts = localCts;
            _speakDoneTcs = doneTcs;
            _manualStopTts = false;
            IsSpeaking = true;
        }

        try
        {
            var token = localCts.Token;
            var id = Guid.NewGuid().ToString("N");
            txtFile = Path.Combine(Path.GetTempPath(), $"ak_tts_{id}.txt");
            ps1File = Path.Combine(Path.GetTempPath(), $"ak_tts_{id}.ps1");
            wavFile = Path.Combine(Path.GetTempPath(), $"ak_tts_{id}.wav");

            await File.WriteAllTextAsync(txtFile, cleanText, new UTF8Encoding(false), token);
            await File.WriteAllTextAsync(ps1File, BuildWindowsTtsScript(txtFile, wavFile, selectedVoice), new UTF8Encoding(true), token);

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{ps1File}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                throw new InvalidOperationException("无法启动语音合成进程");

            lock (_ttsLock) { _ttsSynthProc = proc; }
            await proc.WaitForExitAsync(token);
            lock (_ttsLock)
            {
                if (ReferenceEquals(_ttsSynthProc, proc))
                    _ttsSynthProc = null;
            }

            if (token.IsCancellationRequested || !File.Exists(wavFile) || new FileInfo(wavFile).Length <= 44)
            {
                FinishSpeaking(notifyCompleted: false);
                return;
            }

            lock (_ttsLock)
            {
                if (_manualStopTts || token.IsCancellationRequested)
                {
                    FinishSpeaking(notifyCompleted: false);
                    return;
                }

                _ttsTempWav = wavFile;
                _waveReader = new WaveFileReader(wavFile);
                _waveOut = new WaveOut();
                _waveOut.Init(_waveReader);
                _waveOut.PlaybackStopped += OnWavePlaybackStopped;
                _waveOut.Play();
            }

            using var reg = token.Register(StopSpeaking);
            await doneTcs.Task;
        }
        catch (OperationCanceledException)
        {
            FinishSpeaking(notifyCompleted: false);
        }
        catch
        {
            FinishSpeaking(notifyCompleted: true);
        }
        finally
        {
            TryDeleteFile(txtFile);
            TryDeleteFile(ps1File);
            localCts.Dispose();
        }
    }

    private void OnWavePlaybackStopped(object? sender, StoppedEventArgs e)
    {
        bool manual;
        lock (_ttsLock) { manual = _manualStopTts; }
        FinishSpeaking(notifyCompleted: !manual);
    }

    private void FinishSpeaking(bool notifyCompleted)
    {
        string? wavToDelete;
        TaskCompletionSource<bool>? tcs;

        lock (_ttsLock)
        {
            if (_waveOut != null)
            {
                _waveOut.PlaybackStopped -= OnWavePlaybackStopped;
                if (OperatingSystem.IsWindows())
                {
                    try { _waveOut.Stop(); } catch { }
                }
                _waveOut.Dispose();
                _waveOut = null;
            }
            _waveReader?.Dispose();
            _waveReader = null;
            wavToDelete = _ttsTempWav;
            _ttsTempWav = null;
            IsSpeaking = false;
            tcs = _speakDoneTcs;
            _speakDoneTcs = null;
        }

        TryDeleteFile(wavToDelete);
        tcs?.TrySetResult(true);

        if (notifyCompleted)
            SpeakCompleted?.Invoke(this, EventArgs.Empty);
    }

    public void StopSpeaking()
    {
        Process? procToKill;
        CancellationTokenSource? cts;
        lock (_ttsLock)
        {
            _manualStopTts = true;
            procToKill = _ttsSynthProc;
            _ttsSynthProc = null;
            cts = _ttsCts;
            _ttsCts = null;
        }

        try { cts?.Cancel(); } catch { }
        try
        {
            if (procToKill != null && !procToKill.HasExited)
                procToKill.Kill(entireProcessTree: true);
        }
        catch { }

        FinishSpeaking(notifyCompleted: false);
    }

    private async Task SpeakUnixAsync(string cleanText, CancellationToken ct)
    {
        lock (_ttsLock)
        {
            _manualStopTts = false;
            IsSpeaking = true;
        }

        try
        {
            var psi = OperatingSystem.IsMacOS()
                ? new ProcessStartInfo("say") { UseShellExecute = false, CreateNoWindow = true }
                : new ProcessStartInfo("espeak-ng") { UseShellExecute = false, CreateNoWindow = true };

            if (OperatingSystem.IsLinux())
            {
                psi.ArgumentList.Add("-v");
                psi.ArgumentList.Add("zh");
            }
            psi.ArgumentList.Add(cleanText);

            using var proc = Process.Start(psi);
            if (proc != null)
            {
                lock (_ttsLock) { _ttsSynthProc = proc; }
                await proc.WaitForExitAsync(ct);
            }
        }
        catch { }
        finally
        {
            bool manual;
            lock (_ttsLock)
            {
                manual = _manualStopTts;
                _ttsSynthProc = null;
                IsSpeaking = false;
            }
            if (!manual)
                SpeakCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private static string BuildWindowsTtsScript(string txtPath, string wavPath, string voiceId)
    {
        var escapedTxt = txtPath.Replace("'", "''");
        var escapedWav = wavPath.Replace("'", "''");
        var escapedVoice = (voiceId ?? "").Replace("'", "''");

        return $@"
$ErrorActionPreference = 'Stop'
$text = [System.IO.File]::ReadAllText('{escapedTxt}', [System.Text.Encoding]::UTF8)
$targetId = '{escapedVoice}'
$wavPath = '{escapedWav}'

$winrtOk = $false
try {{
    [Windows.Media.SpeechSynthesis.SpeechSynthesizer, Windows.Media.SpeechSynthesis, ContentType = WindowsRuntime] | Out-Null
    [Windows.Storage.Streams.DataReader, Windows.Storage.Streams, ContentType = WindowsRuntime] | Out-Null

    $synth = New-Object Windows.Media.SpeechSynthesis.SpeechSynthesizer
    $voices = [Windows.Media.SpeechSynthesis.SpeechSynthesizer]::AllVoices
    $chosen = $null
    if (-not [string]::IsNullOrWhiteSpace($targetId)) {{
        $chosen = $voices | Where-Object {{ $_.Id -like ('*' + $targetId + '*') }} | Select-Object -First 1
    }}
    if (-not $chosen) {{
        $chosen = $voices | Where-Object {{ $_.Language -like 'zh*' }} | Select-Object -First 1
    }}
    if ($chosen) {{
        $synth.Voice = $chosen
    }}

    $op = $synth.SynthesizeTextToStreamAsync($text)
    while ($op.Status -eq 'Started') {{ Start-Sleep -Milliseconds 15 }}
    if ($op.Status -ne 'Completed') {{ throw 'WinRT synthesis failed' }}
    $stream = $op.GetResults()
    $size = [uint32]$stream.Size
    $reader = [Windows.Storage.Streams.DataReader]::new($stream.GetInputStreamAt(0))
    $loadOp = $reader.LoadAsync($size)
    while ($loadOp.Status -eq 'Started') {{ Start-Sleep -Milliseconds 15 }}
    $bytes = New-Object byte[] $size
    $reader.ReadBytes($bytes)
    [System.IO.File]::WriteAllBytes($wavPath, $bytes)
    $reader.Dispose()
    $stream.Dispose()
    $synth.Dispose()
    $winrtOk = $true
}} catch {{
    $winrtOk = $false
}}

if (-not $winrtOk) {{
    Add-Type -AssemblyName System.Speech
    $sapi = New-Object System.Speech.Synthesis.SpeechSynthesizer
    try {{
        $zhVoice = $sapi.GetInstalledVoices() | Where-Object {{ $_.VoiceInfo.Culture.Name -like 'zh*' }} | Select-Object -First 1
        if ($zhVoice) {{ $sapi.SelectVoice($zhVoice.VoiceInfo.Name) }}
        $sapi.SetOutputToWaveFile($wavPath)
        $sapi.Speak($text)
    }} finally {{
        $sapi.Dispose()
    }}
}}
";
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  STT 语音识别（NAudio 16kHz 录音 + sherpa-onnx Paraformer 中文模型离线解码）
    // ══════════════════════════════════════════════════════════════════════════
    public async Task<string?> ListenOnceAsync(bool autoStopOnSilence = false, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            SpeechError?.Invoke(this, "当前系统不支持本地录音");
            return null;
        }

        CancelListening();

        // 后台提前开始准备/下载模型，与麦克风录音并发进行，不阻断按住即录
        var modelPrepTask = EnsureRecognizerAsync(notifyStatus: true, ct);

        var samples = new List<float>(SampleRate * 8);
        var stopTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hasSpoken = false;
        var lastSpeechTick = Environment.TickCount64;
        var startTick = Environment.TickCount64;

        WaveIn? waveIn = null;
        try
        {
            waveIn = new WaveIn
            {
                WaveFormat = new WaveFormat(SampleRate, 16, 1),
                BufferMilliseconds = 60,
            };

            waveIn.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded < 2) return;
                var count = e.BytesRecorded / 2;
                double sumSq = 0;

                lock (_sttLock)
                {
                    if (_sttCancelled) return;
                    for (int i = 0; i < count; i++)
                    {
                        short s = (short)(e.Buffer[i * 2] | (e.Buffer[i * 2 + 1] << 8));
                        float f = s / 32768f;
                        samples.Add(f);
                        sumSq += f * f;
                    }
                }

                var rms = Math.Sqrt(sumSq / Math.Max(1, count));
                InputLevelChanged?.Invoke(this, Math.Clamp(rms * 5.2, 0, 1));

                if (autoStopOnSilence)
                {
                    var now = Environment.TickCount64;
                    if (rms >= 0.022)
                    {
                        hasSpoken = true;
                        lastSpeechTick = now;
                    }
                    else if ((hasSpoken && now - lastSpeechTick >= 1250) || now - startTick >= 20_000)
                    {
                        stopTcs.TrySetResult(true);
                    }
                }
            };

            waveIn.RecordingStopped += (_, _) => stopTcs.TrySetResult(true);

            lock (_sttLock)
            {
                _pcmSamples = samples;
                _recordStopTcs = stopTcs;
                _waveIn = waveIn;
                _sttCancelled = false;
                IsListening = true;
            }

            waveIn.StartRecording();
        }
        catch (Exception ex)
        {
            CleanupRecording(waveIn);
            SpeechError?.Invoke(this, $"无法打开麦克风：{ex.Message}");
            return null;
        }

        using var reg = ct.Register(CancelListening);
        using var liveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        string? lastPreviewText = null;
        var liveTask = Task.Run(
            () => RunLivePreviewLoopAsync(samples, modelPrepTask, text => lastPreviewText = text, liveCts.Token),
            CancellationToken.None);

        try
        {
            await stopTcs.Task;
        }
        finally
        {
            liveCts.Cancel();
            CleanupRecording(waveIn);
            try { await liveTask; } catch { }
        }

        float[] audioData;
        bool cancelled;
        lock (_sttLock)
        {
            cancelled = _sttCancelled;
            audioData = samples.ToArray();
        }

        InputLevelChanged?.Invoke(this, 0);

        if (cancelled || audioData.Length < SampleRate / 8 || !HasEffectiveSpeech(audioData))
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
        catch (OperationCanceledException)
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
        Task<OfflineRecognizer?> modelPrepTask,
        Action<string> onPreviewUpdated,
        CancellationToken liveToken)
    {
        const int maxPreviewSamples = SampleRate * 25;
        var lastDecodedCount = 0;
        var lastPreview = "";
        var intervalMs = 300;
        var sw = new Stopwatch();

        try
        {
            while (!liveToken.IsCancellationRequested)
            {
                await Task.Delay(intervalMs, liveToken);

                if (!modelPrepTask.IsCompletedSuccessfully || modelPrepTask.Result is not { } recognizer)
                    continue;

                float[]? snapshot = null;
                lock (_sttLock)
                {
                    if (_sttCancelled || !IsListening)
                        break;

                    var currentCount = samples.Count;
                    if (currentCount >= SampleRate * 35 / 100 &&
                        currentCount - lastDecodedCount >= SampleRate * 25 / 100)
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
                intervalMs = Math.Clamp((int)sw.ElapsedMilliseconds + 220, 300, 750);

                if (liveToken.IsCancellationRequested)
                    break;

                bool stillActive;
                lock (_sttLock) { stillActive = !_sttCancelled && IsListening; }
                if (!stillActive)
                    break;

                if (!string.IsNullOrWhiteSpace(preview) && !string.Equals(preview, lastPreview, StringComparison.Ordinal))
                {
                    lastPreview = preview;
                    onPreviewUpdated(preview);
                    PartialSpeechRecognized?.Invoke(this, preview);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    public void StopListening()
    {
        TaskCompletionSource<bool>? tcs;
        WaveIn? waveIn;
        lock (_sttLock)
        {
            if (!IsListening) return;
            tcs = _recordStopTcs;
            waveIn = _waveIn;
        }

        if (OperatingSystem.IsWindows())
        {
            try { waveIn?.StopRecording(); } catch { }
        }
        tcs?.TrySetResult(true);
    }

    public void CancelListening()
    {
        TaskCompletionSource<bool>? tcs;
        WaveIn? waveIn;
        lock (_sttLock)
        {
            _sttCancelled = true;
            IsListening = false;
            tcs = _recordStopTcs;
            waveIn = _waveIn;
        }

        if (OperatingSystem.IsWindows())
        {
            try { waveIn?.StopRecording(); } catch { }
        }
        InputLevelChanged?.Invoke(this, 0);
        tcs?.TrySetResult(false);
    }

    private void CleanupRecording(WaveIn? waveIn)
    {
        lock (_sttLock)
        {
            IsListening = false;
            if (ReferenceEquals(_waveIn, waveIn))
                _waveIn = null;
            _recordStopTcs = null;
        }
        if (OperatingSystem.IsWindows())
        {
            try { waveIn?.StopRecording(); } catch { }
            try { waveIn?.Dispose(); } catch { }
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

            var needDownload = !SherpaModelManager.IsModelReady(_modelRootDir);
            var (modelPath, tokensPath) = await SherpaModelManager.EnsureParaformerModelAsync(
                _modelRootDir,
                msg =>
                {
                    if (notifyStatus)
                        StatusMessage?.Invoke(this, msg);
                },
                ct);

            if (notifyStatus && needDownload)
                StatusMessage?.Invoke(this, "正在初始化离线中文语音引擎…");

            if (OperatingSystem.IsWindows())
            {
                var arch = Environment.Is64BitProcess ? "win-x64" : "win-x86";
                var ortPath = Path.Combine(AppContext.BaseDirectory, "runtimes", arch, "native", "onnxruntime.dll");
                if (File.Exists(ortPath))
                    NativeLibrary.TryLoad(ortPath, out _);
            }

            var config = new OfflineRecognizerConfig();
            config.ModelConfig.Paraformer.Model = modelPath;
            config.ModelConfig.Tokens = tokensPath;
            config.ModelConfig.NumThreads = 2;
            config.ModelConfig.Provider = "cpu";
            config.ModelConfig.Debug = 0;

            var rec = new OfflineRecognizer(config);
            _recognizer = rec;

            if (notifyStatus && needDownload)
                StatusMessage?.Invoke(this, "离线中文语音引擎已就绪");

            return rec;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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

        double sum = 0;
        for (int i = 0; i < raw.Length; i++) sum += raw[i];
        float mean = (float)(sum / raw.Length);

        float peak = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            var v = Math.Abs(raw[i] - mean);
            if (v > peak) peak = v;
        }

        float gain = peak > 0.002f ? Math.Clamp(0.75f / peak, 1.0f, 8.0f) : 1.0f;
        int pad = Math.Max(0, (int)(SampleRate * padSeconds));
        var output = new float[raw.Length + pad * 2];
        for (int i = 0; i < raw.Length; i++)
        {
            output[pad + i] = Math.Clamp((raw[i] - mean) * gain, -1.0f, 1.0f);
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

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        _disposed = true;
        StopSpeaking();
        CancelListening();
        lock (_decodeLock)
        {
            try { _recognizer?.Dispose(); } catch { }
            _recognizer = null;
        }
        _recognizerInitGate.Dispose();
    }
}
