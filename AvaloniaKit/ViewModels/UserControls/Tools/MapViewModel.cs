using Avalonia;
using Avalonia.Threading;
using AvaloniaKit.Messages;
using AvaloniaKit.Models;
using AvaloniaKit.Resources;
using AvaloniaKit.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaKit.ViewModels.UserControls.Tools;

// ══════════════════════════════════════════════════════════════════════════════
//  MapViewModel — 地图（仿高德：查路线 + 语音包切换 + 独立 Key 管理）
//  · 界面本体是共享 HTML（MapHtml.Build），由平台 IMapService 覆盖层承载；
//    本 VM 负责覆盖层生命周期、语音包持久化以及用户自填高德 Key 与安全密钥管理
//  · 未配置 Key 或打开设置抽屉时自动隐藏覆盖层，避免挡住引导页/设置面板
// ══════════════════════════════════════════════════════════════════════════════
public partial class MapViewModel : PageViewModelBase, ISubPageViewModel
{
    public override bool ShowTitleBar => false;
    public override bool ShowTabBar => false;

    // ★ 覆盖层顶部预留（DIP）：44 状态栏安全区 + 52 标题栏高度，
    //   与 MapUserControl.axaml 的头部布局一致（与抖音同一契约）
    private const double TopOffsetDip = 44 + 52;

    private const string VoiceKey = "map_voice";

    private static readonly HttpClient _testHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

