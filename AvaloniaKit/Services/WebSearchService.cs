using AvaloniaKit.Models;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaKit.Services;

/// <summary>
/// 轻量联网检索服务：用于 DeepSeek「智能搜索」开关增强上下文
/// </summary>
public sealed partial class WebSearchService
{
    private const string CorsProxy = "https://api.allorigins.win/raw?url=";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    static WebSearchService()
    {
        Http.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/124.0.0.0 Safari/537.36");
        Http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
    }

    private static string Route(string directUrl) =>
        OperatingSystem.IsBrowser()
            ? CorsProxy + Uri.EscapeDataString(directUrl)
            : directUrl;

    public Task<IReadOnlyList<WebSearchResult>> SearchAsync(
        string query,
        int maxResults = 4,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Task.FromResult<IReadOnlyList<WebSearchResult>>(Array.Empty<WebSearchResult>());

        return OperatingSystem.IsBrowser()
            ? SearchCoreAsync(query, maxResults, ct)
            : Task.Run(() => SearchCoreAsync(query, maxResults, ct), ct);
    }

    private static async Task<IReadOnlyList<WebSearchResult>> SearchCoreAsync(
        string query,
        int maxResults,
        CancellationToken ct)
    {
        var results = new List<WebSearchResult>();
        var trimmed = query.Trim();
        if (trimmed.Length > 120)
            trimmed = trimmed[..120];

        // Browser 端经过 CORS 代理，设置更短超时避免拖慢整轮响应
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(OperatingSystem.IsBrowser() ? TimeSpan.FromMilliseconds(2500) : TimeSpan.FromMilliseconds(4500));
        var reqCt = timeoutCts.Token;

        try
        {
            var bingUrl = Route($"https://cn.bing.com/search?q={Uri.EscapeDataString(trimmed)}&mkt=zh-CN");
            using var resp = await Http.GetAsync(bingUrl, reqCt).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var html = await resp.Content.ReadAsStringAsync(reqCt).ConfigureAwait(false);
                ParseBingHtml(html, maxResults, results);
            }
        }
        catch
        {
            // 搜索超时或无网络时静默降级
        }

        // Browser 端避免串行第二次代理请求叠加延迟
        if (results.Count == 0 && !OperatingSystem.IsBrowser())
        {
            try
            {
                var baikeUrl = Route(
                    $"https://baike.baidu.com/api/openapi/BaikeLemmaCardApi?scope=103&format=json&appid=379020&bk_key={Uri.EscapeDataString(trimmed)}&bk_length=500");
                using var resp = await Http.GetAsync(baikeUrl, reqCt).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var json = await resp.Content.ReadAsStringAsync(reqCt).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object &&
                        root.TryGetProperty("abstract", out var absEl) &&
                        absEl.ValueKind == JsonValueKind.String)
                    {
                        var snippet = absEl.GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(snippet))
                        {
                            var title = root.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                                ? tEl.GetString() ?? trimmed
                                : trimmed;
                            var url = root.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String
                                ? uEl.GetString() ?? ""
                                : "";
                            results.Add(new WebSearchResult(title, snippet.Trim(), url));
                        }
                    }
                }
            }
            catch
            {
                // 静默降级
            }
        }

        return results;
    }

    private static void ParseBingHtml(string html, int maxResults, List<WebSearchResult> output)
    {
        if (string.IsNullOrEmpty(html)) return;

        foreach (Match itemMatch in BingAlgoBlockRegex().Matches(html))
        {
            if (output.Count >= maxResults) break;
            var block = itemMatch.Value;

            var linkMatch = BingTitleLinkRegex().Match(block);
            if (!linkMatch.Success) continue;

            var url = WebUtility.HtmlDecode(linkMatch.Groups[1].Value).Trim();
            var title = StripTags(linkMatch.Groups[2].Value);
            if (string.IsNullOrWhiteSpace(title)) continue;

            var snippetMatch = BingSnippetRegex().Match(block);
            var snippet = snippetMatch.Success
                ? StripTags(snippetMatch.Groups[1].Value)
                : "";

            output.Add(new WebSearchResult(title, snippet, url));
        }
    }

    private static string StripTags(string html)
    {
        var noTags = HtmlTagRegex().Replace(html, " ");
        var decoded = WebUtility.HtmlDecode(noTags);
        return WhitespaceRegex().Replace(decoded, " ").Trim();
    }

    [GeneratedRegex(@"<li class=""b_algo""[\s\S]*?</li>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BingAlgoBlockRegex();

    [GeneratedRegex(@"<h2[^>]*>\s*<a[^>]*href=""([^""]+)""[^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BingTitleLinkRegex();

    [GeneratedRegex(@"<p[^>]*>([\s\S]*?)</p>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BingSnippetRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.Compiled)]
    private static partial Regex WhitespaceRegex();
}
