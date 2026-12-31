using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wayu;

internal static partial class WebTranslator
{
    const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

    static readonly TimeSpan BingTokenTtl = TimeSpan.FromMinutes(10);
    static readonly HttpClient WebHttp = CreateWebHttp();
    static readonly SemaphoreSlim BingLock = new(1, 1);
    static BingAuth? cachedBing;

    sealed record BingAuth(string Key, string Token, string Ig, string Iid, long Timestamp);

    [GeneratedRegex(@"params_AbusePreventionHelper\s*=\s*\[\s*(\d+)\s*,\s*""([^""]+)""")]
    private static partial Regex BingAbuseRegex();

    [GeneratedRegex(@"IG:""([^""]+)""")]
    private static partial Regex BingIgRegex();

    [GeneratedRegex(@"data-iid=""([^""]+)""")]
    private static partial Regex BingIidRegex();

    static HttpClient CreateWebHttp()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(8),
            ConnectTimeout = TimeSpan.FromSeconds(4)
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(12),
            MaxResponseContentBufferSize = 2 * 1024 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8");
        return client;
    }

    internal static void ResetCache() => cachedBing = null;

    public static async Task<string> TranslateAsync(string text, bool toEnglish, string model = "bing-auto",
        HttpClient? customClient = null, CancellationToken ct = default)
    {
        string trimmed = text.Trim().Trim('"', '“', '”');
        if (trimmed.Length == 0) throw new HubException("翻译结果为空或过长。");

        string sendText = toEnglish ? trimmed : Lexicon.ExpandAbbreviations(trimmed);
        string[] order = BackendOrder(model);
        var transport = customClient ?? WebHttp;

        foreach (string backend in order)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string raw = backend switch
                {
                    "bing" => await ViaBingAsync(transport, sendText, toEnglish, ct).ConfigureAwait(false),
                    "google" => await ViaGoogleAsync(transport, sendText, toEnglish, ct).ConfigureAwait(false),
                    "mymemory" => await ViaMyMemoryAsync(transport, sendText, toEnglish, ct).ConfigureAwait(false),
                    _ => ""
                };
                string result = Postprocess(raw, trimmed, toEnglish);
                if (result.Length > 0) return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Try the next free translation backend in the fallback chain.
            }
        }

        throw new HubException("免密钥翻译通道暂不可用，请检查网络或切换本地/云端模型。");
    }

    static string[] BackendOrder(string? model)
    {
        string m = (model ?? "").Trim().ToLowerInvariant();
        return m switch
        {
            "google" => ["google"],
            "bing" => ["bing"],
            "mymemory" => ["mymemory"],
            _ when m.StartsWith("google", StringComparison.Ordinal) => ["google", "bing", "mymemory"],
            _ => ["bing", "google", "mymemory"]
        };
    }

    static string Postprocess(string output, string sourceText, bool toEnglish)
    {
        string cleaned = Regex.Replace(output.Trim().Trim('"', '“', '”'), @"\s+", " ");
        if (cleaned.Length is 0 or > 500) return "";

        if (toEnglish)
        {
            cleaned = Regex.Replace(cleaned, @"\btake a (?:big )?dump\b", "use my ult", RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"\bbig dump\b", "ult", RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"\bcover me a bit\b", "cover me", RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"\bmiddle road\b", "mid", RegexOptions.IgnoreCase);
            if (cleaned.StartsWith('/') || cleaned.Any(char.IsControl) ||
                Language.Classify(cleaned, Source.Voice) != ActionKind.Translate)
                return "";
            return cleaned;
        }

        return Lexicon.AnnotateGlossary(sourceText, cleaned);
    }

    static async Task<BingAuth> GetBingAuthAsync(HttpClient client, CancellationToken ct)
    {
        long now = Environment.TickCount64;
        if (cachedBing is { } current && now - current.Timestamp < (long)BingTokenTtl.TotalMilliseconds)
            return current;

        await BingLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = Environment.TickCount64;
            if (cachedBing is { } fresh && now - fresh.Timestamp < (long)BingTokenTtl.TotalMilliseconds)
                return fresh;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://cn.bing.com/translator");
            req.Headers.Referrer = new Uri("https://cn.bing.com/");
            using var resp = await client.SendAsync(req, timeout.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            string html = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

            var abuse = BingAbuseRegex().Match(html);
            var ig = BingIgRegex().Match(html);
            if (!abuse.Success || !ig.Success)
                throw new InvalidOperationException("Bing token parse failed.");
            var iid = BingIidRegex().Match(html);

            return cachedBing = new BingAuth(
                abuse.Groups[1].Value,
                abuse.Groups[2].Value,
                ig.Groups[1].Value,
                iid.Success ? iid.Groups[1].Value : "translator.5028",
                Environment.TickCount64);
        }
        finally
        {
            BingLock.Release();
        }
    }

    static async Task<string> ViaBingAsync(HttpClient client, string text, bool toEnglish, CancellationToken ct)
    {
        var auth = await GetBingAuthAsync(client, ct).ConfigureAwait(false);
        string url = $"https://cn.bing.com/ttranslatev3?isVertical=1&IG={Uri.EscapeDataString(auth.Ig)}&IID={Uri.EscapeDataString(auth.Iid)}";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["fromLang"] = "auto-detect",
                ["to"] = toEnglish ? "en" : "zh-Hans",
                ["text"] = text,
                ["token"] = auth.Token,
                ["key"] = auth.Key
            })
        };
        req.Headers.Referrer = new Uri("https://cn.bing.com/translator");

        using var resp = await client.SendAsync(req, timeout.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            cachedBing = null;
            throw new HttpRequestException($"Bing HTTP {(int)resp.StatusCode}");
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("statusCode", out var code) &&
            code.ValueKind == JsonValueKind.Number && code.GetInt32() != 0)
        {
            cachedBing = null;
            throw new InvalidOperationException("Bing token expired.");
        }

        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0) return "";
        var translations = root[0].GetProperty("translations");
        if (translations.ValueKind != JsonValueKind.Array || translations.GetArrayLength() == 0) return "";
        return translations[0].GetProperty("text").GetString() ?? "";
    }

    static async Task<string> ViaGoogleAsync(HttpClient client, string text, bool toEnglish, CancellationToken ct)
    {
        string sl = toEnglish ? "zh-CN" : "en";
        string tl = toEnglish ? "en" : "zh-CN";
        string url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl={sl}&tl={tl}&dt=t&q={Uri.EscapeDataString(text)}";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3.5));
        using var resp = await client.GetAsync(url, timeout.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0 || root[0].ValueKind != JsonValueKind.Array)
            return "";

        var sb = new System.Text.StringBuilder();
        foreach (var seg in root[0].EnumerateArray())
        {
            if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0 && seg[0].ValueKind == JsonValueKind.String)
                sb.Append(seg[0].GetString());
        }
        return sb.ToString();
    }

    static async Task<string> ViaMyMemoryAsync(HttpClient client, string text, bool toEnglish, CancellationToken ct)
    {
        string clipped = text.Length > 480 ? text[..480] : text;
        string pair = toEnglish ? "zh-CN|en" : "en|zh-CN";
        string url = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(clipped)}&langpair={Uri.EscapeDataString(pair)}";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var resp = await client.GetAsync(url, timeout.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
        if (!doc.RootElement.TryGetProperty("responseData", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("translatedText", out var translated) || translated.ValueKind != JsonValueKind.String)
            return "";

        string outText = translated.GetString() ?? "";
        if (outText.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase) ||
            outText.Contains("QUOTA", StringComparison.OrdinalIgnoreCase))
            return "";
        return outText;
    }
}
