using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AvaloniaKit.Models;

/// <summary>高德地图 Web 端 (JS API) 凭证项</summary>
public sealed class MapApiKeyItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string SecurityJsCode { get; set; } = "";

    public string MaskedKey => MaskValue(ApiKey, "未填写 Key");
    public string MaskedSecurity => MaskValue(SecurityJsCode, "未填写安全密钥");
    public string SummaryText => $"Key: {MaskedKey} · 安全密钥: {MaskedSecurity}";

    private static string MaskValue(string value, string emptyHint)
    {
        if (string.IsNullOrWhiteSpace(value)) return emptyHint;
        var trimmed = value.Trim();
        if (trimmed.Length <= 8) return "****";
        return $"{trimmed[..4]}...{trimmed[^4..]}";
    }
}

/// <summary>
/// 高德地图本地持久化设置（使用 Utf8JsonWriter / JsonDocument，兼容 NativeAOT 零反射裁剪）
/// </summary>
public sealed class MapSettingsState
{
    public const string StorageKey = "map_amap_settings_v1";

    public string SelectedKeyId { get; set; } = "";
    public List<MapApiKeyItem> Keys { get; set; } = new();

    public static MapSettingsState CreateDefault() => new()
    {
        SelectedKeyId = "",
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
    }

    public string ToJson()
    {
        EnsureValid();
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("selectedKeyId", SelectedKeyId);
            writer.WriteStartArray("keys");
            foreach (var item in Keys)
            {
                writer.WriteStartObject();
                writer.WriteString("id", item.Id);
                writer.WriteString("name", item.Name);
                writer.WriteString("apiKey", item.ApiKey);
                writer.WriteString("securityJsCode", item.SecurityJsCode);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static MapSettingsState FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return CreateDefault();

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return CreateDefault();

            var state = new MapSettingsState
            {
                SelectedKeyId = ReadString(root, "selectedKeyId")
            };

            if (root.TryGetProperty("keys", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var id = ReadString(el, "id");
                    var name = ReadString(el, "name");
                    var apiKey = ReadString(el, "apiKey");
                    var security = ReadString(el, "securityJsCode");
                    if (string.IsNullOrWhiteSpace(id))
                        id = Guid.NewGuid().ToString("N");

                    state.Keys.Add(new MapApiKeyItem
                    {
                        Id = id,
                        Name = string.IsNullOrWhiteSpace(name) ? "高德 Key" : name,
                        ApiKey = apiKey,
                        SecurityJsCode = security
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

    private static string ReadString(JsonElement obj, string propName)
        => obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";
}
