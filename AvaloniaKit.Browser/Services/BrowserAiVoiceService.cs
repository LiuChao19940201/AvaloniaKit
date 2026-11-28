using Avalonia.Threading;
using AvaloniaKit.Services;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaKit.Browser.Services;

/// <summary>
/// Browser (WASM) 端 AI 语音服务：基于 Web Speech API (speechSynthesis + SpeechRecognition)
/// </summary>
[SupportedOSPlatform("browser")]
public sealed partial class BrowserAiVoiceService : IAiVoiceService
{
    private static readonly IReadOnlyList<AiVoiceOption> Voices =
    [
        new("MSTTS_V110_zhCN_HuihuiM", "慧慧 · 温柔女声", "浏览器中文女声（默认）", "zh-CN"),
        new("MSTTS_V110_zhCN_YaoyaoM", "瑶瑶 · 甜美女声", "清亮活泼中文女声", "zh-CN"),
        new("MSTTS_V110_zhCN_KangkangM", "康康 · 沉稳男声", "低沉稳重中文男声", "zh-CN"),
    ];

    [JSImport("aiSpeak", "aivoice")]
    private static partial void JsSpeak(string text, string voiceId);

    [JSImport("aiStopSpeak", "aivoice")]
    private static partial void JsStopSpeak();

    [JSImport("aiSupportsRecognition", "aivoice")]
    private static partial bool JsSupportsRecognition();

    [JSImport("aiStartListen", "aivoice")]
    private static partial void JsStartListen();

    [JSImport("aiStopListen", "aivoice")]
    private static partial void JsStopListen();

    [JSImport("aiCancelListen", "aivoice")]
    private static partial void JsCancelListen();

    [JSImport("aiSetCallbacks", "aivoice")]
    private static partial void JsSetCallbacks(
        [JSMarshalAs<JSType.Function>] Action onSpeakEnd,
        [JSMarshalAs<JSType.Function<JSType.String>>] Action<string> onPartial,
        [JSMarshalAs<JSType.Function<JSType.String>>] Action<string> onFinal,
        [JSMarshalAs<JSType.Function<JSType.Number>>] Action<double> onLevel);

    private TaskCompletionSource<bool>? _speakTcs;
    private TaskCompletionSource<string?>? _sttTcs;

    public BrowserAiVoiceService()
    {
        JsSetCallbacks(
            onSpeakEnd: () => Dispatcher.UIThread.Post(() =>
            {
                IsSpeaking = false;
                _speakTcs?.TrySetResult(true);
                _speakTcs = null;
                SpeakCompleted?.Invoke(this, EventArgs.Empty);
            }),
            onPartial: text => Dispatcher.UIThread.Post(() =>
            {
                PartialSpeechRecognized?.Invoke(this, text);
            }),
            onFinal: text => Dispatcher.UIThread.Post(() =>
            {
                IsListening = false;
                _sttTcs?.TrySetResult(string.IsNullOrWhiteSpace(text) ? null : text.Trim());
                _sttTcs = null;
            }),
            onLevel: level => Dispatcher.UIThread.Post(() =>
            {
                InputLevelChanged?.Invoke(this, Math.Clamp(level, 0, 1));
            }));
    }

    public string CurrentVoiceId { get; set; } = Voices[0].Id;
    public bool IsSpeaking { get; private set; }
    public bool IsListening { get; private set; }
    public bool SupportsSpeechRecognition => JsSupportsRecognition();

    public event EventHandler? SpeakCompleted;
    public event EventHandler<string>? PartialSpeechRecognized;
    public event EventHandler<double>? InputLevelChanged;
    public event EventHandler<string>? SpeechError;
    public event EventHandler<string>? StatusMessage;

    public IReadOnlyList<AiVoiceOption> GetAvailableVoices() => Voices;

    public async Task SpeakAsync(string text, string? voiceId = null, CancellationToken ct = default)
    {
        StopSpeaking();
        var clean = AiSpeechTextSanitizer.Sanitize(text);
        if (string.IsNullOrWhiteSpace(clean))
        {
            SpeakCompleted?.Invoke(this, EventArgs.Empty);
            return;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _speakTcs = tcs;
        IsSpeaking = true;

        using var reg = ct.Register(StopSpeaking);
        JsSpeak(clean, string.IsNullOrWhiteSpace(voiceId) ? CurrentVoiceId : voiceId);
        await tcs.Task;
    }

    public void StopSpeaking()
    {
        JsStopSpeak();
        IsSpeaking = false;
        _speakTcs?.TrySetResult(false);
        _speakTcs = null;
    }

    public async Task<string?> ListenOnceAsync(bool autoStopOnSilence = false, CancellationToken ct = default)
    {
        CancelListening();
        if (!SupportsSpeechRecognition)
        {
            SpeechError?.Invoke(this, "当前浏览器不支持网页语音识别，请使用 Chrome/Edge 或切到键盘输入");
            return null;
        }
        StatusMessage?.Invoke(this, string.Empty);

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sttTcs = tcs;
        IsListening = true;

        using var reg = ct.Register(CancelListening);
        JsStartListen();
        return await tcs.Task;
    }

    public void StopListening() => JsStopListen();

    public void CancelListening()
    {
        JsCancelListen();
        IsListening = false;
        _sttTcs?.TrySetResult(null);
        _sttTcs = null;
    }
}
