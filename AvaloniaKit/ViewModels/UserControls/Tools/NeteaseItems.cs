using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using AvaloniaKit.Api;
using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaKit.ViewModels.UserControls.Tools;

/// <summary>网易云歌曲条目（推荐/排行/搜索列表共用，封面按需懒加载 + 并发限流 + 内存缓存）</summary>
public partial class NeteaseSongItem : ObservableObject
{
    // ── 静态共享 HTTP 客户端 + 并发限流 + 缓存 ────────────────────────────────
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly SemaphoreSlim _coverGate = new(OperatingSystem.IsBrowser() ? 2 : 6);

    static NeteaseSongItem()
    {
        if (!OperatingSystem.IsBrowser())
        {
            _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0.0.0");
            _http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://music.163.com/");
        }
    }

    // key = thumbUrl, value = Bitmap(可能为null代表加载失败)
    private static readonly ConcurrentDictionary<string, Bitmap?> _bmpCache = new();
    private int _loadingStarted;

    // ── 数据字段 ──────────────────────────────────────────────────────────────
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public long DurationMs { get; set; }

    public string DurationText
    {
        get
        {
            if (DurationMs <= 0) return "";
            var ts = TimeSpan.FromMilliseconds(DurationMs);
            return $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
        }
    }

    // ── CoverUrl：仅记录地址，真正进入可视区访问 CoverBitmap 时再懒加载 ─────
    private string _coverUrl = "";
    public string CoverUrl
    {
        get => _coverUrl;
        set
        {
            if (_coverUrl == value) return;
            _coverUrl = value;
            _coverBitmap = null;
            Interlocked.Exchange(ref _loadingStarted, 0);
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasCover));
            OnPropertyChanged(nameof(CoverBitmap));
        }
    }

    public bool HasCover => !string.IsNullOrEmpty(_coverUrl);

    // ── CoverBitmap：XAML 可见项绑定访问时才触发一次按需加载 ──────────────────
    private Bitmap? _coverBitmap;
    public Bitmap? CoverBitmap
    {
        get
        {
            if (_coverBitmap == null &&
                !string.IsNullOrEmpty(_coverUrl) &&
                Interlocked.CompareExchange(ref _loadingStarted, 1, 0) == 0)
            {
                _ = LoadCoverAsync(_coverUrl);
            }
            return _coverBitmap;
        }
    }

    private static Task NotifyOnUiAsync(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    // ── 异步加载封面（限流 + 低尺寸解码）────────────────────────────────────
    private async Task LoadCoverAsync(string url)
    {
        string normalized = NeteaseApi.NormalizeHttpsUrl(url);
        if (string.IsNullOrEmpty(normalized)) return;

        // 仅给不带 query 参数的网易云直链拼缩略图参数，避免污染 Meting type=pic 链接
        string thumbUrl = normalized.Contains('?')
            ? normalized
            : $"{normalized}?param={(OperatingSystem.IsBrowser() ? "80y80" : "120y120")}";

        // 命中缓存
        if (_bmpCache.TryGetValue(thumbUrl, out var cached))
        {
            if (_coverBitmap != cached)
            {
                _coverBitmap = cached;
                await NotifyOnUiAsync(() => OnPropertyChanged(nameof(CoverBitmap)));
            }
            return;
        }

        // 防止重复下载
        if (!_bmpCache.TryAdd(thumbUrl, null))
        {
            await Task.Delay(500).ConfigureAwait(false);
            if (_bmpCache.TryGetValue(thumbUrl, out var cached2) && cached2 != null)
            {
                _coverBitmap = cached2;
                await NotifyOnUiAsync(() => OnPropertyChanged(nameof(CoverBitmap)));
            }
            return;
        }

        await _coverGate.WaitAsync().ConfigureAwait(false);
        try
        {
            byte[] bytes = await _http.GetByteArrayAsync(thumbUrl).ConfigureAwait(false);
            using var ms = new MemoryStream(bytes);
            var bmp = Bitmap.DecodeToWidth(ms, 96, BitmapInterpolationMode.MediumQuality);

            if (OperatingSystem.IsBrowser())
                await Task.Yield();

            _bmpCache[thumbUrl] = bmp;
            _coverBitmap = bmp;

            await NotifyOnUiAsync(() => OnPropertyChanged(nameof(CoverBitmap)));
        }
        catch
        {
            _bmpCache[thumbUrl] = null;   // 失败也缓存，避免重试风暴
        }
        finally
        {
            _coverGate.Release();
        }
    }

    /// <summary>清空封面内存缓存（可在低内存时调用）</summary>
    public static void ClearCoverCache()
    {
        foreach (var bmp in _bmpCache.Values)
            bmp?.Dispose();
        _bmpCache.Clear();
    }
}

/// <summary>排行榜分类标签</summary>
public partial class NeteaseRankCategory : ObservableObject
{
    public string Name { get; set; } = "";
    public long ListId { get; set; }
    public int Index { get; set; }
    [ObservableProperty] private bool _isSelected = false;
}
