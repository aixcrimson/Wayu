using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Collections.Frozen;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;

namespace Wayu;

internal readonly record struct SpeechSynthesisOptions(string VoiceId, int SpeedPercent, bool Japan = false);
internal readonly record struct SynthesizedAudio(float[] Samples, int SampleRate)
{
    internal int DurationMs => IsEmpty ? 0 : (int)((long)Samples.Length * 1000 / SampleRate);
    internal bool IsEmpty => Samples == null || Samples.Length == 0 || SampleRate <= 0;
}

internal interface ISpeechSynthesizer : IDisposable
{
    bool IsCloud { get; }
    ValueTask<SynthesizedAudio> SynthesizeAsync(string normalizedText, SpeechSynthesisOptions options, CancellationToken ct);
}

internal static class KittenTextCleaner
{
    // 严格逐字节对齐 KittenML/KittenTTS kittenml/kittentts_legacy/onnx_model.py（共 178 字符，含末尾两个 U+0022 占位）
    const string Pad = "$";
    const string Punctuation = ";:,.!?\u00A1\u00BF\u2014\u2026\"\u00AB\u00BB\"\" ";
    const string Letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    const string LettersIpa =
        "\u0251\u0250\u0252\u00E6\u0253\u0299\u03B2\u0254\u0255\u00E7\u0257\u0256\u00F0\u02A4\u0259\u0258" +
        "\u025A\u025B\u025C\u025D\u025E\u025F\u0284\u0261\u0260\u0262\u029B\u0266\u0267\u0127\u0265\u029C" +
        "\u0268\u026A\u029D\u026D\u026C\u026B\u026E\u029F\u0271\u026F\u0270\u014B\u0273\u0272\u0274\u00F8" +
        "\u0275\u0278\u03B8\u0153\u0276\u0298\u0279\u027A\u027E\u027B\u0280\u0281\u027D\u0282\u0283\u0288" +
        "\u02A7\u0289\u028A\u028B\u2C71\u028C\u0263\u0264\u028D\u03C7\u028E\u028F\u0291\u0290\u0292\u0294" +
        "\u02A1\u0295\u02A2\u01C0\u01C1\u01C2\u01C3\u02C8\u02CC\u02D0\u02D1\u02BC\u02B4\u02B0\u02B1\u02B2" +
        "\u02B7\u02E0\u02E4\u02DE\u2193\u2191\u2192\u2197\u2198'\u0329'\u1D7B";

    internal static int SymbolCount => (Pad + Punctuation + Letters + LettersIpa).Length;
    static readonly FrozenDictionary<char, long> Vocab = BuildVocab();

    static FrozenDictionary<char, long> BuildVocab()
    {
        string symbols = Pad + Punctuation + Letters + LettersIpa; // 长度恒为 178
        var dict = new Dictionary<char, long>(symbols.Length);
        for (int i = 0; i < symbols.Length; i++) dict[symbols[i]] = i;
        return dict.ToFrozenDictionary();
    }

    internal static long[] Encode(string phonemes, int maxPhonemes = 380)
    {
        // KittenTTS 官方格式：[0, ...tokens, 10, 0]
        var ids = new List<long>(Math.Min(phonemes.Length, maxPhonemes) + 3) { 0 };
        foreach (char c in phonemes)
        {
            if (ids.Count - 1 >= maxPhonemes) break;
            if (Vocab.TryGetValue(c, out long id)) ids.Add(id);
        }
        ids.Add(10);
        ids.Add(0);
        return ids.ToArray();
    }
}

