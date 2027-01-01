using System.Net.Http;
using System.Text.Json;

namespace Wayu.Tests;

public partial class VoiceTests
{
    [Theory]
    [InlineData("ジェット", "杰特")]
    [InlineData("キルジョイ", "奇乐")]
    [InlineData("スモーク", "烟")]
    [InlineData("スパイク落ちた", "掉包")]
    [InlineData("アタッカースポーン", "匪家")]
    [InlineData("ナイストライ", "可惜")]
    public void JapaneseDictionaryMatchesWholeTermsOnlyInJapanMode(string line, string target)
    {
        var japan = PhraseFixtures.CloudOnlyPlan(new Options { JapanMode = true });
        Assert.Equal((line, target), Assert.Single(japan.IncomingTerms.Match(line, false)));
        Assert.Empty(PhraseFixtures.CloudOnlyPlan().IncomingTerms.Match(line, false));
    }

    [Theory]
    [InlineData("ジェットに120入れた、まだ生きてる。", "杰特")]
    [InlineData("レイズに ８０ 入れた", "雷兹")]
    [InlineData("Jettに35入れた", "杰特")]
    [InlineData("ジェットにヒール入れた", "治疗")]
    [InlineData("Aにスモーク入れた", "烟")]
    [InlineData("箱に120入れた", null)]
    [InlineData("NotJettに80入れた", null)]
    public void JapaneseDamageReportsGetLiteralTermsWithoutInferredDamage(string text, string? target)
    {
        var plan = PhraseFixtures.CloudOnlyPlan(new Options { JapanMode = true });
        var (prompt, hits) = plan.Compose(text, Source.Voice);
        if (target == null) Assert.Empty(hits);
        else Assert.Contains(hits, hit => hit.Target == target);
        Assert.DoesNotContain(hits, hit => hit.Source == "入れた" || hit.Target == "造成伤害");
        Assert.EndsWith(text, prompt);
    }

    [Fact]
    public void JapaneseModelFormatsUseTheSameInstructionAndDictionary()
    {
        var plan = PhraseFixtures.CloudOnlyPlan(new Options { JapanMode = true });
        const string line = "ジェット one HP";
        var domain = plan.Compose(line, Source.Voice, TranslationFormat.QwenMt);
        var plain = plan.Compose(line, Source.Voice);
        Assert.Equal(plan.Instruction(Source.Voice), domain.Prompt);
        Assert.True(domain.Prompt.All(char.IsAscii));
        Assert.Equal(new[] { ("ジェット", "杰特"), ("one HP", "一滴") }, domain.Hits);
        Assert.Equal(domain.Hits, plain.Hits);
        Assert.Contains("ジェット -> 杰特", plain.Prompt);
        Assert.EndsWith(domain.Prompt + "\n" + line, plain.Prompt);
        Assert.NotEqual(domain.Prompt, plan.Instruction(Source.Dictation));
        Assert.Empty(plan.Compose("等一下", Source.Dictation).Hits);
    }

