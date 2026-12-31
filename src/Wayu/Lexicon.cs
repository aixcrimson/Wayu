using System.Text.RegularExpressions;

namespace Wayu;

public static class Lexicon
{
    static readonly Dictionary<string, string> Terms = new()
    {
        ["flank"] = "绕后",
        ["mid"] = "中路",
        ["heaven"] = "高台",
        ["hell"] = "高台下",
        ["rotate"] = "转点",
        ["rotating"] = "转点",
        ["spike"] = "爆能器",
        ["plant"] = "下包",
        ["defuse"] = "拆包",
        ["smoke"] = "封烟",
        ["peek"] = "露头",
        ["site"] = "包点",
        ["save"] = "保枪",
        ["ct"] = "防守方出生点",
        ["long"] = "长道",
        ["short"] = "短道",
        ["default"] = "默认包位",
        ["retake"] = "回防",
        ["behind"] = "身后",
        ["heal"] = "治疗",
        ["sage"] = "贤者",
        ["jett"] = "捷风",
        ["omen"] = "幽影",
        ["sova"] = "猎枭",
        ["reyna"] = "芮娜",
        ["clove"] = "暮蝶",
        ["skye"] = "斯凯",
        ["kj"] = "奇乐",
        ["raze"] = "雷兹",
        ["viper"] = "蝰蛇",
        ["cypher"] = "零"
    };

    internal static readonly (string Word, string Chinese)[] Counts =
        [("one", "一个"), ("two", "两个"), ("three", "三个"), ("four", "四个"), ("five", "五个")];

    // Keep the cloud hint set stable. Local place names reuse those translations.
    internal static readonly Dictionary<string, string> Places = new(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = "A 点", ["B"] = "B 点", ["C"] = "C 点",
        ["mid"] = Terms["mid"], ["heaven"] = Terms["heaven"], ["hell"] = Terms["hell"],
        ["CT"] = Terms["ct"], ["long"] = Terms["long"], ["short"] = Terms["short"],
        ["site"] = Terms["site"], ["behind"] = Terms["behind"], ["flank"] = Terms["flank"],
        ["main"] = "主道", ["garage"] = "车库", ["spawn"] = "出生点", ["market"] = "市场",
        ["elbow"] = "肘部", ["stairs"] = "楼梯"
    };

    internal static readonly Dictionary<string, string> Actions = new()
    {
        ["go"] = "去", ["rotate"] = "转", ["push"] = "推进", ["hold"] = "守住",
        ["watch"] = "注意", ["last"] = "最后一个在", ["all"] = "全在"
    };

    // The original chat allowlist stays exact. Compose the shared location phrases only once.
    public static readonly IReadOnlyDictionary<string, string> Phrases = Common();