    private readonly IMapService? _map;
    private readonly ILocalDataService? _localData;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsKeySetup))]
    private bool _hasService = true;

    [ObservableProperty]
    private bool _isSettingsDrawerOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsKeySetup))]
    private bool _hasConfiguredKey;

    public bool NeedsKeySetup => HasService && !HasConfiguredKey;

    public ObservableCollection<MapApiKeyItem> ApiKeys { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveKeyDisplayName))]
    private string _selectedKeyId = "";

    public string ActiveKeyDisplayName =>
        _settings.Keys.FirstOrDefault(k => string.Equals(k.Id, SelectedKeyId, StringComparison.Ordinal))?.Name
        is { Length: > 0 } name ? name : "未配置 Key";

    [ObservableProperty] private string _editingKeyName = "";
    [ObservableProperty] private string _editingKeyValue = "";
    [ObservableProperty] private string _editingSecurityValue = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeyPasswordChar))]
    private bool _isKeyVisible;

    public char KeyPasswordChar => IsKeyVisible ? '\0' : '•';

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasKeyStatus))]
    private string _keyStatusText = "";

    public bool HasKeyStatus => !string.IsNullOrWhiteSpace(KeyStatusText);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToast))]
    private string _toastMessage = "";

    public bool HasToast => !string.IsNullOrWhiteSpace(ToastMessage);

    private MapSettingsState _settings = MapSettingsState.CreateDefault();
    private bool _hooked;
    private bool _voiceLoaded;
    private bool _settingsLoaded;
    private bool _isOpen;
    private bool _navOpen;               // HTML 内是否处于导航态（决定返回键语义）
    private string _voiceId = "warm";    // 默认语音包（与 MapHtml 内置列表对应）
    private CancellationTokenSource? _toastCts;

    public MapViewModel(IMapService? mapService = null,
                        ILocalDataService? localDataService = null)
    {
        _map = mapService;
        _localData = localDataService;
    }

    public void OnNavigatedTo()
    {
        _isOpen = true;
        HasService = _map != null;

        if (_map != null && !_hooked)
        {
            _map.ExitRequested += OnExitRequested;
            _map.MessageReceived += OnMessageReceived;
            _hooked = true;
        }
        _ = InitializeAndShowAsync();
    }

    private async Task InitializeAndShowAsync()
    {
        await EnsureVoiceLoadedAsync();
        await EnsureSettingsLoadedAsync();

        if (_isOpen && HasService && HasConfiguredKey && !IsSettingsDrawerOpen)
            ShowOverlayCore();
        else
            _map?.Hide();
    }

    private void ShowOverlayCore()
    {
        if (!_isOpen || _map == null || IsSettingsDrawerOpen) return;
        var active = GetActiveKeyItem();
        if (active == null ||
            string.IsNullOrWhiteSpace(active.ApiKey) ||
            string.IsNullOrWhiteSpace(active.SecurityJsCode))
        {
            _map.Hide();
            return;
        }

        _navOpen = false;
        _map.Show(MapHtml.Build(_voiceId, active.ApiKey, active.SecurityJsCode), TopOffsetDip);
    }

    private MapApiKeyItem? GetActiveKeyItem()
    {
        if (_settings.Keys.Count == 0) return null;
        return _settings.Keys.FirstOrDefault(k => string.Equals(k.Id, _settings.SelectedKeyId, StringComparison.Ordinal))
               ?? _settings.Keys[0];
    }

    // ── 设置抽屉开/关与 Key 管理 ──────────────────────────────────────────────
    [RelayCommand]
    private void OpenSettingsDrawer()
    {
        _map?.Hide();
        KeyStatusText = "";
        IsSettingsDrawerOpen = true;
    }

    [RelayCommand]
    private void CloseSettingsDrawer()
    {
        IsSettingsDrawerOpen = false;
        if (_isOpen && HasService && HasConfiguredKey)
            ShowOverlayCore();
    }

    [RelayCommand]
    private void BackToTools()
    {
        IsSettingsDrawerOpen = false;
        _isOpen = false;
        _map?.Hide();
        WeakReferenceMessenger.Default.Send(new NavigateBackFromMapMessage());
    }

    [RelayCommand]
    private void AddNewApiKey()
    {
        SelectedKeyId = "";
        EditingKeyName = $"高德 Key {_settings.Keys.Count + 1}";
        EditingKeyValue = "";
        EditingSecurityValue = "";
        KeyStatusText = "请输入高德 Web 端 Key 与安全密钥后点击保存";
    }

    [RelayCommand]
    private void SelectApiKey(MapApiKeyItem? item)
    {
        if (item == null) return;
        _settings.SelectedKeyId = item.Id;
        SelectedKeyId = item.Id;
        EditingKeyName = item.Name;
        EditingKeyValue = item.ApiKey;
        EditingSecurityValue = item.SecurityJsCode;
        KeyStatusText = "";
        UpdateConfiguredState();
        _ = SaveSettingsAsync();
    }

    [RelayCommand]
    private void ToggleKeyVisibility() => IsKeyVisible = !IsKeyVisible;

    [RelayCommand]
    private async Task SaveCurrentApiKeyAsync()
    {
        var key = EditingKeyValue.Trim();
        var security = EditingSecurityValue.Trim();
        var name = string.IsNullOrWhiteSpace(EditingKeyName) ? "我的高德 Key" : EditingKeyName.Trim();

        if (string.IsNullOrEmpty(key))
        {
            KeyStatusText = "请先填写高德 Web 端 (JS API) Key";
            return;
        }
        if (string.IsNullOrEmpty(security))
        {
            KeyStatusText = "请填写对应的高德安全密钥 (securityJsCode)";
            return;
        }

        var existing = string.IsNullOrWhiteSpace(SelectedKeyId)
            ? null
            : _settings.Keys.FirstOrDefault(k => string.Equals(k.Id, SelectedKeyId, StringComparison.Ordinal));

        if (existing == null)
        {
            existing = new MapApiKeyItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                ApiKey = key,
                SecurityJsCode = security
            };
            _settings.Keys.Add(existing);
        }
        else
        {
            existing.Name = name;
            existing.ApiKey = key;
            existing.SecurityJsCode = security;
        }

        _settings.SelectedKeyId = existing.Id;
        RefreshApiKeyList();
        await SaveSettingsAsync();
        KeyStatusText = "已保存，关闭设置后将自动加载地图";
        ShowToast("高德 Key 已保存");
    }

    [RelayCommand]
    private async Task TestCurrentApiKeyAsync()
    {
        var key = EditingKeyValue.Trim();
        var security = EditingSecurityValue.Trim();
        if (string.IsNullOrEmpty(key))
        {
            KeyStatusText = "请先填写高德 Web 端 Key 再测试";
            return;
        }
        if (string.IsNullOrEmpty(security))
        {
            KeyStatusText = "请填写对应的安全密钥 (securityJsCode)";
            return;
        }

        if (!Regex.IsMatch(key, "^[A-Za-z0-9]{16,64}$") || !Regex.IsMatch(security, "^[A-Za-z0-9]{16,64}$"))
        {
            KeyStatusText = "格式异常：高德 Key 与安全密钥通常为 32 位字母数字组合，请核对是否完整复制";
            return;
        }

        if (OperatingSystem.IsBrowser())
        {
            KeyStatusText = "格式校验通过，保存并关闭设置即可加载高德地图验证";
            return;
        }

        KeyStatusText = "正在连通测试高德 JS API…";
        try
        {
            var url = $"https://webapi.amap.com/maps?v=2.0&key={Uri.EscapeDataString(key)}";
            var resp = await _testHttp.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
            {
                KeyStatusText = $"请求失败（HTTP {(int)resp.StatusCode}），请检查网络";
                return;
            }
            var body = await resp.Content.ReadAsStringAsync();
            if (body.Contains("INVALID_USER_KEY", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("USERKEY_PLAT_NOMATCH", StringComparison.OrdinalIgnoreCase))
            {
                KeyStatusText = "测试未通过：高德返回 Key 无效或平台类型不匹配，请确认创建的是「Web 端 (JS API)」Key";
                return;
            }
            KeyStatusText = "测试通过！高德脚本可正常加载，请记得点击保存";
        }
        catch (Exception ex)
        {
            KeyStatusText = $"测试失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteApiKeyAsync()
    {
        var targetId = SelectedKeyId;
        if (string.IsNullOrWhiteSpace(targetId))
        {
            EditingKeyName = "";
            EditingKeyValue = "";
            EditingSecurityValue = "";
            KeyStatusText = "未选中可删除的 Key";
            return;
        }

        _settings.Keys.RemoveAll(k => string.Equals(k.Id, targetId, StringComparison.Ordinal));
        _settings.EnsureValid();
        RefreshApiKeyList();
        if (!HasConfiguredKey)
            _map?.Hide();
        await SaveSettingsAsync();
        KeyStatusText = HasConfiguredKey ? "已删除所选 Key" : "已清空高德 Key，请重新填写";
        ShowToast("已删除高德 Key");
    }

    private void RefreshApiKeyList()
    {
        ApiKeys.Clear();
        foreach (var k in _settings.Keys)
            ApiKeys.Add(k);

        _settings.EnsureValid();
        SelectedKeyId = _settings.SelectedKeyId;
        var current = GetActiveKeyItem();
        EditingKeyName = current?.Name ?? "";
        EditingKeyValue = current?.ApiKey ?? "";
        EditingSecurityValue = current?.SecurityJsCode ?? "";
        UpdateConfiguredState();
        OnPropertyChanged(nameof(ActiveKeyDisplayName));
    }

    private void UpdateConfiguredState()
    {
        var active = GetActiveKeyItem();
        HasConfiguredKey = active != null &&
                           !string.IsNullOrWhiteSpace(active.ApiKey) &&
                           !string.IsNullOrWhiteSpace(active.SecurityJsCode);
    }

    private async Task EnsureSettingsLoadedAsync()
    {
        if (_settingsLoaded) return;
        _settingsLoaded = true;
        if (_localData == null)
        {
            RefreshApiKeyList();
            return;
        }
        try
        {
            var json = await _localData.LoadSettingAsync(MapSettingsState.StorageKey);
            _settings = MapSettingsState.FromJson(json);
        }
        catch
        {
            _settings = MapSettingsState.CreateDefault();
        }
        RefreshApiKeyList();
    }

    private async Task SaveSettingsAsync()
    {
        if (_localData == null) return;
        try { await _localData.SaveSettingAsync(MapSettingsState.StorageKey, _settings.ToJson()); }
        catch { /* 存储不可用时仅在内存生效 */ }
    }

    private void ShowToast(string message)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var token = _toastCts.Token;
        ToastMessage = message;
        _ = Task.Delay(2000, token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            RunOnUi(() => ToastMessage = "");
        });
    }

    private static void RunOnUi(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }
        Dispatcher.UIThread.Post(action);
    }

    // HTML 内点击返回（可能来自 WebView 线程）→ 调度回 UI 线程
    private void OnExitRequested(object? sender, EventArgs e)
        => RunOnUi(GoBack);

    // HTML 内业务消息（切换语音包，可能来自 WebView 线程）
    private void OnMessageReceived(object? sender, string uri)
        => RunOnUi(() => HandleMessage(uri));

    private void HandleMessage(string uri)
    {
        var (action, args) = ParseAppUri(uri);
        switch (action)
        {
            case "voice":
                string id = args.GetValueOrDefault("id", "");
                if (id.Length == 0 || id == _voiceId) return;
                _voiceId = id;
                _ = SaveVoiceAsync();
                break;

            // 导航开/关：返回键据此先退导航而非退出模块
            case "nav":
                _navOpen = args.GetValueOrDefault("open", "") == "1";
                break;
        }
    }

    // "app://voice?id=warm" → ("voice", {id:warm})
    private static (string Action, Dictionary<string, string> Args) ParseAppUri(string uri)
    {
        var args = new Dictionary<string, string>();
        if (!uri.StartsWith("app://", StringComparison.OrdinalIgnoreCase)) return ("", args);

        string rest = uri["app://".Length..];
        int q = rest.IndexOf('?');
        string action = (q < 0 ? rest : rest[..q]).TrimEnd('/').ToLowerInvariant();
        if (q >= 0)
        {
            foreach (var kv in rest[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = kv.IndexOf('=');
                if (eq <= 0) continue;
                args[kv[..eq]] = Uri.UnescapeDataString(kv[(eq + 1)..]);
            }
        }
        return (action, args);
    }

    // ── 语音包选择持久化（读写静默容错，与抖音关注一致）──────────────────────
    private async Task EnsureVoiceLoadedAsync()
    {
        if (_voiceLoaded) return;
        _voiceLoaded = true;
        if (_localData == null) return;
        try
        {
            string? raw = await _localData.LoadSettingAsync(VoiceKey);
            if (!string.IsNullOrWhiteSpace(raw)) _voiceId = raw.Trim();
        }
        catch { /* 读取失败按默认语音包处理 */ }
    }

    private async Task SaveVoiceAsync()
    {
        if (_localData == null) return;
        try { await _localData.SaveSettingAsync(VoiceKey, _voiceId); }
        catch { /* 存储不可用时静默（仅本次会话生效） */ }
    }

    [RelayCommand]
    private void GoBack()
    {
        if (IsSettingsDrawerOpen)
        {
            CloseSettingsDrawer();
            return;
        }

        // ★ 导航进行中：返回键先退出导航（重建覆盖层回到路线选择），不退出模块
        if (_navOpen && _map != null)
        {
            _map.Hide();
            ShowOverlayCore();
            return;
        }
        _isOpen = false;
        _map?.Hide();
        WeakReferenceMessenger.Default.Send(new NavigateBackFromMapMessage());
    }
}
