using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace Wayu;

public partial class ModelCard : UserControl
{
    internal sealed record ModelChoice(string Id, bool Recommended)
    {
        public string Scenario => Id switch
        {
            Providers.SiliconHunyuan or Providers.SiliconSenseVoice => "免费试用",
            Providers.QwenAsr or Providers.QwenAudioAsr or Providers.SiliconQwenAsr => "多语转写",
            Providers.HyAsr or Providers.DeepSeekAsr => "语音转写",
            "qwen-mt-flash" or "hy-mt3-pro" or "hy-mt3-lite" => "专用翻译",
            "deepseek-v4-pro" => "复杂语境",
            _ => "日常对话"
        };
        public override string ToString() => Id;
    }

    ModelStore store = null!;
    Action saved = null!;
    LogScope log;
    bool voice, loading, replacing;
    Guid? copyFrom;
    Provider[] vendors = [];
    string protocol = "";
    internal ModelCard? Sibling { get; set; }
    internal Action? DraftChanged { get; set; }
    CancellationTokenSource? request;
    internal Func<ModelClient, CancellationToken, Task<(string Text, long Ms)>> Probe
    {
        get => ProbeFor(japan);
        set => customProbe = value;
    }
    Func<ModelClient, CancellationToken, Task<(string Text, long Ms)>>? customProbe;
    internal Func<ModelClient, CancellationToken, Task<(string Text, long Ms)>> ProbeFor(bool listenJapanese) =>
        customProbe ?? ((service, ct) => ConnectionTest.RunAsync(service, ct, japan: listenJapanese));

    bool japan;
    public ModelCard()
    {
        InitializeComponent();
        More.SizeChanged += (_, _) => Motion.RotateGlyph(More, Advanced.Visibility == Visibility.Visible, false);
    }
    internal void SetMode(bool jp, bool outgoingJapanese)
    {
        japan = jp;
        Title.ToolTip = (voice ? "队友语音和" : jp ? "日英译中和" : "英语译中和") +
            (outgoingJapanese ? "中译日" : "中译英");
        Test.ToolTip = voice ? $"发送内置{(jp ? "日文" : "英文")}测试音频，可能计费。不会打开麦克风或队友声道。" :
            jp ? "发送固定日英混合短句，可能计费。" : "发送固定英文短句，可能计费。";
    }

    internal void Attach(bool speech, ModelStore settings, Action onSaved, LogScope scope)
    {
        voice = speech;
        store = settings;
        saved = onSaved;
        log = scope;
        loading = true;
        vendors = Providers.All.Where(p => !voice || p.Audio != null).ToArray();
        Vendor.ItemsSource = vendors.Select(p => p.Name).ToArray();
        Title.Text = voice ? "语音识别" : "翻译";
        Icon.Text = voice ? "\uE720" : "\uE8C1";
        SetMode(false, false);
        Test.Content = TestLabel;
        Reset();
    }

    // Observe the actual editable text, including paste, IME and keyboard selection.
    static readonly DependencyPropertyDescriptor ModelText =
        DependencyPropertyDescriptor.FromProperty(ComboBox.TextProperty, typeof(ComboBox));

    internal void Detach()
    {
        Cancel();
        ModelText.RemoveValueChanged(Model, ModelChanged);
        KeyInput.Clear();
    }

    string TestLabel => voice ? "测试语音" : "测试翻译";
    Provider Selected => vendors[Vendor.SelectedIndex];
    ModelProfile Current => store.Current.For(voice);
    ModelProfile Draft => new()
    {
        Provider = Selected.Id, Address = Address.Text.Trim(), Model = Model.Text.Trim(),
        Protocol = protocol, Workspace = Providers.CleanBailianWorkspace(Workspace.Text)
    };
    internal bool Changed => !loading && store != null && (replacing || copyFrom != null ||
        HasInput || Draft != (Current with { Credential = Guid.Empty }));

    bool HasInput
    {
        get { using var password = KeyInput.SecurePassword; return password.Length > 0; }
    }

    static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    internal void Reset() => LoadProfile(Current);

