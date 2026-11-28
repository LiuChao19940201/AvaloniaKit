using AVFoundation;
using AvaloniaKit.Services;
using Foundation;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaKit.iOS.Services;

/// <summary>
/// iOS 端 AI 语音服务实现（基于 AVSpeechSynthesizer）
/// </summary>
public sealed class IosAiVoiceService : IAiVoiceService, IDisposable
{
    private static readonly IReadOnlyList<AiVoiceOption> Voices =
    [
        new("MSTTS_V110_zhCN_HuihuiM", "慧慧 · 温柔女声", "iOS 中文默认音色", "zh-CN"),
        new("MSTTS_V110_zhCN_YaoyaoM", "瑶瑶 · 甜美女声", "清亮活泼中文女声", "zh-CN"),
        new("MSTTS_V110_zhCN_KangkangM", "康康 · 沉稳男声", "低沉稳重中文男声", "zh-CN"),
    ];

    private readonly AVSpeechSynthesizer _synthesizer = new();
    private TaskCompletionSource<bool>? _speakTcs;

    public IosAiVoiceService()
    {
        _synthesizer.Delegate = new SpeechDelegate(this);
    }

    public string CurrentVoiceId { get; set; } = Voices[0].Id;
    public bool IsSpeaking { get; private set; }
    public bool IsListening => false;
    public bool SupportsSpeechRecognition => false;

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

        var selected = string.IsNullOrWhiteSpace(voiceId) ? CurrentVoiceId : voiceId;
        var utterance = new AVSpeechUtterance(clean)
        {
            Voice = AVSpeechSynthesisVoice.FromLanguage("zh-CN"),
            PitchMultiplier = selected switch
            {
                "MSTTS_V110_zhCN_YaoyaoM" => 1.20f,
                "MSTTS_V110_zhCN_KangkangM" => 0.78f,
                _ => 1.02f,
            },
            Rate = AVSpeechUtterance.DefaultSpeechRate,
        };

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _speakTcs = tcs;
        IsSpeaking = true;

        using var reg = ct.Register(StopSpeaking);
        _synthesizer.SpeakUtterance(utterance);
        await tcs.Task;
    }

    public void StopSpeaking()
    {
        try { _synthesizer.StopSpeaking(AVSpeechBoundary.Immediate); } catch { }
        IsSpeaking = false;
        _speakTcs?.TrySetResult(false);
        _speakTcs = null;
    }

    public Task<string?> ListenOnceAsync(bool autoStopOnSilence = false, CancellationToken ct = default)
    {
        PartialSpeechRecognized?.Invoke(this, string.Empty);
        InputLevelChanged?.Invoke(this, 0);
        StatusMessage?.Invoke(this, string.Empty);
        SpeechError?.Invoke(this, "iOS 端暂未启用麦克风听写，请切到键盘输入");
        return Task.FromResult<string?>(null);
    }

    public void StopListening() { }
    public void CancelListening() { }

    public void Dispose()
    {
        StopSpeaking();
        _synthesizer.Dispose();
    }

    private sealed class SpeechDelegate(IosAiVoiceService owner) : AVSpeechSynthesizerDelegate
    {
        public override void DidFinishSpeechUtterance(AVSpeechSynthesizer synthesizer, AVSpeechUtterance utterance)
        {
            owner.IsSpeaking = false;
            owner._speakTcs?.TrySetResult(true);
            owner._speakTcs = null;
            owner.SpeakCompleted?.Invoke(owner, EventArgs.Empty);
        }

        public override void DidCancelSpeechUtterance(AVSpeechSynthesizer synthesizer, AVSpeechUtterance utterance)
        {
            owner.IsSpeaking = false;
            owner._speakTcs?.TrySetResult(false);
            owner._speakTcs = null;
        }
    }
}