    [Fact]
    public async Task JapanSessionSupportsChatWhenEnabledAndSkipsWhenDisabled()
    {
        var disabled = new Options { JapanMode = true, TextEnabled = false, TeamVoiceEnabled = true };
        using var http = new HttpClient(new Fake((_, _, _) => throw new InvalidOperationException()));
        var skipped = new LiveSession(disabled, new ModelServices("demo", client: http), _ => Assert.Fail(), _ => {}, Assert.Fail, default, PhraseFixtures.CloudOnlyPack)
        {
            CreateOcr = () => throw new InvalidOperationException(),
            FindScreen = _ => throw new InvalidOperationException(),
            OpenCapture = (_, _) => throw new InvalidOperationException(),
            RunAudio = (_, _) => Task.CompletedTask
        };
        Assert.False(skipped.ReadsChat);
        await skipped.RunAsync();
        Assert.Equal(0, skipped.Scans);

        var enabled = new Options { JapanMode = true, TextEnabled = true, ChatChineseFilter = true };
        List<Message> shown = [];
        List<string> prompts = [];
        using var chatHttp = new HttpClient(new Fake((_, root, _) =>
        {
            var text = root.GetProperty("messages")[0].GetProperty("content").GetString()!;
            prompts.Add(text);
            return Task.FromResult(Translated("A大两个"));
        }));
        var session = new LiveSession(enabled, new ModelServices("demo", client: chatHttp), shown.Add, _ => {}, Assert.Fail, default, PhraseFixtures.CloudOnlyPack);
        Assert.True(session.ReadsChat);
        // Traditional Chinese chat UI with Japanese player nicknames and Japanese/English messages
        var parsed = ChatParser.Parse(["(隊伍) たろう#JP1: ジェット A main に二人", "(所有玩家) ユキ: 别急，慢打"]);
        Assert.Equal(2, parsed.Count);
        Assert.Equal(("隊伍", "たろう#JP1", "ジェット A main に二人"), (parsed[0].Channel, parsed[0].Speaker, parsed[0].Body));
        Assert.Equal(("所有玩家", "ユキ", "别急,慢打"), (parsed[1].Channel, parsed[1].Speaker, parsed[1].Body));
        await session.Translator.ChatAsync(parsed[0], 1);
        await session.Translator.ChatAsync(parsed[1], 2); // Chinese chat filtered when ChatChineseFilter=true
        var msg = Assert.Single(shown);
        Assert.Equal(Source.Chat, msg.Source);
        Assert.Equal("たろう#JP1", msg.Speaker);
        Assert.Equal("A大两个", msg.Translation);
        Assert.Equal(CaptionLanguage.Japanese, msg.OriginalLanguage);
        Assert.Contains("ジェット -> 杰特", Assert.Single(prompts));
    }

    [Fact]
    public void JapanChatCorrectionAllowsSingleKanaImprovement()
    {
        var old = new ChatLine("隊伍", "たろう", "ヘブンに一人")
        {
            Evidence = new([.98f, .70f, .99f, .99f, .99f, .99f], [.95f, .95f, .95f], true) { SpeakerSample = 1 }
        };
        var better = new ChatLine("隊伍", "たろう", "ヘフンに一人")
        {
            Evidence = new([.98f, .96f, .99f, .99f, .99f, .99f], [.95f, .95f, .95f], true) { SpeakerSample = 2 }
        };
        Assert.True(ChatTracker.BetterBody(old, better));
    }

    [Fact]
    public void JapanTtsNormalizerCatalogCacheAndLocalGuard()
    {
        Assert.Equal("設置するからカバーして", TtsTextNormalizer.Normalize("設置するからカバーして", japan: true));
        Assert.Equal("Bに2人、80入れた", TtsTextNormalizer.Normalize("Bに2人、80入れた", japan: true));
        Assert.Equal("", TtsTextNormalizer.Normalize("/all テスト", japan: true));
        Assert.Equal("", TtsTextNormalizer.Normalize("！！", japan: true));
        Assert.Equal("Ono Anna", VoiceTtsCatalog.ResolveCloudVoice(null, VoiceTtsCatalog.BailianQwen3Tts, japan: true).Id);
        Assert.Equal("Aiden", VoiceTtsCatalog.ResolveCloudVoice(null, VoiceTtsCatalog.BailianQwen3Tts, japan: false).Id);
        Assert.Equal("Ono Anna", (new Options
        {
            JapanMode = true,
            VoiceSynthesis = new() { Provider = "bailian", Protocol = VoiceTtsCatalog.BailianProtocol, Model = VoiceTtsCatalog.BailianQwen3Tts },
            VoiceOutputCloudVoice = "Ono Anna"
        }).ActiveVoiceOutputVoice);

        var hkKey = VoiceSynthesisCache.KeyFor(new Options { JapanMode = false }, "120");
        var jpKey = VoiceSynthesisCache.KeyFor(new Options { JapanMode = true }, "120");
        Assert.NotEqual(hkKey, jpKey);

        var jpLocal = new Options { JapanMode = true, DictationEnabled = true, VoiceOutputEnabled = true, VoiceOutputBackend = VoiceTtsBackends.Local };
        Assert.False(jpLocal.HasSupportedVoiceBackendForMode);
        var report = VoiceOutputCheck.Evaluate(jpLocal, new(TtsModelStatus.Ready, "dir", null), [new("sp", "耳机", "Audio", false, true)]);
        Assert.False(report.Passed);
        Assert.Equal("tts_backend_unsupported", report.LogReason);
    }