    internal void OnPageOpened()
    {
        // An empty default can coexist with a remembered workspace. Preview it as a draft only.
        if (!Changed && Current.IsUnconfiguredBailian)
        {
            var remembered = store.Recall(Current.Provider, voice);
            if (remembered.Credential != Guid.Empty && store.HasSavedKey(ModelEndpoint.Resolve(remembered, voice)))
            {
                LoadProfile(remembered);
                return;
            }
        }
        Refresh();
    }

    void LoadProfile(ModelProfile profile)
    {
        loading = true;
        Cancel();
        Vendor.SelectedIndex = Array.FindIndex(vendors, p => p.Id == profile.Provider);
        Address.Text = profile.Address;
        Workspace.Text = profile.Workspace;
        protocol = profile.Protocol;
        Protocol.Text = Providers.Protocols[protocol];
        More.Visibility = Show(Selected.Id is not ("bailian" or Providers.SiliconId));
        bool silicon = Selected.Id == Providers.SiliconId;
        Address.IsReadOnly = Selected.Id == "bailian" || silicon;
        AddressLabel.Text = "API 地址";
        Address.ToolTip = Selected.Id == "bailian" ? "根据业务空间 ID 自动填写" : $"官方基址：{Selected.Address}";
        Model.IsEditable = profile.Protocol != "deepseek-asr" && !silicon;
        Motion.SetVisible(ModelNote, silicon);
        ModelNote.Text = !silicon ? "" : voice ? "SenseVoiceSmall 免费" :
            "Hunyuan-MT-7B 免费。免费项限流时不会自动切换到收费模型。";
        Motion.SetVisible(Tenant, Selected.Id == "bailian");
        TenantLabel.Text = "业务空间 ID";
        Motion.SetVisible(Advanced, More.Visibility == Visibility.Visible && profile.Address != Selected.Address);
        ClearDraftKey();
        SetModels(profile.Model);
        loading = false;
        Refresh();
    }

    void SetModels(string text)
    {
        ModelText.RemoveValueChanged(Model, ModelChanged);
        var vendor = Selected;
        Model.ItemsSource = vendor.Models(voice)
            .Select(id => new ModelChoice(id, Providers.IsRecommendedModel(vendor.Id, voice, id)))
            .OrderByDescending(choice => choice.Recommended).ToArray();
        // Both the selected value and the edit text remain the raw ID, never the presentation label.
        Model.SelectedValue = text;
        if (Model.IsEditable) Model.Text = text;
        ModelText.AddValueChanged(Model, ModelChanged);
    }

    void ClearDraftKey()
    {
        replacing = false;
        copyFrom = null;
        KeyInput.Clear();
    }

    void SelectVendor(object sender, SelectionChangedEventArgs e)
    {
        if (loading || store == null || Vendor.SelectedIndex < 0) return;
        LoadProfile(store.Recall(Selected.Id, voice));
    }

    void ToggleAdvanced(object sender, RoutedEventArgs e)
    {
        Motion.SetVisible(Advanced, Advanced.Visibility != Visibility.Visible);
        Refresh();
    }

    void TargetChanged(object sender, RoutedEventArgs e)
    {
        if (loading || store == null) return;
        loading = true;
        Cancel();
        ClearDraftKey();
        if (sender == Workspace && Selected.Id == "bailian") Address.Text = Providers.BailianBase(Providers.CleanBailianWorkspace(Workspace.Text));
        loading = false;
        Refresh();
    }

    void ModelChanged(object? sender, EventArgs e)
    {
        if (loading || store == null) return;
        Cancel();
        Refresh();
    }

    void KeyChanged(object sender, RoutedEventArgs e)
    {
        if (loading || store == null) return;
        Cancel();
        Refresh();
    }

    ModelEndpoint? Preview(out string issue)
    {
        issue = "";
        try { return ModelEndpoint.Resolve(Draft, voice, requireModel: false); }
        catch (HubException ex) { issue = ex.Message; return null; }
    }

    bool CanReuse(ModelEndpoint? endpoint) => endpoint != null && store.HasSavedKey(endpoint);

