using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;

namespace Wayu;

internal enum TranslationFormat { Inline, System, QwenMt }

internal enum LocalKind : byte { None, Phrase, Callout }

internal sealed class VoiceTerms(string body, TranslationPlan plan, TranslationFormat format,
    IReadOnlyList<(string Source, string Target)> hits, IReadOnlyList<string> lines, string block)
{
    internal string Body { get; } = body;
    internal TranslationPlan Plan { get; } = plan;
    internal TranslationFormat Format { get; } = format;
    internal IReadOnlyList<(string Source, string Target)> Hits { get; } = hits;
    internal IReadOnlyList<string> HintLines { get; } = lines;
    internal string Block { get; } = block;
    internal int Count => HintLines.Count;
    internal bool IsValid => Count == 0 ? Block.Length == 0 :
        Count is >= 1 and <= 4 && Block.Length is > 0 and <= TranslationPlan.MaxPhoneticBlockChars;
}

internal sealed class TranslationPlan
{
    internal const string PhoneticHeader = "Possible ASR mishearings (optional)";
    internal const string PhoneticGuide = "Use only for similar sounds if context fits. Keep literal terms, numbers and negation.";
    internal const string PhoneticFooter = "End ASR hints";
    internal const string TermHeader = "Required terminology";
    internal const string TermGuide = "For each matching meaning, copy the exact target after ->. Preserve abbreviations and case. Never expand or substitute synonyms.";
    internal const int MaxPhoneticBlockChars = 384;
    internal static int FixedHintChars => PhoneticHeader.Length + PhoneticGuide.Length + PhoneticFooter.Length + 3;

    internal VoiceTerms? PrepareVoiceTerms(string body, TranslationFormat format, CancellationToken ct)
    {
        if (!body.Any(Language.Latin) || format is not (TranslationFormat.Inline or TranslationFormat.System) ||
            !PhoneticMatcher.ValidInput(body)) return null;
        var analysis = IncomingTerms.Analyze(body, false);
        if (!PhoneticMatcher.ValidInput(analysis.Normalized)) return null;
        var matcher = Resources.HongKongPhonetics;
        ct.ThrowIfCancellationRequested();
        var picked = matcher.Match(analysis, ct);
        if (picked.Count == 0) return new(body, this, format, analysis.Hits, [], "");
        var lines = picked.Select(h => h.Alias is { Length: > 0 }
            ? $"ASR? {h.Alias} -> {h.Source} = {h.Target}"
            : $"ASR? {h.Source} = {h.Target}").ToArray();
        string block = $"{PhoneticHeader}\n{PhoneticGuide}\n{string.Join('\n', lines)}\n{PhoneticFooter}\n";
        return new(body, this, format, analysis.Hits, lines, block);
    }

    internal bool IncomingJapanese { get; }
    internal bool OutgoingJapanese { get; }
    internal bool JapaneseFor(Source source) => source == Source.Dictation ? OutgoingJapanese : IncomingJapanese;
    internal TermBook TermsFor(Source source) => source == Source.Dictation ? OutgoingTerms : IncomingTerms;
    // The UI can change these independently while the session is running.
    internal volatile bool ChatChineseFilter;
    internal volatile bool TeamVoiceChineseFilter;
    internal bool FilterOriginal(Source source) => source switch
    {
        Source.Chat => ChatChineseFilter,
        Source.Voice => TeamVoiceChineseFilter,
        _ => false
    };
    internal LanguagePack Resources => Snapshot.Pack;
    internal string State => Snapshot.State;
    internal TermBook IncomingTerms => IncomingJapanese ? Resources.Japan : Resources.HongKong;
    internal TermBook OutgoingTerms => OutgoingJapanese ? Resources.Japan : Resources.HongKong;

    internal TranslationPlan(Options? settings = null, LanguagePack? resources = null)
    {
        IncomingJapanese = settings?.ListenJapanese == true;
        OutgoingJapanese = settings?.OutgoingJapanese == true;
        ChatChineseFilter = settings?.ChatChineseFilter ?? true;
        TeamVoiceChineseFilter = settings?.TeamVoiceChineseFilter ?? true;
        Snapshot = resources != null ? new(resources, "builtin") : LanguagePack.ReadLocal();
    }

    internal LanguageSnapshot Snapshot { get; }

    internal bool TryTranslateLocal(string body, Source source,
        [NotNullWhen(true)] out string? target, [NotNullWhen(true)] out string? formatted) =>
        TryTranslateLocal(body, source, null, out target, out formatted, out _);

    internal bool TryTranslateLocal(string body, Source source, string? displayBody,
        [NotNullWhen(true)] out string? target, [NotNullWhen(true)] out string? formatted, out LocalKind kind, bool spoken = false)
    {
        target = formatted = null;
        kind = LocalKind.None;
        bool outgoing = source == Source.Dictation;

        if (Resources.Phrases.TryGet(JapaneseFor(source), source, body, out var phraseRaw, spoken))
        {
            if (outgoing)
            {
                // An unchanged phrase can rely on an alias for Japanese output validation.
                bool expanded = spoken && Resources.Phrases.TryGet(OutgoingJapanese, source, body, out var original) &&
                    original != phraseRaw;
                if (!PhraseBook.ValidTarget(true, OutgoingJapanese, body, phraseRaw, out var phraseFmt, Resources.Japan, expanded))
                    return false; // Locked to phrase candidate; never fall through to callout.
                target = phraseRaw;
                formatted = phraseFmt;
                kind = LocalKind.Phrase;
                return true;
            }
            target = phraseRaw;
            formatted = CaptionText.Format(phraseRaw, CaptionLanguage.Chinese);
            kind = LocalKind.Phrase;
            return true;
        }

        if (!Resources.Callouts.TryTranslate(JapaneseFor(source), source, body, displayBody, out var calloutRaw, spoken))
            return false;
        if (!PhraseBook.ValidTarget(outgoing, JapaneseFor(source), body, calloutRaw, out var calloutFmt, Resources.Japan, spoken))
            return false;
        target = calloutRaw;
        formatted = calloutFmt;
        kind = LocalKind.Callout;
        return true;
    }