internal sealed partial class CmuDictPhonemizer
{
    readonly Dictionary<string, string> words = new(140000, StringComparer.OrdinalIgnoreCase);
    static readonly string[] Letters = "ˈeɪ ˈbiː ˈsiː ˈdiː ˈiː ˈɛf ˈʤiː ˈeɪʧ ˈaɪ ˈʤeɪ ˈkeɪ ˈɛl ˈɛm ˈɛn ˈoʊ ˈpiː ˈkjuː ˈɑɹ ˈɛs ˈtiː ˈjuː ˈviː ˈdʌbəljuː ˈɛks ˈwaɪ ˈziː".Split();
    static readonly string[] Units = "zero one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen seventeen eighteen nineteen".Split();
    static readonly string[] Tens = "zero ten twenty thirty forty fifty sixty seventy eighty ninety".Split();

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,(long Size,DateTime Stamp,Lazy<CmuDictPhonemizer> Value)> dictionaries=new(StringComparer.OrdinalIgnoreCase);
    internal static CmuDictPhonemizer Shared(string path)
    {
        var file=new FileInfo(path);
        var size=file.Length;
        var stamp=file.LastWriteTimeUtc;
        var next=(size,stamp,new Lazy<CmuDictPhonemizer>(()=>new(file.FullName)));
        var entry=dictionaries.AddOrUpdate(file.FullName,next,(_,old)=>
            old.Size==size&&old.Stamp==stamp?old:next);
        try{return entry.Value.Value;}
        catch{dictionaries.TryRemove(new(file.FullName,entry));throw;}
    }

    internal CmuDictPhonemizer(string path)
    {
        foreach (string line in File.ReadLines(path))
        {
            int split = line.IndexOf(' ');
            if (split <= 0 || line[0] == ';' || line[split - 1] == ')') continue;
            int hash = line.IndexOf('#', split);
            words.TryAdd(line[..split], line[(split + 1)..(hash < 0 ? line.Length : hash)]);
        }
    }

    internal static string ConvertPhones(string phones)
    {
        var result = new StringBuilder();
        foreach (string p in phones.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (p[^1] == '1') result.Append('ˈ');
            if (p[^1] == '2') result.Append('ˌ');
            result.Append(p.TrimEnd('0', '1', '2') switch
            {
                "AA" => "ɑ", "AE" => "æ", "AH" => p == "AH0" ? "ə" : "ʌ", "AO" => "ɔ",
                "AW" => "aʊ", "AY" => "aɪ", "EH" => "ɛ", "ER" => p == "ER0" ? "ɚ" : "ɝ",
                "EY" => "eɪ", "IH" => "ɪ", "IY" => "iː", "OW" => "oʊ", "OY" => "ɔɪ", "UH" => "ʊ", "UW" => "uː",
                "CH" => "ʧ", "DH" => "ð", "G" => "ɡ", "HH" => "h", "JH" => "ʤ", "NG" => "ŋ",
                "R" => "ɹ", "SH" => "ʃ", "TH" => "θ", "Y" => "j", "ZH" => "ʒ",
                _ => p.ToLowerInvariant()
            });
        }
        return result.ToString();
    }

    static string Number(int n)
    {
        if (n < 20) return Units[n];
        int divisor = n < 100 ? 10 : n < 1000 ? 100 : 1000;
        string head = divisor == 10 ? Tens[n / 10] : Units[n / divisor] + (divisor == 100 ? " hundred" : " thousand");
        return n % divisor == 0 ? head : head + " " + Number(n % divisor);
    }

    internal static string ExpandNumber(string value)
    {
        var parts = value.Split('.');
        string Digits(string digits) => string.Join(' ', digits.Select(d => Units[d - '0']));
        string whole = parts[0].Length > 4 ? Digits(parts[0]) : Number(int.Parse(parts[0]));
        return parts.Length == 1 ? whole : whole + " point " + Digits(parts[1]);
    }

    string Word(string word)
    {
        if (words.TryGetValue(word, out var phones)) return ConvertPhones(phones);
        foreach (var (suffix, sound) in new[] { ("ing", "ɪŋ"), ("ed", "d"), ("s", "s") })
            if (word.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
                words.TryGetValue(word[..^suffix.Length], out var stem)) return ConvertPhones(stem) + sound;
        return AsciiGraphemeFallback.ToIpa(word);
    }

    [GeneratedRegex(@"[A-Za-z]+(?:'[A-Za-z]+)*|[0-9]+(?:\.[0-9]+)?|[,.!?;:]")]
    private static partial Regex Tokens();

    internal string Phonemize(string text)
    {
        var tokens = Tokens().Matches(text);
        List<string> sounds = [];
        for (int i = 0; i < tokens.Count; ++i)
        {
            string word = tokens[i].Value;
            if (char.IsAsciiDigit(word[0])) sounds.AddRange(ExpandNumber(word).Split().Select(Word));
            else if (word == "A" && i == 0 && tokens.Count > 1 && char.IsAsciiLetterLower(tokens[1].Value[0])) sounds.Add("ə");
            else if (word.Length == 1 && char.IsAsciiLetterUpper(word[0])) sounds.Add(Letters[word[0] - 'A']);
            else sounds.Add(char.IsAsciiLetter(word[0]) ? Word(word) : word);
        }
        return string.Join(' ', sounds);
    }
}

