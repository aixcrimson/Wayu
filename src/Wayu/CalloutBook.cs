using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Wayu;

// Generic slot-based local callout translator: 1 glossary entity slot + 1 bounded integer slot.
// Zero game agent names, categories, or callout phrases are hardcoded here.
internal sealed class CalloutBook
{
    internal const int MaxSlots = 16;
    internal const int MaxRules = 128;
    internal const int MaxPatterns = 512;
    internal const int MaxCategoryLength = 64;
    internal const int MaxEntityLength = 64;
    internal const int MaxRawEntityNamesPerBucket = 1024;
    internal const int MaxUniqueEntitiesPerBucket = 256;
    internal const int MaxTotalCombinations = 8192;
    internal const int MaxRawMessageLength = 256;
    internal const int MaxFoldedLength = PhraseBook.MaxTextLength;

    internal readonly record struct KeyPair(string Left, string Right);

    sealed class KeyPairComparer : IEqualityComparer<KeyPair>
    {
        internal static readonly KeyPairComparer Instance = new();
        public bool Equals(KeyPair x, KeyPair y) =>
            string.Equals(x.Left, y.Left, StringComparison.Ordinal) &&
            string.Equals(x.Right, y.Right, StringComparison.Ordinal);
        public int GetHashCode(KeyPair obj) =>
            HashCode.Combine(StringComparer.Ordinal.GetHashCode(obj.Left), StringComparer.Ordinal.GetHashCode(obj.Right));
    }

    internal enum TokenKind : byte { AsciiWord, Digits, Cjk, Minus }
    internal readonly record struct Token(int Start, int End, TokenKind Kind);

    internal readonly record struct ParsedMessage(
        KeyPair Key, string NumberText, int PauseAfter, int LastNumToken, int TotalTokens);

    internal sealed record Binding(
        int Min, int Max, CalloutNumberMode Mode,
        bool EntityInLeft, int EntityStartToken, int EntityEndToken,
        string TargetEntity, string TargetPart0, string TargetPart1, string TargetPart2, bool TargetFirstIsEntity,
        int RuleIndex, int VariantOrdinal, int EntityRow, string EntitySource, bool IsBare)
    {
        internal string? SpokenTargetEntity { get; set; }

        internal string Render(int value, bool spoken = false)
        {
            string entity = spoken ? SpokenTargetEntity! : TargetEntity;
            string num = value.ToString(CultureInfo.InvariantCulture);
            return TargetFirstIsEntity
                ? string.Concat(TargetPart0, entity, TargetPart1, num, TargetPart2)
                : string.Concat(TargetPart0, num, TargetPart1, entity, TargetPart2);
        }
    }

    // Read-only audit projection consumed by ResourcePreviewTests so review never duplicates compilation logic.
    internal sealed record AuditSlot(
        string Name, string Kind, string? Category, int? Min, int? Max, string? NumberMode, int[]? EntityCounts);

    internal sealed record AuditEntity(
        string Slot, int Bucket, int Row, string Column, string Source, string Key, string Target, string Status);

    internal sealed record AuditExcluded(
        int Bucket, int RuleIndex, int VariantOrdinal, int EntityRow, string Source, string Reason, int Min, int Max);

    internal sealed record AuditPattern(
        int RuleIndex, int VariantOrdinal, PhraseDirection Direction, string DirectionLabel,
        string SourceTemplate, string TargetTemplate, string Signature,
        string EntitySlot, string IntSlot, CalloutNumberMode NumberMode, int Min, int Max,
        string SourcePart0, string SourcePart1, string SourcePart2, bool SourceFirstIsEntity,
        string TargetPart0, string TargetPart1, string TargetPart2, bool TargetFirstIsEntity,
        bool IsBare, int[] Buckets);

    internal sealed record AuditAcceptedEntity(
        int Row, string Source, string Key, string Target, IReadOnlyList<string> DuplicateSources);

    internal sealed record AuditSnapshot(
        IReadOnlyList<AuditSlot> Slots,
        IReadOnlyList<AuditEntity> Entities,
        IReadOnlyList<AuditPattern> Patterns,
        IReadOnlyList<AuditExcluded> Excluded,
        IReadOnlyDictionary<(string Slot, int Bucket), IReadOnlyList<AuditAcceptedEntity>> AcceptedEntities);

    static readonly FrozenDictionary<KeyPair, Binding[]> EmptyBucket =
        new Dictionary<KeyPair, Binding[]>(KeyPairComparer.Instance).ToFrozenDictionary(KeyPairComparer.Instance);

    internal static readonly CalloutBook Empty = new(
        0, 0, [0, 0, 0, 0], [0, 0, 0, 0],
        [EmptyBucket, EmptyBucket, EmptyBucket, EmptyBucket],
        new([], [], [], [], new Dictionary<(string, int), IReadOnlyList<AuditAcceptedEntity>>()));

    readonly FrozenDictionary<KeyPair, Binding[]>[] buckets;
    readonly int[] indexCounts;
    readonly int[] bindingCounts;

    internal int RuleCount { get; }
    internal int PatternCount { get; }
    internal IReadOnlyList<int> IndexCounts => indexCounts;
    internal IReadOnlyList<int> BindingCounts => bindingCounts;
    internal AuditSnapshot Audit { get; }

    CalloutBook(int ruleCount, int patternCount, int[] indexCounts, int[] bindingCounts,
        FrozenDictionary<KeyPair, Binding[]>[] buckets, AuditSnapshot audit)
    {
        RuleCount = ruleCount;
        PatternCount = patternCount;
        this.indexCounts = indexCounts;
        this.bindingCounts = bindingCounts;
        this.buckets = buckets;
        Audit = audit;
    }

