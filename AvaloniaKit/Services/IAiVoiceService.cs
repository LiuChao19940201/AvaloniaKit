using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaKit.Services;

/// <summary>可选朗读音色</summary>
public sealed record AiVoiceOption(string Id, string Name, string Description, string Locale);

/// <summary>
/// 跨平台 AI 语音服务接口（TTS 朗读 + STT 语音识别）
/// </summary>
public interface IAiVoiceService
{
    IReadOnlyList<AiVoiceOption> GetAvailableVoices();
    string CurrentVoiceId { get; set; }
    bool IsSpeaking { get; }
    bool IsListening { get; }
    bool SupportsSpeechRecognition { get; }

    event EventHandler? SpeakCompleted;
    event EventHandler<string>? PartialSpeechRecognized;
    event EventHandler<double>? InputLevelChanged;
    event EventHandler<string>? SpeechError;
    event EventHandler<string>? StatusMessage;

    void WarmUp() { }
    Task SpeakAsync(string text, string? voiceId = null, CancellationToken ct = default);
    void StopSpeaking();

    Task<string?> ListenOnceAsync(bool autoStopOnSilence = false, CancellationToken ct = default);
    void StopListening();
    void CancelListening();
}

/// <summary>将 Markdown 回复清洗为适合语音朗读的自然纯文本</summary>
public static partial class AiSpeechTextSanitizer
{
    public static string Sanitize(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return string.Empty;

        var text = markdown;
        // 替换围栏代码块内容为简短提示，避免朗读大量符号
        text = CodeBlockRegex().Replace(text, "，代码片段已略，");
        // 行内代码去掉反引号
        text = InlineCodeRegex().Replace(text, "$1");
        // Markdown 链接保留显示文字
        text = MarkdownLinkRegex().Replace(text, "$1");
        // 标题井号与加粗斜体/引用/无序列表前缀
        text = HeadingRegex().Replace(text, "");
        text = EmphasisRegex().Replace(text, "");
        text = BulletRegex().Replace(text, "");
        // 清理多余空白
        text = MultiWhitespaceRegex().Replace(text, " ").Trim();
        return text;
    }

    [GeneratedRegex(@"```[\s\S]*?```", RegexOptions.Compiled)]
    private static partial Regex CodeBlockRegex();

    [GeneratedRegex(@"`([^`]*)`", RegexOptions.Compiled)]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\([^\)]+\)", RegexOptions.Compiled)]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"^\s{0,3}#{1,6}\s+", RegexOptions.Multiline | RegexOptions.Compiled)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"(\*\*|__|~~|\*|_)", RegexOptions.Compiled)]
    private static partial Regex EmphasisRegex();

    [GeneratedRegex(@"^\s*([-*+>]|\d+\.)\s+", RegexOptions.Multiline | RegexOptions.Compiled)]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.Compiled)]
    private static partial Regex MultiWhitespaceRegex();
}

/// <summary>测试/未注册平台服务的空实现兜底</summary>
public sealed class NullAiVoiceService : IAiVoiceService
{
    private static readonly IReadOnlyList<AiVoiceOption> DefaultVoices =
    [
        new("MSTTS_V110_zhCN_HuihuiM", "慧慧 · 温柔女声", "标准普通话女声（默认）", "zh-CN"),
        new("MSTTS_V110_zhCN_YaoyaoM", "瑶瑶 · 甜美女声", "轻快自然中文女声", "zh-CN"),
        new("MSTTS_V110_zhCN_KangkangM", "康康 · 沉稳男声", "清晰稳重中文男声", "zh-CN"),
    ];

    public IReadOnlyList<AiVoiceOption> GetAvailableVoices() => DefaultVoices;
    public string CurrentVoiceId { get; set; } = DefaultVoices[0].Id;
    public bool IsSpeaking => false;
    public bool IsListening => false;
    public bool SupportsSpeechRecognition => false;

    public event EventHandler? SpeakCompleted;
    public event EventHandler<string>? PartialSpeechRecognized;
    public event EventHandler<double>? InputLevelChanged;
    public event EventHandler<string>? SpeechError;
    public event EventHandler<string>? StatusMessage;

    public Task SpeakAsync(string text, string? voiceId = null, CancellationToken ct = default)
    {
        SpeakCompleted?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public void StopSpeaking() { }

    public Task<string?> ListenOnceAsync(bool autoStopOnSilence = false, CancellationToken ct = default)
    {
        PartialSpeechRecognized?.Invoke(this, string.Empty);
        InputLevelChanged?.Invoke(this, 0);
        SpeechError?.Invoke(this, string.Empty);
        StatusMessage?.Invoke(this, string.Empty);
        return Task.FromResult<string?>(null);
    }

    public void StopListening() { }
    public void CancelListening() { }
}