internal static class NpyVoiceLoader
{
    // 读取 voices.npz 内单个 .npy（shape (400, 256), little-endian float32），无需 NumSharp 或第三方解析库
    internal static float[] LoadVoiceMatrix(string npzPath, string entryKey)
    {
        using var zip = ZipFile.OpenRead(npzPath);
        var entry = zip.GetEntry(entryKey + ".npy")
            ?? throw new InvalidDataException($"Missing voice entry: {entryKey}");
        if (entry.Length is < 409610 or > 420000) throw new InvalidDataException();
        using var stream = entry.Open();
        using var ms = new MemoryStream((int)Math.Min(entry.Length, 2 * 1024 * 1024));
        stream.CopyTo(ms);
        byte[] raw = ms.ToArray();
        if (raw.Length < 16 || raw[0] != 0x93 || raw[1] != (byte)'N' || raw[2] != (byte)'U' ||
            raw[3] != (byte)'M' || raw[4] != (byte)'P' || raw[5] != (byte)'Y')
            throw new InvalidDataException("Invalid NPY header.");
        byte major = raw[6];
        int headerLen = major == 1
            ? BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(8, 2))
            : BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(8, 4));
        int dataOffset = (major == 1 ? 10 : 12) + headerLen;
        if (major is < 1 or > 3 || headerLen <= 0 || headerLen > raw.Length - 12)
            throw new InvalidDataException();
        string header = Encoding.ASCII.GetString(raw, dataOffset - headerLen, headerLen).Replace(" ", "");
        if (!header.Contains("'descr':'<f4'") || !header.Contains("'fortran_order':False") ||
            !header.Contains("'shape':(400,256)")) throw new InvalidDataException();
        int payloadBytes = raw.Length - dataOffset;
        int stride = VoiceTtsCatalog.LocalStyleDim * sizeof(float);
        if (dataOffset <= 0 || payloadBytes != 400 * stride || payloadBytes % stride != 0)
            throw new InvalidDataException("Corrupted voice matrix.");
        var table = new float[payloadBytes / sizeof(float)];
        Buffer.BlockCopy(raw, dataOffset, table, 0, payloadBytes);
        return table;
    }
}

internal static class AsciiGraphemeFallback
{
    static readonly (string Digraph, string Ipa)[] Digraphs = [
        ("tion", "ʃən"), ("sh", "ʃ"), ("ch", "ʧ"), ("th", "θ"), ("ph", "f"), ("ng", "ŋ"),
        ("qu", "kw"), ("ck", "k"), ("wh", "w"), ("ee", "iː"), ("ea", "iː"), ("oo", "uː"),
        ("ai", "eɪ"), ("ay", "eɪ"), ("oa", "oʊ"), ("ou", "aʊ"), ("ow", "oʊ"), ("oi", "ɔɪ"),
        ("oy", "ɔɪ"), ("er", "ɚ"), ("ir", "ɚ"), ("ur", "ɚ"), ("ar", "ɑɹ"), ("or", "ɔɹ")
    ];

    internal static string ToIpa(string word)
    {
        string lower = word.ToLowerInvariant();
        var sb = new StringBuilder(lower.Length * 2);
        for (int i = 0; i < lower.Length;)
        {
            bool matched = false;
            foreach (var (dg, ipa) in Digraphs)
            {
                if (i + dg.Length <= lower.Length && lower.AsSpan(i, dg.Length).SequenceEqual(dg))
                {
                    sb.Append(ipa);
                    i += dg.Length;
                    matched = true;
                    break;
                }
            }
            if (matched) continue;
            char c = lower[i++];
            if (c == 'e' && i == lower.Length && lower.Length > 2) continue; // 词尾静音 e
            sb.Append(c switch
            {
                'a' => "æ", 'b' => "b", 'c' => i < lower.Length && lower[i] is 'e' or 'i' or 'y' ? "s" : "k",
                'd' => "d", 'e' => "ɛ", 'f' => "f", 'g' => "ɡ", 'h' => "h", 'i' => "ɪ",
                'j' => "ʤ", 'k' => "k", 'l' => "l", 'm' => "m", 'n' => "n", 'o' => "ɑ",
                'p' => "p", 'q' => "k", 'r' => "ɹ", 's' => "s", 't' => "t", 'u' => "ʌ",
                'v' => "v", 'w' => "w", 'x' => "ks", 'y' => i == 1 ? "j" : "i", 'z' => "z",
                _ => ""
            });
        }
        return sb.ToString();
    }
}

