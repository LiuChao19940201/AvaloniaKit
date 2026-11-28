using AvaloniaKit.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaKit.Services;

/// <summary>对话发送给 DeepSeek API 的单条请求消息</summary>
public sealed record DeepSeekRequestMessage(
    string Role,
    string Text,
    ChatImageAttachment? Image = null);

/// <summary>
/// DeepSeek OpenAI 兼容接口客户端（纯 Utf8JsonWriter + JsonDocument，完全 NativeAOT 安全）
/// </summary>
public sealed class DeepSeekApiService
{
    private const string ChatEndpoint = "https://api.deepseek.com/chat/completions";
    private const string ModelsEndpoint = "https://api.deepseek.com/models";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(3)
    };

    /// <summary>流式调用 DeepSeek Chat Completions 接口</summary>
    public async Task StreamChatAsync(
        string apiKey,
        string model,
        IReadOnlyList<DeepSeekRequestMessage> history,
        string? systemPrompt,
        Action<string>? onReasoningDelta,
        Action<string>? onContentDelta,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("请先在左上角设置中填写 DeepSeek API Key。");

        var payloadJson = BuildChatPayloadJson(model, history, systemPrompt, stream: true);

        if (OperatingSystem.IsBrowser())
        {
            await StreamChatCoreAsync(apiKey, payloadJson, onReasoningDelta, onContentDelta, ct);
        }
        else
        {
            // Android 等移动端禁止主线程同步网络 IO（含 DNS 解析），必须调度到后台线程池执行
            await Task.Run(
                () => StreamChatCoreAsync(apiKey, payloadJson, onReasoningDelta, onContentDelta, ct),
                ct).ConfigureAwait(false);
        }
    }

    private static async Task StreamChatCoreAsync(
        string apiKey,
        string payloadJson,
        Action<string>? onReasoningDelta,
        Action<string>? onContentDelta,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, ChatEndpoint)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        req.Options.Set(new HttpRequestOptionsKey<bool>("WebAssemblyEnableStreamingResponse"), true);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException(FormatHttpError(resp.StatusCode, errBody));
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null) break;
            if (!ParseSseDataLine(line, out var reasoningDelta, out var contentDelta))
                break;

            if (!string.IsNullOrEmpty(reasoningDelta))
                onReasoningDelta?.Invoke(reasoningDelta);
            if (!string.IsNullOrEmpty(contentDelta))
                onContentDelta?.Invoke(contentDelta);
        }
    }

    /// <summary>测试 API Key 是否有效并列出可用模型</summary>
    public async Task<(bool Success, string Message)> TestApiKeyAsync(
        string apiKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return (false, "API Key 不能为空");

        async Task<(bool Success, string Message)> CoreAsync()
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ModelsEndpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
                return (false, FormatHttpError(resp.StatusCode, body));

            using var doc = JsonDocument.Parse(body);
            var count = 0;
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                count = data.GetArrayLength();

            return (true, $"连接成功，可用模型 {count} 个");
        }

        try
        {
            return OperatingSystem.IsBrowser()
                ? await CoreAsync()
                : await Task.Run(CoreAsync, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, "连接已取消");
        }
        catch (Exception ex)
        {
            return (false, $"连接失败：{ex.Message}");
        }
    }

    /// <summary>使用 Utf8JsonWriter 构造请求 JSON（零反射，兼容 NativeAOT）</summary>
    public static string BuildChatPayloadJson(
        string model,
        IReadOnlyList<DeepSeekRequestMessage> history,
        string? systemPrompt,
        bool stream)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("model", string.IsNullOrWhiteSpace(model) ? "deepseek-chat" : model);
            writer.WriteBoolean("stream", stream);
            writer.WriteStartArray("messages");

            if (!string.IsNullOrWhiteSpace(systemPrompt))
            {
                writer.WriteStartObject();
                writer.WriteString("role", "system");
                writer.WriteString("content", systemPrompt);
                writer.WriteEndObject();
            }

            foreach (var msg in history)
            {
                writer.WriteStartObject();
                writer.WriteString("role", msg.Role);

                if (msg.Role == "user" && msg.Image is { Base64Data.Length: > 0 } img)
                {
                    writer.WriteStartArray("content");

                    writer.WriteStartObject();
                    writer.WriteString("type", "text");
                    writer.WriteString("text", string.IsNullOrWhiteSpace(msg.Text) ? "请分析这张图片。" : msg.Text);
                    writer.WriteEndObject();

                    writer.WriteStartObject();
                    writer.WriteString("type", "image_url");
                    writer.WriteStartObject("image_url");
                    writer.WriteString("url", $"data:{img.MimeType};base64,{img.Base64Data}");
                    writer.WriteEndObject();
                    writer.WriteEndObject();

                    writer.WriteEndArray();
                }
                else
                {
                    writer.WriteString("content", msg.Text);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>
    /// 解析单行 SSE 数据。遇到 [DONE] 返回 false 通知结束，其余行返回 true。
    /// </summary>
    public static bool ParseSseDataLine(
        string line,
        out string? reasoningDelta,
        out string? contentDelta)
    {
        reasoningDelta = null;
        contentDelta = null;

        if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.Ordinal))
            return true;

        var data = line.AsSpan(5).Trim();
        if (data.IsEmpty)
            return true;

        if (data.SequenceEqual("[DONE]"))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(data.ToString());
            var root = doc.RootElement;
            if (!root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                return true;
            }

            var first = choices[0];
            if (!first.TryGetProperty("delta", out var delta) ||
                delta.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            if (delta.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
                reasoningDelta = rc.GetString();

            if (delta.TryGetProperty("content", out var ct) && ct.ValueKind == JsonValueKind.String)
                contentDelta = ct.GetString();
        }
        catch
        {
            // 忽略单帧解析异常，继续读取后续流
        }

        return true;
    }

    private static string FormatHttpError(HttpStatusCode statusCode, string body)
    {
        var apiMsg = ExtractErrorMessage(body);
        var prefix = statusCode switch
        {
            HttpStatusCode.Unauthorized => "API Key 无效或已过期",
            HttpStatusCode.PaymentRequired => "账户余额不足，请检查 DeepSeek 额度",
            HttpStatusCode.TooManyRequests => "请求过于频繁，请稍后重试",
            _ => $"接口请求失败 ({(int)statusCode})"
        };
        return string.IsNullOrWhiteSpace(apiMsg) ? prefix : $"{prefix}：{apiMsg}";
    }

    private static string? ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err) &&
                err.ValueKind == JsonValueKind.Object &&
                err.TryGetProperty("message", out var msg) &&
                msg.ValueKind == JsonValueKind.String)
            {
                return msg.GetString();
            }
        }
        catch { }
        return body.Length > 120 ? body[..120] : body;
    }
}