    internal static bool IsValidSlotName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 24) return false;
        if (name[0] is < 'a' or > 'z') return false;
        for (int i = 1; i < name.Length; i++)
        {
            char c = name[i];
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_')) return false;
        }
        return true;
    }

    static bool IsValidIntLiteral(string raw)
    {
        if (raw.Length is 0 or > 3 || raw[0] is < '1' or > '9') return false;
        for (int i = 1; i < raw.Length; i++)
            if (!char.IsAsciiDigit(raw[i])) return false;
        return true;
    }

    internal static void ValidateJsonElement(JsonElement el)
    {
        if (Encoding.UTF8.GetByteCount(el.GetRawText()) > LanguagePack.MaxCalloutsJsonBytes)
            throw new InvalidDataException();
        if (el.ValueKind != JsonValueKind.Object) throw new InvalidDataException();

        bool hasSlots = false, hasRules = false;
        int rootCount = 0;
        JsonElement slotsEl = default, rulesEl = default;
        foreach (var prop in el.EnumerateObject())
        {
            rootCount++;
            if (prop.Name == "Slots") { hasSlots = true; slotsEl = prop.Value; }
            else if (prop.Name == "Rules") { hasRules = true; rulesEl = prop.Value; }
            else throw new InvalidDataException();
        }
        if (rootCount != 2 || !hasSlots || !hasRules) throw new InvalidDataException();
        if (slotsEl.ValueKind != JsonValueKind.Object || rulesEl.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException();

        int slotCount = 0;
        foreach (var slotProp in slotsEl.EnumerateObject())
        {
            slotCount++;
            if (slotCount > MaxSlots || !IsValidSlotName(slotProp.Name)) throw new InvalidDataException();
            var sv = slotProp.Value;
            if (sv.ValueKind != JsonValueKind.Object) throw new InvalidDataException();

            string? kind = null;
            int propCount = 0;
            bool hasCategory = false, hasMin = false, hasMax = false, hasMode = false;
            foreach (var sp in sv.EnumerateObject())
            {
                propCount++;
                switch (sp.Name)
                {
                    case "Kind":
                        if (sp.Value.ValueKind != JsonValueKind.String) throw new InvalidDataException();
                        kind = sp.Value.GetString();
                        break;
                    case "Category":
                        if (sp.Value.ValueKind != JsonValueKind.String) throw new InvalidDataException();
                        hasCategory = true;
                        break;
                    case "Min":
                        if (sp.Value.ValueKind != JsonValueKind.Number || !IsValidIntLiteral(sp.Value.GetRawText()))
                            throw new InvalidDataException();
                        hasMin = true;
                        break;
                    case "Max":
                        if (sp.Value.ValueKind != JsonValueKind.Number || !IsValidIntLiteral(sp.Value.GetRawText()))
                            throw new InvalidDataException();
                        hasMax = true;
                        break;
                    case "NumberMode":
                        if (sp.Value.ValueKind != JsonValueKind.String) throw new InvalidDataException();
                        hasMode = true;
                        break;
                    default:
                        throw new InvalidDataException();
                }
            }
            if (kind == "glossary")
            {
                if (propCount != 2 || !hasCategory) throw new InvalidDataException();
            }
            else if (kind == "int")
            {
                if (propCount != 4 || !hasMin || !hasMax || !hasMode) throw new InvalidDataException();
            }
            else throw new InvalidDataException();
        }

        int ruleCount = 0;
        foreach (var ruleEl in rulesEl.EnumerateArray())
        {
            ruleCount++;
            if (ruleCount > MaxRules || ruleEl.ValueKind != JsonValueKind.Array || ruleEl.GetArrayLength() != 3)
                throw new InvalidDataException();
            foreach (var cell in ruleEl.EnumerateArray())
                if (cell.ValueKind != JsonValueKind.String) throw new InvalidDataException();
        }
    }

    static bool IsHalfwidthKanaOrPunct(int value) =>
        value is (>= 0xFF66 and <= 0xFF9F) or 0xFF64 or 0xFF61;

    // Safe width folding: fullwidth ASCII -> ASCII, local FormKC only on halfwidth katakana/punct runs,
    // all other characters kept raw so circled digits/superscripts/fractions fail the final FormKC check.
    internal static bool FoldSafeWidth(string? raw, out string folded)
    {
        folded = "";
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxRawMessageLength || PhraseBook.HasForbiddenText(raw))
            return false;

        var sb = new StringBuilder(raw.Length);
        StringBuilder? halfRun = null;
        bool pendingSpace = false;

        void FlushHalf()
        {
            if (halfRun == null || halfRun.Length == 0) return;
            if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
            sb.Append(halfRun.ToString().Normalize(NormalizationForm.FormKC));
            halfRun.Clear();
        }

        for (int i = 0; i < raw.Length;)
        {
            if (!Rune.TryGetRuneAt(raw, i, out var rune)) return false;
            int start = i;
            i += rune.Utf16SequenceLength;
            int v = rune.Value;

            if (IsHalfwidthKanaOrPunct(v))
            {
                (halfRun ??= new StringBuilder()).Append((char)v);
                continue;
            }
            FlushHalf();

            if (Rune.IsWhiteSpace(rune))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (pendingSpace) { sb.Append(' '); pendingSpace = false; }

            if (v is >= 0xFF01 and <= 0xFF5E)
            {
                char ascii = (char)(v - 0xFEE0);
                sb.Append(ascii is >= 'A' and <= 'Z' ? (char)(ascii + 32) : ascii);
            }
            else if (v is 0x2018 or 0x2019 or 0x02BC) sb.Append('\'');
            else if (v == 0x2212) sb.Append('-');
            else if (v is >= 'A' and <= 'Z') sb.Append((char)(v + 32));
            else sb.Append(raw.AsSpan(start, rune.Utf16SequenceLength));
        }
        FlushHalf();

        if (sb.Length is 0 or > MaxFoldedLength) return false;
        string result = sb.ToString();
        if (!result.IsNormalized(NormalizationForm.FormKC) || TranslationPlan.ContainsCommand(result))
            return false;
        folded = result;
        return true;
    }

    static bool IsCjkTokenRune(Rune r) =>
        Language.Han(r) || (r.Value <= 0xFFFF && (Language.Kana((char)r.Value) || r.Value is 'ー' or '〇'));

    static bool TokenizeCore(string folded, bool isMessage, bool allowSlash, bool allowMinus,
        List<Token> tokens, out int pauseAfter)
    {
        tokens.Clear();
        pauseAfter = -1;
        if (folded.Contains('?')) return false;

        int len = folded.Length;
        if (isMessage && len > 0 && folded[len - 1] is '.' or '。' or '!')
        {
            len--;
            while (len > 0 && folded[len - 1] == ' ') len--;
        }
        if (len == 0) return false;

        for (int i = 0; i < len;)
        {
            char c = folded[i];
            if (c == ' ') { i++; continue; }
            if (c is ',' or '、')
            {
                if (!isMessage || pauseAfter >= 0 || tokens.Count == 0) return false;
                pauseAfter = tokens.Count;
                i++;
                continue;
            }
            if (c == '-')
            {
                if (!allowMinus) return false;
                tokens.Add(new(i, i + 1, TokenKind.Minus));
                i++;
                continue;
            }
            if (char.IsAsciiDigit(c))
            {
                int start = i++;
                while (i < len && char.IsAsciiDigit(folded[i])) i++;
                tokens.Add(new(start, i, TokenKind.Digits));
                continue;
            }
            if (char.IsAsciiLetter(c))
            {
                int start = i++;
                while (i < len)
                {
                    char next = folded[i];
                    if (char.IsAsciiLetter(next)) { i++; continue; }
                    if (next is '\'' or '/')
                    {
                        if (next == '/' && !allowSlash) return false;
                        if (i + 1 < len && char.IsAsciiLetter(folded[i - 1]) && char.IsAsciiLetter(folded[i + 1]))
                        {
                            i++;
                            continue;
                        }
                        return false;
                    }
                    break;
                }
                tokens.Add(new(start, i, TokenKind.AsciiWord));
                continue;
            }
            if (!Rune.TryGetRuneAt(folded, i, out var rune)) return false;
            if (IsCjkTokenRune(rune))
            {
                int next = i + rune.Utf16SequenceLength;
                tokens.Add(new(i, next, TokenKind.Cjk));
                i = next;
                continue;
            }
            return false;
        }

        if (tokens.Count == 0) return false;
        if (pauseAfter >= 0 && pauseAfter == tokens.Count) return false;
        return true;
    }

    static bool IsReservedNumToken(string folded, List<Token> tokens, int index)
    {
        var tok = tokens[index];
        switch (tok.Kind)
        {
            case TokenKind.Digits:
                return true;
            case TokenKind.AsciiWord:
            {
                var span = folded.AsSpan(tok.Start, tok.End - tok.Start);
                if (CalloutNumbers.EnNumberWords.GetAlternateLookup<ReadOnlySpan<char>>().Contains(span))
                    return true;
                if (span.SequenceEqual("a") && index + 1 < tokens.Count && tokens[index + 1].Kind == TokenKind.AsciiWord)
                {
                    var next = tokens[index + 1];
                    return folded.AsSpan(next.Start, next.End - next.Start).SequenceEqual("hundred");
                }
                return false;
            }
            case TokenKind.Cjk:
                return tok.End - tok.Start == 1 && CalloutNumbers.IsCjkReservedChar(folded[tok.Start]);
            default:
                return false;
        }
    }

    static string JoinTokens(string folded, List<Token> tokens, int start, int endExclusive)
    {
        if (start >= endExclusive) return "";
        int totalLen = endExclusive - start - 1;
        for (int i = start; i < endExclusive; i++) totalLen += tokens[i].End - tokens[i].Start;
        var sb = new StringBuilder(totalLen);
        for (int i = start; i < endExclusive; i++)
        {
            if (i > start) sb.Append(' ');
            sb.Append(folded.AsSpan(tokens[i].Start, tokens[i].End - tokens[i].Start));
        }
        return sb.ToString();
    }

    internal static bool TryParseMessage(string? raw, out ParsedMessage parsed)
    {
        parsed = default;
        if (!FoldSafeWidth(raw, out string folded)) return false;
        var tokens = new List<Token>(16);
        if (!TokenizeCore(folded, isMessage: true, allowSlash: true, allowMinus: true, tokens, out int pauseAfter))
            return false;

        int firstNum = -1, lastNum = -1;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (!IsReservedNumToken(folded, tokens, i)) continue;
            if (firstNum < 0) firstNum = i;
            lastNum = i;
        }
        if (firstNum < 0) return false;
        if (pauseAfter >= 0 && firstNum < pauseAfter && pauseAfter <= lastNum) return false;

        string left = JoinTokens(folded, tokens, 0, firstNum);
        string right = JoinTokens(folded, tokens, lastNum + 1, tokens.Count);
        string numText = folded.Substring(tokens[firstNum].Start, tokens[lastNum].End - tokens[firstNum].Start);
        parsed = new(new(left, right), numText, pauseAfter, lastNum, tokens.Count);
        return true;
    }

    static bool TryTokenizeEntity(string raw, out string key, out int tokenCount)
    {
        key = "";
        tokenCount = 0;
        if (!FoldSafeWidth(raw, out string folded)) return false;
        var tokens = new List<Token>(8);
        if (!TokenizeCore(folded, isMessage: false, allowSlash: true, allowMinus: false, tokens, out _))
            return false;
        for (int i = 0; i < tokens.Count; i++)
            if (IsReservedNumToken(folded, tokens, i)) return false;
        key = JoinTokens(folded, tokens, 0, tokens.Count);
        tokenCount = tokens.Count;
        return true;
    }

    static bool TryTokenizeStaticSegment(string segment, bool allowMinusAtEnd, out string key, out int tokenCount, out int minusCount)
    {
        key = "";
        tokenCount = 0;
        minusCount = 0;
        if (string.IsNullOrWhiteSpace(segment)) return true;
        if (!FoldSafeWidth(segment, out string folded)) return false;
        var tokens = new List<Token>(8);
        if (!TokenizeCore(folded, isMessage: false, allowSlash: false, allowMinus: true, tokens, out _))
            return false;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (IsReservedNumToken(folded, tokens, i)) return false;
            if (tokens[i].Kind == TokenKind.Minus)
            {
                minusCount++;
                if (!allowMinusAtEnd || i != tokens.Count - 1) return false;
            }
        }
        if (minusCount > 1) return false;
        key = JoinTokens(folded, tokens, 0, tokens.Count);
        tokenCount = tokens.Count;
        return true;
    }

    static bool TrySplitTemplate(string template,
        out string part0, out string slot1, out string part1, out string slot2, out string part2)
    {
        part0 = slot1 = part1 = slot2 = part2 = "";
        if (template.Contains('｛') || template.Contains('｝')) return false;

        int open1 = -1, close1 = -1, open2 = -1, close2 = -1;
        bool inBrace = false;
        for (int i = 0; i < template.Length; i++)
        {
            char c = template[i];
            if (c == '{')
            {
                if (inBrace || open2 >= 0) return false;
                inBrace = true;
                if (open1 < 0) open1 = i;
                else open2 = i;
            }
            else if (c == '}')
            {
                if (!inBrace) return false;
                inBrace = false;
                if (close1 < 0) close1 = i;
                else close2 = i;
            }
        }
        if (inBrace || close2 < 0) return false;

        slot1 = template.Substring(open1 + 1, close1 - open1 - 1);
        slot2 = template.Substring(open2 + 1, close2 - open2 - 1);
        if (!IsValidSlotName(slot1) || !IsValidSlotName(slot2) || slot1 == slot2) return false;

        part0 = template[..open1];
        part1 = template[(close1 + 1)..open2];
        part2 = template[(close2 + 1)..];
        return true;
    }

    static bool HasHan(string text)
    {
        foreach (var r in text.EnumerateRunes())
            if (Language.Han(r)) return true;
        return false;
    }

    static string CombineKeys(string a, string b) =>
        a.Length == 0 ? b : b.Length == 0 ? a : a + " " + b;

    static bool GluesAscii(string left, string right) =>
        left.Length > 0 && right.Length > 0 && char.IsAsciiLetter(left[^1]) && char.IsAsciiLetter(right[0]);

    static string BuildSample(string part0, string part1, string part2, bool firstIsEntity,
        string entitySource, string numText, bool numIsEnglish)
    {
        if (firstIsEntity)
        {
            string beforeNum = part0 + entitySource + part1;
            string sepBefore = numIsEnglish && GluesAscii(beforeNum, numText) ? " " : "";
            string sepAfter = numIsEnglish && GluesAscii(numText, part2) ? " " : "";
            return string.Concat(beforeNum, sepBefore, numText, sepAfter, part2);
        }
        else
        {
            string sepBefore = numIsEnglish && GluesAscii(part0, numText) ? " " : "";
            string afterNum = part1 + entitySource + part2;
            string sepAfter = numIsEnglish && GluesAscii(numText, afterNum) ? " " : "";
            return string.Concat(part0, sepBefore, numText, sepAfter, afterNum);
        }
    }

    sealed record SlotDef(string Name, bool IsGlossary, string? Category, int Min, int Max, CalloutNumberMode Mode, string? ModeLabel);

    sealed record BucketEntity(int Row, string Source, string Key, int TokenCount, string Target, List<string> Duplicates)
    {
        internal string? SpokenTarget { get; set; }
    }

    static readonly int[][] BucketSourceCols = [[3], [5, 3], [1], [1]];
    static readonly int[] BucketTargetCol = [1, 1, 3, 5];

    static string ExcelColumn(int colIndex) => colIndex switch
    {
        1 => "C", 2 => "D", 3 => "E", 4 => "F", 5 => "G", 6 => "H", _ => "?"
    };

    static List<BucketEntity> DeriveEntities(string[][] rows, string slotName, string category, int bucket,
        List<AuditEntity> auditEntities)
    {
        int[] srcCols = BucketSourceCols[bucket];
        int tgtCol = BucketTargetCol[bucket];

        bool categoryExists = false;
        foreach (var row in rows)
            if (row[0] == category) { categoryExists = true; break; }
        if (!categoryExists) throw new InvalidDataException();

        // Cross-category & cross-row ambiguity scan across ALL rows in the workbook.
        var spokenNormTarget = new Dictionary<string, string?>();
        var spokenTokTarget = new Dictionary<string, string?>();
        static void Track(Dictionary<string, string?> table, string key, string standard)
        {
            if (standard.Length == 0 || table.TryGetValue(key, out var prior) && prior != standard)
                table[key] = null;
            else table[key] = standard;
        }
        var normTarget = new Dictionary<string, string?>(StringComparer.Ordinal);
        var tokTarget = new Dictionary<string, string?>(StringComparer.Ordinal);
        var otherNorm = new HashSet<string>(StringComparer.Ordinal);
        var otherTok = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in rows)
        {
            bool isOther = row[0] != category;
            string standard = TermBook.StandardTarget(row, tgtCol);
            string to = TermBook.PreferredTarget(row, tgtCol);
            foreach (int col in srcCols)
            foreach (string name in TermBook.Names(row, col))
            {
                string nk = TermBook.Normalize(name);
                if (nk.Length > 0)
                {
                    if (bucket >= 2) Track(spokenNormTarget, nk, standard);
                    if (isOther) otherNorm.Add(nk);
                    if (to.Length > 0)
                    {
                        if (!normTarget.TryGetValue(nk, out var prev)) normTarget[nk] = to;
                        else if (prev != to) normTarget[nk] = null;
                    }
                }
                if (TryTokenizeEntity(name, out string tk, out _))
                {
                    if (bucket >= 2) Track(spokenTokTarget, tk, standard);
                    if (isOther) otherTok.Add(tk);
                    if (to.Length > 0)
                    {
                        if (!tokTarget.TryGetValue(tk, out var prev)) tokTarget[tk] = to;
                        else if (prev != to) tokTarget[tk] = null;
                    }
                }
            }
        }

        var accepted = new List<BucketEntity>();
        var byKey = new Dictionary<string, BucketEntity>(StringComparer.Ordinal);
        int rawCount = 0;

        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (row[0] != category) continue;
            int excelRow = i + 7;
            string target = TermBook.PreferredTarget(row, tgtCol);

            foreach (int col in srcCols)
            {
                var names = new List<(string Text, int ColIndex)>();
                string std = row[col].Trim();
                if (std.Length > 0) names.Add((std, col));
                foreach (var alias in row[col + 1].Split('、', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    names.Add((alias, col + 1));

                if (names.Count == 0)
                {
                    auditEntities.Add(new(slotName, bucket, excelRow, ExcelColumn(col), "", "", target, "missing_source"));
                    continue;
                }

                foreach (var (name, colIdx) in names)
                {
                    rawCount++;
                    if (rawCount > MaxRawEntityNamesPerBucket) throw new InvalidDataException();

                    string colLetter = ExcelColumn(colIdx);
                    if (target.Length == 0)
                    {
                        auditEntities.Add(new(slotName, bucket, excelRow, colLetter, name, "", "", "missing_target"));
                        continue;
                    }
                    if (!TryTokenizeEntity(name, out string key, out int tokCount))
                    {
                        auditEntities.Add(new(slotName, bucket, excelRow, colLetter, name, "", target, "unsupported"));
                        continue;
                    }
                    string nk = TermBook.Normalize(name);
                    bool conflicted = otherNorm.Contains(nk) || otherTok.Contains(key) ||
                        (normTarget.TryGetValue(nk, out var nt) && nt == null) ||
                        (tokTarget.TryGetValue(key, out var tt) && tt == null);
                    if (conflicted)
                    {
                        auditEntities.Add(new(slotName, bucket, excelRow, colLetter, name, key, target, "conflict"));
                        continue;
                    }
                    if (name.Length > MaxEntityLength || target.Length > MaxEntityLength)
                        throw new InvalidDataException();
                    if (!TryTokenizeEntity(target, out _, out _))
                        throw new InvalidDataException();

                    string? spoken = spokenNormTarget.GetValueOrDefault(nk);
                    if (spoken == null || spokenTokTarget.GetValueOrDefault(key) != spoken ||
                        spoken.Length > MaxEntityLength || !TryTokenizeEntity(spoken, out _, out _)) spoken = null;
                    if (byKey.TryGetValue(key, out var existing))
                    {
                        if (existing.Target != target) throw new InvalidDataException();
                        if (existing.SpokenTarget != spoken) existing.SpokenTarget = null;
                        existing.Duplicates.Add(name);
                        auditEntities.Add(new(slotName, bucket, excelRow, colLetter, name, key, target, "duplicate"));
                        continue;
                    }

                    if (accepted.Count >= MaxUniqueEntitiesPerBucket) throw new InvalidDataException();
                    var entity = new BucketEntity(excelRow, name, key, tokCount, target, []) { SpokenTarget = spoken };
                    accepted.Add(entity);
                    byKey.Add(key, entity);
                    auditEntities.Add(new(slotName, bucket, excelRow, colLetter, name, key, target, "accepted"));
                }
            }
        }

        if (accepted.Count == 0) throw new InvalidDataException();
        return accepted;
    }

    internal static CalloutBook Compile(CalloutData? data, string[][] rows, TermBook japanTerms, string[] prompts)
    {
        if (data == null) return Empty;
        if (data.Slots == null || data.Rules == null) throw new InvalidDataException();
        if (data.Slots.Count == 0 && data.Rules.Length == 0) return Empty;
        if (data.Slots.Count == 0 || data.Rules.Length == 0) throw new InvalidDataException();
        if (data.Slots.Count > MaxSlots || data.Rules.Length > MaxRules) throw new InvalidDataException();
        if (prompts is not { Length: 4 }) throw new InvalidDataException();

        var slotDefs = new Dictionary<string, SlotDef>(StringComparer.Ordinal);
        var slotOrder = new List<SlotDef>(data.Slots.Count);
        foreach (var (name, slot) in data.Slots)
        {
            if (slot == null || !IsValidSlotName(name) || slotDefs.ContainsKey(name))
                throw new InvalidDataException();
            if (slot.Kind == "glossary")
            {
                if (slot.Min != null || slot.Max != null || slot.NumberMode != null)
                    throw new InvalidDataException();
                string? cat = slot.Category;
                if (string.IsNullOrEmpty(cat) || cat.Length > MaxCategoryLength ||
                    cat.Trim().Length != cat.Length || PhraseBook.HasForbiddenText(cat))
                    throw new InvalidDataException();
                var def = new SlotDef(name, true, cat, 0, 0, default, null);
                slotDefs.Add(name, def);
                slotOrder.Add(def);
            }
            else if (slot.Kind == "int")
            {
                if (slot.Category != null || slot.Min is not int min || slot.Max is not int max)
                    throw new InvalidDataException();
                if (min < 1 || max > 999 || min > max) throw new InvalidDataException();
                if (!CalloutNumbers.TryParseMode(slot.NumberMode, out var mode))
                    throw new InvalidDataException();
                var def = new SlotDef(name, false, null, min, max, mode, slot.NumberMode);
                slotDefs.Add(name, def);
                slotOrder.Add(def);
            }
            else throw new InvalidDataException();
        }

        var usedSlots = new HashSet<string>(StringComparer.Ordinal);
        var entityCache = new Dictionary<(string Slot, int Bucket), List<BucketEntity>>();
        var auditEntities = new List<AuditEntity>();
        var auditPatterns = new List<AuditPattern>();
        var auditExcluded = new List<AuditExcluded>();

        List<BucketEntity> GetEntities(SlotDef slot, int bucket)
        {
            var key = (slot.Name, bucket);
            if (!entityCache.TryGetValue(key, out var list))
            {
                list = DeriveEntities(rows, slot.Name, slot.Category!, bucket, auditEntities);
                entityCache.Add(key, list);
            }
            return list;
        }

        var templateSigs = new HashSet<string>[4];
        var bucketMaps = new Dictionary<KeyPair, List<Binding>>[4];
        int[] indexCounts = new int[4];
        int[] bindingCounts = new int[4];
        for (int b = 0; b < 4; b++)
        {
            templateSigs[b] = new(StringComparer.Ordinal);
            bucketMaps[b] = new(KeyPairComparer.Instance);
        }

        int totalPatterns = 0;
        long totalCombinations = 0;

        for (int ruleIdx = 0; ruleIdx < data.Rules.Length; ruleIdx++)
        {
            var row = data.Rules[ruleIdx];
            if (row is not { Length: 3 }) throw new InvalidDataException();
            for (int c = 0; c < 3; c++)
            {
                string cell = row[c];
                if (string.IsNullOrEmpty(cell) || cell.Trim().Length != cell.Length || PhraseBook.HasForbiddenText(cell))
                    throw new InvalidDataException();
            }
            if (!PhraseBook.TryParseDirection(row[0], out var dir)) throw new InvalidDataException();
            string sourcesCell = row[1], targetTemplate = row[2];
            if (sourcesCell.Length > PhraseBook.MaxCellLength || targetTemplate.Length > PhraseBook.MaxTextLength)
                throw new InvalidDataException();

            if (!TrySplitTemplate(targetTemplate, out string tp0, out string tSlot1, out string tp1, out string tSlot2, out string tp2))
                throw new InvalidDataException();
            if (!slotDefs.TryGetValue(tSlot1, out var td1) || !slotDefs.TryGetValue(tSlot2, out var td2) ||
                td1.IsGlossary == td2.IsGlossary)
                throw new InvalidDataException();

            bool targetFirstIsEntity = td1.IsGlossary;
            var rowEntitySlot = targetFirstIsEntity ? td1 : td2;
            var rowIntSlot = targetFirstIsEntity ? td2 : td1;
            usedSlots.Add(rowEntitySlot.Name);
            usedSlots.Add(rowIntSlot.Name);

            // Validate target static segments (minus allowed only as last token before int slot).
            if (!TryTokenizeStaticSegment(tp0, allowMinusAtEnd: !targetFirstIsEntity, out _, out _, out int tm0) ||
                !TryTokenizeStaticSegment(tp1, allowMinusAtEnd: targetFirstIsEntity, out _, out _, out int tm1) ||
                !TryTokenizeStaticSegment(tp2, allowMinusAtEnd: false, out _, out _, out int tm2) ||
                tm0 + tm1 + tm2 > 1)
                throw new InvalidDataException();

            bool targetStaticBlank = string.IsNullOrWhiteSpace(tp0) && string.IsNullOrWhiteSpace(tp1) && string.IsNullOrWhiteSpace(tp2);
            bool targetIsBareFormat = tp0.Length == 0 && tp1 == " " && tp2.Length == 0;

            string[] variants = sourcesCell.Split('、');
            if (variants.Length == 0) throw new InvalidDataException();
            totalPatterns += variants.Length;
            if (totalPatterns > MaxPatterns) throw new InvalidDataException();

            int[] targetBuckets = dir switch
            {
                PhraseDirection.EnToZh => [0, 1],
                PhraseDirection.JaToZh => [1],
                PhraseDirection.ZhToEn => [2],
                PhraseDirection.ZhToJa => [3],
                _ => throw new InvalidDataException()
            };

            for (int vIdx = 0; vIdx < variants.Length; vIdx++)
            {
                string srcTemplate = variants[vIdx];
                if (srcTemplate.Length is 0 or > PhraseBook.MaxTextLength || srcTemplate.Trim().Length != srcTemplate.Length)
                    throw new InvalidDataException();
                if (!TrySplitTemplate(srcTemplate, out string sp0, out string sSlot1, out string sp1, out string sSlot2, out string sp2))
                    throw new InvalidDataException();
                if (!slotDefs.TryGetValue(sSlot1, out var sd1) || !slotDefs.TryGetValue(sSlot2, out var sd2) ||
                    sd1.IsGlossary == sd2.IsGlossary)
                    throw new InvalidDataException();

                bool srcFirstIsEntity = sd1.IsGlossary;
                var srcEntitySlot = srcFirstIsEntity ? sd1 : sd2;
                var srcIntSlot = srcFirstIsEntity ? sd2 : sd1;
                if (srcEntitySlot.Name != rowEntitySlot.Name || srcIntSlot.Name != rowIntSlot.Name)
                    throw new InvalidDataException();

                if (!TryTokenizeStaticSegment(sp0, allowMinusAtEnd: !srcFirstIsEntity, out string sk0, out int st0, out int sm0) ||
                    !TryTokenizeStaticSegment(sp1, allowMinusAtEnd: srcFirstIsEntity, out string sk1, out int st1, out int sm1) ||
                    !TryTokenizeStaticSegment(sp2, allowMinusAtEnd: false, out string sk2, out int st2, out int sm2) ||
                    sm0 + sm1 + sm2 > 1)
                    throw new InvalidDataException();

                bool isBare = st0 == 0 && st1 == 0 && st2 == 0;
                if (isBare)
                {
                    if (rowIntSlot.Mode != CalloutNumberMode.Digits ||
                        targetFirstIsEntity != srcFirstIsEntity ||
                        !targetIsBareFormat)
                        throw new InvalidDataException();
                }
                else
                {
                    if (targetStaticBlank) throw new InvalidDataException();
                }

                string sig = $"{(srcFirstIsEntity ? "E" : "N")}|{rowEntitySlot.Name}|{rowIntSlot.Name}|{sk0}|{sk1}|{sk2}";
                auditPatterns.Add(new(ruleIdx + 1, vIdx + 1, dir, row[0], srcTemplate, targetTemplate, sig,
                    rowEntitySlot.Name, rowIntSlot.Name, rowIntSlot.Mode, rowIntSlot.Min, rowIntSlot.Max,
                    sp0, sp1, sp2, srcFirstIsEntity, tp0, tp1, tp2, targetFirstIsEntity, isBare, targetBuckets));

                foreach (int bucket in targetBuckets)
                {
                    if (!templateSigs[bucket].Add(sig)) throw new InvalidDataException();
                    indexCounts[bucket]++;

                    var entities = GetEntities(rowEntitySlot, bucket);
                    bool outgoing = bucket is 2 or 3;
                    bool japan = bucket is 1 or 3;
                    int promptIndex = bucket;
                    int addedForTemplate = 0;

                    var longest = CalloutNumbers.LongestAllowed(rowIntSlot.Min, rowIntSlot.Max, rowIntSlot.Mode);

                    foreach (var ent in entities)
                    {
                        totalCombinations++;
                        if (totalCombinations > MaxTotalCombinations) throw new InvalidDataException();

                        if (isBare)
                        {
                            if (!outgoing && !HasHan(ent.Target))
                            {
                                auditExcluded.Add(new(bucket, ruleIdx + 1, vIdx + 1, ent.Row, ent.Source,
                                    "no_target_han", rowIntSlot.Min, rowIntSlot.Max));
                                continue;
                            }
                            if (outgoing && !HasHan(ent.Source))
                            {
                                auditExcluded.Add(new(bucket, ruleIdx + 1, vIdx + 1, ent.Row, ent.Source,
                                    "no_source_han", rowIntSlot.Min, rowIntSlot.Max));
                                continue;
                            }
                        }

                        // Target ASCII glue check: entity must not fuse with adjacent ASCII static text.
                        string tgtLeft = targetFirstIsEntity ? tp0 : tp1;
                        string tgtRight = targetFirstIsEntity ? tp1 : tp2;
                        if (GluesAscii(tgtLeft, ent.Target) || GluesAscii(ent.Target, tgtRight))
                            throw new InvalidDataException();

                        KeyPair key;
                        int entStart, entEnd;
                        if (srcFirstIsEntity)
                        {
                            string left = CombineKeys(CombineKeys(sk0, ent.Key), sk1);
                            key = new(left, sk2);
                            entStart = st0;
                            entEnd = st0 + ent.TokenCount;
                        }
                        else
                        {
                            string right = CombineKeys(CombineKeys(sk1, ent.Key), sk2);
                            key = new(sk0, right);
                            entStart = st1;
                            entEnd = st1 + ent.TokenCount;
                        }

                        var binding = new Binding(
                            rowIntSlot.Min, rowIntSlot.Max, rowIntSlot.Mode,
                            srcFirstIsEntity, entStart, entEnd,
                            ent.Target, tp0, tp1, tp2, targetFirstIsEntity,
                            ruleIdx + 1, vIdx + 1, ent.Row, ent.Source, isBare);

                        // Compile-time boundary, word-glue, ValidTarget and EchoesPrompt checks at Min, Max and LongestAllowed.
                        if (ent.SpokenTarget is { } standard && !GluesAscii(tgtLeft, standard) && !GluesAscii(standard, tgtRight))
                            binding.SpokenTargetEntity = standard;
                        var probes = new List<(int Value, string Text, bool IsEn)>(3)
                        {
                            (rowIntSlot.Min, rowIntSlot.Min.ToString(CultureInfo.InvariantCulture), false)
                        };
                        if (rowIntSlot.Max != rowIntSlot.Min)
                            probes.Add((rowIntSlot.Max, rowIntSlot.Max.ToString(CultureInfo.InvariantCulture), false));
                        if (!probes.Any(p => p.Value == longest.Value && p.Text == longest.Text))
                            probes.Add(longest);

                        foreach (var probe in probes)
                        {
                            string sample = BuildSample(sp0, sp1, sp2, srcFirstIsEntity, ent.Source, probe.Text, probe.IsEn);
                            if (!TryParseMessage(sample, out var reparsed) || reparsed.Key != key ||
                                !string.Equals(reparsed.NumberText, probe.Text, StringComparison.Ordinal))
                                throw new InvalidDataException();

                            if (binding.SpokenTargetEntity != null)
                            {
                                string speech = binding.Render(probe.Value, true);
                                if (!PhraseBook.ValidTarget(true, japan, sample, speech, out var fmt, japanTerms, spoken: true) ||
                                    ModelClient.EchoesPrompt(speech, prompts[promptIndex]) ||
                                    ModelClient.EchoesPrompt(fmt, prompts[promptIndex])) binding.SpokenTargetEntity = null;
                            }
                            string rendered = binding.Render(probe.Value);
                            if (!PhraseBook.ValidTarget(outgoing, japan, sample, rendered, out string formatted, japanTerms))
                                throw new InvalidDataException();
                            if (ModelClient.EchoesPrompt(rendered, prompts[promptIndex]) ||
                                ModelClient.EchoesPrompt(formatted, prompts[promptIndex]))
                                throw new InvalidDataException();
                        }

                        if (!bucketMaps[bucket].TryGetValue(key, out var list))
                            bucketMaps[bucket][key] = list = [];
                        list.Add(binding);
                        bindingCounts[bucket]++;
                        addedForTemplate++;
                    }

                    if (addedForTemplate == 0) throw new InvalidDataException();
                }
            }
        }

        if (usedSlots.Count != slotDefs.Count) throw new InvalidDataException();

        // Sort each (bucket, key) bindings and prove complete closed-interval disjointness + 72-pair Zh/Ja safety.
        var frozen = new FrozenDictionary<KeyPair, Binding[]>[4];
        for (int b = 0; b < 4; b++)
        {
            var map = new Dictionary<KeyPair, Binding[]>(bucketMaps[b].Count, KeyPairComparer.Instance);
            foreach (var (key, list) in bucketMaps[b])
            {
                list.Sort((x, y) =>
                {
                    int c = x.Min.CompareTo(y.Min);
                    if (c != 0) return c;
                    c = x.Max.CompareTo(y.Max);
                    if (c != 0) return c;
                    c = x.RuleIndex.CompareTo(y.RuleIndex);
                    return c != 0 ? c : x.VariantOrdinal.CompareTo(y.VariantOrdinal);
                });

                bool hasZh = false, hasJa = false;
                for (int i = 0; i < list.Count; i++)
                {
                    if (i > 0 && list[i].Min <= list[i - 1].Max)
                        throw new InvalidDataException();
                    var langs = CalloutNumbers.AllowedLangs(list[i].Mode);
                    if ((langs & NumberLangs.Zh) != 0) hasZh = true;
                    if ((langs & NumberLangs.Ja) != 0) hasJa = true;
                }

                var arr = list.ToArray();
                if (hasZh && hasJa)
                {
                    for (int h = 2; h <= 9; h++)
                    for (int u = 1; u <= 9; u++)
                    {
                        int zhIdx = FindBinding(arr, h * 100 + u * 10);
                        int jaIdx = FindBinding(arr, h * 100 + u);
                        if (zhIdx >= 0 && jaIdx >= 0 &&
                            (CalloutNumbers.AllowedLangs(arr[zhIdx].Mode) & NumberLangs.Zh) != 0 &&
                            (CalloutNumbers.AllowedLangs(arr[jaIdx].Mode) & NumberLangs.Ja) != 0)
                            throw new InvalidDataException();
                    }
                }
                map.Add(key, arr);
            }
            frozen[b] = map.ToFrozenDictionary(KeyPairComparer.Instance);
        }

        // Build read-only audit snapshot.
        var auditSlots = new List<AuditSlot>(slotOrder.Count);
        foreach (var s in slotOrder)
        {
            int[]? counts = null;
            if (s.IsGlossary)
            {
                counts = new int[4];
                for (int b = 0; b < 4; b++)
                    counts[b] = entityCache.TryGetValue((s.Name, b), out var list) ? list.Count : 0;
            }
            auditSlots.Add(new(s.Name, s.IsGlossary ? "glossary" : "int", s.Category,
                s.IsGlossary ? null : s.Min, s.IsGlossary ? null : s.Max, s.ModeLabel, counts));
        }

        var acceptedMap = entityCache.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<AuditAcceptedEntity>)kv.Value
                .Select(e => new AuditAcceptedEntity(e.Row, e.Source, e.Key, e.Target, e.Duplicates.ToArray()))
                .ToArray());

        return new(data.Rules.Length, totalPatterns, indexCounts, bindingCounts, frozen,
            new(auditSlots, auditEntities, auditPatterns, auditExcluded, acceptedMap));
    }

    static int FindBinding(Binding[] sorted, int val)
    {
        int lo = 0, hi = sorted.Length - 1, found = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (sorted[mid].Min <= val) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found >= 0 && val <= sorted[found].Max ? found : -1;
    }

    internal bool TryTranslate(bool japan, Source source, string body, string? displayBody,
        [NotNullWhen(true)] out string? target, bool spoken = false)
    {
        target = null;
        int bucketIndex = (japan, source) switch
        {
            (false, Source.Chat or Source.Voice) => 0,
            (true, Source.Chat or Source.Voice) => 1,
            (false, Source.Dictation) => 2,
            (true, Source.Dictation) => 3,
            _ => -1
        };
        if (bucketIndex < 0) return false;
        var bucket = buckets[bucketIndex];
        if (bucket.Count == 0) return false;

        if (!TryParseMessage(body, out var parsed)) return false;
        if (displayBody != null && !string.Equals(displayBody, body, StringComparison.Ordinal))
        {
            // Reject OCR compatibility collapses such as circled "②" -> "2" or superscript "²" -> "2".
            if (!TryParseMessage(displayBody, out var rawParsed) ||
                rawParsed.Key != parsed.Key ||
                !string.Equals(rawParsed.NumberText, parsed.NumberText, StringComparison.Ordinal) ||
                rawParsed.PauseAfter != parsed.PauseAfter)
                return false;
        }

        if (!bucket.TryGetValue(parsed.Key, out var bindings)) return false;

        int hitIndex = -1, hitValue = 0;
        ReadOnlySpan<char> numSpan = parsed.NumberText;
        if (CalloutNumbers.TryParseDigits(numSpan, out int digitVal))
        {
            hitIndex = FindBinding(bindings, digitVal);
            hitValue = digitVal;
        }
        else if (char.IsAsciiLetter(numSpan[0]))
        {
            if (CalloutNumbers.TryParseWord(numSpan, NumberLangs.En, out int enVal))
            {
                int idx = FindBinding(bindings, enVal);
                if (idx >= 0 && (CalloutNumbers.AllowedLangs(bindings[idx].Mode) & NumberLangs.En) != 0)
                { hitIndex = idx; hitValue = enVal; }
            }
        }
        else
        {
            // CJK numeral: check Zh and Ja separately (72 H百U forms differ across Zh/Ja in 201..999).
            int zhIdx = CalloutNumbers.TryParseWord(numSpan, NumberLangs.Zh, out int zhVal) ? FindBinding(bindings, zhVal) : -1;
            if (zhIdx >= 0 && (CalloutNumbers.AllowedLangs(bindings[zhIdx].Mode) & NumberLangs.Zh) == 0) zhIdx = -1;
            int jaIdx = CalloutNumbers.TryParseWord(numSpan, NumberLangs.Ja, out int jaVal) ? FindBinding(bindings, jaVal) : -1;
            if (jaIdx >= 0 && (CalloutNumbers.AllowedLangs(bindings[jaIdx].Mode) & NumberLangs.Ja) == 0) jaIdx = -1;
            if (zhIdx >= 0 && jaIdx >= 0 && (zhIdx != jaIdx || zhVal != jaVal)) return false;
            if (zhIdx >= 0) { hitIndex = zhIdx; hitValue = zhVal; }
            else if (jaIdx >= 0) { hitIndex = jaIdx; hitValue = jaVal; }
        }
        if (hitIndex < 0) return false;
        var b = bindings[hitIndex];

        // Verify optional single pause (',' or '、') sits strictly at an allowed entity boundary.
        if (parsed.PauseAfter >= 0)
        {
            bool pauseOk;
            if (b.EntityInLeft)
            {
                // Only immediately after the complete entity (e.g. "Jett, 120", "ジェット、に120入れた").
                pauseOk = parsed.PauseAfter == b.EntityEndToken;
            }
            else
            {
                int rightBase = parsed.LastNumToken + 1;
                int beforeEntity = rightBase + b.EntityStartToken;
                int afterEntity = rightBase + b.EntityEndToken;
                // Allow right before entity ("120, Jett", "30 hp, Sage") or after entity if suffix follows.
                pauseOk = parsed.PauseAfter == beforeEntity ||
                          (afterEntity < parsed.TotalTokens && parsed.PauseAfter == afterEntity);
            }
            if (!pauseOk) return false;
        }

        spoken &= source == Source.Dictation;
        if (spoken && b.SpokenTargetEntity == null) return false;
        target = b.Render(hitValue, spoken);
        return true;
    }
}
