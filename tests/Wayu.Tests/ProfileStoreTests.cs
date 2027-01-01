using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Wayu.Tests;

public sealed class ProfileStoreTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("WayuProfile-");
    string Home => root.FullName;
    string Backups => Path.Combine(Home, "history");
    string PathOf(string file) => Path.Combine(Home, file);
    string Read(string file) => File.ReadAllText(PathOf(file));
    void Write(string file, string text) => File.WriteAllText(PathOf(file), text);
    ProfileStore Store() => new(Home, Backups);
    public void Dispose() => root.Delete(true);

    const string Prompts = """{"Schema":1,"JapanMode":true,"EnglishPrompt":"legacy-only","Defaults":{"x":"old"}}""";
    const string Glossary = """{"Schema":1,"Terms":[{"Id":"custom"}]}""";

    [Fact]
    public void NewInstallSavesOnlyGeneralSettings()
    {
        var store = Store();
        var options = store.Open();
        Assert.True(options.TextEnabled && !options.TeamVoiceEnabled && !options.DictationEnabled);
        Assert.Equal(ModelAccounts.Defaults(), options.Services);
        Assert.Empty(root.GetFileSystemInfos());
        store.Save(options);
        store.Save(options);
        Assert.Equal("settings.json", Assert.Single(root.GetFileSystemInfos()).Name);
        Assert.Equal(options, Store().Open());
        AssertNoLanguageOverrides(Read("settings.json"));
    }

    static void AssertNoLanguageOverrides(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(1, doc.RootElement.GetProperty("SettingsSchema").GetInt32());
        foreach (string prop in new[] { "EnglishPrompt", "JapanesePrompt", "HongKongRules", "JapanRules",
            "PersonalTerms", "PromptDefaults", "TeamVoiceLanguage", "TermStyle", "ProfileRevision" })
            Assert.False(doc.RootElement.TryGetProperty(prop, out _), prop);
        Assert.DoesNotContain("legacy-only", json);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MigratesOnlyModeOnceAndPreservesGeneralSettingsAndRollbackFiles(bool japan)
    {
        var services = ModelAccounts.Defaults();
        var translation = services.Translation with { Credential = Guid.NewGuid() };
        services = services with { Translation = translation };
        var old = new Options
        {
            Services = services, SavedModels = new() { ["mt:deepseek"] = translation },
            Font = 21, PauseKey = 118, Chat = new(10, 20, 320, 160), ChatDisplay = "display-test",
            JapanMode = !japan, IncomingJapanese = true, TextEnabled = false, TeamVoiceEnabled = true, DictationEnabled = false,
            ChatNickname = "test-name", TeamInput = "test-cable", Microphone = "test-mic"
        };
        var settings = JsonSerializer.SerializeToNode(old)!.AsObject();
        settings["ProfileRevision"] = Guid.NewGuid().ToString("N");
        settings["EnglishPrompt"] = "legacy-only";
        settings["JapanesePrompt"] = "legacy-only";
        settings["HongKongRules"] = new JsonObject { ["VoiceWords"] = "legacy-only" };
        settings["JapanRules"] = new JsonObject { ["UseTerms"] = false };
        settings["PersonalTerms"] = new JsonArray("legacy-only");
        settings["TermStyle"] = "english";
        settings["TeamVoiceLanguage"] = "en";
        var prompts = JsonNode.Parse(Prompts)!;
        prompts["JapanMode"] = japan;
        Write("prompts.json", prompts.ToJsonString());
        Write("glossary.json", Glossary);
        Write("settings.json", settings.ToJsonString());
        Write("settings.previous.json", "older-build");

        var store = Store();
        var current = store.Open();
        Assert.Null(current.ProfileNotice);
        Assert.Equal(japan, current.JapanMode);
        Assert.False(current.ReadsChat);
        Assert.Equal(translation, current.SavedModels!["mt:deepseek"]);
        Assert.Equal(old with { JapanMode = japan, SavedModels = current.SavedModels }, current);
        AssertNoLanguageOverrides(Read("settings.json"));
        string backup = Assert.Single(Directory.GetDirectories(Backups));
        Assert.Equal(settings.ToJsonString(), File.ReadAllText(Path.Combine(backup, "settings.json")));
        Assert.Equal("older-build", Read("settings.previous.json"));

        store.Save(current with { JapanMode = !japan, TextEnabled = true });
        var reopened = Store().Open();
        Assert.Equal(!japan, reopened.JapanMode);
        Assert.True(reopened.ReadsChat);
        Assert.Equal(services, reopened.Services);
        AssertNoLanguageOverrides(Read("settings.previous.json"));
        AssertNoLanguageOverrides(Read("settings.json"));
        Assert.Equal(prompts.ToJsonString(), Read("prompts.json"));
        Assert.Equal(Glossary, Read("glossary.json"));
        Assert.Single(Directory.GetDirectories(Backups));
        Assert.Equal("settings.json", Path.GetFileName(Assert.Single(Directory.GetFiles(backup))));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("""{"Schema":1,"JapanMode":"false"}""")]
    [InlineData("""{"Schema":42,"JapanMode":false}""")]
    public void MissingOrUnreadablePersonalFilesCannotBlockGeneralSettings(string? prompts)
    {
        Write("settings.json", """{"JapanMode":true,"Model":"hy-mt3-plus","EnglishPrompt":"legacy-only"}""");
        if (prompts != null) Write("prompts.json", prompts);
        Write("glossary.json", "{");
        var store = Store();
        var options = store.Open();
        Assert.Null(options.ProfileNotice);
        Assert.True(options.JapanMode);
        Assert.False(options.NeedsMicrophone || options.TeamVoiceEnabled);
        Assert.Null(options.Services); // Preserve the existing legacy credential migration path.
        Assert.Equal("hy-mt3-plus", options.Model);
        store.Save(options with { Font = 24 });
        Assert.Equal(24, Store().Open().Font);
        AssertNoLanguageOverrides(Read("settings.json"));
        if (prompts == null) Assert.False(File.Exists(PathOf("prompts.json")));
        else Assert.Equal(prompts, Read("prompts.json"));
        Assert.Equal("{", Read("glossary.json"));
    }

    [Fact]
    public void MissingSettingsDoNotRestoreCredentialsOrAudioConsentFromOldBackups()
    {
        Write("prompts.json", Prompts);
        Write("settings.previous.json", """{"CableVoiceEnabled":true,"DictationEnabled":true,"Model":"hy-mt3-lite"}""");
        var options = Store().Open();
        Assert.True(options.JapanMode);
        Assert.False(options.TeamVoiceEnabled || options.DictationEnabled);
        Assert.Equal(ModelAccounts.Defaults(), options.Services);
        Assert.Equal(Prompts, Read("prompts.json"));
        AssertNoLanguageOverrides(Read("settings.json"));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("""{"SettingsSchema":2,"DictationEnabled":true}""")]
    [InlineData("""{"SettingsSchema":{},"CableVoiceEnabled":true}""")]
    public void BrokenOrFutureSettingsStayReadOnly(string json)
    {
        Write("settings.json", json);
        Write("prompts.json", Prompts);
        var store = Store();
        var settings = store.Open();
        Assert.Contains("暂停保存", settings.ProfileNotice);
        Assert.False(settings.NeedsMicrophone || settings.TeamVoiceEnabled);
        Assert.Throws<IOException>(() => store.Save(settings));
        Assert.Equal(json, Read("settings.json"));
        Assert.Equal(Prompts, Read("prompts.json"));
        Assert.False(Directory.Exists(Backups));
    }

    [Fact]
    public void AStaleWindowCannotOverwriteAnotherSave()
    {
        var first = Store();
        var second = Store();
        var original = first.Open();
        second.Save(second.Open() with { JapanMode = true });
        Assert.Throws<IOException>(() => first.Save(original));
        Assert.True(Store().Open().JapanMode);
    }

    [Fact]
    public void FailedFinalWriteLeavesPreviousSettingsInPlace()
    {
        var store = Store();
        var original = new Options { JapanMode = true, Services = ModelAccounts.Defaults() };
        store.Save(original);
        using (File.Open(PathOf("settings.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Record.Exception(() => store.Save(original with { JapanMode = false }));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }
        Assert.Equal(original, Store().Open());
        Assert.Empty(root.GetFiles("*.tmp"));
        store.Save(original with { JapanMode = false });
        Assert.False(Store().Open().JapanMode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolvesPendingLegacyTransactionBeforeImportingTheMode(bool committed)
    {
        string id = $"20261220-123456-{Guid.NewGuid():N}";
        string folder = Directory.CreateDirectory(Path.Combine(Backups, id)).FullName;
        File.WriteAllText(Path.Combine(folder, "prompts.json"), Prompts);
        File.WriteAllText(Path.Combine(folder, "glossary.json.absent"), "");
        File.WriteAllText(Path.Combine(folder, "personal.json"), "{}");
        Write("profile.pending", id);
        Write("settings.json", committed ? JsonSerializer.Serialize(new { ProfileRevision = id }) : "{}");
        Write("prompts.json", """{"Schema":1,"JapanMode":false}""");
        Write("glossary.json", Glossary);
        var options = Store().Open();
        Assert.Null(options.ProfileNotice);
        Assert.Equal(!committed, options.JapanMode);
        Assert.False(File.Exists(PathOf("profile.pending")));
        Assert.Equal(committed, File.Exists(PathOf("glossary.json")));
        Assert.Equal(committed, File.Exists(Path.Combine(folder, "personal.json")));
        Assert.Equal(!committed, File.Exists(Path.Combine(folder, "uncommitted.json")));
        Assert.Equal(options.JapanMode, Store().Open().JapanMode);
    }

    [Fact]
    public void IncompleteRollbackIsNotAppliedPartially()
    {
        string id = Guid.NewGuid().ToString("N");
        string folder = Directory.CreateDirectory(Path.Combine(Backups, id)).FullName;
        File.WriteAllText(Path.Combine(folder, "prompts.json"), Prompts);
        File.WriteAllText(Path.Combine(folder, "personal.json"), "{}");
        Write("profile.pending", id);
        Write("settings.json", "{}");
        Write("prompts.json", "in-progress");
        var store = Store();
        var options = store.Open();
        Assert.Throws<IOException>(() => store.Save(options));
        Assert.Equal("in-progress", Read("prompts.json"));
        Assert.Equal(id, Read("profile.pending"));
        Assert.Equal("{}", Read("settings.json"));
    }

    [Theory]
    [InlineData("local", 85, 85)]
    [InlineData("bailian", 110, 110)]
    [InlineData("silicon", 120, 110)]
    [InlineData("tencent", 135, 100)]
    [InlineData("deepseek", 110, 100)]
    public void VoiceOutputRateAndProviderPreferencesSurviveMigration(string backend, int savedRate, int effectiveRate)
    {
        Write("settings.json", new JsonObject{
            ["VoiceOutputBackend"]=backend, ["VoiceOutputSpeedPercent"]=savedRate,
            ["TeamInput"]="legacy-capture", ["TeamListenOutput"]="ear",
            ["Microphone"]="mic", ["VoiceOutputDevice"]="saved-output"
        }.ToJsonString());
        var store=Store();
        var o=store.Open();
        Assert.Equal(backend,o.VoiceOutputBackend);
        Assert.Equal(savedRate==120?110:savedRate,o.VoiceOutputSpeedPercent);
        Assert.Equal(effectiveRate,o.EffectiveVoiceOutputSpeed);
        Assert.Equal(("legacy-capture","ear","mic","saved-output"),(o.TeamInput,o.TeamListenOutput,o.Microphone,o.VoiceOutputDevice));
        Assert.Equal(effectiveRate,VoiceSynthesisCache.KeyFor(o,"A").SpeedPercent);
        store.Save(o);
        Assert.Equal(o,Store().Open());
        var next=o with {VoiceOutputBackend="local"};
        Assert.Equal(savedRate==120?110:savedRate,next.EffectiveVoiceOutputSpeed);
        Assert.Equal(savedRate==120?110:savedRate,o.VoiceOutputSpeedPercent);
    }

    [Fact]
    public void LatestTtsDefaultsAndRemovedDirectFieldsDoNotInheritOld120()
    {
        var o=Options.Decode("""{"VoiceOutputBackend":"bailian","VoiceOutputSpeedPercent":120,"DirectSendEnabled":true,"DirectSendKey":82,"DictationEnabled":true,"DictationKey":71}""");
        Assert.Equal(110,o.EffectiveVoiceOutputSpeed);
        Assert.Equal(110,(o with{VoiceOutputBackend="local"}).EffectiveVoiceOutputSpeed);
        Assert.Equal(110,new Options().EffectiveVoiceOutputSpeed);
        using var serialized=JsonDocument.Parse(JsonSerializer.Serialize(o));
        Assert.False(serialized.RootElement.TryGetProperty("DirectSendEnabled",out _));
        Assert.False(serialized.RootElement.TryGetProperty("DirectSendKey",out _));
        Assert.Equal(71,o.DictationKey);
    }

    [Theory]
    [InlineData("local",110)]
    [InlineData("bailian",110)]
    [InlineData("silicon",110)]
    [InlineData("tencent",100)]
    [InlineData("deepseek",100)]
    public void NewDefaultCacheRatesMatchBackendCapabilities(string backend,int expected)
    {
        var o=new Options{VoiceOutputBackend=backend};
        Assert.Equal(expected,VoiceSynthesisCache.KeyFor(o,"Two mid").SpeedPercent);
        Assert.Null(o.LocalVoiceSpeedPercent);Assert.Null(o.CloudVoiceSpeedPercent);
    }

    [Fact]
    public void ExplicitRatePreferencesAreIndependentAndMigrateWithOrderPrecedence()
    {
        var o=Options.Decode("""{"VoiceOutputSpeedPercent":115,"LocalVoiceSpeedPercent":125,"CloudVoiceSpeedPercent":105}""");
        Assert.Equal(105,o.VoiceOutputSpeedPercent);
        o.VoiceOutputBackend="local";Assert.Equal(125,o.EffectiveVoiceOutputSpeed);
        o.VoiceOutputSpeedPercent=120; // explicitly selected the old local default; retain it
        o.VoiceOutputBackend="tencent";Assert.Equal(105,o.VoiceOutputSpeedPercent);Assert.Equal(100,o.EffectiveVoiceOutputSpeed);
        o.VoiceOutputBackend="silicon";Assert.Equal(105,o.EffectiveVoiceOutputSpeed);
        o.VoiceOutputSpeedPercent=110; // explicitly selected the cloud default
        var raw=JsonSerializer.Serialize(o);
        Assert.Contains("\"LocalVoiceSpeedPercent\":120",raw);Assert.Contains("\"CloudVoiceSpeedPercent\":110",raw);
        Assert.DoesNotContain("\"VoiceOutputSpeedPercent\":",raw);
        Assert.Equal(o,Options.Decode(raw));
        var reversed=Options.Decode("""{"LocalVoiceSpeedPercent":125,"CloudVoiceSpeedPercent":105,"VoiceOutputSpeedPercent":115}""");
        Assert.Equal(125,reversed.LocalVoiceSpeedPercent);Assert.Equal(105,reversed.CloudVoiceSpeedPercent);
        var malformed=Options.Decode("""{"VoiceOutputSpeedPercent":"bad","LocalVoiceSpeedPercent":{},"CloudVoiceSpeedPercent":true,"DictationEnabled":true}""");
        Assert.True(malformed.DictationEnabled);Assert.Equal(110,malformed.EffectiveVoiceOutputSpeed);
        Assert.Equal(110,(malformed with{VoiceOutputBackend="local"}).EffectiveVoiceOutputSpeed);
    }

    [Fact]
    public void VoiceOutputDefaultsClampAndRoundTrip()
    {
        var old = Options.Decode("""{"DictationEnabled":true}""");
        Assert.Equal(110, old.VoiceOutputSpeedPercent);
        Assert.Equal(110, new Options().VoiceOutputSpeedPercent);
        Assert.False(old.CanVoiceOutput);
        Assert.True(old.UsesCloudVoiceOutput);
        Assert.Equal("Andy_v3.1", old.ActiveVoiceOutputVoice);
        Assert.Equal("Jasper", (old with { VoiceOutputVoice = "obsolete", VoiceOutputBackend = "local" }).ActiveVoiceOutputVoice);
        Assert.False(old.AutoGamePtt);
        Assert.Equal(0, old.VoiceOutputKey);
        old.DictationKey = 'R';
        Assert.Equal('R', old.EffectiveVoiceOutputKey);
        var o = old with { VoiceOutputEnabled = true, VoiceOutputKey = 'T', VoiceOutputDevice = "endpoint",
            VoiceOutputVoice = "Bella", VoiceOutputSpeedPercent = 500, VoiceOutputVolume = 1,
            VoiceOutputMonitor = false, VoiceOutputMonitorVolume = -1, GameVoiceKey=TalkKey.Mouse5 };
        Assert.Equal((135, 20, 0, 0), (o.VoiceOutputSpeedPercent, o.VoiceOutputVolume,
            o.VoiceOutputMonitorVolume, o.GamePttKey));
        Store().Save(o);
        Assert.Equal(o, Store().Open());
        Assert.True((o with { JapanMode = true }).CanVoiceOutput);
        Assert.False((o with { JapanMode = true, VoiceOutputBackend = VoiceTtsBackends.Local }).HasSupportedVoiceBackendForMode);
    }

    [Fact]
    public void GameOpenKeyMigratesOldOnAndOffWithoutSilentlyEnablingOrSerializingLegacyFlags()
    {
        string on=System.Text.Json.JsonSerializer.Serialize(Options.Decode("""{"VoiceOutputAutoPtt":true,"VoiceOutputPttKey":86}"""));
        using var doc=System.Text.Json.JsonDocument.Parse(on);
        Assert.True(doc.RootElement.TryGetProperty("GameVoiceKey",out var key));
        Assert.Equal(86,key.GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("VoiceOutputAutoPtt",out _));
        Assert.False(doc.RootElement.TryGetProperty("VoiceOutputPttKey",out _));
        string off=System.Text.Json.JsonSerializer.Serialize(Options.Decode("""{"VoiceOutputAutoPtt":false,"VoiceOutputPttKey":86}"""));
        using var offDoc=System.Text.Json.JsonDocument.Parse(off);
        Assert.False(offDoc.RootElement.TryGetProperty("GameVoiceKey",out var offKey)&&offKey.ValueKind==System.Text.Json.JsonValueKind.Number&&offKey.GetInt32()!=0);
    }

    [Theory]
    [InlineData("""{"VoiceOutputAutoPtt":true,"VoiceOutputPttKey":84}""",84)]
    [InlineData("""{"VoiceOutputAutoPtt":true}""",86)]
    [InlineData("""{"VoiceOutputAutoPtt":false,"VoiceOutputPttKey":84}""",0)]
    [InlineData("""{"VoiceOutputPttKey":84}""",0)]
    [InlineData("""{"VoiceOutputAutoPtt":true,"VoiceOutputPttKey":5}""",0)]
    [InlineData("""{"VoiceOutputAutoPtt":"true","VoiceOutputPttKey":86}""",0)]
    [InlineData("""{"GameVoiceKey":0,"VoiceOutputAutoPtt":true,"VoiceOutputPttKey":86}""",0)]
    [InlineData("""{"VoiceOutputAutoPtt":true,"VoiceOutputPttKey":86,"GameVoiceKey":0}""",0)]
    [InlineData("""{"GameVoiceKey":84,"VoiceOutputAutoPtt":true,"VoiceOutputPttKey":86}""",84)]
    [InlineData("""{"GameVoiceKey":"invalid","VoiceOutputAutoPtt":true,"VoiceOutputPttKey":86}""",0)]
    [InlineData("""{"GameVoiceKey":null,"VoiceOutputAutoPtt":true,"VoiceOutputPttKey":86}""",0)]
    public void GamePttMigrationNeverSilentlyEnablesUnsafeOldChoice(string json,int expected)
    {
        var o=Options.Decode(json);
        Assert.Equal(expected,o.GamePttKey);Assert.Equal(expected!=0,o.AutoGamePtt);
        var roundtrip=Options.Decode(System.Text.Json.JsonSerializer.Serialize(o));
        Assert.Equal(o,roundtrip);
    }

    [Fact]
    public void NewLocalDefaultAndMaximumAreSeparateFromApiAndExplicitPriorValues()
    {
        var o=Options.Decode("""{"VoiceOutputBackend":"local","VoiceOutputSpeedPercent":120}""");
        Assert.Equal(110,o.EffectiveVoiceOutputSpeed);
        Assert.Null(o.LocalVoiceSpeedPercent);
        o.VoiceOutputSpeedPercent=150;
        Assert.Equal(150,o.LocalVoiceSpeedPercent);
        Assert.Equal(150,VoiceSynthesisCache.KeyFor(o,"Two mid").SpeedPercent);
        o.VoiceOutputBackend="bailian";
        Assert.Equal(110,o.EffectiveVoiceOutputSpeed);
        o.VoiceOutputSpeedPercent=150;
        Assert.Equal(135,o.CloudVoiceSpeedPercent);
        o.VoiceOutputBackend="local";
        Assert.Equal(150,o.EffectiveVoiceOutputSpeed);
        var explicitOld=Options.Decode("""{"VoiceOutputBackend":"local","LocalVoiceSpeedPercent":120}""");
        Assert.Equal(120,explicitOld.EffectiveVoiceOutputSpeed);
    }

    [Theory]
    [InlineData("""{"VoiceOutputBackend":"local","LocalVoiceSpeedPercent":150,"CloudVoiceSpeedPercent":150}""",150,135)]
    [InlineData("""{"VoiceOutputBackend":"local","LocalVoiceSpeedPercent":180,"CloudVoiceSpeedPercent":70}""",150,85)]
    [InlineData("""{"VoiceOutputBackend":"local","VoiceOutputSpeedPercent":150}""",135,135)]
    [InlineData("""{"VoiceOutputBackend":"local","VoiceOutputSpeedPercent":140}""",135,135)]
    [InlineData("""{"VoiceOutputBackend":"local","LocalVoiceSpeedPercent":120}""",120,110)]
    [InlineData("""{"VoiceOutputBackend":"local","VoiceOutputSpeedPercent":120,"CloudVoiceSpeedPercent":125}""",110,125)]
    public void LocalAndCloudBoundsRoundtripOldExplicitAndLegacyGlobal(string json,int local,int cloud)
    {
        var o=Options.Decode(json);
        Assert.Equal(local,o.EffectiveVoiceOutputSpeed);
        Assert.Equal(local,VoiceSynthesisCache.KeyFor(o,"A").SpeedPercent);
        Assert.Equal(o,Options.Decode(JsonSerializer.Serialize(o)));
        o.VoiceOutputBackend="silicon";
        Assert.Equal(cloud,o.EffectiveVoiceOutputSpeed);
        Assert.Equal(cloud,VoiceSynthesisCache.KeyFor(o,"A").SpeedPercent);
        o.VoiceOutputBackend="deepseek";
        Assert.Equal(100,o.EffectiveVoiceOutputSpeed);
        o.VoiceOutputBackend="local";
        Assert.Equal(local,o.EffectiveVoiceOutputSpeed);
        o.VoiceOutputBackend="bailian";
        Assert.Equal(cloud,o.EffectiveVoiceOutputSpeed);
    }
}
