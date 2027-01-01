using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wayu;

internal static class WebTranslator
{
    static readonly HttpClient Shared = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        UseCookies = false,
        UseProxy = true,
        PooledConnectionLifetime = TimeSpan.FromMinutes(8),
        ConnectTimeout = TimeSpan.FromSeconds(5)
    }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 2 * 1024 * 1024 };

    const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    static readonly object TokenGate = new();
    static string bingKey = "";
    static string bingToken = "";
    static string bingIg = "";
    static string bingIid = "translator.5028";
    static long bingExpiresAt;

    internal static void ResetCache()
    {
        lock (TokenGate)
        {
            bingKey = bingToken = bingIg = "";
            bingIid = "translator.5028";
            bingExpiresAt = 0;
        }
    }

    static string CleanOutput(string text)
    {
        text = Regex.Replace((text ?? "").Trim(), @"\s+", " ");
        if (text.Length >= 2 && ((text[0] == '"' && text[^1] == '"') || (text[0] == '“' && text[^1] == '”')))
            text = text[1..^1].Trim();
        return text;
    }

    public static async Task<string> TranslateAsync(string text, string targetLang, string channel,
        HttpClient? client, CancellationToken ct)
    {
        string input = (text ?? "").Trim();
        if (input.Length == 0) throw new HubException("待翻译文本为空。", reason: "empty");

        var http = client ?? Shared;
        bool googleFirst = string.Equals(channel, "google-auto", StringComparison.OrdinalIgnoreCase);

        string? result = null;
        if (googleFirst)
        {
            result = await TryGoogleAsync(http, input, targetLang, ct).ConfigureAwait(false)
                ?? await TryBingAsync(http, input, targetLang, ct).ConfigureAwait(false)
                ?? await TryMyMemoryAsync(http, input, targetLang, ct).ConfigureAwait(false);
        }
        else
        {
            result = await TryBingAsync(http, input, targetLang, ct).ConfigureAwait(false)
                ?? await TryGoogleAsync(http, input, targetLang, ct).ConfigureAwait(false)
                ?? await TryMyMemoryAsync(http, input, targetLang, ct).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(result))
            throw new HubException("免密钥机翻暂时不可用，请检查网络连接或切换至本地大模型。", reason: "web_unavailable");

        string cleaned = CleanOutput(result);
        if (cleaned.Length is 0 or > 500)
            throw new HubException("翻译结果为空或过长。", reason: cleaned.Length == 0 ? "empty" : "too_long");
        return cleaned;
    }

    static async Task<(string Key, string Token, string Ig, string Iid)?> GetBingAuthAsync(HttpClient http, CancellationToken ct)
    {
        long now = Environment.TickCount64;
        lock (TokenGate)
        {
            if (bingKey.Length > 0 && bingToken.Length > 0 && now < bingExpiresAt)
                return (bingKey, bingToken, bingIg, bingIid);
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://cn.bing.com/translator");
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            string html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            var mParams = Regex.Match(html, @"params_AbusePreventionHelper\s*=\s*\[(\d+)\s*,\s*""([^""]+)""");
            if (!mParams.Success) return null;
            var mIg = Regex.Match(html, @"IG:""([A-Fa-f0-9]+)""");
            var mIid = Regex.Match(html, @"data-iid=""([^""]+)""");

            string key = mParams.Groups[1].Value;
            string token = mParams.Groups[2].Value;
            string ig = mIg.Success ? mIg.Groups[1].Value : "";
            string iid = mIid.Success ? mIid.Groups[1].Value : "translator.5028";

            lock (TokenGate)
            {
                bingKey = key;
                bingToken = token;
                bingIg = ig;
                bingIid = iid;
                bingExpiresAt = Environment.TickCount64 + 8 * 60 * 1000;
            }
            return (key, token, ig, iid);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    static async Task<string?> TryBingAsync(HttpClient http, string text, string targetLang, CancellationToken ct)
    {
        var auth = await GetBingAuthAsync(http, ct).ConfigureAwait(false);
        if (auth == null) return null;

        try
        {
            string to = targetLang switch
            {
                "en" => "en",
                "ja" => "ja",
                _ => "zh-Hans"
            };
            string from = to == "zh-Hans" ? "auto-detect" : "zh-Hans";
            string url = $"https://cn.bing.com/ttranslatev3?isVertical=1&IG={Uri.EscapeDataString(auth.Value.Ig)}&IID={Uri.EscapeDataString(auth.Value.Iid)}";
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["fromLang"] = from,
                    ["text"] = text,
                    ["to"] = to,
                    ["token"] = auth.Value.Token,
                    ["key"] = auth.Value.Key
                })
            };
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Referer", "https://cn.bing.com/translator");
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                ResetCache();
                return null;
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return null;
            var translations = doc.RootElement[0].GetProperty("translations");
            if (translations.ValueKind != JsonValueKind.Array || translations.GetArrayLength() == 0)
                return null;
            return translations[0].GetProperty("text").GetString();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            ResetCache();
            return null;
        }
    }

    static async Task<string?> TryGoogleAsync(HttpClient http, string text, string targetLang, CancellationToken ct)
    {
        try
        {
            string tl = targetLang switch
            {
                "en" => "en",
                "ja" => "ja",
                _ => "zh-CN"
            };
            string sl = tl == "zh-CN" ? "auto" : "zh-CN";
            string url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl={sl}&tl={tl}&dt=t&q={Uri.EscapeDataString(text)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return null;
            var sentences = doc.RootElement[0];
            if (sentences.ValueKind != JsonValueKind.Array) return null;
            var sb = new StringBuilder();
            foreach (var item in sentences.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 0 &&
                    item[0].ValueKind == JsonValueKind.String)
                    sb.Append(item[0].GetString());
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    static async Task<string?> TryMyMemoryAsync(HttpClient http, string text, string targetLang, CancellationToken ct)
    {
        try
        {
            string pair = targetLang switch
            {
                "en" => "zh-CN|en",
                "ja" => "zh-CN|ja",
                _ => "en|zh-CN"
            };
            string url = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(text)}&langpair={Uri.EscapeDataString(pair)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("responseData", out var data) ||
                !data.TryGetProperty("translatedText", out var translated))
                return null;
            return translated.GetString();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }
}
