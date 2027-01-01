using System.Net.Http;

namespace Wayu;

internal sealed class ModelStore
{
    internal const string LegacyTarget = "Wayu/TokenHub";
    readonly Options options;
    readonly IModelVault vault;
    readonly Action<Options> persist;
    public ModelAccounts Current => options.Services ?? (MigrationPending ? ModelAccounts.LegacyTencent(options.Model) : ModelAccounts.Defaults());
    public bool MigrationPending => options.Services == null;
    public string? Warning { get; private set; }

    static string SlotKey(string provider, bool voice) => (voice ? "asr:" : "mt:") + provider;

    public ModelStore(Options options, IModelVault vault, Action<Options> persist)
    {
        this.options = options;
        this.vault = vault;
        this.persist = persist;
        if (options.SavedModels is { Count: > 0 } saved)
        {
            var valid = new Dictionary<string, ModelProfile>(StringComparer.Ordinal);
            foreach (var (key, profile) in saved)
            {
                if (profile == null) continue;
                bool isVoice = key.StartsWith("asr:", StringComparison.Ordinal);
                if (!isVoice && !key.StartsWith("mt:", StringComparison.Ordinal)) continue;
                try
                {
                    var resolved = ModelEndpoint.Resolve(profile, isVoice).Profile;
                    if (key == SlotKey(resolved.Provider, isVoice))
                        valid[key] = resolved;
                }
                catch (HubException) { }
            }
            options.SavedModels = valid.Count > 0 ? valid : null;
        }
        if (options.Services is { } services)
        {
            // Keep a valid sibling when one profile is missing or damaged. Never restore a shared key here.
            options.Services = new(Check(services.Translation, false), Check(services.Speech, true));
        }
        else Migrate();
    }

    static ModelEndpoint? TryResolve(ModelProfile? profile, bool voice)
    {
        if (profile == null || profile.IsUnconfiguredBailian) return null;
        try { return ModelEndpoint.Resolve(profile, voice); }
        catch (HubException) { return null; }
    }

    static bool IsValidUnconfiguredBailian(ModelProfile profile, bool voice) =>
        profile.IsUnconfiguredBailian &&
        profile.Protocol == (voice ? Providers.Bailian.AudioProtocol : Providers.Bailian.TextProtocol) &&
        Providers.ValidModel(profile.Model) && (!voice || ModelEndpoint.QwenSync(profile.Model));

    ModelProfile Check(ModelProfile? profile, bool voice)
    {
        if (profile != null)
        {
            if (IsValidUnconfiguredBailian(profile, voice)) return profile;
            try { return ModelEndpoint.Resolve(profile, voice).Profile; }
            catch (HubException) { }
        }
        Warning = "部分服务配置无效，请在「模型配置」中重新设置。";
        return ModelAccounts.Defaults().For(voice);
    }

    // Write and verify fresh targets before publishing their IDs in the atomic settings file.
    // Until both operations succeed, even an unrelated autosave must still describe the old setup.
    ModelProfile Stage(ModelEndpoint endpoint, string key, List<string> staged)
    {
        endpoint.ValidateCredential(key);
        Guid id = Guid.NewGuid();
        string target = endpoint.Target(id);
        if (!vault.Write(target, key)) throw new HubException("无法写入 Windows 凭据管理器。");
        staged.Add(target);
        if (vault.Read(target) != key) throw new HubException("无法核对已保存的密钥。");
        return endpoint.Profile with { Credential = id };
    }

    void Commit(ModelAccounts accounts, Dictionary<string, ModelProfile>? savedModels = null)
    {
        var updated = savedModels ?? options.SavedModels;
        try { persist(options with { Services = accounts, SavedModels = updated }); }
        catch (Exception) { throw new HubException("配置保存失败，原配置仍然有效。"); }
        options.Services = accounts;
        options.SavedModels = updated;
    }

    internal ModelProfile CurrentVoiceSynthesis => options.VoiceSynthesis ?? BailianTtsEndpoint.DefaultProfile();