// A window lends its validated model to a preview or session. An invalidation
// also prevents a late return from keeping an obsolete session alive.
internal sealed class LocalVoiceModel(Func<string, ISpeechSynthesizer> create)
{
    readonly object sync = new();
    ISpeechSynthesizer? idle;
    string? directory;
    int generation;

    internal ISpeechSynthesizer Rent(string path)
    {
        int ticket;
        ISpeechSynthesizer? model;
        lock (sync)
        {
            ticket = generation;
            model = idle;
            idle = null;
            if (directory == path && model != null) return new Lease(this, path, ticket, model);
        }
        model?.Dispose();
        return new Lease(this, path, ticket, create(path));
    }

    internal void Reset()
    {
        ISpeechSynthesizer? old;
        lock (sync) { generation++; old = idle; idle = null; }
        old?.Dispose();
    }

    sealed class Lease(LocalVoiceModel owner, string path, int ticket, ISpeechSynthesizer model) : IStreamingSpeechSynthesizer
    {
        ISpeechSynthesizer? current = model;
        public bool SupportsStreaming=>current is IStreamingSpeechSynthesizer {SupportsStreaming:true};
        public Task<StreamCompletion> ProduceAsync(string text,SpeechSynthesisOptions options,
            Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask> append,CancellationToken ct)=>
            ((IStreamingSpeechSynthesizer)(current??throw new ObjectDisposedException(nameof(Lease)))).ProduceAsync(text,options,append,ct);
        public bool IsCloud => false;
        public ValueTask<SynthesizedAudio> SynthesizeAsync(string text, SpeechSynthesisOptions options, CancellationToken ct) =>
            (current ?? throw new ObjectDisposedException(nameof(Lease))).SynthesizeAsync(text, options, ct);

        public void Dispose()
        {
            var returned = Interlocked.Exchange(ref current, null);
            if (returned == null) return;
            lock (owner.sync)
            {
                if (ticket == owner.generation && owner.idle == null)
                {
                    owner.idle = returned;
                    owner.directory = path;
                    return;
                }
            }
            returned.Dispose();
        }
    }
}

internal sealed class KittenTtsSynthesizer : IStreamingSpeechSynthesizer
{
    readonly InferenceSession session;
    readonly TtsInferenceCores inferenceCores;
    public bool IsCloud => false;
    readonly CmuDictPhonemizer phonemizer;
    readonly Dictionary<string, float> priors;
    readonly string modelDir;
    readonly string tokenInputName;
    readonly bool styleIs3D;
    readonly string audioOutputName;
    readonly SemaphoreSlim inferGate = new(1, 1);
    readonly Dictionary<string, float[]> loadedVoices = new(StringComparer.Ordinal);
    int disposed;

    internal static int Threads(nuint mask)=>System.Numerics.BitOperations.PopCount(mask)>=8?4:2;
    public bool SupportsStreaming=>true;
    internal KittenTtsSynthesizer(string modelDir)
    {
        this.modelDir = modelDir;
        inferenceCores = TtsInferenceCores.Detect();
        using var opts = new SessionOptions
        {
            IntraOpNumThreads = Threads(inferenceCores.Mask),
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        if (inferenceCores.Mask != 0)
            opts.AddSessionConfigEntry("session.intra_op_thread_affinities", string.Join(";",Enumerable.Repeat(inferenceCores.WorkerAffinities,opts.IntraOpNumThreads-1)));
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(modelDir, "config.json")));
        priors = config.RootElement.TryGetProperty("speed_priors", out var speeds)
            ? speeds.Deserialize<Dictionary<string, float>>() ?? [] : [];

