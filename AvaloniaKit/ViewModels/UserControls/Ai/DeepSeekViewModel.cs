using Avalonia.Media.Imaging;
using Avalonia.Threading;
using AvaloniaKit.Messages;
using AvaloniaKit.Models;
using AvaloniaKit.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaKit.ViewModels.UserControls.Ai;

/// <summary>
/// DeepSeek 主页 ViewModel：
/// · 高度还原 DeepSeek App 主界面（空态欢迎页、按住说话+蓝色波纹遮罩、键盘文字输入、深度思考、智能搜索、图片导入）
/// · 真实对接 DeepSeek 流式对话 API（支持 deepseek-chat / deepseek-reasoner / base64 多模态识图）
/// · 全屏语音打电话闭环（聆听 → DeepSeek → 选中音色朗读 → 自动下一轮聆听）
/// · 左上角设置抽屉：仅提供 Key 选择/修改/新增/删除/测试 与 朗读音色切换/试听
/// </summary>
public partial class DeepSeekViewModel : PageViewModelBase, ISubPageViewModel, INavigationAware
{
    private const string SettingsStorageKey = "deepseek_settings_v3";
    private const string LegacyV2StorageKey = "deepseek_settings_v2";
    private const string LegacySettingsStorageKey = "deepseek_settings_v1";
    private const int WaveBarCount = 24;

    private readonly DeepSeekApiService _api;
    private readonly WebSearchService _webSearch;
    private readonly ILocalDataService? _localData;
    private readonly IImagePickerService? _imagePicker;
    private readonly IAiVoiceService _voice;

    private DeepSeekSettingsState _settings = DeepSeekSettingsState.CreateDefault();
    private CancellationTokenSource? _chatCts;
    private CancellationTokenSource? _voiceCallCts;
    private CancellationTokenSource? _holdSttCts;
    private CancellationTokenSource? _toastCts;
    private Task<string?>? _holdSttTask;
    private DeepSeekChatMessage? _speakingMessage;
    private string? _lastSpeechError;
    private DateTimeOffset _voiceCallStartUtc;
    private bool _settingsLoaded;

    public override string Title => "DeepSeek";
    public override bool ShowTitleBar => false;
    public override bool ShowTabBar => false;

    /// <summary>请求 View 滚动到底部事件</summary>
    public event EventHandler? ScrollToBottomRequested;

    /// <summary>请求 View 写入系统剪贴板事件</summary>
    public event EventHandler<string>? CopyToClipboardRequested;

    /// <summary>切到键盘输入时请求 View 自动聚焦文本框并呼出软键盘</summary>
    public event EventHandler? FocusInputRequested;

    public ObservableCollection<DeepSeekChatMessage> Messages { get; } = new();
    public ObservableCollection<double> WaveBarHeights { get; } = new();
    public ObservableCollection<DeepSeekApiKeyItem> ApiKeys { get; } = new();
    public ObservableCollection<AiVoiceOption> AvailableVoices { get; } = new();