    internal BailianTtsSynthesizer? CreateBailianTts(HttpClient? client = null)
    {
        if (options.VoiceOutputBackend is not (VoiceTtsBackends.Bailian or VoiceTtsBackends.Local)) return null;
        var profile = CurrentVoiceSynthesis;
        if (profile.Credential == Guid.Empty) return null;
        var endpoint = new BailianTtsEndpoint(profile);
        string key = vault.Read(endpoint.Target(profile.Credential)) ?? "";
        if (key.Length == 0) return null;
        endpoint.ValidateCredential(key);
        return new(endpoint, key, client);
    }

    internal ModelProfile CurrentExternalVoiceSynthesis(string provider) =>
        options.ExternalVoiceSynthesis?.GetValueOrDefault(provider)??ExternalVoiceEndpoint.DefaultProfile(provider);

    internal ICloudSpeechSynthesizer? CreateCloudVoiceSynthesis(HttpClient? client=null)
    {
        string provider=options.VoiceOutputBackend;
        if(provider==VoiceTtsBackends.Bailian)return CreateBailianTts(client);
        if(!VoiceTtsBackends.IsExternal(provider)||!options.HasSupportedVoiceBackend)return null;
        var p=CurrentExternalVoiceSynthesis(provider);
        if(p.Provider!=provider)throw new HubException("语音合成配置与所选厂商不匹配。",reason:"tts_backend_unsupported");
        if(p.Credential==Guid.Empty)return null;
        var endpoint=new ExternalVoiceEndpoint(p);
        string key=vault.Read(endpoint.Target(p.Credential))??"";
        if(key.Length==0)return null;
        endpoint.ValidateCredential(key);
        return new ExternalCloudTtsSynthesizer(endpoint,key,client);
    }

    internal bool VoiceSynthesisConfigured()
    {
        try { using var synth=CreateCloudVoiceSynthesis();return synth!=null; }
        catch (HubException) { return false; }
    }

    internal void ValidateVoiceDraft(string provider, string workspace, string key)
    {
        if (provider == VoiceTtsBackends.Bailian)
        {
            var current = CurrentVoiceSynthesis;
            var endpoint = new BailianTtsEndpoint(current with { Workspace = workspace });
            if (key.Length == 0 && current.Workspace == workspace && current.Credential != Guid.Empty)
                key = vault.Read(endpoint.Target(current.Credential)) ?? "";
            endpoint.ValidateCredential(key);
        }
        else
        {
            var current = CurrentExternalVoiceSynthesis(provider);
            var endpoint = new ExternalVoiceEndpoint(ExternalVoiceEndpoint.DefaultProfile(provider));
            if (key.Length == 0 && current.Provider == provider && current.Credential != Guid.Empty &&
                new ExternalVoiceEndpoint(current).Scope == endpoint.Scope)
                key = vault.Read(endpoint.Target(current.Credential)) ?? "";
            endpoint.ValidateCredential(key);
        }
    }

    internal void SaveExternalVoiceSynthesis(string provider,string replacementKey,bool clear, bool activate = false)
    {
        if(!VoiceTtsBackends.IsExternal(provider)||!VoiceTtsBackends.Supported(provider))
            throw new HubException("此合成方式尚不可用。",reason:"tts_backend_unsupported");
        var current=CurrentExternalVoiceSynthesis(provider);
        var profile=ExternalVoiceEndpoint.DefaultProfile(provider);
        var endpoint=new ExternalVoiceEndpoint(profile);
        ExternalVoiceEndpoint? old=null;
        if(current.Credential!=Guid.Empty&&current.Provider==provider)try{old=new(current);}catch(HubException){}
        string? previous=old?.Target(current.Credential),staged=null;
        try{
            if(!clear&&replacementKey.Length>0){
                endpoint.ValidateCredential(replacementKey);
                profile=profile with{Credential=Guid.NewGuid()};
                staged=endpoint.Target(profile.Credential);
                if(!vault.Write(staged,replacementKey)||vault.Read(staged)!=replacementKey)
                    throw new HubException("无法保存语音合成密钥。");
            }else if(!clear&&old?.Scope==endpoint.Scope)profile=profile with{Credential=current.Credential};
            else if(!clear&&current.Credential!=Guid.Empty)throw new HubException("请重新填写语音合成密钥。");
            var next=options.ExternalVoiceSynthesis==null?new Dictionary<string,ModelProfile>(StringComparer.Ordinal):new(options.ExternalVoiceSynthesis,StringComparer.Ordinal);
            next[provider]=profile;
            persist(options with{ExternalVoiceSynthesis=next, VoiceOutputBackend=activate ? provider : options.VoiceOutputBackend});
            if (activate) options.VoiceOutputBackend = provider;
            options.ExternalVoiceSynthesis=next;
        }catch(Exception ex){
            if(staged!=null)vault.Write(staged,"");
            if(ex is HubException)throw;
            throw new HubException("语音配置保存失败，原配置仍然有效。");
        }
        if(previous!=null&&current.Credential!=profile.Credential)vault.Write(previous,"");
    }

