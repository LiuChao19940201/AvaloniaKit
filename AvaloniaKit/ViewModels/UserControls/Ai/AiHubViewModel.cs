using Avalonia.Threading;
using AvaloniaKit.Messages;
using AvaloniaKit.Models;
using AvaloniaKit.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaKit.ViewModels.UserControls.Ai;

/// <summary>
/// 第二个主 Tab「AI」入口列表页
/// · 动态关联本地 DeepSeek API Key 配置状态：未配置显示「未接入」，配置后显示「已接入」
/// </summary>
public partial class AiHubViewModel : PageViewModelBase, INavigationAware, IRecipient<DeepSeekConnectionStatusChangedMessage>
{
    private const string SettingsStorageKey = "deepseek_settings_v3";
    private readonly ILocalDataService? _localData;
    private CancellationTokenSource? _toastCts;

    public override string Title => "AI";

    public IReadOnlyList<AiProviderItem> Providers { get; } =
    [
        new(AiProviderKind.DeepSeek, "DeepSeek", "深度思考 · 智能搜索 · 识图 · 语音通话", "未接入", false),
        new(AiProviderKind.Doubao, "豆包", "字节跳动 AI 助手 · 日常陪伴与创作", "敬请期待", false),
        new(AiProviderKind.Qwen, "通义千问", "阿里云大模型 · 全能问答与办公", "敬请期待", false),
        new(AiProviderKind.Kimi, "Kimi", "Moonshot · 超长文本阅读与解析", "敬请期待", false),
        new(AiProviderKind.ChatGpt, "ChatGPT", "OpenAI · 多任务智能对话助手", "敬请期待", false),
        new(AiProviderKind.Gemini, "Gemini", "Google · 多模态理解与推理", "敬请期待", false),
    ];

    public AiHubViewModel(ILocalDataService? localDataService = null)
    {
        _localData = localDataService;
        WeakReferenceMessenger.Default.Register(this);
        _ = SyncDeepSeekStatusAsync();
    }

    public void OnNavigatedTo() => _ = SyncDeepSeekStatusAsync();

    public void Receive(DeepSeekConnectionStatusChangedMessage message)
    {
        if (Dispatcher.UIThread.CheckAccess())
            ApplyDeepSeekStatus(message.IsConfigured);
        else
            Dispatcher.UIThread.Post(() => ApplyDeepSeekStatus(message.IsConfigured));
    }

    private async Task SyncDeepSeekStatusAsync()
    {
        if (_localData == null) return;
        try
        {
            var json = await _localData.LoadSettingAsync(SettingsStorageKey);
            if (string.IsNullOrWhiteSpace(json))
            {
                ApplyDeepSeekStatus(false);
                return;
            }
            var state = DeepSeekSettingsState.FromJson(json);
            bool configured = state.Keys.Any(k => !string.IsNullOrWhiteSpace(k.ApiKey));
            ApplyDeepSeekStatus(configured);
        }
        catch { }
    }

    private void ApplyDeepSeekStatus(bool configured)
    {
        var deepSeek = Providers[0];
        deepSeek.IsAvailable = configured;
        deepSeek.BadgeText = configured ? "已接入" : "未接入";
    }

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

        _ = ShowToastAsync($"{item.Name} 暂未开放，请点击 DeepSeek 体验");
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
