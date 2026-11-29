using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AvaloniaKit.Models;

/// <summary>AI 助手提供商类型</summary>
public enum AiProviderKind
{
    DeepSeek,
    Doubao,
    Qwen,
    Kimi,
    ChatGpt,
    Gemini
}

/// <summary>AI 列表页中的模型入口项</summary>
public partial class AiProviderItem : ObservableObject
{
    public AiProviderKind Kind { get; }
    public string Name { get; }
    public string Description { get; }

    [ObservableProperty] private string _badgeText;
    [ObservableProperty] private bool _isAvailable;

    public AiProviderItem(
        AiProviderKind kind,
        string name,
        string description,
        string badgeText,
        bool isAvailable)
    {
        Kind = kind;
        Name = name;
        Description = description;
        _badgeText = badgeText;
        _isAvailable = isAvailable;
    }

    public bool IsDeepSeek => Kind == AiProviderKind.DeepSeek;
    public bool IsDoubao => Kind == AiProviderKind.Doubao;
    public bool IsQwen => Kind == AiProviderKind.Qwen;
    public bool IsKimi => Kind == AiProviderKind.Kimi;
    public bool IsChatGpt => Kind == AiProviderKind.ChatGpt;
    public bool IsGemini => Kind == AiProviderKind.Gemini;
}

/// <summary>DeepSeek API Key 配置项</summary>
public sealed class DeepSeekApiKeyItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ApiKey { get; set; } = "";

    public string MaskedKey
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ApiKey)) return "未填写 Key";
            var trimmed = ApiKey.Trim();
            if (trimmed.Length <= 10) return trimmed;
            return $"{trimmed[..6]}...{trimmed[^4..]}";
        }
    }
}

/// <summary>
/// DeepSeek 本地持久化设置（使用 Utf8JsonWriter / JsonDocument，兼容 NativeAOT 零反射裁剪）
/// </summary>
public sealed class DeepSeekSettingsState
{
    /// <summary>切勿硬编码提交真实密钥，留空要求用户在设置抽屉中手动填写</summary>
    public const string DefaultApiKey = "";
    public const string DefaultKeyId = "default-deepseek";
    public const string DefaultVoiceId = "MSTTS_V110_zhCN_HuihuiM";

    public string SelectedKeyId { get; set; } = DefaultKeyId;
    public string SelectedVoiceId { get; set; } = DefaultVoiceId;
    public bool AutoSpeak { get; set; }
    public List<DeepSeekApiKeyItem> Keys { get; set; } = new();

    public static DeepSeekSettingsState CreateDefault() => new()
    {
        SelectedKeyId = "",
        SelectedVoiceId = DefaultVoiceId,
        AutoSpeak = true,
        Keys = new()
    };

    public void EnsureValid()
    {
        if (Keys.Count == 0)
        {
            SelectedKeyId = "";
        }
        else if (string.IsNullOrWhiteSpace(SelectedKeyId) ||
                 !Keys.Exists(k => string.Equals(k.Id, SelectedKeyId, StringComparison.Ordinal)))
        {
            SelectedKeyId = Keys[0].Id;
        }

        if (string.IsNullOrWhiteSpace(SelectedVoiceId))
        {
            SelectedVoiceId = DefaultVoiceId;
        }
    }

    public string ToJson()
    {
        EnsureValid();
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("selectedKeyId", SelectedKeyId);
            writer.WriteString("selectedVoiceId", SelectedVoiceId);
            writer.WriteBoolean("autoSpeak", AutoSpeak);
            writer.WriteStartArray("keys");
            foreach (var item in Keys)
            {
                writer.WriteStartObject();
                writer.WriteString("id", item.Id);
                writer.WriteString("name", item.Name);
                writer.WriteString("apiKey", item.ApiKey);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static DeepSeekSettingsState FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return CreateDefault();

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return CreateDefault();

            var state = new DeepSeekSettingsState
            {
                SelectedKeyId = root.TryGetProperty("selectedKeyId", out var sk) && sk.ValueKind == JsonValueKind.String
                    ? sk.GetString() ?? ""
                    : "",
                SelectedVoiceId = root.TryGetProperty("selectedVoiceId", out var sv) && sv.ValueKind == JsonValueKind.String
                    ? sv.GetString() ?? ""
                    : "",
                AutoSpeak = root.TryGetProperty("autoSpeak", out var au) && au.ValueKind == JsonValueKind.True
            };

            if (root.TryGetProperty("keys", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var id = el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                        ? idEl.GetString() ?? ""
                        : "";
                    var name = el.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                        ? nEl.GetString() ?? ""
                        : "";
                    var key = el.TryGetProperty("apiKey", out var kEl) && kEl.ValueKind == JsonValueKind.String
                        ? kEl.GetString() ?? ""
                        : "";
                    if (string.IsNullOrWhiteSpace(id))
                        id = Guid.NewGuid().ToString("N");
                    state.Keys.Add(new DeepSeekApiKeyItem
                    {
                        Id = id,
                        Name = string.IsNullOrWhiteSpace(name) ? "DeepSeek Key" : name,
                        ApiKey = key
                    });
                }
            }

            state.EnsureValid();
            return state;
        }
        catch
        {
            return CreateDefault();
        }
    }
}

/// <summary>联网搜索单条结果</summary>
public sealed record WebSearchResult(string Title, string Snippet, string Url);

/// <summary>聊天附加图片</summary>
public sealed record ChatImageAttachment(string MimeType, string Base64Data, Bitmap? PreviewBitmap);
