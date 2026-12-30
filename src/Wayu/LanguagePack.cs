using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wayu;

internal sealed record CalloutSlotData(
    string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Min = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Max = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NumberMode = null);

internal sealed record CalloutData(
    Dictionary<string, CalloutSlotData> Slots,
    string[][] Rules);

// The executable pins its author's public key. Only data is carried by an update.
// A session owns one snapshot even when Wayu.lang changes underneath it.
internal sealed record LanguageData(int Schema, int Revision, int Feishu, string[] Contexts,
    string[] Prompts, string[][] Rows, Dictionary<string, int>[]? Vocabularies = null,
    string[][]? Phrases = null, CalloutData? Callouts = null,
    Dictionary<string, string>? PhoneticAliases = null);

internal readonly record struct LanguageSnapshot(LanguagePack Pack, string State)
{
    internal int Revision => Pack.Data.Revision;
    internal bool External => State == "updated";
}

internal sealed class LanguagePack
{
    internal const int MaxSpeechWords = 2000;
    internal const int MaxDecodedBytes = 16 * 1024 * 1024;
    internal const int MaxCalloutsJsonBytes = 1024 * 1024;
    internal LanguageData Data { get; }
    // Two packs can share a revision yet differ in prompts or terminology.
    string? contentId;
    internal string ContentId => contentId ??= Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Data)));
    readonly Lazy<PhoneticMatcher> hongKongPhonetics;
    internal PhoneticMatcher HongKongPhonetics => hongKongPhonetics.Value;
    internal bool IsHongKongPhoneticsCreated => hongKongPhonetics.IsValueCreated;
    internal TermBook HongKong { get; }
    internal PhraseBook Phrases { get; }
    internal CalloutBook Callouts { get; }
    internal TermBook Japan { get; }
    internal string[] MixedTeamVoice { get; }
    internal IReadOnlyDictionary<string, int>? MixedTeamWeights { get; }
    internal string[] Chinese { get; }
    internal string[] HongKongVoice { get; }
    internal string[] JapanVoice { get; }

    internal LanguagePack(LanguageData data)
    {
        if (data is not { Schema: 1, Revision: > 0, Feishu: > 0, Contexts.Length: 3, Prompts.Length: 4, Rows.Length: > 0 } ||
            data.Contexts.Concat(data.Prompts).Any(s => string.IsNullOrWhiteSpace(s) || s.Any(char.IsControl)) ||
            data.Contexts.Any(s => s.EnumerateRunes().Count() > 400) ||
            data.Prompts.Any(s => !s.All(char.IsAscii)) ||
            data.Rows.Any(row => row is not { Length: 7 } || row.Any(s => s == null || s.Any(char.IsControl))
                || string.IsNullOrWhiteSpace(row[0]) || string.IsNullOrWhiteSpace(row[1])))
            throw new InvalidDataException();

        Data = data;
        // Signed lists follow the same order as Contexts. Legacy packs and source
        // builds derive neutral hints from the glossary without per-term overrides.
        if (data.Vocabularies is { } lists && (lists.Length != 3 || lists.Any(list =>
            list == null || list.Values.Any(weight => weight <= 0)))) throw new InvalidDataException();
        if (data.PhoneticAliases is { } aliases)
            ValidatePhoneticAliases(aliases);
        HongKongVoice = Words(0, 3, 1);
        JapanVoice = Words(1, 5, 3, 1);
        Chinese = Words(2, 1);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var mixed = new List<string>();
        Dictionary<string, int>? weights = data.Vocabularies == null ? null : new(StringComparer.Ordinal);
        foreach (int group in new[] { 1, 2 })
        foreach (string word in group == 1 ? JapanVoice : Chinese)
        {
            if (mixed.Count == MaxSpeechWords) break;
            if (!seen.Add(TermBook.Normalize(word))) continue;
            mixed.Add(word);
            weights?.Add(word, data.Vocabularies![group][word]);
        }
        MixedTeamVoice = mixed.ToArray();
        MixedTeamWeights = weights;
        HongKong = new(data.Rows, false);
        hongKongPhonetics = new(() => PhoneticMatcher.Compile(HongKong, Data.Vocabularies != null ? HongKongVoice : null, Data.PhoneticAliases),
            LazyThreadSafetyMode.ExecutionAndPublication);
        Japan = new(data.Rows, true);
        Phrases = PhraseBook.Compile(data.Phrases, Japan, data.Prompts, data.Rows, HongKong);
        Callouts = CalloutBook.Compile(data.Callouts, data.Rows, Japan, data.Prompts);

        string[] Words(int index, params int[] columns)
        {
            var words = data.Vocabularies?[index].Keys.ToArray() ??
                columns.SelectMany(c => data.Rows.SelectMany(row => TermBook.Names(row, c)))
                    .DistinctBy(TermBook.Normalize).ToArray();
            // These limits belong to the Qwen Audio vocabulary API, not the source dictionary.
            if (words.Length is 0 or > MaxSpeechWords ||
                words.Any(w => string.IsNullOrWhiteSpace(w) || w.Any(char.IsControl) ||
                    (w.All(char.IsAscii) ? w.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 7
                                         : w.EnumerateRunes().Count() > 15)) ||
                words.DistinctBy(TermBook.Normalize).Count() != words.Length)
                throw new InvalidDataException();
            return words;
        }
    }

    // P-256 SPKI followed by the fixed-width signature and the signed gzip payload.
    const int KeyBytes = 91, Header = KeyBytes + 64;
    // A checkout builds with the published vocabulary and basic task instructions.
    // Release builds supply the signed snapshot instead. Both trust the same update key.
    internal static LanguagePack ReadSourceDefaults(Stream vocabulary)
    {
        using var reader = new StreamReader(vocabulary);
        if (reader.ReadLine() != "分类\t中文标准名\t中文别名\t英文标准名\t英文别名\t日文标准名\t日文别名")
            throw new InvalidDataException();
        var rows = new List<string[]>();
        while (reader.ReadLine() is { } line) rows.Add(line.Split('\t'));
        static string Incoming(string from) =>
            $"Translate the full VALORANT {from} message into concise, natural Simplified Chinese. Always use matching suggested terms verbatim. Keep subjects, numbers, negation, and damage vs HP. Output only the translation.";
        static string Outgoing(string to) =>
            $"Translate Chinese VALORANT comms into brief, {to} (use short callout phrases when natural, without dropping who/whom or changing meaning). Always use matching suggested terms verbatim. Keep numbers, negation, and damage vs HP. Output only the translation.";
        return new(new LanguageData(1, LanguageBaseline.Revision, LanguageBaseline.Feishu,
            ["Transcribe Chinese and English team chat.", "Transcribe Chinese, Japanese and English team chat.", "Transcribe the Chinese player."],
            [Incoming("EN/ZH"), Incoming("JP/EN"), Outgoing("natural in-game English"), Outgoing("casual in-game Japanese")],
            rows.ToArray()));
    }

    static readonly Lazy<(byte[] Key, LanguagePack Pack)> BuiltIn = new(() =>
    {
        var assembly = typeof(LanguagePack).Assembly;
        var key = Convert.FromBase64String(
            "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEqiW+hJ+Fb597dHMO4ZVOReKgq2DFO4v4x5pZjH20Bhvwgct68+7XImBVqzZFXj47k//no4oAu1iaIiKIxIRpSg==");
        using var stream = assembly.GetManifestResourceStream("Wayu.Language");
        if (stream == null)
        {
            using var vocabulary = assembly.GetManifestResourceStream("Wayu.Glossary") ?? throw new InvalidDataException();
            return (key, ReadSourceDefaults(vocabulary));
        }
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return (key, Decode(bytes.ToArray(), key));
    });
    internal static LanguagePack Default => BuiltIn.Value.Pack;
    internal const int MaxUpdateBytes = 16 * 1024 * 1024;
    internal static string LocalPath => Path.Combine(AppContext.BaseDirectory, "Wayu.lang");
    internal static LanguageSnapshot ReadLocal(string? path = null)
    {
        var (pack, state) = Load(path ?? LocalPath);
        return new(pack, state);
    }
    internal static LanguagePack VerifyUpdate(byte[] raw) => Decode(raw, BuiltIn.Value.Key);
    internal static LanguageData ReadData(Stream stream)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[16384];
        int total = 0;
        while (true)
        {
            int read = stream.Read(chunk, 0, Math.Min(chunk.Length, MaxDecodedBytes - total + 1));
            if (read == 0) break;
            total += read;
            if (total > MaxDecodedBytes) throw new InvalidDataException();
            buffer.Write(chunk, 0, read);
        }
        var opts = new JsonDocumentOptions
        {
            AllowDuplicateProperties = false,
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false
        };
        using var doc = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), opts);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, "Callouts", StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Name != "Callouts") throw new InvalidDataException();
                if (prop.Value.ValueKind != JsonValueKind.Null)
                    CalloutBook.ValidateJsonElement(prop.Value);
            }
            else if (string.Equals(prop.Name, "PhoneticAliases", StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Name != "PhoneticAliases") throw new InvalidDataException();
                if (prop.Value.ValueKind != JsonValueKind.Null)
                    ValidatePhoneticAliasesJson(prop.Value);
            }
        }
        return root.Deserialize<LanguageData>() ?? throw new InvalidDataException();
    }

    internal const int MaxPhoneticAliases = 512;

    static void ValidatePhoneticAliasesJson(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        int count = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
        {
            if (++count > MaxPhoneticAliases || prop.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException();
            string key = prop.Name, target = prop.Value.GetString() ?? "";
            if (!seen.Add(TermBook.Normalize(key))) throw new InvalidDataException();
            ValidatePhoneticAliasEntry(key, target);
        }
    }

    static void ValidatePhoneticAliases(Dictionary<string, string> aliases)
    {
        if (aliases.Count > MaxPhoneticAliases) throw new InvalidDataException();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, target) in aliases)
        {
            if (key == null || target == null || !seen.Add(TermBook.Normalize(key)))
                throw new InvalidDataException();
            ValidatePhoneticAliasEntry(key, target);
        }
    }

    static void ValidatePhoneticAliasEntry(string key, string target)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(target) ||
            key != key.Trim() || target != target.Trim() ||
            PhraseBook.HasForbiddenText(key) || PhraseBook.HasForbiddenText(target) ||
            !PhoneticMatcher.ValidAliasSource(TermBook.Normalize(key)) ||
            TermBook.Normalize(target).Length is 0 or > 33)
            throw new InvalidDataException();
    }

    internal static LanguagePack Decode(byte[] raw, byte[] trustedKey)
    {
        if (raw.Length <= Header || !raw.AsSpan(0, KeyBytes).SequenceEqual(trustedKey))
            throw new InvalidDataException();
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(trustedKey, out _);
        if (!key.VerifyData(raw.AsSpan(Header), raw.AsSpan(KeyBytes, 64), HashAlgorithmName.SHA256))
            throw new CryptographicException();
        using var gzip = new GZipStream(new MemoryStream(raw, Header, raw.Length - Header), CompressionMode.Decompress);
        return new(ReadData(gzip));
    }

    internal static (LanguagePack Pack, string State) Load(string path)
        => Load(path, Default, BuiltIn.Value.Key);

    static readonly Lock cacheGate = new();
    static readonly List<(string Content, string Key, LanguagePack Pack)> verified = [];

    internal static (LanguagePack Pack, string State) Load(string path, LanguagePack baseline, byte[] trustedKey)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            // Bound untrusted input before allocating. This is a transport guard, not a term limit.
            if (file.Length > MaxUpdateBytes) return (baseline, "oversize");
            byte[] raw = new byte[file.Length];
            file.ReadExactly(raw);
            var content = Convert.ToHexString(SHA256.HashData(raw));
            var key = Convert.ToHexString(SHA256.HashData(trustedKey));
            LanguagePack? pack = null;
            lock (cacheGate)
            {
                int found = verified.FindIndex(item => item.Content == content && item.Key == key);
                if (found >= 0)
                {
                    var hit = verified[found];
                    if (found != verified.Count - 1)
                    {
                        verified.RemoveAt(found);
                        verified.Add(hit);
                    }
                    pack = hit.Pack;
                }
            }
            if (pack == null)
            {
                var decoded = Decode(raw, trustedKey);
                lock (cacheGate)
                {
                    int found = verified.FindIndex(item => item.Content == content && item.Key == key);
                    if (found >= 0) pack = verified[found].Pack;
                    else
                    {
                        if (verified.Count >= 8) verified.RemoveAt(0);
                        verified.Add((content, key, decoded));
                        pack = decoded;
                    }
                }
            }
            return pack.Data.Revision > baseline.Data.Revision ? (pack, "updated") : (baseline, "older");
        }
        catch (FileNotFoundException) { return (baseline, "builtin"); }
        catch (DirectoryNotFoundException) { return (baseline, "builtin"); }
        catch (CryptographicException) { return (baseline, "signature"); }
        catch (Exception e) when (e is InvalidDataException or JsonException or ArgumentException)
        { return (baseline, "invalid"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return (baseline, "unreadable"); }
    }
}