    internal void Refresh()
    {
        Model.Tag = Providers.IsRecommendedModel(Selected.Id, voice, Model.Text.Trim())
            ? Resources["SelectedRecommendation"] : null;
        if (copyFrom != null && copyFrom != store.Current.For(!voice).Credential)
        {
            copyFrom = null;
            Cancel();
        }
        bool expanded = Advanced.Visibility == Visibility.Visible;
        Motion.RotateGlyph(More, expanded);
        var endpoint = Preview(out var issue);
        bool customAddress = Selected.Id != "bailian" && Address.Text.Trim() != Selected.Address;
        Motion.SetVisible(Destination, expanded || customAddress || Selected.Id == "bailian" && Workspace.Text.Trim().Length > 0 && endpoint == null);
        Target.Text = endpoint == null ? issue :
            (customAddress ? "自定义地址  ·  " : "请求地址  ·  ") + endpoint.EffectiveRequest.AbsoluteUri;
        Target.SetResourceReference(TextBlock.ForegroundProperty, endpoint == null || customAddress ? "WarningInk" : "Muted");
        bool reuse = CanReuse(endpoint);
        bool stored = copyFrom != null || reuse && !replacing;
        Motion.SetVisible(Stored, stored);
        KeyInput.Visibility = Show(!stored);
        KeyStatus.Text = copyFrom != null ? voice ? "翻译密钥副本 · 未保存" : "语音密钥副本 · 未保存" : "已保存";
        Replace.Visibility = Show(reuse && copyFrom == null);
        Copy.Content = Selected.Id == "bailian" && Workspace.Text.Trim().Length == 0
            ? (voice ? "使用翻译的百炼配置" : "使用语音的百炼配置")
            : (voice ? "使用翻译密钥" : "使用语音识别密钥");
        Motion.SetVisible(Copy, !reuse && !stored && !HasInput && store.FindCopyableSibling(Draft, voice) != null, true);
        Undo.Visibility = Show(Changed);
        Save.IsEnabled = Changed;
        RefreshSync();
        Sibling?.RefreshSync();
        DraftChanged?.Invoke();
    }

    void RefreshSync()
    {
        Motion.SetVisible(SaveSyncButton, Sibling is { } other && Changed && !Copying && !other.HasInput &&
            !other.replacing && !other.Copying && Selected.Id == other.Selected.Id &&
            Preview(out _) is { } source && (source.OfficialTencent || source.OfficialDeepSeek ||
            source.OfficialSilicon || source.OfficialBailian), true);
        SaveSyncButton.Content = voice ? "保存并同步密钥到翻译" : "保存并同步密钥到语音识别";
    }

    void SaveAndSync(object sender, RoutedEventArgs e)
    {
        if (Sibling is not { } other || SaveSyncButton.Visibility != Visibility.Visible || !TrySave()) return;
        if (store.FindCopyableSibling(other.Draft, other.voice) == null)
        {
            Report("来源已保存，请核对另一项的官方地址和业务空间。", true);
            return;
        }
        other.CopyKey(sender, e);
        if (!other.Copying || !other.TrySave()) Report("来源已保存，另一项未同步，请检查配置。", true);
    }

    void ReplaceKey(object sender, RoutedEventArgs e)
    {
        Cancel();
        replacing = true;
        Refresh();
        KeyInput.Focus();
    }

    void CopyKey(object sender, RoutedEventArgs e)
    {
        Cancel();
        var source = store.FindCopyableSibling(Draft, voice);
        if (source == null) return;
        if (Selected.Id == "bailian" && Workspace.Text.Trim().Length == 0)
            Workspace.Text = source.Workspace;
        if (Preview(out _) == null) return;
        copyFrom = source.Credential;
        Refresh();
    }

    void Discard(object sender, RoutedEventArgs e)
    {
        Reset();
        saved();
    }

    string Input(ModelEndpoint endpoint)
    {
        if (copyFrom != null)
        {
            return store.CopySiblingKey(voice, endpoint, copyFrom.Value);
        }
        string input = Providers.CleanKeyInput(KeyInput.Password);
        if (input.Length > 0 || replacing) Providers.ValidateKey(input);
        return input;
    }

    internal Action<string>? OpenUrl { get; set; }
    void GetKey(object sender, RoutedEventArgs e)
    {
        try { OpenKeyPage(Selected.Id, OpenUrl); }
        catch { Report("无法打开浏览器，请前往厂商官方控制台获取密钥。", true); }
    }