    internal SpeechHints Speech(bool dictate)
    {
        int index = dictate ? 2 : IncomingJapanese ? 1 : 0;
        var words = dictate ? Resources.Chinese : IncomingJapanese ? Resources.MixedTeamVoice : Resources.HongKongVoice;
        return new(dictate ? "zh" : null, Resources.Data.Contexts[index], words,
            dictate ? ["zh"] : IncomingJapanese ? ["ja", "en", "zh"] : null,
            index == 1 ? Resources.MixedTeamWeights : Resources.Data.Vocabularies?[index]);
    }

    internal string Instruction(Source source) =>
        Resources.Data.Prompts[(source == Source.Dictation ? 2 : 0) + (JapaneseFor(source) ? 1 : 0)];

    internal (string Prompt, IReadOnlyList<(string Source, string Target)> Hits)
        Compose(string text, Source source, TranslationFormat format = TranslationFormat.Inline) =>
        ComposeCore(text, source, format, null);

    internal (string Prompt, IReadOnlyList<(string Source, string Target)> Hits)
        ComposeCore(string text, Source source, TranslationFormat format, VoiceTerms? voiceTerms, bool spoken = false)
    {
        string block = voiceTerms?.Block ?? "";
        var hits = voiceTerms?.Hits ?? TermsFor(source).Match(text, source == Source.Dictation, spoken: spoken);
        string instruction = Instruction(source);
        if (format == TranslationFormat.QwenMt) return (instruction, hits);
        if (format == TranslationFormat.System && hits.Count == 0 && block.Length == 0) return (instruction, hits);
        var prompt = new StringBuilder(block);
        if (hits.Count > 0)
        {
            prompt.Append(TermHeader).Append('\n').Append(TermGuide).Append('\n');
            foreach (var (from, to) in hits)
                prompt.Append(from).Append(" -> ").Append(to).Append('\n');
        }
        prompt.Append(instruction);
        if (format == TranslationFormat.Inline) prompt.Append('\n').Append(text);
        return (prompt.ToString(), hits);
    }

    internal static bool ContainsCommand(string text)
    {
        foreach (var line in text.AsSpan().EnumerateLines())
            if (line.TrimStart().StartsWith("/", StringComparison.Ordinal)) return true;
        return false;
    }

    internal static bool ValidDictation(string result, string original, bool japan,
        IReadOnlyList<(string Source, string Target)>? hits = null) =>
        ValidateDictation(result, original, japan, hits, out _);

    internal static bool ValidateDictation(string result, string original, bool japan,
        IReadOnlyList<(string Source, string Target)>? hits, out string? reason)
    {
        string text;
        try { text = result.Normalize(NormalizationForm.FormKC).Trim(); }
        catch (ArgumentException) { reason = "invalid_unicode"; return false; }

        reason = null;
        if (text.Length == 0) reason = "empty";
        else if (Regex.IsMatch(text, @"^(?:翻译|日语|日文|訳文|日本語|翻訳|Translation)\s*:|^(?:以下是|翻译结果|译文|翻訳結果|こちらが訳)", RegexOptions.IgnoreCase))
            reason = "label_prefix";
        else if (ContainsCommand(text)) reason = "command";
        else if (!japan)
        {
            if (text.Any(c => char.IsControl(c) && !char.IsWhiteSpace(c)))
            {
                reason = "control_char";
                return false;
            }
            bool han = false, latin = false, digit = false;
            foreach (var c in text.EnumerateRunes())
            {
                if (Language.Han(c)) han = true;
                else if ((c.IsAscii || c.Value is >= 0x00C0 and <= 0x024F) && Rune.IsLetter(c)) latin = true;
                else if (c.Value != 0x02BC && Rune.IsLetter(c))
                {
                    reason = "non_english_letter";
                    return false;
                }
                else if (Rune.IsDigit(c)) digit = true;
            }
            if (han) reason = "han_residue";
            else if (!latin && !digit) reason = "no_words";
        }
        else if (text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')) reason = "control_char";
        else
        {
            static string Callout(string s) => Language.Fingerprint(CaptionText.MatchKey(s));
            string call = Callout(text);
            if (call == Callout(original)) reason = "echo_source";
            else if (text.Any(Language.Kana) || call is "了解" or "解除" or "設置" or "敵発見" or "裏注意" or "裏取り注意" ||
                     hits?.Any(hit => call == Callout(hit.Target)) == true) return true;
            else if (!text.EnumerateRunes().Any(Rune.IsDigit) || text.EnumerateRunes().Any(Rune.IsLetter))
                reason = "no_japanese";
        }
        return reason == null;
    }
}
