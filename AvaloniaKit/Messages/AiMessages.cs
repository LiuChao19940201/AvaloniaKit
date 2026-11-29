namespace AvaloniaKit.Messages;

/// <summary>从 AI 列表页导航进入 DeepSeek 主页</summary>
public sealed class NavigateToDeepSeekMessage;

/// <summary>从 DeepSeek 主页返回 AI 列表页</summary>
public sealed class NavigateBackFromDeepSeekMessage;

/// <summary>DeepSeek API Key 配置状态变更通知（有有效 Key 为 true，空则为 false）</summary>
public sealed record DeepSeekConnectionStatusChangedMessage(bool IsConfigured);
