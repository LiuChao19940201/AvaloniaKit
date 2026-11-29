using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace AvaloniaKit.Api;

// ══════════════════════════════════════════════════════════════════════════════
//  NeteaseApi — 按平台返回网易云接口地址（Web 端多镜像池 + Meting 兜底）
// ══════════════════════════════════════════════════════════════════════════════
public static class NeteaseApi
{
    private static readonly string[] WebMirrors =
    [
        "https://netease-cloud-music-api-beta-lyart.vercel.app",
        "https://163api.qijieya.cn",
    ];

    private static readonly string[] MetingMirrors =
    [
        "https://api.injahow.cn/meting/",
        "https://api.qijieya.cn/meting/",
    ];

    private static int _preferredWebMirrorIndex;

    private static bool IsWeb => OperatingSystem.IsBrowser();

    /// <summary>按最近成功状态返回排序后的 Web 镜像列表。</summary>
    public static IReadOnlyList<string> GetWebMirrorsOrdered()
    {
        int preferred = Volatile.Read(ref _preferredWebMirrorIndex);
        if (preferred <= 0 || preferred >= WebMirrors.Length)
            return WebMirrors;

        var ordered = new List<string>(WebMirrors.Length) { WebMirrors[preferred] };
        for (int i = 0; i < WebMirrors.Length; i++)
        {
            if (i != preferred) ordered.Add(WebMirrors[i]);
        }
        return ordered;
    }

    /// <summary>记录当前可用的镜像地址，后续请求优先命中。</summary>
    public static void ReportMirrorSuccess(string urlOrBase)
    {
        if (string.IsNullOrEmpty(urlOrBase)) return;
        for (int i = 0; i < WebMirrors.Length; i++)
        {
            if (urlOrBase.StartsWith(WebMirrors[i], StringComparison.OrdinalIgnoreCase))
            {
                Volatile.Write(ref _preferredWebMirrorIndex, i);
                return;
            }
        }
    }

    /// <summary>推荐新音乐（未登录态首页）</summary>
    public static string PersonalizedNewSong(int limit) => IsWeb
        ? $"{GetWebMirrorsOrdered()[0]}/personalized/newsong?limit={limit}"
        : $"https://music.163.com/api/personalized/newsong?limit={limit}";

    public static IReadOnlyList<string> PersonalizedNewSongUrls(int limit)
        => BuildPlatformUrls(
            mirror => $"{mirror}/personalized/newsong?limit={limit}",
            $"https://music.163.com/api/personalized/newsong?limit={limit}");

    /// <summary>歌单详情（拿实时 trackIds）</summary>
    public static string PlaylistDetail(long listId) => IsWeb
        ? $"{GetWebMirrorsOrdered()[0]}/playlist/detail?id={listId}"
        : $"https://music.163.com/api/v6/playlist/detail?id={listId}&n=0";

    public static IReadOnlyList<string> PlaylistDetailUrls(long listId)
        => BuildPlatformUrls(
            mirror => $"{mirror}/playlist/detail?id={listId}",
            $"https://music.163.com/api/v6/playlist/detail?id={listId}&n=0");

    /// <summary>老版歌单详情（tracks 兜底，数据可能滞后）</summary>
    public static string PlaylistDetailLegacy(long listId) => IsWeb
        ? $"{GetWebMirrorsOrdered()[0]}/playlist/detail?id={listId}"
        : $"https://music.163.com/api/playlist/detail?id={listId}";

    public static IReadOnlyList<string> PlaylistDetailLegacyUrls(long listId)
        => BuildPlatformUrls(
            mirror => $"{mirror}/playlist/detail?id={listId}",
            $"https://music.163.com/api/playlist/detail?id={listId}");

    /// <summary>批量歌曲详情（封面/时长）</summary>
    public static string SongDetail(IReadOnlyList<long> ids) => IsWeb
        ? $"{GetWebMirrorsOrdered()[0]}/song/detail?ids={string.Join(",", ids)}"
        : BuildDesktopSongDetailUrl(ids);

    public static IReadOnlyList<string> SongDetailUrls(IReadOnlyList<long> ids)
    {
        string joined = string.Join(",", ids);
        return BuildPlatformUrls(
            mirror => $"{mirror}/song/detail?ids={joined}",
            BuildDesktopSongDetailUrl(ids));
    }

