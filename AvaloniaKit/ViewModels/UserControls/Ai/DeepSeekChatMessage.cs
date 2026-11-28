using Avalonia.Media.Imaging;
using AvaloniaKit.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AvaloniaKit.ViewModels.UserControls.Ai;

/// <summary>
/// DeepSeek 对话消息项（支持用户多模态图片消息与助手思考/流式/操作栏状态）
/// </summary>
public partial class DeepSeekChatMessage : ObservableObject
{
    public bool IsUser { get; init; }
    public bool IsAssistant => !IsUser;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowActionBar))]
    private string _content = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReasoning))]
    private string _reasoningContent = "";

    [ObservableProperty]
    private bool _isReasoningExpanded = true;

    [ObservableProperty]
    private bool _isThinking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowActionBar))]
    private bool _isStreaming;

    [ObservableProperty]
    private string _thinkingDurationText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchSummary))]
    private string _searchSummaryText = "";

    [ObservableProperty]
    private bool _isLiked;

    [ObservableProperty]
    private bool _isDisliked;

    [ObservableProperty]
    private bool _isSpeakingThis;

    [ObservableProperty]
    private string _modelLabel = "DeepSeek";

    public ChatImageAttachment? Attachment { get; init; }

    public Bitmap? ImageBitmap => Attachment?.PreviewBitmap;
    public bool HasImage => Attachment?.PreviewBitmap != null;
    public bool HasReasoning => !string.IsNullOrEmpty(ReasoningContent);
    public bool HasSearchSummary => !string.IsNullOrEmpty(SearchSummaryText);
    public bool ShowActionBar => IsAssistant && !IsStreaming && !string.IsNullOrEmpty(Content);
}