    static Dictionary<string, string> Common()
    {
        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["go"] = "走", ["wait"] = "等等", ["wait for me"] = "等我一下",
            ["watch flank"] = "小心绕后", ["watch out"] = "小心", ["watch our flank"] = "注意身后",
            ["they're rotating b"] = "他们转 B 了", ["don't rotate"] = "别转点",
            ["don't peek"] = "别露头", ["hold on"] = "等一下", ["save"] = "保枪",
            ["nice try"] = "可惜了", ["nt"] = "可惜了", ["good job"] = "干得好",
            ["nice"] = "漂亮", ["my bad"] = "我的问题", ["on my way"] = "我在路上",
            ["thank you"] = "谢谢", ["thanks"] = "谢谢", ["need help"] = "需要支援",
            ["behind you"] = "在你身后", ["come back"] = "回来", ["fall back"] = "先撤",
            ["plant"] = "下包", ["defuse"] = "拆包", ["spike down"] = "掉包了"
        };
        p["dont rotate"] = p["don't rotate"];
        foreach (string site in new[] { "A", "B", "C" })
        {
            p[site] = Places[site];
            p["go " + site] = Render("go", site);
        }
        foreach (string prefix in new[] { "one", "two", "all", "rotate" })
            foreach (string site in new[] { "A", "B" }) p[prefix + " " + site] = Render(prefix, site);
        foreach (string prefix in new[] { "one", "two", "last" }) p[prefix + " mid"] = Render(prefix, "mid");
        p["two mid one b"] = p["two mid"] + "，" + p["one b"];
        (string Key, string Value)[] extra =
        [
            ("asite", "A 包点"), ("a site", "A 包点"), ("bsite", "B 包点"), ("b site", "B 包点"),
            ("csite", "C 包点"), ("c site", "C 包点"), ("ona", "在 A 点"), ("onb", "在 B 点"),
            ("onc", "在 C 点"), ("ata", "在 A 点"), ("atb", "在 B 点"), ("atc", "在 C 点"),
            ("gg", "打得好"), ("wp", "打得好"), ("ggwp", "打得漂亮"), ("ns", "好枪"),
            ("gj", "干得漂亮"), ("glhf", "祝好运，玩得开心"), ("ty", "谢谢"), ("thx", "谢谢"),
            ("np", "没事"), ("mb", "我的锅"), ("afk", "挂机不在"), ("dc", "掉线了"),
            ("ez", "轻松拿下"), ("ggez", "轻松拿下"), ("+4", "在家挂机"), ("brb", "马上回来"),
            ("omw", "我在路上"), ("eco", "经济局"), ("rush b", "一波冲 B"), ("rush a", "一波冲 A"),
            ("stick", "强拆"), ("stick it", "别松手继续拆"), ("tap", "假拆"), ("half", "拆到一半"),
            ("cover me", "掩护我")
        ];
        foreach (var (abbr, zh) in extra) p.TryAdd(abbr, zh);
        return p;
    }

    static readonly Dictionary<string, string> AbbrExpand = new(StringComparer.OrdinalIgnoreCase)
    {
        ["nt"] = "nice try", ["gg"] = "good game", ["wp"] = "well played",
        ["ggwp"] = "good game well played", ["mb"] = "my bad", ["ns"] = "nice shot",
        ["gj"] = "good job", ["ty"] = "thank you", ["thx"] = "thanks",
        ["np"] = "no problem", ["glhf"] = "good luck have fun", ["ez"] = "easy",
        ["dc"] = "disconnected", ["omw"] = "on my way", ["brb"] = "be right back"
    };

    static readonly Dictionary<string, string> Agents = new(StringComparer.OrdinalIgnoreCase)
    {
        ["astra"] = "亚星卓", ["breach"] = "铁臂", ["brimstone"] = "炼狱", ["chamber"] = "尚勃勒",
        ["clove"] = "暮蝶", ["cypher"] = "零", ["deadlock"] = "钢锁", ["fade"] = "黑梦",
        ["gekko"] = "盖可", ["harbor"] = "海神", ["iso"] = "壹决", ["jett"] = "捷风",
        ["kay/o"] = "K/O", ["kayo"] = "K/O", ["killjoy"] = "奇乐", ["kj"] = "奇乐",
        ["neon"] = "霓虹", ["omen"] = "幽影", ["phoenix"] = "不死鸟", ["raze"] = "雷兹",
        ["reyna"] = "芮娜", ["sage"] = "贤者", ["skye"] = "斯凯", ["sova"] = "猎枭",
        ["tejo"] = "钛狐", ["viper"] = "蝰蛇", ["vyse"] = "维斯", ["waylay"] = "幻棱",
        ["yoru"] = "夜露"
    };

    static readonly Dictionary<string, string> GlossaryTerms = BuildGlossary();
    static Dictionary<string, string> BuildGlossary()
    {
        var g = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["eco"] = "经济局", ["half buy"] = "半起", ["full buy"] = "全起", ["force buy"] = "强起",
            ["save"] = "保枪", ["plant"] = "下包", ["spike"] = "爆能器", ["spike down"] = "掉包",
            ["defuse"] = "拆包", ["ninja defuse"] = "偷包", ["stick"] = "强拆", ["stick it"] = "别松手继续拆",
            ["tap"] = "假拆", ["half"] = "拆了一半", ["cover me"] = "掩护我", ["peek"] = "露头",
            ["wide peek"] = "大拉", ["jiggle peek"] = "小身位晃", ["trade"] = "补枪", ["entry"] = "突破进点",
            ["lurk"] = "单摸", ["stack"] = "赌点", ["rotate"] = "转点", ["retake"] = "回防",
            ["rush"] = "突点", ["rush b"] = "一波冲B", ["rush a"] = "一波冲A", ["execute"] = "爆点",
            ["fake"] = "假打", ["split"] = "夹击", ["default"] = "默认控图", ["flank"] = "绕后",
            ["watch flank"] = "防绕后", ["heaven"] = "高台/二楼", ["hell"] = "高台下", ["rafters"] = "高台",
            ["cubby"] = "凹槽", ["elbow"] = "弯道", ["catwalk"] = "小道", ["lit"] = "打残",
            ["tagged"] = "打中", ["low"] = "残血", ["one tap"] = "一枪头", ["one shot"] = "一枪死",
            ["one hp"] = "一滴血", ["clutch"] = "残局", ["wallbang"] = "穿点", ["crossfire"] = "交叉枪线",
            ["smoke"] = "封烟", ["one way smoke"] = "单向烟", ["flash"] = "闪光", ["ult"] = "大招",
            ["ultimate"] = "大招", ["orb"] = "能量球", ["drop me"] = "发把枪", ["vandal"] = "狂徒",
            ["phantom"] = "幻影", ["operator"] = "冥驹/大狙", ["op"] = "大狙", ["sheriff"] = "正义",
            ["spectre"] = "骇灵", ["guardian"] = "戍卫", ["marshal"] = "飞将", ["judge"] = "判官",
            ["bucky"] = "雄鹿", ["ghost"] = "鬼魅", ["classic"] = "标配", ["frenzy"] = "狂怒",
            ["stinger"] = "蜂刺", ["bulldog"] = "獠犬", ["odin"] = "奥丁", ["ares"] = "战神"
        };
        foreach (var (agent, zh) in Agents) g.TryAdd(agent, zh);
        return g;
    }

    static readonly Dictionary<string, string> ChineseVoiceLines = BuildChineseVoiceLines();
    static Dictionary<string, string> BuildChineseVoiceLines()
    {
        (string Zh, string En)[] items =
        [
            ("A包", "A site"), ("B包", "B site"), ("C包", "C site"),
            ("A包点", "A site"), ("B包点", "B site"), ("C包点", "C site"),
            ("A点", "A site"), ("B点", "B site"), ("C点", "C site"),
            ("去A", "go A"), ("去B", "go B"), ("去C", "go C"),
            ("在A", "on A"), ("在B", "on B"), ("在C", "on C"),
            ("打A", "hit A"), ("打B", "hit B"), ("打C", "hit C"),
            ("A大有人", "1 A main"), ("B大有人", "1 B main"), ("中路有人", "1 mid"),
            ("中路两个", "2 mid"), ("A点没人", "A clear"), ("B点没人", "B clear"), ("C点没人", "C clear"),
            ("高处有一个", "1 heaven"), ("二楼有一个", "1 heaven"), ("高台有人", "1 heaven"),
            ("低处有一个", "1 hell"), ("包点有人", "1 on site"), ("连接有人", "1 link"),
            ("大厅有人", "1 lobby"), ("楼梯有人", "1 stairs"), ("箱后有人", "1 behind box"),
            ("拐角有人", "1 corner"), ("他们在压中", "pushing mid"), ("有个绕后的", "1 flanking"),
            ("小心屁股", "watch flank"), ("小心绕后", "watch flank"), ("注意绕后", "watch flank"),
            ("架后面", "hold flank"), ("防守家方向有一个", "1 CT"),
            ("打得好", "nice"), ("打得漂亮", "wp"), ("可惜", "nt"), ("好枪", "ns"),
            ("干得漂亮", "gj"), ("谢谢", "ty"), ("没事", "np"), ("我的锅", "my bad"),
            ("我掉线了", "sorry dc"), ("我要挂机一会", "afk a bit"), ("轻松拿下", "ez"),
            ("能给我个皮肤吗", "can I get skin?"), ("能给我把枪吗", "can you drop me?"),
            ("发把枪", "drop me pls"), ("能丢个包给我吗", "drop spike pls"),
            ("给我个闪", "flash for me"), ("给个闪", "flash for me"), ("这里封烟", "smoke here"),
            ("给个单向烟", "one way smoke here"), ("掩护我", "cover me"), ("给我掩护", "cover me"),
            ("卖我", "bait me"), ("我接敌你补枪", "swing off my contact"), ("补掉他", "trade him"),
            ("我死了你补枪", "trade me"), ("我开大了", "ulting"), ("开大了", "ulting"),
            ("我要开大", "using ult"), ("别开大", "save ult"), ("大招好了", "ult ready"),
            ("留大招", "save ult"), ("给我治疗", "heal me"), ("抱团", "group up"),
            ("散开", "spread out"), ("撤", "fall back"), ("往后拉", "fall back"),
            ("搜角落", "check corners"), ("搜一下近点", "clear close"), ("静步", "walk"),
            ("慢慢走", "walk"), ("换弹", "reloading"), ("别动", "hold"), ("架住", "holding"),
            ("别露头", "don't peek"), ("别转点", "don't rotate"),
            ("经济局", "eco round"), ("这局省着点", "full save"), ("半起", "half buy"),
            ("全起", "full buy"), ("强起", "force buy"), ("对面经济局", "they're eco"),
            ("保枪", "save"), ("别强起", "don't force"), ("转点", "rotate"), ("换点", "rotate"),
            ("回防", "retake"), ("一波冲B", "rush B"), ("冲B", "rush B"), ("冲A", "rush A"),
            ("一波冲A", "rush A"), ("默认", "play default"), ("爆点", "execute"),
            ("我单摸", "I'm lurking"), ("搜点", "clearing"), ("下包", "plant"),
            ("我在下包", "planting"), ("拆包", "defuse"), ("我在拆包", "defusing, cover me"),
            ("强拆", "sticking"), ("别松手", "stick it"), ("松手别拆了", "get off spike"),
            ("他假拆", "fake defuse"), ("他摸包了", "he tapped"), ("他在蹲人", "camping"),
            ("穿点", "wallbang"), ("赌点", "they're stacked"), ("打交叉火力", "crossfire"),
            ("打残了", "he's lit"), ("他残血", "he's low"), ("打到一百二", "hit 120"),
            ("极残", "one tap"), ("一枪", "one shot"), ("打头了", "dinked, low"),
            ("还剩一个", "1 left"), ("最后一个", "last one"), ("最后一个在A", "last A"),
            ("最后一个在B", "last B"), ("最后一个在C", "last C"), ("我准备好了", "ready"),
            ("别急", "play slow"), ("小心狙", "watch OP"), ("有狙", "they have OP"),
            ("他们没枪", "they're eco"), ("我卡了", "lagging"), ("掉包了", "spike down")
        ];
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (zh, en) in items) map[NormalizeChinese(zh)] = en;
        return map;
    }

    static string NormalizeChinese(string text) =>
        Regex.Replace(text.Trim(), @"[\s，。,.!！?？~～、]+", "");

    public static bool TryDirectEnglish(string chinese, out string english) =>
        ChineseVoiceLines.TryGetValue(NormalizeChinese(chinese), out english!);

    public static string ExpandAbbreviations(string text) =>
        Regex.Replace(text, @"\b[A-Za-z]{2,5}\b", m => AbbrExpand.TryGetValue(m.Value, out var full) ? full : m.Value);

    public static bool TryParseHeroDamage(string text, out string chinese)
    {
        chinese = "";
        string s = text.Trim();
        var numMatch = Regex.Match(s, @"^([A-Za-z][A-Za-z0-9/\-]{1,14})\s+(\d{1,3})[\.!?\s]*$");
        if (numMatch.Success && Agents.TryGetValue(numMatch.Groups[1].Value, out var zhHero) &&
            int.TryParse(numMatch.Groups[2].Value, out int dmg))
        {
            if (dmg is >= 80 and <= 150) { chinese = $"打了 {zhHero} {dmg}（残血）"; return true; }
            if (dmg is >= 1 and <= 10) { chinese = $"{zhHero} 极残（一枪）"; return true; }
        }
        var oneMatch = Regex.Match(s, @"^([A-Za-z][A-Za-z0-9/\-]{1,14})\s+(?:one|1hp|low|lit)[\.!?\s]*$", RegexOptions.IgnoreCase);
        if (oneMatch.Success && Agents.TryGetValue(oneMatch.Groups[1].Value, out var zhAgent))
        {
            bool oneShot = s.EndsWith("one", StringComparison.OrdinalIgnoreCase) || s.Contains("1hp", StringComparison.OrdinalIgnoreCase);
            chinese = oneShot ? $"{zhAgent} 极残（一枪）" : $"{zhAgent} 残血";
            return true;
        }
        return false;
    }

    public static string AnnotateGlossary(string sourceEnglish, string chineseTranslation)
    {
        string low = sourceEnglish.ToLowerInvariant();
        var hits = new List<(int Len, string Base, string Tag)>();
        foreach (var (term, zhTerm) in GlossaryTerms)
        {
            if (chineseTranslation.Contains(zhTerm, StringComparison.Ordinal)) continue;
            string pattern = $@"(?<![a-z]){Regex.Escape(term.ToLowerInvariant())}(?![a-z])";
            if (Regex.IsMatch(low, pattern))
                hits.Add((term.Length, term.ToLowerInvariant(), $"{term.ToLowerInvariant()}={zhTerm}"));
        }
        if (hits.Count == 0) return chineseTranslation;

        hits.Sort((a, b) => b.Len.CompareTo(a.Len));
        var picked = new List<string>(2);
        var used = new List<string>(2);
        foreach (var (_, baseTerm, tag) in hits)
        {
            if (used.Any(u => baseTerm.Contains(u, StringComparison.Ordinal) || u.Contains(baseTerm, StringComparison.Ordinal)))
                continue;
            used.Add(baseTerm);
            picked.Add(tag);
            if (picked.Count == 2) break;
        }
        return picked.Count > 0 ? $"{chineseTranslation}（{string.Join("，", picked)}）" : chineseTranslation;
    }

    internal static string Translate(Callout clause) =>
        Phrases.TryGetValue(clause.English, out var phrase) ? phrase : Render(clause.Prefix, clause.Place);

    static string Render(string prefix, string place)
    {
        string location = place.Length > 2 && place[1] == ' '
            ? place[..2] + Places[place[2..]] : Places[place];
        string target = char.IsAsciiLetter(location[0]) ? " " + location : location;
        if (prefix.Length == 0) return "疑似" + target;
        if (prefix == "spike down") return location + "掉包了";
        foreach (var (word, chinese) in Counts)
            if (word == prefix) return location + chinese;

        bool negative = prefix.StartsWith("don't ", StringComparison.Ordinal);
        string action = negative ? prefix[6..] : prefix;
        if (action == "rotate" && place is "A" or "B" or "C") target = " " + place;
        return (negative ? "别" : "") + Actions[action] + target;
    }

    public static string Key(string body)
    {
        var key = Regex.Replace(body.Trim().Replace('’', '\''), @"[\s,，]+", " ")
            .TrimEnd('.', '!', '?', '。', '！', '？', ' ');
        // OCR can join "go B" into "goB". Require an uppercase site letter to avoid matching words like "gob".
        return key is ['g' or 'G', 'o', 'A' or 'B' or 'C'] ? key.Insert(2, " ") : key;
    }
    public static string Prompt(string body)
    {
        var words = Regex.Matches(body.ToLowerInvariant(), "[a-z]+").Select(m => m.Value).Distinct();
        var hints = words.Where(Terms.ContainsKey).Select(t => $"{t} 翻译成 {Terms[t]}");
        return "以下内容来自 VALORANT 队友的简短报点。保留人数、方向、否定和 A/B/C 点位。\n" +
            string.Join("\n", hints) + "\n将下列队友原话译成简体中文，只输出简短译文。\n" + body;
    }

    internal const int MaxEnglishPromptLength = 1200;
    const string ExampleHeading = "【风格示例】";
    // Keep counts, places and instructions out of examples. Lite can copy them into other calls.
    internal const string DefaultEnglishPrompt =
        "这是 VALORANT 国际服队内聊天。像真实玩家打字一样，尽可能简短、自然、口语化。\n" +
        "优先使用游戏术语和常见英文缩写。可省略不必要的主语和冠词，不必写完整句子。人数用阿拉伯数字。\n" +
        "保留原意、人数、方向、角色名、A/B/C 等点位、否定和不确定性。不添加原文没有的信息，不用生硬的书面语。\n" +
        ExampleHeading + "\n" +
        "这次我的锅 → my bad\n" +
        "我在赶来的路上 → omw\n" +
        "这波打得漂亮 → nice play\n" +
        "【示例结束】只模仿写法，所有信息以最后的原话为准。\n" +
        "将以下中文翻译为英语，只输出一行英文，不加引号、标签、解释或句末句号。";

    internal static string EnglishPrompt(string body, string? instructions = null)
    {
        // Avoid one-character matches such as 零 in a number and duplicate hints for 转点.
        var hints = Terms.Concat(Places)
            .Where(pair => pair.Value.Length > 1 && body.Contains(pair.Value, StringComparison.Ordinal))
            .DistinctBy(pair => pair.Value)
            .Select(pair => $"{pair.Value} 翻译成 {pair.Key}");
        var prompt = string.IsNullOrWhiteSpace(instructions) ? DefaultEnglishPrompt : instructions;
        // Preserve the built-in order. A custom prompt needs no placeholder or example section.
        int examples = prompt.IndexOf("\n" + ExampleHeading, StringComparison.Ordinal);
        string terms = string.Join("\n", hints);
        if (examples >= 0) prompt = prompt.Insert(examples, "\n" + terms);
        else if (terms.Length > 0) prompt = terms + "\n" + prompt;
        return prompt + "\n" + body;
    }
}
