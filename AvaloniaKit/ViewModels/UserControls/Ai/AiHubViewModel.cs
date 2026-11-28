using AvaloniaKit.Messages;
using AvaloniaKit.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaKit.ViewModels.UserControls.Ai;

/// <summary>
/// 第二个主 Tab「AI」入口列表页（替代原通讯录）
/// </summary>
public partial class AiHubViewModel : PageViewModelBase
{
    private CancellationTokenSource? _toastCts;

    public override string Title => "AI";

    public IReadOnlyList<AiProviderItem> Providers { get; } =
    [
        new(AiProviderKind.DeepSeek, "DeepSeek", "深度思考 · 智能搜索 · 识图 · 语音通话", "已接入", true),
        new(AiProviderKind.Doubao, "豆包", "字节跳动 AI 助手 · 日常陪伴与创作", "敬请期待", false),
        new(AiProviderKind.Qwen, "通义千问", "阿里云大模型 · 全能问答与办公", "敬请期待", false),
        new(AiProviderKind.Kimi, "Kimi", "Moonshot · 超长文本阅读与解析", "敬请期待", false),
        new(AiProviderKind.ChatGpt, "ChatGPT", "OpenAI · 多任务智能对话助手", "敬请期待", false),
        new(AiProviderKind.Gemini, "Gemini", "Google · 多模态理解与推理", "敬请期待", false),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusToast))]
    private string? _statusToast;

    public bool HasStatusToast => !string.IsNullOrWhiteSpace(StatusToast);

    [RelayCommand]
    private void OpenProvider(AiProviderItem? item)
    {
        if (item == null) return;

        if (item.Kind == AiProviderKind.DeepSeek)
        {
            StatusToast = null;
            WeakReferenceMessenger.Default.Send(new NavigateToDeepSeekMessage());
            return;
        }

        _ = ShowToastAsync($"当前已完整接入 DeepSeek，{item.Name} 敬请期待");
    }

    private async Task ShowToastAsync(string message)
    {
        _toastCts?.Cancel();
        var cts = _toastCts = new CancellationTokenSource();
        StatusToast = message;
        try
        {
            await Task.Delay(2400, cts.Token);
            if (!cts.IsCancellationRequested)
                StatusToast = null;
        }
        catch (OperationCanceledException) { }
    }
}
