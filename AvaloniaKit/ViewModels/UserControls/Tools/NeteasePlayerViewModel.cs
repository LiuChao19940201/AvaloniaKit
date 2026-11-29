using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using AvaloniaKit.Api;
using AvaloniaKit.Extensions;
using AvaloniaKit.Messages;
using AvaloniaKit.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaKit.ViewModels.UserControls.Tools;

public partial class NeteasePlayerViewModel : PageViewModelBase, ISubPageViewModel
{
    public override bool ShowTitleBar => false;
    public override bool ShowTabBar => false;

    // ★ 修复：移除使用 HttpClientHandler 的 _coverHttp，统一使用 _http。
    //   HttpClientHandler.MaxAutomaticRedirections 在 Browser/WASM 平台不支持，
    //   会导致静态构造函数抛出 PlatformNotSupportedException，引发白屏。
    //   浏览器底层 fetch API 会自动处理重定向，无需也无法在 .NET 层干预。
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };

    static NeteasePlayerViewModel()
    {
        if (!OperatingSystem.IsBrowser())
        {
            _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0.0.0");
            _http.DefaultRequestHeaders.TryAddWithoutValidation(
                "Referer", "https://music.163.com/");
        }
    }

    private IAudioService? Audio { get; }

    public NeteasePlayerViewModel(IAudioService? audioService = null)
        => Audio = audioService;

    [ObservableProperty] private long _songId = 0;
    [ObservableProperty] private string _songName = "";
    [ObservableProperty] private string _artist = "";
    [ObservableProperty] private string _album = "";
    [ObservableProperty] private string _coverUrl = "";

    // ★ 播放器封面：Bitmap 绑定（Avalonia 不能直接从 http URL 渲染图片）
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoadedCover))]
    private Bitmap? _coverBitmap;

    // ★ 预降采样背景图（替代实时 Effect="blur(60)"，WASM 零模糊开销）
    [ObservableProperty]
    private Bitmap? _backgroundBitmap;

    public bool HasLoadedCover => CoverBitmap != null;

    private static Task RunOnUiAsync(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private async Task LoadCoverBitmapAsync(string url)
    {
        url = NeteaseApi.NormalizeHttpsUrl(url);
        if (string.IsNullOrEmpty(url)) return;
        // ★ 播放页封面按端分级尺寸，失败自动重试一次
        int coverWidth = OperatingSystem.IsBrowser() ? 240 : 400;
        string thumbUrl = url.Contains('?') ? url : $"{url}?param={coverWidth}y{coverWidth}";
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                // 封面 CDN(music.126.net) 与 Meting pic 接口自带 CORS:*，三端均可直连
                byte[] bytes = await _http.GetByteArrayAsync(thumbUrl, cts.Token).ConfigureAwait(false);
                using var ms = new MemoryStream(bytes);
                var bmp = Bitmap.DecodeToWidth(ms, coverWidth, BitmapInterpolationMode.MediumQuality);
                ms.Position = 0;
                var bgBmp = Bitmap.DecodeToWidth(ms, 14, BitmapInterpolationMode.MediumQuality);
                await RunOnUiAsync(() =>
                {
                    CoverBitmap = bmp;
                    BackgroundBitmap = bgBmp;
                });
                return;
            }
            catch { await Task.Delay(600); /* 重试一次后仍失败则保持占位 */ }
        }
    }

    // ── ★ 封面兜底：入参未带封面 URL 时从 song/detail 补取 al.picUrl ──
    private async Task LoadCoverFromDetailAsync(long songId, CancellationToken ct)
    {
        foreach (var url in NeteaseApi.SongDetailUrls([songId]))
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts2.CancelAfter(TimeSpan.FromSeconds(6));
                string raw = await _http.GetStringAsync(url, cts2.Token);
                NeteaseApi.ReportMirrorSuccess(url);
                using var doc = JsonDocument.Parse(raw);

                if (!doc.RootElement.TryGetProperty("songs", out var songs) ||
                    songs.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var s in songs.EnumerateArray())
                {
                    string? pic = s.TryGetProperty("al", out var al) ? al.TryGetStr("picUrl") : null;
                    pic = NeteaseApi.NormalizeHttpsUrl(pic);
                    if (!string.IsNullOrEmpty(pic) && !ct.IsCancellationRequested)
                    {
                        await RunOnUiAsync(() => CoverUrl = pic);
                        await LoadCoverBitmapAsync(pic);
                        return;
                    }
                    break;
                }
            }
            catch { /* 尝试下一镜像 */ }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayBtnIcon))]
    private bool _isPlaying = false;

    [ObservableProperty] private double _progressValue = 0;
    [ObservableProperty] private string _currentTimeStr = "0:00";
    [ObservableProperty] private string _totalTimeStr = "0:00";
    [ObservableProperty] private long _durationMs = 0;
    [ObservableProperty] private long _currentMs = 0;

    public string PlayBtnIcon => IsPlaying
        ? "M6 19H10V5H6V19ZM14 5V19H18V5H14Z"
        : "M8 5V19L19 12Z";

    [ObservableProperty] private string _qualityText = "标准音质";
    [ObservableProperty] private bool _isLoading = false;
    [ObservableProperty] private string _statusText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RepeatModeIcon))]
    [NotifyPropertyChangedFor(nameof(RepeatModeName))]
    private int _repeatMode = 0;

    /// <summary>播放模式名称：0=列表循环 1=单曲循环 2=随机播放</summary>
    public string RepeatModeName => RepeatMode switch
    {
        1 => "单曲循环",
        2 => "随机播放",
        _ => "列表循环",
    };

    public string RepeatModeIcon => RepeatMode switch
    {
        // 单曲循环：循环箭头中间带 “1”
        1 => "M7 7h10v3l4-4-4-4v3H5v6h2V7zm10 10H7v-3l-4 4 4 4v-3h12v-6h-2v4zm-4-2V9h-1l-2 1v1h1.5v4H13z",
        // 随机播放：交叉箭头
        2 => "M10.59 9.17L5.41 4 4 5.41l5.17 5.17 1.42-1.41zM14.5 4l2.04 2.04L4 18.59 5.41 20 17.96 7.46 20 9.5V4h-5.5zm.33 9.41l-1.41 1.41 3.13 3.13L14.5 20H20v-5.5l-2.04 2.04-3.13-3.13z",
        // 列表循环：循环箭头
        _ => "M7 7h10v3l4-4-4-4v3H5v6h2V7zm10 10H7v-3l-4 4 4 4v-3h12v-6h-2v4z",
    };

    // ── 模式切换 toast：短暂显示当前播放模式名称 ──
    [ObservableProperty] private string _modeToastText = "";
    [ObservableProperty] private bool _isModeToastVisible = false;
    private CancellationTokenSource? _toastCts;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LikeColor))]
    private bool _isLiked = false;
    public string LikeColor => IsLiked ? "#E05C5C" : "#AAAAAA";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewModeName))]
    private bool _isLyricView = false;   // ★ 默认黑胶封面视图，与网易云 App 一致
    public string ViewModeName => IsLyricView ? "封面" : "歌词";

    public ObservableCollection<LyricLine> LyricLines { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentLyricText))]
    private int _currentLyricIndex = -1;

    public string CurrentLyricText => CurrentLyricIndex >= 0 && CurrentLyricIndex < LyricLines.Count
        ? LyricLines[CurrentLyricIndex].Text : "";

    [ObservableProperty] private bool _hasLyric = false;
    [ObservableProperty] private bool _isLyricLoading = false;
    [ObservableProperty] private string _lyricStatus = "";

    private CancellationTokenSource? _loadCts;

    // ★ 拖动进度条期间为 true：播放回调不再覆盖滑块位置与时间显示，避免滑块回跳
    private bool _isSeekDragging;

    /// <summary>进度条按下，开始拖动（view code-behind 调用）</summary>
    public void BeginSeekDrag() => _isSeekDragging = true;

    /// <summary>拖动过程中实时预览目标时间（view code-behind 调用）</summary>
    public void PreviewSeek(double percent)
    {
        if (DurationMs <= 0) return;
        CurrentTimeStr = FormatTime((long)(DurationMs * percent / 100.0));
    }

    // ══════════════════════════════════════════════════════════════════════════
    public void OnNavigatedTo(long songId, string songName, string artist,
                               string album, string coverUrl)
    {
        // ★ 同一首歌重复进入（如返回列表后再次点击当前曲目）：无缝续播，
        //   不重新加载、不清进度，只重新挂上离开时退订的音频事件
        if (songId == SongId && Audio != null && (IsPlaying || DurationMs > 0))
        {
            UnsubscribeAudio();   // 防重复订阅
            SubscribeAudio();
            IsPlaying = Audio.IsPlaying;   // ★ 用户可能在迷你栏暂停/恢复过，同步真实状态
            return;
        }

        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();

        Audio?.Stop();
        UnsubscribeAudio();

        SongId = songId;
        SongName = songName;
        Artist = artist;
        Album = album;
        CoverUrl = coverUrl;
        CoverBitmap = null;   // 清除上一首封面，避免短暂显示旧图
        BackgroundBitmap = null;

        IsPlaying = false;
        ProgressValue = 0;
        CurrentTimeStr = "0:00";
        TotalTimeStr = "0:00";
        CurrentMs = 0;
        DurationMs = 0;
        CurrentLyricIndex = -1;
        LyricLines.Clear();
        HasLyric = false;
        IsLyricView = false;   // ★ 每首歌默认先展示黑胶封面
        StatusText = "";

        SubscribeAudio();

        _ = LoadLyricAsync(songId, _loadCts.Token);
        _ = LoadAndPlayAsync(songId, _loadCts.Token);
        // ★ 搜索/离线数据可能缺封面：没带 URL 时从歌曲详情补取
        if (!string.IsNullOrEmpty(coverUrl))
            _ = LoadCoverBitmapAsync(coverUrl);
        else
            _ = LoadCoverFromDetailAsync(songId, _loadCts.Token);
    }

    public void OnNavigatedAway()
    {
        _loadCts?.Cancel();
        UnsubscribeAudio();
    }

    public void OnNavigatedBack()
    {
        SubscribeAudio();
        if (Audio != null)
        {
            IsPlaying = Audio.IsPlaying;
            CurrentMs = Audio.CurrentMs;
            DurationMs = Audio.DurationMs;
            if (DurationMs > 0)
            {
                ProgressValue = CurrentMs * 100.0 / DurationMs;
                CurrentTimeStr = FormatTime(CurrentMs);
                TotalTimeStr = FormatTime(DurationMs);
            }
        }
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  获取播放链接并播放（多候选顺序回退试播）
    // ══════════════════════════════════════════════════════════════════════════
    private async Task LoadAndPlayAsync(long id, CancellationToken ct)
    {
        IsLoading = true;
        StatusText = "获取播放链接…";
        try
        {
            if (Audio == null)
            {
                StatusText = "音频服务未初始化，请检查平台配置";
                return;
            }

            await TryPlayCandidatesAsync(EnumerateCandidatePlayUrlsAsync(id, ct), ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await RunOnUiAsync(() =>
                StatusText = $"播放失败：{ex.Message}");
        }
        finally
        {
            await RunOnUiAsync(() => IsLoading = false);
        }
    }

    public async Task<bool> TryPlayCandidatesAsync(
        IAsyncEnumerable<string> candidates, CancellationToken ct)
    {
        if (Audio == null) return false;

        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Exception? lastError = null;

        await foreach (var candidate in candidates.WithCancellation(ct))
        {
            if (ct.IsCancellationRequested) return false;

            string normalized = NeteaseApi.NormalizeHttpsUrl(candidate);
            if (string.IsNullOrWhiteSpace(normalized) || !tried.Add(normalized))
                continue;

            await RunOnUiAsync(() => StatusText = "缓冲中…");

            try
            {
                await Audio.PlayAsync(normalized);
                if (ct.IsCancellationRequested) return false;

                await RunOnUiAsync(() =>
                {
                    IsPlaying = Audio.IsPlaying;
                    DurationMs = Audio.DurationMs;
                    if (DurationMs > 0)
                        TotalTimeStr = FormatTime(DurationMs);
                    StatusText = IsPlaying ? "" : "缓冲中，稍候…";
                });
                return true;
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) throw;
                lastError = new TimeoutException("缓冲超时");
            }
            catch (Exception ex) when (ex.Message.Contains("AUTOPLAY_BLOCKED", StringComparison.OrdinalIgnoreCase))
            {
                await RunOnUiAsync(() =>
                {
                    IsPlaying = false;
                    StatusText = "浏览器限制自动播放，请点击播放按钮";
                });
                return false;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        if (!ct.IsCancellationRequested)
        {
            string hint = lastError != null
                ? "当前歌曲暂无法播放（版权或网络限制），可切换下一首"
                : "无法获取播放链接（版权限制）";
            await RunOnUiAsync(() =>
            {
                IsPlaying = false;
                StatusText = hint;
            });
        }
        return false;
    }

    private async IAsyncEnumerable<string> EnumerateCandidatePlayUrlsAsync(
        long id, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // 非 Browser 平台优先走官方 outer/url HEAD 获取直连 CDN
        if (!OperatingSystem.IsBrowser())
        {
            string outerUrl = NeteaseApi.OuterAudioUrl(id);
            string? resolved = null;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, outerUrl);
                using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts2.CancelAfter(TimeSpan.FromSeconds(8));
                var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts2.Token);
                string final = resp.RequestMessage?.RequestUri?.ToString() ?? outerUrl;
                if (resp.IsSuccessStatusCode &&
                    (final.Contains(".mp3") || final.Contains("music.126.net")))
                    resolved = NeteaseApi.NormalizeHttpsUrl(final);
            }
            catch { /* 继续下一策略 */ }

            if (!string.IsNullOrEmpty(resolved))
                yield return resolved;
        }

        // Browser / 全平台：1) Meting 直链（302 到 https CDN，无额外 JSON 往返）
        foreach (var metingUrl in NeteaseApi.MetingSongAudioUrls(id))
        {
            if (ct.IsCancellationRequested) yield break;
            yield return metingUrl;
        }

        // 2) Netease 镜像 API 解析直链（v1 标准音质 + 经典接口）
        foreach (var api in NeteaseApi.SongUrlMirrorEndpoints(id))
        {
            if (ct.IsCancellationRequested) yield break;
            string? songUrl = null;
            try
            {
                using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts2.CancelAfter(TimeSpan.FromSeconds(6));
                string raw = await _http.GetStringAsync(api, cts2.Token);
                NeteaseApi.ReportMirrorSuccess(api);
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                if (root.TryGetProperty("data", out var data) &&
                    data.ValueKind == JsonValueKind.Array &&
                    data.GetArrayLength() > 0)
                {
                    songUrl = NeteaseApi.NormalizeHttpsUrl(data[0].TryGetStr("url"));
                }
            }
            catch { /* 继续下一镜像 */ }

            if (!string.IsNullOrEmpty(songUrl))
                yield return songUrl;
        }

        // 3) 官方外链最终兜底
        yield return NeteaseApi.OuterAudioUrl(id);
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  IAudioService 事件 — 所有回调强制 Dispatcher.UIThread.Post
    //  原因：ProgressChanged 由后台 Timer/轮询线程触发，
    //        直接修改 ObservableProperty 会在非UI线程发出 PropertyChanged，
    //        导致 Avalonia 绑定静默失败，进度条完全不动。
    // ══════════════════════════════════════════════════════════════════════════
    private void SubscribeAudio()
    {
        if (Audio == null) return;
        Audio.ProgressChanged += OnProgressChanged;
        Audio.PlaybackEnded += OnPlaybackEnded;
        Audio.PlaybackError += OnPlaybackError;
    }

    private void UnsubscribeAudio()
    {
        if (Audio == null) return;
        Audio.ProgressChanged -= OnProgressChanged;
        Audio.PlaybackEnded -= OnPlaybackEnded;
        Audio.PlaybackError -= OnPlaybackError;
    }

    private void OnProgressChanged(object? _, AudioProgressEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            CurrentMs = e.CurrentMs;
            DurationMs = e.DurationMs;
            if (DurationMs > 0 && !_isSeekDragging)   // ★ 拖动中不覆盖滑块/时间
            {
                double newProgress = CurrentMs * 100.0 / DurationMs;
                if (Math.Abs(newProgress - ProgressValue) >= 0.15 || CurrentMs == 0 || CurrentMs >= DurationMs)
                    ProgressValue = newProgress;

                string curStr = FormatTime(CurrentMs);
                if (CurrentTimeStr != curStr)
                    CurrentTimeStr = curStr;

                string totStr = FormatTime(DurationMs);
                if (TotalTimeStr != totStr)
                    TotalTimeStr = totStr;
            }
            UpdateLyricHighlight();
            if (Audio != null) IsPlaying = Audio.IsPlaying;
        });
    }

    private void OnPlaybackEnded(object? _, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            IsPlaying = false;
            ProgressValue = 0;
            CurrentMs = 0;
            CurrentTimeStr = "0:00";

            if (RepeatMode == 1)
            {
                Audio?.SeekTo(0);
                Audio?.Resume();
                IsPlaying = true;
            }
            else
            {
                StatusText = "播放完毕";
                // ★ 随机模式下通知列表随机选曲
                WeakReferenceMessenger.Default.Send(
                    new NeteasePlayNextMessage { Random = RepeatMode == 2 });
            }
        });
    }

    private void OnPlaybackError(object? _, string msg)
    {
        Dispatcher.UIThread.Post(() =>
        {
            IsPlaying = false;
            StatusText = $"错误：{msg}";
        });
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  命令
    // ══════════════════════════════════════════════════════════════════════════
    [RelayCommand]
    private void GoBack()
    {
        OnNavigatedAway();
        WeakReferenceMessenger.Default.Send(new NavigateBackFromNeteasePlayerMessage());
    }

    [RelayCommand]
    private void TogglePlay()
    {
        if (Audio == null) return;
        if (IsPlaying)
        {
            Audio.Pause();
            IsPlaying = false;
        }
        else
        {
            Audio.Resume();
            IsPlaying = Audio.IsPlaying;
            if (StatusText.Contains("自动播放", StringComparison.Ordinal) ||
                StatusText.Contains("缓冲", StringComparison.Ordinal))
                StatusText = "";
        }
    }

    [RelayCommand]
    private void PrevSong()
        => WeakReferenceMessenger.Default.Send(new NeteasePlayPrevMessage());

    [RelayCommand]
    private void NextSong()
        => WeakReferenceMessenger.Default.Send(
            new NeteasePlayNextMessage { Random = RepeatMode == 2 });

    [RelayCommand] private void ToggleView() => IsLyricView = !IsLyricView;
    [RelayCommand] private void ToggleLike() => IsLiked = !IsLiked;

    [RelayCommand]
    private void ToggleRepeatMode()
    {
        RepeatMode = (RepeatMode + 1) % 3;
        ShowModeToast(RepeatModeName);
    }

    private void ShowModeToast(string text)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var token = _toastCts.Token;
        ModeToastText = text;
        IsModeToastVisible = true;
        _ = Task.Delay(1500, token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            Dispatcher.UIThread.Post(() => IsModeToastVisible = false);
        });
    }

    [RelayCommand]
    private void SeekProgress(double percent)
    {
        _isSeekDragging = false;
        if (DurationMs <= 0 || Audio == null) return;
        long target = (long)(DurationMs * percent / 100.0);
        Audio.SeekTo(target);
        // ★ 立即同步本地状态，不等下一次进度回调，手感更跟手
        CurrentMs = target;
        CurrentTimeStr = FormatTime(target);
        UpdateLyricHighlight();
    }

    /// <summary>★ 点击歌词行跳转到对应时间播放（仿网易云；暂停中则顺带续播）</summary>
    [RelayCommand]
    private void SeekToLyric(LyricLine? line)
    {
        if (line is null || Audio == null || DurationMs <= 0) return;
        Audio.SeekTo(line.TimeMs);
        CurrentMs = line.TimeMs;
        CurrentTimeStr = FormatTime(line.TimeMs);
        ProgressValue = line.TimeMs * 100.0 / DurationMs;
        UpdateLyricHighlight();
        if (!IsPlaying)
        {
            Audio.Resume();
            IsPlaying = Audio.IsPlaying;
        }
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  歌词
    // ══════════════════════════════════════════════════════════════════════════
    private async Task LoadLyricAsync(long id, CancellationToken ct)
    {
        IsLyricLoading = true;
        LyricStatus = "歌词加载中…";
        try
        {
            string? lrcText = null;
            bool fetchedAny = false;

            foreach (var url in NeteaseApi.LyricUrls(id))
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts2.CancelAfter(TimeSpan.FromSeconds(8));
                    string raw = await _http.GetStringAsync(url, cts2.Token);
                    if (string.IsNullOrWhiteSpace(raw)) continue;

                    fetchedAny = true;
                    string trimmed = raw.TrimStart();
                    if (trimmed.StartsWith('{'))
                    {
                        using var doc = JsonDocument.Parse(raw);
                        if (doc.RootElement.TryGetProperty("lrc", out var lrc))
                            lrcText = lrc.TryGetStr("lyric");
                    }
                    else
                    {
                        lrcText = raw;
                    }

                    NeteaseApi.ReportMirrorSuccess(url);
                    if (!string.IsNullOrWhiteSpace(lrcText))
                        break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch { /* 尝试下一歌词源 */ }
            }

            if (!string.IsNullOrWhiteSpace(lrcText))
            {
                ParseLrc(lrcText);
                HasLyric = LyricLines.Count > 0;
                LyricStatus = HasLyric ? "" : "纯音乐，请欣赏";
            }
            else
            {
                LyricStatus = fetchedAny ? "暂无歌词" : "歌词加载失败";
            }
        }
        catch (OperationCanceledException) { }
        catch { LyricStatus = "歌词加载失败"; }
        finally { IsLyricLoading = false; }
    }

    private void ParseLrc(string lrc)
    {
        var reg = new Regex(@"\[(\d{2}):(\d{2})[\.:](\d{2,3})\](.*)");
        var lines = new List<LyricLine>();
        foreach (var line in lrc.Split('\n'))
        {
            var m = reg.Match(line.Trim());
            if (!m.Success) continue;
            int min = int.Parse(m.Groups[1].Value);
            int sec = int.Parse(m.Groups[2].Value);
            string msStr = m.Groups[3].Value;
            int ms = msStr.Length == 2 ? int.Parse(msStr) * 10 : int.Parse(msStr);
            string text = m.Groups[4].Value.Trim();
            if (string.IsNullOrEmpty(text)) continue;
            if (Regex.IsMatch(text, @"^(作词|作曲|编曲|制作|出品|混音|录音|监制|OP|SP|ISRC)")) continue;
            lines.Add(new LyricLine { TimeMs = min * 60_000L + sec * 1000L + ms, Text = text });
        }
        lines.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
        LyricLines.Clear();
        foreach (var l in lines) LyricLines.Add(l);
    }

    private void UpdateLyricHighlight()
    {
        if (LyricLines.Count == 0) return;
        int idx = 0;
        for (int i = 0; i < LyricLines.Count; i++)
        {
            if (LyricLines[i].TimeMs <= CurrentMs) idx = i;
            else break;
        }
        if (idx == CurrentLyricIndex) return;
        if (CurrentLyricIndex >= 0 && CurrentLyricIndex < LyricLines.Count)
            LyricLines[CurrentLyricIndex].IsActive = false;
        CurrentLyricIndex = idx;
        if (idx < LyricLines.Count)
            LyricLines[idx].IsActive = true;
    }

    private static string FormatTime(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(ms);
        return $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
    }
}

// ── 歌词行模型 ────────────────────────────────────────────────────────────────
public partial class LyricLine : ObservableObject
{
    public long TimeMs { get; set; }
    public string Text { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Foreground))]
    [NotifyPropertyChangedFor(nameof(FontWeight))]
    [NotifyPropertyChangedFor(nameof(FontSize))]
    private bool _isActive = false;

    // ★ 深色模糊背景上的歌词配色：当前行用鲜艳红醒目提示，其余半透白
    public string FontWeight => IsActive ? "SemiBold" : "Normal";
    public string Foreground => IsActive ? "#FF5252" : "#66FFFFFF";
    public double FontSize => IsActive ? 18 : 15;
}
