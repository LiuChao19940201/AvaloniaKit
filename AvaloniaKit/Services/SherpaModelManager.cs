using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaKit.Services;

/// <summary>
/// 开源语音识别引擎 sherpa-onnx 的中文离线模型管理器（Paraformer-zh-small，~78MB）。
/// 优先使用国内镜像 hf-mirror.com，失败自动回退 huggingface.co；下载带原子落盘与进度回调。
/// </summary>
public static class SherpaModelManager
{
    public const string ModelFolderName = "paraformer-zh-small-2024-03-09";
    public const string ModelFileName = "model.int8.onnx";
    public const string TokensFileName = "tokens.txt";

    private const long MinModelBytes = 50_000_000;
    private const long MinTokensBytes = 10_000;

    private static readonly string[] MirrorBaseUrls =
    [
        "https://hf-mirror.com/csukuangfj/sherpa-onnx-paraformer-zh-small-2024-03-09/resolve/main",
        "https://huggingface.co/csukuangfj/sherpa-onnx-paraformer-zh-small-2024-03-09/resolve/main",
    ];

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(10)
    };

    private static readonly SemaphoreSlim Gate = new(1, 1);

    static SherpaModelManager()
    {
        Http.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "AvaloniaKit/1.0 (+https://github.com/k2-fsa/sherpa-onnx)");
    }

    public static (string ModelPath, string TokensPath) GetModelPaths(string rootDirectory)
    {
        var dir = Path.Combine(rootDirectory, "sherpa-models", ModelFolderName);
        return (Path.Combine(dir, ModelFileName), Path.Combine(dir, TokensFileName));
    }

    public static bool IsModelReady(string rootDirectory)
    {
        var (modelPath, tokensPath) = GetModelPaths(rootDirectory);
        return IsFileValid(modelPath, MinModelBytes) && IsFileValid(tokensPath, MinTokensBytes);
    }

    public static Task<(string ModelPath, string TokensPath)> EnsureParaformerModelAsync(
        string rootDirectory,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        if (IsModelReady(rootDirectory))
            return Task.FromResult(GetModelPaths(rootDirectory));

        return OperatingSystem.IsBrowser()
            ? EnsureCoreAsync(rootDirectory, onProgress, ct)
            : Task.Run(() => EnsureCoreAsync(rootDirectory, onProgress, ct), ct);
    }

    private static async Task<(string ModelPath, string TokensPath)> EnsureCoreAsync(
        string rootDirectory,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        if (IsModelReady(rootDirectory))
            return GetModelPaths(rootDirectory);

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsModelReady(rootDirectory))
                return GetModelPaths(rootDirectory);

            var (modelPath, tokensPath) = GetModelPaths(rootDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(modelPath)!);

            if (!IsFileValid(tokensPath, MinTokensBytes))
            {
                onProgress?.Invoke("正在下载离线中文词表…");
                await DownloadWithMirrorsAsync(TokensFileName, tokensPath, MinTokensBytes, null, ct).ConfigureAwait(false);
            }

            if (!IsFileValid(modelPath, MinModelBytes))
            {
                var lastPct = -1;
                await DownloadWithMirrorsAsync(
                    ModelFileName,
                    modelPath,
                    MinModelBytes,
                    (read, total) =>
                    {
                        if (total > 0)
                        {
                            var pct = (int)(read * 100 / total);
                            if (pct != lastPct && (pct % 5 == 0 || pct == 100))
                            {
                                lastPct = pct;
                                var mbRead = read / (1024.0 * 1024.0);
                                var mbTotal = total / (1024.0 * 1024.0);
                                onProgress?.Invoke($"正在下载离线中文语音模型 {pct}% ({mbRead:F1}/{mbTotal:F0}MB)…");
                            }
                        }
                        else if (read > 0 && read / (5 * 1024 * 1024) != lastPct)
                        {
                            lastPct = (int)(read / (5 * 1024 * 1024));
                            onProgress?.Invoke($"正在下载离线中文语音模型 ({read / (1024.0 * 1024.0):F1}MB)…");
                        }
                    },
                    ct).ConfigureAwait(false);
            }

            return (modelPath, tokensPath);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task DownloadWithMirrorsAsync(
        string fileName,
        string targetPath,
        long minBytes,
        Action<long, long>? onBytesProgress,
        CancellationToken ct)
    {
        Exception? lastErr = null;
        foreach (var baseUrl in MirrorBaseUrls)
        {
            var url = $"{baseUrl}/{fileName}";
            var tmpPath = targetPath + ".tmp";
            try
            {
                using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();

                var totalBytes = resp.Content.Headers.ContentLength ?? -1;
                await using (var src = await resp.Content.ReadAsStreamAsync(ct))
                await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                {
                    var buf = new byte[65536];
                    long readTotal = 0;
                    while (true)
                    {
                        var n = await src.ReadAsync(buf, ct);
                        if (n <= 0) break;
                        await dst.WriteAsync(buf.AsMemory(0, n), ct);
                        readTotal += n;
                        onBytesProgress?.Invoke(readTotal, totalBytes);
                    }
                    await dst.FlushAsync(ct);
                }

                if (!IsFileValid(tmpPath, minBytes))
                    throw new InvalidDataException($"下载文件不完整：{fileName}");

                File.Move(tmpPath, targetPath, overwrite: true);
                return;
            }
            catch (OperationCanceledException)
            {
                TryDelete(tmpPath);
                throw;
            }
            catch (Exception ex)
            {
                TryDelete(tmpPath);
                lastErr = ex;
            }
        }

        throw new InvalidOperationException($"语音模型 {fileName} 下载失败：{lastErr?.Message}", lastErr);
    }

    private static bool IsFileValid(string path, long minBytes)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists && fi.Length >= minBytes;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