    public DeepSeekViewModel(
        DeepSeekApiService? apiService = null,
        WebSearchService? webSearchService = null,
        ILocalDataService? localDataService = null,
        IImagePickerService? imagePickerService = null,
        IAiVoiceService? voiceService = null)
    {
        _api = apiService ?? new DeepSeekApiService();
        _webSearch = webSearchService ?? new WebSearchService();
        _localData = localDataService;
        _imagePicker = imagePickerService;
        _voice = voiceService ?? new NullAiVoiceService();

        for (int i = 0; i < WaveBarCount; i++)
            WaveBarHeights.Add(6);

        Messages.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasMessages));
            OnPropertyChanged(nameof(ShowFooterDisclaimer));
        };

        _voice.SpeakCompleted += OnVoiceSpeakCompleted;
        _voice.PartialSpeechRecognized += OnVoicePartialRecognized;
        _voice.InputLevelChanged += OnVoiceInputLevelChanged;
        _voice.SpeechError += OnVoiceSpeechError;
        _voice.StatusMessage += OnVoiceStatusMessage;

        SyncVoicesFromService();
        ApplySettingsToUi(_settings);
        _ = LoadSettingsAsync();
    }

    // ── 页面状态 ─────────────────────────────────────────────────────────────
    public bool HasMessages => Messages.Count > 0;
    public bool ShowFooterDisclaimer => HasMessages;

    [ObservableProperty]
    private string _chatTitle = "";

    [ObservableProperty]
    private bool _isVoiceInputMode = true;

    [ObservableProperty]
    private bool _isDeepThinkingEnabled;

    [ObservableProperty]
    private bool _isWebSearchEnabled;

    [ObservableProperty]
    private bool _isAutoSpeakEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendMessage))]
    private string _inputText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendMessage))]
    private bool _isGenerating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingImage))]
    [NotifyPropertyChangedFor(nameof(PendingImageBitmap))]
    [NotifyPropertyChangedFor(nameof(CanSendMessage))]
    private ChatImageAttachment? _pendingImage;

    public bool HasPendingImage => PendingImage?.PreviewBitmap != null;
    public Bitmap? PendingImageBitmap => PendingImage?.PreviewBitmap;
    public bool CanSendMessage => !IsGenerating && (!string.IsNullOrWhiteSpace(InputText) || HasPendingImage);

    // ── 按住说话遮罩状态 ─────────────────────────────────────────────────────
    [ObservableProperty]
    private bool _isRecordingOverlayVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordingHintText))]
    private bool _isCancellingVoice;

    public string RecordingHintText => IsCancellingVoice ? "松手取消发送" : "松手发送，上滑取消";

    [ObservableProperty]
    private string _recordingLiveText = "";

    // ── 轻提示 Toast ─────────────────────────────────────────────────────────
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToast))]
    private string? _toastMessage;

    public bool HasToast => !string.IsNullOrWhiteSpace(ToastMessage);

    // ── 左上角设置抽屉（仅 Key 管理 + 朗读音色） ────────────────────────────
    [ObservableProperty]
    private bool _isSettingsDrawerOpen;

    [ObservableProperty]
    private string _selectedKeyId = "";

    [ObservableProperty]
    private string _editingKeyName = "";

    [ObservableProperty]
    private string _editingKeyValue = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeyPasswordChar))]
    private bool _isKeyPlainVisible;

    public char KeyPasswordChar => IsKeyPlainVisible ? '\0' : '•';

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasKeyTestStatus))]
    private string _keyTestStatusText = "";

    public bool HasKeyTestStatus => !string.IsNullOrWhiteSpace(KeyTestStatusText);

    [ObservableProperty]
    private string _selectedVoiceId = DeepSeekSettingsState.DefaultVoiceId;

    public string ActiveKeyDisplayName =>
        ApiKeys.FirstOrDefault(k => k.Id == SelectedKeyId)?.Name ?? "未配置";

    public string ActiveVoiceDisplayName =>
        AvailableVoices.FirstOrDefault(v => v.Id == SelectedVoiceId)?.Name ?? "默认音色";

    // ── 全屏语音通话状态 ─────────────────────────────────────────────────────
    [ObservableProperty]
    private bool _isVoiceCallActive;

    [ObservableProperty]
    private string _voiceCallStatusText = "准备连接...";

    [ObservableProperty]
    private string _voiceCallDurationText = "00:00";

    [ObservableProperty]
    private string _voiceCallUserTranscript = "";

    [ObservableProperty]
    private string _voiceCallAiReplyPreview = "";

    [ObservableProperty]
    private bool _isCallMuted;

    // ── 生命周期 & 返回 ──────────────────────────────────────────────────────
    public async void OnNavigatedTo()
    {
        _voice.WarmUp();
        if (!_settingsLoaded)
            await LoadSettingsAsync();
    }

    [RelayCommand]
    private void GoBack()
    {
        if (IsVoiceCallActive)
        {
            EndVoiceCall();
            return;
        }
        if (IsSettingsDrawerOpen)
        {
            IsSettingsDrawerOpen = false;
            return;
        }

        StopGenerating();
        _voice.StopSpeaking();
        _voice.CancelListening();
        WeakReferenceMessenger.Default.Send(new NavigateBackFromDeepSeekMessage());
    }

    [RelayCommand]
    private void BackToAiHub()
    {
        IsSettingsDrawerOpen = false;
        EndVoiceCall();
        StopGenerating();
        _voice.StopSpeaking();
        _voice.CancelListening();
        WeakReferenceMessenger.Default.Send(new NavigateBackFromDeepSeekMessage());
    }

    // ── 输入模式与功能开关 ───────────────────────────────────────────────────
    [RelayCommand]
    private void ToggleInputMode()
    {
        IsVoiceInputMode = !IsVoiceInputMode;
        if (!IsVoiceInputMode)
            FocusInputRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ToggleDeepThinking() => IsDeepThinkingEnabled = !IsDeepThinkingEnabled;

    [RelayCommand]
    private void ToggleWebSearch() => IsWebSearchEnabled = !IsWebSearchEnabled;

    [RelayCommand]
    private void ToggleAutoSpeak()
    {
        IsAutoSpeakEnabled = !IsAutoSpeakEnabled;
        _settings.AutoSpeak = IsAutoSpeakEnabled;
        if (!IsAutoSpeakEnabled)
            _voice.StopSpeaking();
        _ = SaveSettingsAsync();
        ShowToast(IsAutoSpeakEnabled ? "已开启自动语音播报" : "已关闭自动语音播报");
    }

    [RelayCommand]
    private void NewChat()
    {
        StopGenerating();
        _voice.StopSpeaking();
        Messages.Clear();
        ChatTitle = "";
        PendingImage = null;
        InputText = "";
    }

    // ── 图片导入 ─────────────────────────────────────────────────────────────
    [RelayCommand]
    private async Task PickImageAsync()
    {
        if (_imagePicker == null)
        {
            ShowToast("当前平台暂不支持选择图片");
            return;
        }

        var stream = await _imagePicker.PickImageAsync();
        if (stream == null) return;

        try
        {
            using (stream)
            {
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms);
                var rawBytes = ms.ToArray();
                if (rawBytes.Length == 0) return;

                var mime = DetectImageMimeType(rawBytes);
                ms.Position = 0;
                var preview = Bitmap.DecodeToWidth(ms, 480, BitmapInterpolationMode.MediumQuality);

                // 若原图过大（> 3.5MB），使用编码后的预览图控制上传体积，保证接口快速响应
                byte[] uploadBytes = rawBytes;
                string uploadMime = mime;
                if (rawBytes.Length > 3_500_000)
                {
                    using var encoded = new MemoryStream();
                    preview.Save(encoded, PngBitmapEncoderOptions.Default);
                    uploadBytes = encoded.ToArray();
                    uploadMime = "image/png";
                }

                PendingImage = new ChatImageAttachment(
                    uploadMime,
                    Convert.ToBase64String(uploadBytes),
                    preview);

                // 导入图片后若当前为按住说话模式，切到文字输入方便补充提问（仍可随时切回语音）
                if (IsVoiceInputMode)
                    IsVoiceInputMode = false;
            }
        }
        catch (Exception ex)
        {
            ShowToast($"图片读取失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void RemovePendingImage() => PendingImage = null;

    // ── 文字与多模态发送 ─────────────────────────────────────────────────────
    [RelayCommand]
    private async Task SendTextMessageAsync()
    {
        var text = InputText.Trim();
        var image = PendingImage;

        if (IsGenerating || (string.IsNullOrEmpty(text) && image == null))
            return;

        InputText = "";
        PendingImage = null;

        if (string.IsNullOrEmpty(text) && image != null)
            text = "请识别并分析这张图片的内容。";

        await SendMessageCoreAsync(text, image, isVoiceCallTurn: false, CancellationToken.None);
    }

    [RelayCommand]
    private void StopGenerating()
    {
        _chatCts?.Cancel();
        _chatCts = null;
        IsGenerating = false;
    }

    private async Task<string?> SendMessageCoreAsync(
        string userText,
        ChatImageAttachment? image,
        bool isVoiceCallTurn,
        CancellationToken externalCt)
    {
        var apiKey = GetCurrentApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            ShowToast("请先点击左上角配置有效的 DeepSeek API Key");
            IsSettingsDrawerOpen = true;
            return null;
        }

        _chatCts?.Cancel();
        var cts = _chatCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var ct = cts.Token;

        if (string.IsNullOrWhiteSpace(ChatTitle))
            ChatTitle = userText.Length > 12 ? userText[..12] + "…" : userText;

        var userMsg = new DeepSeekChatMessage
        {
            IsUser = true,
            Content = userText,
            Attachment = image
        };
        Messages.Add(userMsg);

        var useReasoner = IsDeepThinkingEnabled && !isVoiceCallTurn;
        var modelId = useReasoner ? "deepseek-reasoner" : "deepseek-chat";

        var assistantMsg = new DeepSeekChatMessage
        {
            IsUser = false,
            IsStreaming = true,
            IsThinking = useReasoner,
            ThinkingDurationText = useReasoner ? "深度思考中…" : "",
            ModelLabel = useReasoner ? "DeepSeek 深度思考" : "DeepSeek"
        };
        Messages.Add(assistantMsg);
        IsGenerating = true;
        ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);

        var sw = Stopwatch.StartNew();
        var reasoningSb = new StringBuilder();
        var contentSb = new StringBuilder();

        try
        {
            // 构建系统提示词（智能搜索 + 语音通话口语要求）
            var sysParts = new List<string>();
            if (IsWebSearchEnabled && !string.IsNullOrWhiteSpace(userText))
            {
                assistantMsg.SearchSummaryText = "正在联网搜索…";
                var searchResults = await _webSearch.SearchAsync(userText, 4, ct);
                if (searchResults.Count > 0)
                {
                    assistantMsg.SearchSummaryText = $"已联网搜索 {searchResults.Count} 条参考资料";
                    var sb = new StringBuilder();
                    sb.AppendLine("以下是实时联网搜索到的参考资料，请结合这些最新信息准确回答用户问题：");
                    for (int i = 0; i < searchResults.Count; i++)
                    {
                        var r = searchResults[i];
                        sb.AppendLine($"[{i + 1}] {r.Title}");
                        if (!string.IsNullOrWhiteSpace(r.Snippet))
                            sb.AppendLine($"    摘要：{r.Snippet}");
                        if (!string.IsNullOrWhiteSpace(r.Url))
                            sb.AppendLine($"    来源：{r.Url}");
                    }
                    sysParts.Add(sb.ToString());
                }
                else
                {
                    assistantMsg.SearchSummaryText = "";
                }
            }

            if (isVoiceCallTurn)
            {
                sysParts.Add("当前处于实时语音通话模式，请用简洁、自然、口语化的中文回答（一般控制在 2 到 4 句话内），不要使用 Markdown 标题、表格或符号列表。");
            }

            var systemPrompt = sysParts.Count > 0 ? string.Join("\n\n", sysParts) : null;

            // 构建历史记录（最多保留最近 16 条，排除当前占位助手消息）
            var history = Messages
                .Take(Messages.Count - 1)
                .TakeLast(16)
                .Select(m => new DeepSeekRequestMessage(
                    m.IsUser ? "user" : "assistant",
                    m.Content,
                    m.Attachment))
                .ToList();

            var lastScrollTick = 0L;
            await _api.StreamChatAsync(
                apiKey,
                modelId,
                history,
                systemPrompt,
                onReasoningDelta: delta => Dispatcher.UIThread.Post(() =>
                {
                    reasoningSb.Append(delta);
                    assistantMsg.ReasoningContent = reasoningSb.ToString();
                    var now = Environment.TickCount64;
                    if (now - lastScrollTick >= 80)
                    {
                        lastScrollTick = now;
                        ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
                    }
                }),
                onContentDelta: delta => Dispatcher.UIThread.Post(() =>
                {
                    if (assistantMsg.IsThinking)
                    {
                        assistantMsg.IsThinking = false;
                        assistantMsg.ThinkingDurationText = $"已深度思考 ({Math.Max(1, (int)sw.Elapsed.TotalSeconds)} 秒)";
                    }
                    contentSb.Append(delta);
                    assistantMsg.Content = contentSb.ToString();
                    if (isVoiceCallTurn)
                        VoiceCallAiReplyPreview = assistantMsg.Content;
                    var now = Environment.TickCount64;
                    if (now - lastScrollTick >= 80)
                    {
                        lastScrollTick = now;
                        ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
                    }
                }),
                ct);

            if (assistantMsg.IsThinking)
            {
                assistantMsg.IsThinking = false;
                if (reasoningSb.Length > 0)
                    assistantMsg.ThinkingDurationText = $"已深度思考 ({Math.Max(1, (int)sw.Elapsed.TotalSeconds)} 秒)";
            }

            // 某些情况下模型可能只输出思考而正文为空，兜底提示
            if (string.IsNullOrWhiteSpace(assistantMsg.Content) && reasoningSb.Length > 0)
                assistantMsg.Content = "（思考过程已生成，详见上方思考内容。）";

            var finalText = assistantMsg.Content;

            if (!isVoiceCallTurn && IsAutoSpeakEnabled && !string.IsNullOrWhiteSpace(finalText))
                _ = SpeakMessageInternalAsync(assistantMsg);

            return finalText;
        }
        catch (OperationCanceledException)
        {
            if (string.IsNullOrWhiteSpace(assistantMsg.Content))
                assistantMsg.Content = "已停止生成。";
            return null;
        }
        catch (Exception ex)
        {
            assistantMsg.IsThinking = false;
            assistantMsg.Content = $"请求失败：{ex.Message}";
            ShowToast(ex.Message);
            return null;
        }
        finally
        {
            assistantMsg.IsStreaming = false;
            assistantMsg.IsThinking = false;
            IsGenerating = false;
            ScrollToBottomRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    // ── 消息操作栏命令 ───────────────────────────────────────────────────────
    [RelayCommand]
    private void ToggleReasoningExpand(DeepSeekChatMessage? msg)
    {
        if (msg == null) return;
        msg.IsReasoningExpanded = !msg.IsReasoningExpanded;
    }

    [RelayCommand]
    private void CopyMessage(DeepSeekChatMessage? msg)
    {
        if (msg == null || string.IsNullOrEmpty(msg.Content)) return;
        CopyToClipboardRequested?.Invoke(this, msg.Content);
        ShowToast("已复制到剪贴板");
    }

    [RelayCommand]
    private void ToggleLike(DeepSeekChatMessage? msg)
    {
        if (msg == null) return;
        msg.IsLiked = !msg.IsLiked;
        if (msg.IsLiked) msg.IsDisliked = false;
    }

    [RelayCommand]
    private void ToggleDislike(DeepSeekChatMessage? msg)
    {
        if (msg == null) return;
        msg.IsDisliked = !msg.IsDisliked;
        if (msg.IsDisliked) msg.IsLiked = false;
    }

    [RelayCommand]
    private void SpeakMessage(DeepSeekChatMessage? msg)
    {
        if (msg == null || string.IsNullOrWhiteSpace(msg.Content)) return;

        if (msg.IsSpeakingThis)
        {
            _voice.StopSpeaking();
            msg.IsSpeakingThis = false;
            _speakingMessage = null;
            return;
        }

        _ = SpeakMessageInternalAsync(msg);
    }

    private async Task SpeakMessageInternalAsync(DeepSeekChatMessage msg)
    {
        if (_speakingMessage != null)
            _speakingMessage.IsSpeakingThis = false;

        _speakingMessage = msg;
        msg.IsSpeakingThis = true;
        await _voice.SpeakAsync(msg.Content, SelectedVoiceId);
    }

    [RelayCommand]
    private async Task RegenerateMessageAsync(DeepSeekChatMessage? msg)
    {
        if (msg == null || IsGenerating) return;

        var idx = Messages.IndexOf(msg);
        if (idx <= 0) return;

        // 找到该助手消息前的最后一条用户消息
        DeepSeekChatMessage? prevUser = null;
        for (int i = idx - 1; i >= 0; i--)
        {
            if (Messages[i].IsUser)
            {
                prevUser = Messages[i];
                break;
            }
        }
        if (prevUser == null) return;

        // 移除该条及之后的消息重新生成
        while (Messages.Count > idx - 1 && Messages.Count > 0)
        {
            if (Messages[^1] == prevUser)
            {
                Messages.RemoveAt(Messages.Count - 1);
                break;
            }
            Messages.RemoveAt(Messages.Count - 1);
        }

        await SendMessageCoreAsync(prevUser.Content, prevUser.Attachment, isVoiceCallTurn: false, CancellationToken.None);
    }

    // ── 按住说话（图 2 交互） ────────────────────────────────────────────────
    public void BeginHoldVoice()
    {
        if (IsGenerating || IsVoiceCallActive) return;

        if (!_voice.SupportsSpeechRecognition)
        {
            ShowToast("当前平台暂不支持麦克风语音识别，请点击右下角切到键盘输入");
            return;
        }

        _voice.StopSpeaking();
        _holdSttCts?.Cancel();
        _holdSttCts = new CancellationTokenSource();

        IsCancellingVoice = false;
        RecordingLiveText = "";
        _lastSpeechError = null;
        ResetWaveBars();
        IsRecordingOverlayVisible = true;

        _holdSttTask = _voice.ListenOnceAsync(autoStopOnSilence: false, _holdSttCts.Token);
    }

    public void UpdateHoldCancelState(bool cancelling)
    {
        if (IsCancellingVoice != cancelling)
            IsCancellingVoice = cancelling;
    }

    public async Task EndHoldVoiceAsync()
    {
        if (!IsRecordingOverlayVisible) return;

        var cancelled = IsCancellingVoice;
        IsRecordingOverlayVisible = false;
        IsCancellingVoice = false;
        ResetWaveBars();

        var sttTask = _holdSttTask;
        _holdSttTask = null;

        if (cancelled)
        {
            _voice.CancelListening();
            _holdSttCts?.Cancel();
            ShowToast("已取消语音发送");
            return;
        }

        _voice.StopListening();
        string? recognized = null;
        if (sttTask != null)
        {
            try { recognized = await sttTask; }
            catch { }
        }

        if (string.IsNullOrWhiteSpace(recognized))
            recognized = RecordingLiveText.Trim();

        RecordingLiveText = "";

        if (string.IsNullOrWhiteSpace(recognized))
        {
            if (string.IsNullOrWhiteSpace(_lastSpeechError))
                ShowToast("未识别到清晰语音，请长按后多说一秒再松手");
            _lastSpeechError = null;
            return;
        }

        _lastSpeechError = null;
        await SendMessageCoreAsync(recognized, null, isVoiceCallTurn: false, CancellationToken.None);
    }

    // ── 全屏语音打电话闭环 ───────────────────────────────────────────────────
    [RelayCommand]
    private void StartVoiceCall()
    {
        if (IsVoiceCallActive) return;

        if (string.IsNullOrWhiteSpace(GetCurrentApiKey()))
        {
            ShowToast("请先点击左上角配置有效的 DeepSeek API Key");
            IsSettingsDrawerOpen = true;
            return;
        }

        StopGenerating();
        _voice.StopSpeaking();
        _voice.CancelListening();

        _voiceCallCts?.Cancel();
        var cts = _voiceCallCts = new CancellationTokenSource();

        IsCallMuted = false;
        VoiceCallUserTranscript = "";
        VoiceCallAiReplyPreview = "";
        VoiceCallStatusText = _voice.SupportsSpeechRecognition ? "正在聆听..." : "当前平台不支持实时麦克风识别";
        _voiceCallStartUtc = DateTimeOffset.UtcNow;
        VoiceCallDurationText = "00:00";
        IsVoiceCallActive = true;

        _ = RunVoiceCallTimerAsync(cts.Token);
        _ = RunVoiceCallLoopAsync(cts.Token);
    }

    [RelayCommand]
    private void EndVoiceCall()
    {
        if (!IsVoiceCallActive && _voiceCallCts == null) return;

        _voiceCallCts?.Cancel();
        _voiceCallCts = null;
        _voice.CancelListening();
        _voice.StopSpeaking();
        StopGenerating();

        IsVoiceCallActive = false;
        IsCallMuted = false;
    }

    [RelayCommand]
    private void ToggleCallMute()
    {
        IsCallMuted = !IsCallMuted;
        if (IsCallMuted)
        {
            _voice.CancelListening();
            VoiceCallStatusText = "麦克风已静音";
        }
        else
        {
            VoiceCallStatusText = "恢复聆听...";
        }
    }

    [RelayCommand]
    private void InterruptAndListenInCall()
    {
        if (!IsVoiceCallActive) return;
        _voice.StopSpeaking();
        StopGenerating();
        VoiceCallStatusText = "正在聆听...";
    }

    private async Task RunVoiceCallTimerAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && IsVoiceCallActive)
            {
                var elapsed = DateTimeOffset.UtcNow - _voiceCallStartUtc;
                Dispatcher.UIThread.Post(() =>
                {
                    VoiceCallDurationText = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
                });
                await Task.Delay(1000, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunVoiceCallLoopAsync(CancellationToken ct)
    {
        if (!_voice.SupportsSpeechRecognition)
            return;

        while (!ct.IsCancellationRequested && IsVoiceCallActive)
        {
            if (IsCallMuted)
            {
                await Task.Delay(250, ct);
                continue;
            }

            Dispatcher.UIThread.Post(() =>
            {
                VoiceCallUserTranscript = "";
                VoiceCallStatusText = "正在聆听，请说话…";
            });

            // 在通话模式下启用语音能量 VAD（autoStopOnSilence: true），说话停顿约 1.25 秒后自动断句并识别
            using var roundCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var listenTask = _voice.ListenOnceAsync(autoStopOnSilence: true, roundCts.Token);

            // Web 端浏览器原生识别无内置静音断句时，仍保留部分结果超时兜底
            if (OperatingSystem.IsBrowser())
            {
                var lastHeardAt = DateTimeOffset.MinValue;
                var hasHeardText = false;

                void OnPartial(object? _, string text)
                {
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        hasHeardText = true;
                        lastHeardAt = DateTimeOffset.UtcNow;
                    }
                }

                _voice.PartialSpeechRecognized += OnPartial;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        while (!roundCts.IsCancellationRequested && !listenTask.IsCompleted)
                        {
                            await Task.Delay(250, roundCts.Token);
                            if (hasHeardText && (DateTimeOffset.UtcNow - lastHeardAt).TotalMilliseconds >= 1350)
                            {
                                _voice.StopListening();
                                break;
                            }
                        }
                    }
                    catch { }
                }, CancellationToken.None);

                try
                {
                    var webSpoken = await listenTask;
                    if (ct.IsCancellationRequested || !IsVoiceCallActive) break;
                    if (string.IsNullOrWhiteSpace(webSpoken)) continue;

                    Dispatcher.UIThread.Post(() =>
                    {
                        VoiceCallUserTranscript = webSpoken;
                        VoiceCallAiReplyPreview = "";
                        VoiceCallStatusText = "DeepSeek 思考中…";
                    });

                    var webReply = await SendMessageCoreAsync(webSpoken, null, isVoiceCallTurn: true, ct);
                    if (ct.IsCancellationRequested || !IsVoiceCallActive || string.IsNullOrWhiteSpace(webReply))
                        continue;

                    Dispatcher.UIThread.Post(() => { VoiceCallStatusText = "正在语音回复…"; });
                    await _voice.SpeakAsync(webReply, SelectedVoiceId, ct);
                }
                catch (OperationCanceledException) { break; }
                finally
                {
                    _voice.PartialSpeechRecognized -= OnPartial;
                    roundCts.Cancel();
                }
                continue;
            }

            string? spoken;
            try
            {
                spoken = await listenTask;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            finally
            {
                roundCts.Cancel();
            }

            if (ct.IsCancellationRequested || !IsVoiceCallActive)
                break;

            if (string.IsNullOrWhiteSpace(spoken))
                continue;

            Dispatcher.UIThread.Post(() =>
            {
                VoiceCallUserTranscript = spoken;
                VoiceCallAiReplyPreview = "";
                VoiceCallStatusText = "DeepSeek 思考中…";
            });

            var reply = await SendMessageCoreAsync(spoken, null, isVoiceCallTurn: true, ct);
            if (ct.IsCancellationRequested || !IsVoiceCallActive || string.IsNullOrWhiteSpace(reply))
                continue;

            Dispatcher.UIThread.Post(() =>
            {
                VoiceCallStatusText = "正在语音回复…";
            });

            await _voice.SpeakAsync(reply, SelectedVoiceId, ct);
        }
    }

    // ── 左上角设置抽屉（仅 Key 选择/修改 & 朗读音色切换） ───────────────────
    [RelayCommand]
    private void OpenSettingsDrawer()
    {
        KeyTestStatusText = "";
        SyncEditorFromSelectedKey();
        IsSettingsDrawerOpen = true;
    }

    [RelayCommand]
    private void CloseSettingsDrawer() => IsSettingsDrawerOpen = false;

    [RelayCommand]
    private void ToggleKeyVisibility() => IsKeyPlainVisible = !IsKeyPlainVisible;

    [RelayCommand]
    private void SelectApiKey(DeepSeekApiKeyItem? item)
    {
        if (item == null) return;
        SelectedKeyId = item.Id;
        _settings.SelectedKeyId = item.Id;
        SyncEditorFromSelectedKey();
        OnPropertyChanged(nameof(ActiveKeyDisplayName));
        _ = SaveSettingsAsync();
        ShowToast($"已切换到「{item.Name}」");
    }

    [RelayCommand]
    private void SaveCurrentApiKey()
    {
        var name = string.IsNullOrWhiteSpace(EditingKeyName) ? "DeepSeek Key" : EditingKeyName.Trim();
        var value = EditingKeyValue.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            ShowToast("API Key 不能为空");
            return;
        }

        var existing = _settings.Keys.FirstOrDefault(k => k.Id == SelectedKeyId);
        if (existing != null)
        {
            existing.Name = name;
            existing.ApiKey = value;
        }
        else
        {
            var created = new DeepSeekApiKeyItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                ApiKey = value
            };
            _settings.Keys.Add(created);
            SelectedKeyId = created.Id;
            _settings.SelectedKeyId = created.Id;
        }

        RefreshApiKeyList();
        OnPropertyChanged(nameof(ActiveKeyDisplayName));
        NotifyConnectionStatus();
        _ = SaveSettingsAsync();
        ShowToast("API Key 已保存");
    }

    [RelayCommand]
    private void AddNewApiKey()
    {
        SelectedKeyId = "";
        EditingKeyName = "";
        EditingKeyValue = "";
        IsKeyPlainVisible = true;
        KeyTestStatusText = "请输入名称与 API Key 后点击保存";
        OnPropertyChanged(nameof(ActiveKeyDisplayName));
    }

    [RelayCommand]
    private void DeleteApiKey(DeepSeekApiKeyItem? item)
    {
        var target = item ?? _settings.Keys.FirstOrDefault(k => k.Id == SelectedKeyId);
        if (target == null)
        {
            EditingKeyName = "";
            EditingKeyValue = "";
            return;
        }

        _settings.Keys.Remove(target);
        _settings.EnsureValid();
        SelectedKeyId = _settings.SelectedKeyId;
        RefreshApiKeyList();
        SyncEditorFromSelectedKey();
        KeyTestStatusText = "";
        OnPropertyChanged(nameof(ActiveKeyDisplayName));
        NotifyConnectionStatus();
        _ = SaveSettingsAsync();
        ShowToast("已删除该 API Key");
    }

    [RelayCommand]
    private async Task TestCurrentApiKeyAsync()
    {
        var keyToTest = string.IsNullOrWhiteSpace(EditingKeyValue)
            ? GetCurrentApiKey()
            : EditingKeyValue.Trim();

        KeyTestStatusText = "正在测试连接…";
        var (ok, msg) = await _api.TestApiKeyAsync(keyToTest);
        KeyTestStatusText = ok ? $"✓ {msg}" : $"✕ {msg}";
    }

    [RelayCommand]
    private void SelectVoice(AiVoiceOption? option)
    {
        if (option == null) return;
        SelectedVoiceId = option.Id;
        _settings.SelectedVoiceId = option.Id;
        _voice.CurrentVoiceId = option.Id;
        OnPropertyChanged(nameof(ActiveVoiceDisplayName));
        _ = SaveSettingsAsync();
        ShowToast($"朗读音色已切换为「{option.Name}」");
    }

    [RelayCommand]
    private async Task PreviewVoiceAsync(AiVoiceOption? option)
    {
        if (option == null) return;
        SelectVoice(option);
        await _voice.SpeakAsync("你好，我是 DeepSeek，很高兴为你服务。", option.Id);
    }

    // ── 语音服务事件回调 ─────────────────────────────────────────────────────
    private void OnVoiceSpeakCompleted(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_speakingMessage != null)
            {
                _speakingMessage.IsSpeakingThis = false;
                _speakingMessage = null;
            }
        });
    }

    private void OnVoicePartialRecognized(object? sender, string text)
    {
        void Apply()
        {
            if (IsRecordingOverlayVisible)
                RecordingLiveText = text;
            if (IsVoiceCallActive)
                VoiceCallUserTranscript = text;
        }

        if (Dispatcher.UIThread.CheckAccess())
            Apply();
        else
            Dispatcher.UIThread.Post(Apply);
    }

    private void OnVoiceInputLevelChanged(object? sender, double level)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsRecordingOverlayVisible) return;
            var rand = Random.Shared;
            for (int i = 0; i < WaveBarHeights.Count; i++)
            {
                var centerFactor = 1.0 - Math.Abs(i - WaveBarCount / 2.0) / (WaveBarCount / 2.0);
                var h = 5 + Math.Clamp(level, 0.04, 1.0) * (12 + 22 * centerFactor) * (0.65 + rand.NextDouble() * 0.55);
                WaveBarHeights[i] = Math.Round(Math.Clamp(h, 4, 42), 1);
            }
        });
    }

    private void OnVoiceSpeechError(object? sender, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Dispatcher.UIThread.Post(() =>
        {
            _lastSpeechError = message;
            ShowToast(message);
        });
    }

    private void OnVoiceStatusMessage(object? sender, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        if (Dispatcher.UIThread.CheckAccess())
            ShowToast(message);
        else
            Dispatcher.UIThread.Post(() => ShowToast(message));
    }

    private void ResetWaveBars()
    {
        for (int i = 0; i < WaveBarHeights.Count; i++)
            WaveBarHeights[i] = 6;
    }

    // ── 设置加载/保存辅助 ────────────────────────────────────────────────────
    private async Task LoadSettingsAsync()
    {
        try
        {
            if (_localData == null) return;
            var json = await _localData.LoadSettingAsync(SettingsStorageKey);
            if (!string.IsNullOrWhiteSpace(json))
            {
                var loaded = DeepSeekSettingsState.FromJson(json);
                ApplySettingsToUi(loaded);
                return;
            }

            // 从 v2 / v1 迁移：保留音色偏好并开启自动语音播报，彻底清空历史缓存的旧 Key
            var legacyRaw = await _localData.LoadSettingAsync(LegacyV2StorageKey)
                            ?? await _localData.LoadSettingAsync(LegacySettingsStorageKey);
            if (!string.IsNullOrWhiteSpace(legacyRaw))
            {
                var old = DeepSeekSettingsState.FromJson(legacyRaw);
                var migrated = DeepSeekSettingsState.CreateDefault();
                migrated.SelectedVoiceId = old.SelectedVoiceId;
                migrated.AutoSpeak = true;
                ApplySettingsToUi(migrated);
                await _localData.SaveSettingAsync(SettingsStorageKey, migrated.ToJson());
                await _localData.SaveSettingAsync(LegacyV2StorageKey, "");
                await _localData.SaveSettingAsync(LegacySettingsStorageKey, "");
            }
        }
        catch { }
        finally
        {
            _settingsLoaded = true;
        }
    }

    private async Task SaveSettingsAsync()
    {
        try
        {
            if (_localData == null) return;
            await _localData.SaveSettingAsync(SettingsStorageKey, _settings.ToJson());
        }
        catch { }
    }

    private void ApplySettingsToUi(DeepSeekSettingsState state)
    {
        state.EnsureValid();
        _settings = state;

        SelectedKeyId = state.SelectedKeyId;
        IsAutoSpeakEnabled = state.AutoSpeak;

        // 匹配当前平台支持的音色，若找不到则默认使用第一个可用音色
        var matchedVoice = AvailableVoices.FirstOrDefault(v =>
            string.Equals(v.Id, state.SelectedVoiceId, StringComparison.Ordinal));
        SelectedVoiceId = matchedVoice?.Id ?? AvailableVoices.FirstOrDefault()?.Id ?? state.SelectedVoiceId;
        _settings.SelectedVoiceId = SelectedVoiceId;
        _voice.CurrentVoiceId = SelectedVoiceId;

        RefreshApiKeyList();
        SyncEditorFromSelectedKey();
        OnPropertyChanged(nameof(ActiveKeyDisplayName));
        OnPropertyChanged(nameof(ActiveVoiceDisplayName));
        NotifyConnectionStatus();
    }

    private void NotifyConnectionStatus()
    {
        bool configured = _settings.Keys.Any(k => !string.IsNullOrWhiteSpace(k.ApiKey));
        WeakReferenceMessenger.Default.Send(new DeepSeekConnectionStatusChangedMessage(configured));
    }

    private void SyncVoicesFromService()
    {
        AvailableVoices.Clear();
        foreach (var v in _voice.GetAvailableVoices())
            AvailableVoices.Add(v);
    }

    private void RefreshApiKeyList()
    {
        ApiKeys.Clear();
        foreach (var k in _settings.Keys)
            ApiKeys.Add(k);
    }

    private void SyncEditorFromSelectedKey()
    {
        var current = _settings.Keys.FirstOrDefault(k => k.Id == SelectedKeyId);
        EditingKeyName = current?.Name ?? "";
        EditingKeyValue = current?.ApiKey ?? "";
    }

    private string GetCurrentApiKey() =>
        _settings.Keys.FirstOrDefault(k => k.Id == SelectedKeyId)?.ApiKey?.Trim() ?? "";

    private void ShowToast(string message)
    {
        _toastCts?.Cancel();
        var cts = _toastCts = new CancellationTokenSource();
        ToastMessage = message;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2600, cts.Token);
                if (!cts.IsCancellationRequested)
                    Dispatcher.UIThread.Post(() => ToastMessage = null);
            }
            catch (OperationCanceledException) { }
        });
    }

    private static string DetectImageMimeType(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 4 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46)
            return "image/gif";
        if (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
            bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            return "image/webp";
        return "image/jpeg";
    }
}