    internal static void OpenKeyPage(string provider, Action<string>? open)
    {
        string? url = provider switch
        {
            "deepseek" => "https://platform.deepseek.com/api_keys",
            "bailian" => "https://bailian.console.aliyun.com/",
            "tencent" => "https://console.cloud.tencent.com/tokenhub/apikey?regionId=1",
            "silicon" => "https://cloud.siliconflow.cn/account/ak",
            _ => null
        };
        if (url == null) return;
        if (open != null) open(url);
        else System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
    }

    internal void SelectPresetVendor(string id) => LoadProfile(store.Recall(id, voice));
    internal bool Copying => copyFrom.HasValue;
    internal bool ValidateDraft(out string error)
    {
        try
        {
            var endpoint = ModelEndpoint.Resolve(Draft, voice);
            var key = Input(endpoint);
            endpoint.ValidateCredential(key.Length == 0 ? store.Read(endpoint) : key);
            error = "";
            return true;
        }
        catch (Exception ex) { error = ModelClient.Explain(ex); return false; }
    }

    void SaveClick(object sender, RoutedEventArgs e) => TrySave();

    internal bool TrySave()
    {
        Cancel();
        try
        {
            var endpoint = ModelEndpoint.Resolve(Draft, voice);
            store.Save(endpoint, Input(endpoint), clear: false);
            Reset();
            saved();
            return true;
        }
        catch (Exception ex) { Report(ModelClient.Explain(ex), true); return false; }
    }

    internal void Cancel()
    {
        request?.Cancel();
        request = null;
        Test.Content = TestLabel;
        Motion.SetOpacityPulse(ResultBanner, false);
        SaveTestedButton.Visibility = ResultBanner.Visibility = Result.Visibility = Visibility.Collapsed;
        Result.Text = "";
    }

    internal void Report(string text, bool error = false)
    {
        Result.SetResourceReference(TextBlock.ForegroundProperty, error ? "ErrorInk" : "AccentInk");
        Result.Text = text;
        Result.Visibility = Visibility.Visible;
        bool testing = text == "正在测试…";
        if (!testing) Motion.SetOpacityPulse(ResultBanner, false);
        Motion.SetVisible(ResultBanner, true);
        if (testing) Motion.SetOpacityPulse(ResultBanner, true, .65, this);
    }

    async void RunRequest(object sender, RoutedEventArgs e)
    {
        bool cancel = request != null && Equals(Test.Content, "取消");
        Cancel();
        if (cancel) return;
        using var current = request = new CancellationTokenSource(TimeSpan.FromSeconds(21));
        string stage = voice ? "stage=asr" : "stage=translation";
        try
        {
            var endpoint = ModelEndpoint.Resolve(Draft, voice);
            var key = Input(endpoint);
            if (key.Length == 0) key = store.Read(endpoint);
            Providers.ValidateKey(key);
            var service = new ModelClient(endpoint, key);
            Test.Content = "取消";
            Report("正在测试…");
            log.Info("connection.test", stage);
            bool sampleJapanese = japan;
            var (text, ms) = await ProbeFor(sampleJapanese)(service, current.Token);
            if (request != current) return;
            current.Token.ThrowIfCancellationRequested();
            log.Info("connection.ok", $"{stage} ms={ms}");
            var locale = voice ? CaptionText.OriginalLanguage(text, Source.Voice, sampleJapanese) : CaptionLanguage.Chinese;
            var clean = CaptionText.Format(text, locale);
            var sample = text.Contains(key, StringComparison.Ordinal) || clean.Contains(key, StringComparison.Ordinal) ? "" :
                "  ·  " + (clean.Length > 80 ? clean[..80] + "…" : clean);
            Motion.SetVisible(SaveTestedButton, Changed, true);
            Report($"正常{(Changed ? "（尚未保存，请点「保存」）" : "")}  ·  {ms} ms{sample}");
        }
        catch (Exception ex)
        {
            if (request != current) return;
            log.Error("connection.failed", ex, stage);
            Report(ModelClient.Explain(ex), true);
        }
        finally
        {
            if (request == current)
            {
                request = null;
                Test.Content = TestLabel;
            }
        }
    }
}