    [Fact]
    public async Task JapanCloudTtsSendsJapaneseLanguageHintsAndTypes()
    {
        string? audio31Body = null;
        using var h1 = new HttpClient(new BailianTtsSynthesizerTests.Handler(req =>
        {
            audio31Body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return BailianTtsSynthesizerTests.StreamResponse();
        }));
        using var s1 = new BailianTtsSynthesizer(new(BailianTtsEndpoint.DefaultProfile() with { Workspace = "llm-test" }), "demo-key", h1);
        var a1 = await s1.SynthesizeAsync("設置するからカバーして", new("Andy_v3.1", 110, Japan: true), default);
        Assert.False(a1.IsEmpty);
        using var a1Doc = JsonDocument.Parse(audio31Body!);
        Assert.Equal("ja", a1Doc.RootElement.GetProperty("input").GetProperty("language_hints")[0].GetString());
        Assert.Equal("設置するからカバーして", a1Doc.RootElement.GetProperty("input").GetProperty("text").GetString());

        string? qwen3Body = null;
        using var h2 = new HttpClient(new BailianTtsSynthesizerTests.Handler(req =>
        {
            qwen3Body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            byte[] wave = WaveTtsPayloadTests.Wav(Enumerable.Repeat((byte)50, 2400).ToArray(), qwen: true);
            string waveChunk = "data: " + JsonSerializer.Serialize(new { output = new { audio = new { data = Convert.ToBase64String(wave) } } }) + "\n\n";
            return new() { Content = new StringContent(waveChunk + "data: {\"output\":{\"finish_reason\":\"stop\"},\"usage\":{\"input_tokens\":11,\"output_tokens\":42}}\n\n", System.Text.Encoding.UTF8, "text/event-stream") };
        }));
        using var s2 = new BailianTtsSynthesizer(new(BailianTtsEndpoint.DefaultProfile() with { Workspace = "llm-test", Model = VoiceTtsCatalog.BailianQwen3Tts }), "demo-key", h2);
        var a2 = await s2.SynthesizeAsync("設置するからカバーして", new("Ono Anna", 100, Japan: true), default);
        Assert.False(a2.IsEmpty);
        using var a2Doc = JsonDocument.Parse(qwen3Body!);
        Assert.Equal("Japanese", a2Doc.RootElement.GetProperty("input").GetProperty("language_type").GetString());
        Assert.Equal("Ono Anna", a2Doc.RootElement.GetProperty("input").GetProperty("voice").GetString());
        Assert.Equal("設置するからカバーして", a2Doc.RootElement.GetProperty("input").GetProperty("text").GetString());
    }

