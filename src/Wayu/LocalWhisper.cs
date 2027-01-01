using System.Buffers.Binary;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using Whisper.net;

namespace Wayu;

internal static class LocalWhisper
{
    const long MinModelBytes = 10L * 1024 * 1024;
    static readonly SemaphoreSlim DownloadLock = new(1, 1);
    static readonly SemaphoreSlim InferenceLock = new(1, 1);
    static readonly HttpClient Downloader = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15)
    }) { Timeout = TimeSpan.FromMinutes(20) };

    static string? loadedPath;
    static WhisperFactory? loadedFactory;

    static readonly string[] MirrorBases =
    [
        "https://hf-mirror.com/ggerganov/whisper.cpp/resolve/main/",
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/"
    ];

    static readonly Regex BracketNoise = new(
        @"\[(?:\s*(?:BLANK_AUDIO|MUSIC|SILENCE|NOISE|INAUDIBLE|LAUGHTER|APPLAUSE|音乐|静音|掌声|笑声|空白音频)[^\]]*)\]|\((?:\s*(?:music|silence|inaudible|laughter|applause|音乐|静音)[^\)]*)\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static string UserModelDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Wayu", "models", "whisper");

    internal static string AppModelDirectory =>
        Path.Combine(AppContext.BaseDirectory, "models", "whisper");

    internal static string ModelFileName(string model)
    {
        string clean = Path.GetFileName((model ?? "").Trim());
        if (clean.Length == 0) clean = "base";
        if (!clean.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
            clean = (clean.StartsWith("ggml-", StringComparison.OrdinalIgnoreCase) ? clean : "ggml-" + clean) + ".bin";
        return clean;
    }

    internal static string? FindExistingModel(string model)
    {
        string fileName = ModelFileName(model);
        foreach (string dir in new[] { AppModelDirectory, UserModelDirectory })
        {
            string path = Path.Combine(dir, fileName);
            if (File.Exists(path) && new FileInfo(path).Length >= MinModelBytes)
                return path;
        }
        return null;
    }

    internal static async Task<string> EnsureModelAsync(string model, HttpClient? client, CancellationToken ct)
    {
        if (FindExistingModel(model) is { } existing) return existing;

        await DownloadLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (FindExistingModel(model) is { } rechecked) return rechecked;
            string fileName = ModelFileName(model);
            string dir = UserModelDirectory;
            Directory.CreateDirectory(dir);
            string target = Path.Combine(dir, fileName);
            string part = target + ".part";
            var http = client ?? Downloader;
            Exception? lastError = null;

            foreach (string baseUrl in MirrorBases)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var response = await http.GetAsync(baseUrl + Uri.EscapeDataString(fileName),
                        HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        lastError = new HubException($"模型下载失败（{(int)response.StatusCode}）。");
                        continue;
                    }
                    await using (var remote = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var local = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        await remote.CopyToAsync(local, ct).ConfigureAwait(false);
                    }
                    if (new FileInfo(part).Length < MinModelBytes)
                    {
                        File.Delete(part);
                        lastError = new HubException("下载的离线语音模型文件不完整。");
                        continue;
                    }
                    File.Move(part, target, overwrite: true);
                    return target;
                }
                catch (OperationCanceledException)
                {
                    TryDelete(part);
                    throw;
                }
                catch (Exception ex)
                {
                    TryDelete(part);
                    lastError = ex;
                }
            }

            throw new HubException($"无法自动下载离线语音模型 {fileName}，请检查网络，或手动下载后放入：{dir}（{lastError?.Message}）");
        }
        finally
        {
            DownloadLock.Release();
        }
    }

    internal static float[] DecodePcm16Wav(byte[] wav)
    {
        if (wav == null || wav.Length < 44) return [];
        if (wav[0] != 'R' || wav[1] != 'I' || wav[2] != 'F' || wav[3] != 'F' ||
            wav[8] != 'W' || wav[9] != 'A' || wav[10] != 'V' || wav[11] != 'E')
            return [];

        int offset = 12;
        int dataOffset = -1;
        int dataLength = 0;
        while (offset + 8 <= wav.Length)
        {
            uint chunkId = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(offset, 4));
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(offset + 4, 4));
            offset += 8;
            if (chunkSize < 0) break;
            if (chunkId == 0x61746164) // "data"
            {
                dataOffset = offset;
                dataLength = Math.Min(chunkSize, wav.Length - offset);
                break;
            }
            offset += chunkSize + (chunkSize & 1);
        }
        if (dataOffset < 0 || dataLength < 2) return [];

        int sampleCount = dataLength / 2;
        var samples = new float[sampleCount];
        var span = wav.AsSpan(dataOffset, sampleCount * 2);
        for (int i = 0; i < sampleCount; i++)
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(i * 2, 2)) / 32768f;
        return samples;
    }

    internal static string CleanTranscript(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string text = BracketNoise.Replace(raw, " ");
        text = Regex.Replace(text, @"\s+", " ").Trim();
        if (text.Length == 0 || text.All(c => char.IsPunctuation(c) || char.IsWhiteSpace(c))) return "";
        return text;
    }

    public static async Task<string> RecognizeAsync(byte[] wav, string model, HttpClient? client, CancellationToken ct)
    {
        float[] samples = DecodePcm16Wav(wav);
        if (samples.Length < 800) return "";

        string modelPath = await EnsureModelAsync(model, client, ct).ConfigureAwait(false);
        await InferenceLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (loadedFactory == null || !string.Equals(loadedPath, modelPath, StringComparison.OrdinalIgnoreCase))
            {
                loadedFactory?.Dispose();
                loadedFactory = WhisperFactory.FromPath(modelPath);
                loadedPath = modelPath;
            }

            int threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
            using var processor = loadedFactory.CreateBuilder()
                .WithLanguage("auto")
                .WithThreads(threads)
                .WithNoContext()
                .Build();

            var sb = new StringBuilder();
            await foreach (var segment in processor.ProcessAsync(samples, ct).ConfigureAwait(false))
            {
                if (!string.IsNullOrWhiteSpace(segment.Text))
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(segment.Text.Trim());
                }
            }
            return CleanTranscript(sb.ToString());
        }
        catch (OperationCanceledException) { throw; }
        catch (HubException) { throw; }
        catch (Exception ex)
        {
            throw new HubException($"本地离线语音识别失败：{ex.Message}");
        }
        finally
        {
            InferenceLock.Release();
        }
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