        var dictionary = Task.Run(() => CmuDictPhonemizer.Shared(Path.Combine(modelDir, "cmudict.dict")));
        try { session = new InferenceSession(Path.Combine(modelDir, VoiceTtsCatalog.LocalFiles[0].RelativePath), opts); }
        catch
        {
            _ = dictionary.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
        try
        {
            phonemizer = dictionary.GetAwaiter().GetResult();
            var inputs = session.InputMetadata;
            tokenInputName = inputs.ContainsKey("input_ids") ? "input_ids"
                : inputs.ContainsKey("tokens") ? "tokens"
                : throw new InvalidDataException("Unsupported Kitten ONNX input names.");
            if (!inputs.TryGetValue("style", out var styleMeta) || !inputs.ContainsKey("speed"))
                throw new InvalidDataException("Missing style or speed input in Kitten ONNX.");
            styleIs3D = styleMeta.Dimensions.Length == 3;
            audioOutputName = session.OutputMetadata.Keys.First();
        }
        catch { session.Dispose(); throw; }
    }

    float[] GetVoiceTable(string voiceId)
    {
        var preset = VoiceTtsCatalog.ResolveLocalVoice(voiceId);
        if (loadedVoices.TryGetValue(preset.Id, out var table)) return table;
        table = NpyVoiceLoader.LoadVoiceMatrix(Path.Combine(modelDir, "voices.npz"), preset.Key);
        loadedVoices[preset.Id] = table;
        return table;
    }

    public ValueTask<SynthesizedAudio> SynthesizeAsync(string normalizedText,SpeechSynthesisOptions options,CancellationToken ct)
        =>RunAsync(null,normalizedText,options,ct);

    public async Task<StreamCompletion> ProduceAsync(string normalizedText,SpeechSynthesisOptions options,
        Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask> append,CancellationToken ct)
    {
        long bytes=0;
        await RunAsync(async samples=>{
            byte[] pcm=EncodePcm(samples);
            await append(pcm,ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            bytes+=pcm.Length;
        },normalizedText,options,ct).ConfigureAwait(false);
        return new(default,bytes);
    }

    internal static byte[] EncodePcm(float[] samples)
    {
        var pcm=new byte[samples.Length*2];
        for(int i=0;i<samples.Length;i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i*2),
                (short)Math.Clamp(Math.Round(samples[i]*32768),short.MinValue,short.MaxValue));
        return pcm;
    }