    IEnumerable<(string Label, string Slot, ModelEndpoint Endpoint, string Key)> ImportSources(string provider="bailian")
    {
        foreach (var (profile, voice) in new[] { (Current.Speech, true), (Current.Translation, false),
            (options.SavedModels?.GetValueOrDefault("asr:"+provider), true),
            (options.SavedModels?.GetValueOrDefault("mt:"+provider), false) })
        {
            if (profile?.Provider != provider || TryResolve(profile, voice) is not { } endpoint) continue;
            if(!(provider=="bailian"&&endpoint.OfficialBailian||provider=="silicon"&&endpoint.OfficialSilicon||provider=="tencent"&&endpoint.OfficialTencent||provider=="deepseek"&&endpoint.OfficialDeepSeek))continue;
            string key;
            try { key = ReadSaved(endpoint); endpoint.ValidateCredential(key); }
            catch (HubException) { continue; }
            yield return (voice ? "语音识别" : "翻译", SlotKey(provider, voice), endpoint, key);
        }
    }

    internal (string Workspace, string SourceLabel)? FindImportableBailianSource()
    {
        foreach (var item in ImportSources()) return (item.Endpoint.Profile.Workspace, item.Label);
        return null;
    }

    internal string? FindImportableExternalVoiceSource(string provider)
    {
        if(!VoiceTtsBackends.IsExternal(provider))return null;
        foreach(var item in ImportSources(provider))return item.Label;
        return null;
    }

    internal void ImportExternalVoiceSynthesis(string provider,string sourceSlot)
    {
        foreach(var item in ImportSources(provider))
            if(sourceSlot==item.Slot||sourceSlot==item.Label){
                SaveExternalVoiceSynthesis(provider,item.Key,false);return;
            }
        throw new HubException("未找到可导入的同厂商官方配置。");
    }

    internal void ImportBailianVoiceSynthesis(string sourceSlot)
    {
        foreach (var item in ImportSources())
            if (sourceSlot == item.Slot || sourceSlot == item.Label)
            {
                SaveVoiceSynthesis(item.Endpoint.Profile.Workspace, options.ActiveVoiceOutputModel, item.Key, false);
                return;
            }
        throw new HubException("未找到可导入的百炼配置。");
    }

    internal void SaveVoiceSynthesis(string workspace, string model, string replacementKey, bool clear, bool activate = false)
    {
        var current = CurrentVoiceSynthesis;
        BailianTtsEndpoint? old = null;
        if (current.Credential != Guid.Empty)
            try { old = new(current); } catch (HubException) { }
        string? previous = old?.Target(current.Credential);
        string? staged = null;
        var profile = BailianTtsEndpoint.DefaultProfile() with { Workspace = workspace.Trim(), Model = model.Trim() };
        if (!VoiceTtsCatalog.IsValidCloudModel(profile.Model)) throw new HubException("请检查合成模型。");
        try
        {
            if (profile.Workspace.Length > 0 || replacementKey.Length > 0)
            {
                var endpoint = new BailianTtsEndpoint(profile);
                profile = endpoint.Profile;
                if (!clear && replacementKey.Length != 0)
                {
                    endpoint.ValidateCredential(replacementKey);
                    profile = profile with { Credential = Guid.NewGuid() };
                    staged = endpoint.Target(profile.Credential);
                    if (!vault.Write(staged, replacementKey) || vault.Read(staged) != replacementKey)
                        throw new HubException("无法保存语音合成密钥。");
                }
                else if (!clear && old?.Scope == endpoint.Scope) profile = profile with { Credential = current.Credential };
            }
            if (!clear && old != null && profile.Credential == Guid.Empty)
                throw new HubException("更换业务空间时请重新填写密钥。");
            var next = options with { VoiceSynthesis = profile, VoiceOutputCloudVoice = options.VoiceOutputCloudVoice,
                VoiceOutputBackend = activate ? VoiceTtsBackends.Bailian : options.VoiceOutputBackend };
            persist(next);
            options.VoiceOutputBackend = next.VoiceOutputBackend;
            options.VoiceSynthesis = profile;
            options.VoiceOutputCloudVoice = next.VoiceOutputCloudVoice;
        }
        catch (Exception ex)
        {
            if (staged != null) vault.Write(staged, "");
            if (ex is HubException) throw;
            throw new HubException("语音配置保存失败，原配置仍然有效。");
        }
        if (previous != null && current.Credential != profile.Credential) vault.Write(previous, "");
    }