    [Fact]
    public async Task JapanVoiceAndDictationKeepTheirOwnPromptsCachesAndClipboard()
    {
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        var messages = new List<Message>();
        var prompts = new List<string>();
        var clips = new Queue<string>(["ジェット one HP", "two mid", "我来守", "等一下", "等一下"]);
        using var http = new HttpClient(new Fake((_, root, _) =>
        {
            if (root.TryGetProperty("data", out _)) return Task.FromResult(Transcript(clips.Dequeue()));
            var text = root.GetProperty("messages")[0].GetProperty("content").GetString()!;
            prompts.Add(text);
            return Task.FromResult(Translated(text.EndsWith("等一下") ? "待って！" : "模拟译文。"));
        }));
        var options = new Options { JapanMode = true, TeamVoiceChineseFilter = false };
        var translator = new LiveSession(options, new("demo", client: http), messages.Add, _ => {}, Assert.Fail, default, PhraseFixtures.CloudOnlyPack).Translator;
        await translator.VoiceAsync(Spoken());
        await translator.VoiceAsync(Spoken());
        await translator.VoiceAsync(Spoken());
        await translator.DictateAsync(Spoken(), presses.Begin());
        await translator.DictateAsync(Spoken(), presses.Begin());
        var plan = PhraseFixtures.CloudOnlyPlan(options);
        Assert.Equal(new[] {
            plan.Compose("ジェット one HP", Source.Voice).Prompt,
            plan.Compose("two mid", Source.Voice).Prompt,
            plan.Compose("等一下", Source.Dictation).Prompt
        }, prompts);
        Assert.Contains("ジェット -> 杰特", prompts[0]);
        Assert.DoesNotContain("ジェット", prompts[1]);
        Assert.Equal(plan.Instruction(Source.Dictation) + "\n等一下", prompts[2]);
        Assert.True(messages[2].OriginalOnly);
        Assert.Equal(new[] { "模拟译文", "模拟译文", "我来守", "待って！", "待って！" }, messages.Select(m => m.Translation));
        Assert.Equal(["待って！", "待って！"], clipboard.Writes);
        Assert.True(messages[^1].JapaneseOutput);
    }

    [Theory]
    [InlineData("ジェットは A main", ActionKind.Translate)]
    [InlineData("ﾍﾌﾞﾝに二人", ActionKind.Translate)]
    [InlineData("設置", ActionKind.Translate)]
    [InlineData("解除！", ActionKind.Translate)]
    [InlineData("敵発見", ActionKind.ShowOriginal)]
    [InlineData("下水道", ActionKind.ShowOriginal)]
    [InlineData("等我 mid スモーク", ActionKind.Translate)]
    [InlineData("等我 mid 裏", ActionKind.ShowOriginal)]
    [InlineData("watch flank", ActionKind.Translate)]
    [InlineData("去中央看看", ActionKind.ShowOriginal)]
    [InlineData("先别解除警报", ActionKind.ShowOriginal)]
    [InlineData("[無音]", ActionKind.Ignore)]
    [InlineData("<|nospeech|>", ActionKind.Ignore)]
    public void JapanRouting(string text, ActionKind expected)
    {
        var japan = PhraseFixtures.CloudOnlyPlan(new Options { JapanMode = true });
        Assert.Equal(expected, Language.ClassifyIncoming(text, Source.Voice, japan, out _, out _, out _));
        Assert.Equal(ActionKind.ShowOriginal,
            Language.ClassifyIncoming("ジェットは A main", Source.Voice, null, out _, out _, out _));
    }

    [Theory]
    [InlineData("了解。")]
    [InlineData("解除！")]
    [InlineData("設置？")]
    [InlineData("敵発見!")]
    [InlineData("裏取り注意。")]
    public void JapaneseCalloutsAllowFinalPunctuation(string value) =>
        Assert.True(TranslationPlan.ValidDictation(value, "测试原文", true));

    [Theory]
    [InlineData("了解。", "了解")]
    [InlineData("等一下！", "等一下")]
    [InlineData("待って？", "待って。")]
    public void JapanesePunctuationDoesNotTurnAnEchoIntoATranslation(string result, string original) =>
        Assert.False(TranslationPlan.ValidDictation(result, original, true));

    [Theory]
    [InlineData("/all 待って")]
    [InlineData("／all 待って")]
    [InlineData("等一下")]
    [InlineData("翻译结果：待って")]
    [InlineData("let's go")]
    [InlineData("待って\n説明")]
    public void UnsafeOrWrongLanguageIsNotJapanese(string value) =>
        Assert.False(TranslationPlan.ValidDictation(value, "等一下", true));