    async ValueTask<SynthesizedAudio> RunAsync(Func<float[],ValueTask>? emit,
        string normalizedText, SpeechSynthesisOptions options, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ct.ThrowIfCancellationRequested();
        if (options.Japan)
            throw new HubException("本地轻量模型仅支持英语语音输出，日语输出请切换云端合成。", reason: "tts_backend_unsupported");
        string[] chunks = TtsTextNormalizer.SplitChunks(normalizedText);
        if (chunks.Length == 0) return new([], VoiceTtsCatalog.SampleRate);

        float speed = Options.ClampLocalVoiceSpeed(options.SpeedPercent) / 100f *
            priors.GetValueOrDefault(VoiceTtsCatalog.ResolveLocalVoice(options.VoiceId).Key, .8f);
        await inferGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            return await Task.Run(() => SynthesizeChunks(emit,chunks, options.VoiceId, speed, ct), ct)
                .ConfigureAwait(false);
        }
        finally { inferGate.Release(); }
    }

    async Task<SynthesizedAudio> SynthesizeChunks(Func<float[],ValueTask>? emit,string[] chunks, string voiceId, float speed, CancellationToken ct)
    {
        float[] voiceTable = GetVoiceTable(voiceId);
        int maxStyleSlots = voiceTable.Length / VoiceTtsCatalog.LocalStyleDim;
        var segments = new List<float[]>(chunks.Length);
        int totalSamples = 0;

        foreach (string chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            long[] tokens = KittenTextCleaner.Encode(WithSentenceEnd(phonemizer.Phonemize(chunk)));
            if (tokens.Length <= 3) continue;
            int styleIndex = Math.Clamp(chunk.Length, 0, maxStyleSlots - 1);
            float[] styleVec = new float[VoiceTtsCatalog.LocalStyleDim];
            Array.Copy(voiceTable, styleIndex * VoiceTtsCatalog.LocalStyleDim, styleVec, 0, VoiceTtsCatalog.LocalStyleDim);

            long[] styleDims = styleIs3D ? [1, 1, VoiceTtsCatalog.LocalStyleDim] : [1, VoiceTtsCatalog.LocalStyleDim];
            using var ids = OrtValue.CreateTensorValueFromMemory<long>(tokens, [1, tokens.Length]);
            using var style = OrtValue.CreateTensorValueFromMemory<float>(styleVec, styleDims);
            using var rate = OrtValue.CreateTensorValueFromMemory<float>(new[] { speed }, [1]);
            using var run = new RunOptions();
            using var cancel = ct.Register(() => run.Terminate = true);
            var feeds = new Dictionary<string, OrtValue> { [tokenInputName] = ids, ["style"] = style, ["speed"] = rate };
            float[] raw;
            var thread=Thread.CurrentThread;
            var oldPriority=thread.Priority;
            bool lower=Threads(inferenceCores.Mask)==4;
            try
            {
                if(lower)thread.Priority=ThreadPriority.BelowNormal;
                using var placement = inferenceCores.Enter();
                using var results = session.Run(run, feeds, [audioOutputName]);
                raw = results.First().GetTensorDataAsSpan<float>().ToArray();
            }
            catch (OnnxRuntimeException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            finally { if(lower)thread.Priority=oldPriority; }
            ct.ThrowIfCancellationRequested();
            // The model does not guarantee a silent suffix. Let the signal determine the end.
            float[] polished = PolishChunk(raw);
            if (polished.Length == 0) continue;
            if(emit!=null){await emit(polished).ConfigureAwait(false);continue;}
            segments.Add(polished);
            totalSamples += polished.Length;
        }

        if (segments.Count == 0) return new([], VoiceTtsCatalog.SampleRate);
        if (segments.Count == 1) return new(segments[0], VoiceTtsCatalog.SampleRate);
        float[] merged = new float[totalSamples];
        int offset = 0;
        for (int i = 0; i < segments.Count; i++)
        {
            Array.Copy(segments[i], 0, merged, offset, segments[i].Length);
            offset += segments[i].Length;
        }
        return new(merged, VoiceTtsCatalog.SampleRate);
    }

    internal static string WithSentenceEnd(string phones) =>
        phones.Length == 0 || !phones.Any(char.IsLetter) || char.IsPunctuation(phones[^1]) ? phones : phones + " .";

    internal static float[] PolishChunk(float[] raw) =>
        AudioPostProcess.TrimAndPolish(raw, VoiceTtsCatalog.SampleRate, minimumTailMs: 120, threshold: .002f);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        inferGate.Wait();
        try { session.Dispose(); }
        finally { inferGate.Release(); }
        // 不调用 inferGate.Dispose()：未触碰 AvailableWaitHandle 时无内核句柄，避免并发退出任务 Release 抛 ObjectDisposedException。
    }
}

internal static class AudioPostProcess
{
    internal static float[] TrimAndPolish(float[] raw, int sampleRate, int minimumTailMs = 0, float threshold = .008f)
    {
        int first = -1, last = 0;
        float peak = 0;
        for (int i = 0; i < raw.Length; ++i)
        {
            if (!float.IsFinite(raw[i])) raw[i] = 0;
            float level = MathF.Abs(raw[i]);
            if (level <= threshold) continue;
            if (first < 0) first = i;
            last = i;
            peak = Math.Max(peak, level);
        }
        if (first < 0) return [];
        int start = Math.Max(0, first - sampleRate / 50);
        int end = last + 1 + sampleRate * Math.Max(40, minimumTailMs) / 1000;
        var data = raw[start..Math.Min(raw.Length, end)];
        if (minimumTailMs > 0 && end > raw.Length) Array.Resize(ref data, end - start);
        float gain = peak > .95f ? .95f / peak : 1f;
        int fade = Math.Max(1, sampleRate / 200);
        for (int i = 0; i < data.Length; i++)
        {
            float envelope = Math.Min(fade, Math.Min(i, data.Length - 1 - i)) / (float)fade;
            data[i] = Math.Clamp(data[i] * gain, -.98f, .98f) * envelope;
        }
        return data;
    }
}