    void Migrate()
    {
        var staged = new List<string>();
        try
        {
            var old = vault.Read(LegacyTarget) ?? throw new HubException("无法读取旧密钥。");
            if (old.Length == 0) { options.Services = ModelAccounts.Defaults(); return; }
            var accounts = ModelAccounts.LegacyTencent(options.Model);
            var mt = Stage(ModelEndpoint.Resolve(accounts.Translation, false), old, staged);
            var asr = Stage(ModelEndpoint.Resolve(accounts.Speech, true), old, staged);
            Commit(new(mt, asr));
            Warning = null;
        }
        catch (HubException)
        {
            foreach (var target in staged) vault.Write(target, "");
            Warning = "旧密钥暂未分开保存。仍沿用原腾讯云配置，请检查凭据管理器或设置目录。";
        }
    }

    string ReadSaved(ModelEndpoint saved)
    {
        string target;
        if (MigrationPending && saved.OfficialTencent) target = LegacyTarget;
        else if (saved.Profile.Credential != Guid.Empty) target = saved.Target(saved.Profile.Credential);
        else return "";
        return vault.Read(target) ?? throw new HubException("无法读取 Windows 凭据管理器，请稍后重试。");
    }

    ModelEndpoint? FindSaved(ModelEndpoint target)
    {
        var active = TryResolve(Current.For(target.Voice), target.Voice);
        if (active != null && active.Scope == target.Scope) return active;
        if (options.SavedModels != null &&
            options.SavedModels.TryGetValue(SlotKey(target.Profile.Provider, target.Voice), out var remembered))
        {
            var endpoint = TryResolve(remembered, target.Voice);
            if (endpoint != null && endpoint.Scope == target.Scope) return endpoint;
        }
        return null;
    }

    ModelEndpoint? FindVendorSaved(string provider, bool voice)
    {
        var active = Current.For(voice);
        if (active.Provider == provider)
        {
            var resolved = TryResolve(active, voice);
            if (resolved != null) return resolved;
        }
        if (options.SavedModels != null &&
            options.SavedModels.TryGetValue(SlotKey(provider, voice), out var remembered))
            return TryResolve(remembered, voice);
        return null;
    }

    public ModelProfile Recall(string provider, bool voice)
    {
        var existing = FindVendorSaved(provider, voice);
        if (existing != null) return existing.Profile;
        var active = Current.For(voice);
        if (active.Provider == provider) return active;
        return Providers.Find(provider, voice)!.Preset(voice);
    }

    public string Read(ModelEndpoint endpoint)
    {
        if (endpoint.Profile.LocalWithoutKey) return "";
        var saved = FindSaved(endpoint);
        return saved == null ? "" : ReadSaved(saved);
    }

    public bool HasSavedKey(ModelEndpoint endpoint)
    {
        if (endpoint.Profile.LocalWithoutKey) return true;
        var saved = FindSaved(endpoint);
        if (saved == null) return false;
        try { return ReadSaved(saved).Length > 0; }
        catch (HubException) { return false; }
    }

    public bool Configured(bool voice)
    {
        var endpoint = TryResolve(Current.For(voice), voice);
        if (endpoint == null) return false;
        if (endpoint.Profile.LocalWithoutKey) return true;
        try { return ReadSaved(endpoint).Length > 0; }
        catch (HubException) { return false; }
    }