    [Fact]
    public void JapanUsesTheSameNamesForVoiceRecognitionAndBothTranslationDirections()
    {
        var japan = PhraseFixtures.CloudOnlyPlan(new Options { JapanMode = true });
        var team = japan.Speech(false);
        Assert.Equal(["ja", "en", "zh"], team.Languages!);
        Assert.Contains("ジェット", team.Vocabulary!);
        Assert.Contains("Jett", team.Vocabulary!);
        Assert.Contains("捷风", team.Vocabulary!);
        Assert.Contains(("ジェット", "杰特"), japan.IncomingTerms.Match("ジェットに一人", false));
        Assert.Contains(("Jett", "杰特"), japan.IncomingTerms.Match("Jett one HP", false));

        var dictate = japan.Speech(true);
        Assert.Equal(["zh"], dictate.Languages!);
        Assert.Contains("捷风", dictate.Vocabulary!);
        Assert.DoesNotContain("ジェット", dictate.Vocabulary!);
        Assert.Contains(("捷风", "ジェット"), japan.OutgoingTerms.Match("捷风在中路", true));
        Assert.Contains(("捷风", "Jett"), PhraseFixtures.CloudOnlyPlan().OutgoingTerms.Match("捷风在中路", true));
    }

    [Fact]
    public void LegacyJapanControlsCannotReplacePromptsOrDisableTermsAndSpeechHints()
    {
        var options = JsonSerializer.Deserialize<Options>("""
            {
              "JapanMode": true,
              "JapanesePrompt": "old output",
              "JapanRules": { "VoicePrompt": "old input", "UseTerms": false, "UseSpeechContext": false, "UseHotwords": false },
              "Rules": { "VoiceWords": "特別", "VoiceContext": "old hint" },
              "PersonalTerms": [{ "Chinese": "替代词", "Japanese": "ジェット" }]
            }
            """)!;
        var plan = PhraseFixtures.CloudOnlyPlan(options);
        var expected = PhraseFixtures.CloudOnlyPlan(new Options { JapanMode = true });
        Assert.Equal(expected.Compose("ジェット", Source.Voice).Prompt, plan.Compose("ジェット", Source.Voice).Prompt);
        Assert.Equal(expected.Compose("捷风", Source.Dictation).Prompt, plan.Compose("捷风", Source.Dictation).Prompt);
        Assert.Equal(expected.Speech(false).Context, plan.Speech(false).Context);
        Assert.Equal(expected.Speech(false).Vocabulary, plan.Speech(false).Vocabulary);
        Assert.Contains(("ジェット", "杰特"), plan.IncomingTerms.Match("ジェット", false));
    }

    [Fact]
    public void UnsupportedVoiceKeyPressTriggersPromptOncePerPress()
    {
        var o = new Options
        {
            JapanMode = true,
            DictationEnabled = true,
            DictationKey = 0x54,
            VoiceOutputKey = 0x59,
            VoiceOutputEnabled = false,
            VoiceOutputBackend = VoiceTtsBackends.Local
        };
        Assert.NotNull(VoiceOutputCheck.UnsupportedBackendMessage(o));
        int downKey = 0x59;
        int prompts = 0;
        var keys = new MicrophoneKeys(o, code => code == downKey, blockedVoiceKey: () => prompts++);
        // Key already held on startup must not spuriously prompt.
        Assert.Null(keys.Next(new CancellationToken(canceled: true)));
        Assert.Equal(0, prompts);
        // Release, then press again: prompts exactly once while held.
        downKey = 0;
        Assert.Null(keys.Next(new CancellationToken(canceled: true)));
        downKey = 0x59;
        Assert.Null(keys.Next(new CancellationToken(canceled: true)));
        Assert.Null(keys.Next(new CancellationToken(canceled: true)));
        Assert.Equal(1, prompts);
        // Release and press a second time: prompts again.
        downKey = 0;
        Assert.Null(keys.Next(new CancellationToken(canceled: true)));
        downKey = 0x59;
        Assert.Null(keys.Next(new CancellationToken(canceled: true)));
        Assert.Equal(2, prompts);
    }
}