    private static string BuildDesktopSongDetailUrl(IReadOnlyList<long> ids)
    {
        var sb = new StringBuilder("[");
        for (int i = 0; i < ids.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"id\":").Append(ids[i]).Append('}');
        }
        sb.Append(']');
        return $"https://music.163.com/api/v3/song/detail?c={Uri.EscapeDataString(sb.ToString())}";
    }

    /// <summary>官方搜索（v3 结构，含 privilege 可播性信息）</summary>
    public static string CloudSearch(string keyword, int limit) => IsWeb
        ? $"{GetWebMirrorsOrdered()[0]}/cloudsearch?keywords={Uri.EscapeDataString(keyword)}&limit={limit}&offset=0"
        : $"https://music.163.com/api/cloudsearch/pc?s={Uri.EscapeDataString(keyword)}&type=1&limit={limit}&offset=0";

    public static IReadOnlyList<string> CloudSearchUrls(string keyword, int limit)
    {
        string encoded = Uri.EscapeDataString(keyword);
        return BuildPlatformUrls(
            mirror => $"{mirror}/cloudsearch?keywords={encoded}&limit={limit}&offset=0",
            $"https://music.163.com/api/cloudsearch/pc?s={encoded}&type=1&limit={limit}&offset=0");
    }

    /// <summary>老版搜索兜底（只取 id 列表）</summary>
    public static string SearchLegacy(string keyword, int limit) => IsWeb
        ? $"{GetWebMirrorsOrdered()[0]}/search?keywords={Uri.EscapeDataString(keyword)}&limit={limit}&offset=0"
        : $"https://music.163.com/api/search/get/web?s={Uri.EscapeDataString(keyword)}&type=1&limit={limit}&offset=0";

    public static IReadOnlyList<string> SearchLegacyUrls(string keyword, int limit)
    {
        string encoded = Uri.EscapeDataString(keyword);
        return BuildPlatformUrls(
            mirror => $"{mirror}/search?keywords={encoded}&limit={limit}&offset=0",
            $"https://music.163.com/api/search/get/web?s={encoded}&type=1&limit={limit}&offset=0");
    }

    /// <summary>歌词</summary>
    public static string Lyric(long songId) => IsWeb
        ? $"{GetWebMirrorsOrdered()[0]}/lyric?id={songId}"
        : $"https://music.163.com/api/song/lyric?id={songId}&lv=1&kv=1&tv=-1";

    /// <summary>获取歌词候选地址列表（Web 端优先走国内 Meting 直连 31ms，再走 Netease 镜像兜底）。</summary>
    public static IReadOnlyList<string> LyricUrls(long songId)
    {
        if (!IsWeb)
            return [$"https://music.163.com/api/song/lyric?id={songId}&lv=1&kv=1&tv=-1"];

        var mirrors = GetWebMirrorsOrdered();
        var list = new List<string>(mirrors.Count + MetingMirrors.Length);
        foreach (var meting in MetingMirrors)
            list.Add($"{meting}?server=netease&type=lrc&id={songId}");
        foreach (var m in mirrors)
            list.Add($"{m}/lyric?id={songId}");
        return list;
    }

    /// <summary>播放链接镜像（NeteaseCloudMusicApi 格式：data[0].url）</summary>
    public static string SongUrlMirror(long songId)
        => $"{GetWebMirrorsOrdered()[0]}/song/url?id={songId}";

    /// <summary>返回所有 Netease 镜像的播放直链解析接口（优先 v1 标准音质，次选经典接口）。</summary>
    public static IReadOnlyList<string> SongUrlMirrorEndpoints(long songId)
    {
        var mirrors = GetWebMirrorsOrdered();
        var list = new List<string>(mirrors.Count * 2);
        foreach (var m in mirrors)
        {
            list.Add($"{m}/song/url/v1?id={songId}&level=standard");
            list.Add($"{m}/song/url?id={songId}");
        }
        return list;
    }

    /// <summary>Meting 歌单接口候选列表（带 CORS:*）。</summary>
    public static IReadOnlyList<string> MetingPlaylistUrls(long listId)
        => BuildMetingUrls($"?server=netease&type=playlist&id={listId}");

    /// <summary>Meting 音频直链候选列表（302 到 https://m*.music.126.net/*.mp3）。</summary>
    public static IReadOnlyList<string> MetingSongAudioUrls(long songId)
        => BuildMetingUrls($"?server=netease&type=url&id={songId}");

    /// <summary>网易云官方外链兜底地址。</summary>
    public static string OuterAudioUrl(long songId)
        => $"https://music.163.com/song/media/outer/url?id={songId}.mp3";

    /// <summary>将网易域名下的 http:// 升级为 https://，防止浏览器混合内容拦截。</summary>
    public static string NormalizeHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return url ?? string.Empty;

        string trimmed = url.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Host.EndsWith(".126.net", StringComparison.OrdinalIgnoreCase) ||
             uri.Host.Equals("126.net", StringComparison.OrdinalIgnoreCase) ||
             uri.Host.EndsWith(".163.com", StringComparison.OrdinalIgnoreCase) ||
             uri.Host.Equals("163.com", StringComparison.OrdinalIgnoreCase)))
        {
            return "https://" + trimmed["http://".Length..];
        }
        return trimmed;
    }

    /// <summary>从 Meting 等链接的 query 参数中解析歌曲 id。</summary>
    public static long TryExtractSongIdFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return 0;

        int qIdx = url.IndexOf('?');
        if (qIdx < 0 || qIdx == url.Length - 1)
            return 0;

        var query = url[(qIdx + 1)..];
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            if (pair[..eq].Equals("id", StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(pair[(eq + 1)..], out long id) && id > 0)
            {
                return id;
            }
        }
        return 0;
    }

    private static IReadOnlyList<string> BuildPlatformUrls(Func<string, string> mirrorBuilder, string desktopUrl)
    {
        if (!IsWeb)
            return [desktopUrl];

        var mirrors = GetWebMirrorsOrdered();
        var list = new List<string>(mirrors.Count);
        foreach (var m in mirrors)
            list.Add(mirrorBuilder(m));
        return list;
    }

    private static IReadOnlyList<string> BuildMetingUrls(string suffix)
    {
        var list = new List<string>(MetingMirrors.Length);
        foreach (var m in MetingMirrors)
            list.Add(m + suffix);
        return list;
    }
}