    static bool SameKeyOrigin(ModelEndpoint source, ModelEndpoint destination) =>
        source.OfficialTencent && destination.OfficialTencent ||
        source.OfficialDeepSeek && destination.OfficialDeepSeek ||
        source.OfficialSilicon && destination.OfficialSilicon ||
        source.OfficialBailian && destination.OfficialBailian && source.Profile.Workspace == destination.Profile.Workspace;

    internal ModelProfile? FindCopyableSibling(ModelProfile draft, bool destinationVoice)
    {
        var source = Current.For(!destinationVoice);
        if (source.Credential == Guid.Empty || source.Provider != draft.Provider) return null;
        if (draft.Provider == "bailian" && draft.Workspace.Length == 0 && draft.Address.Length == 0)
            draft = draft with { Workspace = source.Workspace, Address = source.Address };
        try
        {
            var target = ModelEndpoint.Resolve(draft, destinationVoice, requireModel: false);
            CopySiblingKey(destinationVoice, target, source.Credential);
            return source;
        }
        catch (HubException) { return null; }
    }

    public bool CanCopyTranslationKey(ModelEndpoint? destination) =>
        destination is { Voice: true } && FindCopyableSibling(destination.Profile, true) != null;

    public string CopyTranslationKey(ModelEndpoint destination) =>
        CopySiblingKey(true, destination, Current.Translation.Credential);

    internal string CopySiblingKey(bool destinationVoice, ModelEndpoint destination, Guid expectedSourceCredential)
    {
        var source = TryResolve(Current.For(!destinationVoice), !destinationVoice);
        if (source == null || expectedSourceCredential == Guid.Empty || source.Profile.Credential != expectedSourceCredential ||
            destination.Voice != destinationVoice || !SameKeyOrigin(source, destination))
            throw new HubException("请重新选择密钥。两项必须使用相同的官方服务地址和业务空间。");
        string key = ReadSaved(source);
        source.ValidateCredential(key);
        destination.ValidateCredential(key);
        return key;
    }

    public ModelClient Client(bool voice)
    {
        var profile = Current.For(voice);
        if (profile.IsUnconfiguredBailian) return ModelClient.Unconfigured(voice);
        var endpoint = ModelEndpoint.Resolve(profile, voice);
        return new ModelClient(endpoint, endpoint.Profile.LocalWithoutKey ? "" : ReadSaved(endpoint));
    }

    public void Save(ModelEndpoint draft, string replacement, bool clear)
    {
        if (MigrationPending) Migrate();
        if (MigrationPending) throw new HubException(Warning!);
        var endpoint = ModelEndpoint.Resolve(draft.Profile, draft.Voice);
        var activePrevious = TryResolve(Current.For(draft.Voice), draft.Voice);
        var slotPrevious = FindSaved(endpoint);
        var vendorPrevious = FindVendorSaved(endpoint.Profile.Provider, draft.Voice);
        var next = endpoint.Profile with { Credential = Guid.Empty };
        var staged = new List<string>();
        if (clear && slotPrevious == null) throw new HubException("请先还原地址，再清除已保存的密钥。");
        try
        {
            if (!clear && !endpoint.Profile.LocalWithoutKey)
            {
                if (replacement.Length > 0) next = Stage(endpoint, replacement, staged);
                else
                {
                    endpoint.ValidateCredential(Read(endpoint));
                    next = next with { Credential = slotPrevious!.Profile.Credential };
                }
            }
            var nextSaved = options.SavedModels != null
                ? new Dictionary<string, ModelProfile>(options.SavedModels, StringComparer.Ordinal)
                : new Dictionary<string, ModelProfile>(StringComparer.Ordinal);
            if (activePrevious != null)
                nextSaved[SlotKey(activePrevious.Profile.Provider, draft.Voice)] = activePrevious.Profile;
            nextSaved[SlotKey(next.Provider, draft.Voice)] = next;
            Commit(Current.Change(draft.Voice, next), nextSaved);
        }
        catch
        {
            foreach (var target in staged) vault.Write(target, "");
            throw;
        }

        Warning = null;
        if (vendorPrevious != null)
        {
            var old = vendorPrevious.Profile.Credential;
            if (old != Guid.Empty && old != next.Credential && !vault.Write(vendorPrevious.Target(old), ""))
                Warning = "新设置已生效，但旧凭据未能删除，请在 Windows 凭据管理器中检查。";
        }
    }
}
