using System.Windows;
using System.Windows.Controls;

namespace Wayu;

public partial class MainWindow
{
    internal System.Net.Http.HttpClient? VoiceCloudClient { get; init; }
    internal Func<List<VoiceOutputChoice>>? ListVoiceOutputDevices { get; init; }
    internal Func<Options, TtsModelInspection, IReadOnlyList<VoiceOutputChoice>, string, VoiceOutputReport>? InspectVoiceOutput { get; init; }
    internal TtsModelStore? VoiceModelStore { get; init; }
    internal TtsModelDownloader? VoiceModelDownloader { get; init; }
    internal Func<ISpeechSynthesizer>? CreateTts { get; init; }
    internal IVoiceOutputPlayer? VoicePlayer { get; init; }
    internal bool? StreamingVoice { get; init; }
    internal IPttKeyHolder? PttHolder { get; init; }
    readonly VoiceSynthesisCache voiceCache = new();
    readonly LocalVoiceModel localVoiceModel = new(path => new KittenTtsSynthesizer(path));
    readonly bool externalAudio;
    CancellationTokenSource? voiceModelDownloading, voicePreview;
    Task voiceDownloadWork = Task.CompletedTask;
    List<VoiceOutputChoice> voiceDevices = [];
    TtsModelInspection voiceModel = new(TtsModelStatus.Missing, null, null);
    bool VoiceOutputOn => live?.VoiceOutputEnabled ?? settings.CanVoiceOutput;
    bool VoiceBusy => voiceModelDownloading != null || voicePreview != null;

    void InitializeVoiceSettings()
    {
        TalkKey[] choices = [new(0, "跟随中译英"), .. TalkKey.Choices.Skip(1)];
        VoiceOutputKeyButton.ItemsSource = choices;
        VoiceOutputKeyButton.SelectedItem = choices.FirstOrDefault(k => k.Code == settings.VoiceOutputKey) ?? choices[0];
        VoiceOutputBackendCombo.ItemsSource = VoiceTtsBackends.DisplayChoices;
        VoiceCloudModelCombo.ItemsSource = VoiceTtsCatalog.CloudModelChoices;
        VoiceCloudWorkspace.Text = models.CurrentVoiceSynthesis.Workspace;
        SyncVoiceControls();
        VoiceOutputVolumeSlider.Value = settings.VoiceOutputVolume;
        VoiceOutputMonitorToggle.IsChecked = settings.VoiceOutputMonitor;
        VoiceOutputMonitorVolumeSlider.Value = externalAudio?settings.VoiceOutputMonitorVolume:AudioSelections.Resolve(settings,[settings.AudioRouting?.PhysicalPlayback??"",settings.TeamListenOutput]).LocalVolume;
        TalkKey[] gameKeys=[new(0,"手动开麦"),..TalkKey.PttChoices];

        GamePttButton.ItemsSource=gameKeys;
        GamePttButton.SelectedItem=gameKeys.First(k=>k.Code==settings.GamePttKey);
        VoiceLabels();
    }

    bool changingVoice;
    void SyncVoiceControls()
    {
        changingVoice = true;
        try
        {
            bool cloud = settings.UsesCloudVoiceOutput;
            string model=settings.ActiveVoiceOutputModel;
            bool bailian=settings.VoiceOutputBackend==VoiceTtsBackends.Bailian;
            VoiceOutputBackendCombo.SelectedValue = settings.VoiceOutputBackend;
            VoiceCloudModelCombo.Visibility=bailian?Visibility.Visible:Visibility.Collapsed;
            VoiceCloudModelCombo.SelectedValue = bailian ? (VoiceTtsCatalog.IsQwen3Model(model) ? VoiceTtsCatalog.BailianQwen3Tts : VoiceTtsCatalog.BailianAudio31Tts) : null;
            VoiceExternalModelLabel.Visibility=cloud&&!bailian&&settings.HasSupportedVoiceBackend?Visibility.Visible:Visibility.Collapsed;
            VoiceExternalModelLabel.Text=model;
            VoiceCloudWorkspaceRow.Visibility=bailian?Visibility.Visible:Visibility.Collapsed;
            VoiceCloudNotice.Text=$"启动检测、试听和播报会发送英文短句至{VoiceTtsBackends.Name(settings.VoiceOutputBackend)}，可能计费。命中本机内存缓存时不重复计费。";
            if(settings.VoiceOutputBackend==VoiceTtsBackends.Tencent)
                VoiceCloudNotice.Text+="须在广州 TokenHub 控制台开启此语音模型的后付费并授权 API 密钥。";
            VoiceCloudConfigPanel.Visibility = cloud && settings.HasSupportedVoiceBackend ? Visibility.Visible : Visibility.Collapsed;
            VoiceLocalModelPanel.Visibility = cloud ? Visibility.Collapsed : Visibility.Visible;
            var presets = cloud ? VoiceTtsCatalog.CloudVoicesFor(model) : VoiceTtsCatalog.LocalVoices;
            VoiceOutputVoiceCombo.ItemsSource = presets;
            VoiceOutputVoiceCombo.IsEnabled = settings.HasSupportedVoiceBackend;
            VoiceOutputVoiceCombo.SelectedItem = presets.FirstOrDefault(v => v.Id == settings.ActiveVoiceOutputVoice);
            VoiceOutputSpeedSlider.IsEnabled = settings.HasSupportedVoiceBackend && (!cloud || VoiceTtsCatalog.SupportsCloudSpeed(model));
            VoiceOutputSpeedSlider.Minimum = Options.MinVoiceSpeedPercent;
            VoiceOutputSpeedSlider.Maximum = cloud?Options.MaxCloudVoiceSpeedPercent:Options.MaxLocalVoiceSpeedPercent;
            VoiceOutputSpeedSlider.Value = settings.VoiceOutputSpeedPercent;
            TestVoiceOutputButton.ToolTip = cloud ? $"向{VoiceTtsBackends.Name(settings.VoiceOutputBackend)}发送测试短句并播放，可能计费" : "在本机合成并播放";
            VoiceLabels();
        }
        finally { changingVoice = false; }
    }

    void VoiceBackendChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || changingVoice || VoiceOutputBackendCombo.SelectedValue is not string backend ||
            !VoiceTtsBackends.Supported(backend)) return;
        var next = settings with { VoiceOutputBackend = backend };
        if (!VoiceBusy && running == null && TrySave(next))
        {
            settings.VoiceOutputBackend = next.VoiceOutputBackend;
            RefreshModelStatusCache();
            RefreshHomeReadiness();
            if (settings.UsesCloudVoiceOutput) localVoiceModel.Reset();
            VoiceCloudKeyInput.Clear();
            VoiceCloudWorkspace.Text = models.CurrentVoiceSynthesis.Workspace;
        }
        SyncVoiceControls();
        RefreshVoiceDevices();
    }

    void VoiceCloudModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || changingVoice || settings.VoiceOutputBackend != VoiceTtsBackends.Bailian ||
            VoiceCloudModelCombo.SelectedValue is not string model ||
            !VoiceTtsCatalog.CloudModelChoices.Any(c => c.Id == model)) return;
        try
        {
            if (!VoiceBusy && running == null)
                models.SaveVoiceSynthesis(models.CurrentVoiceSynthesis.Workspace,
                    model, "", false);
        }
        catch (HubException ex) { Feedback.Text = ex.Message; }
        RefreshModelStatusCache();
        SyncVoiceControls();
        ShowVoiceReport();
    }

    void ReplaceVoiceKey(object sender, RoutedEventArgs e)
    {
        VoiceCloudSaved.Visibility = ReplaceVoiceCloudButton.Visibility = Visibility.Collapsed;
        VoiceCloudKeyInput.Visibility = Visibility.Visible;
        VoiceCloudKeyInput.Focus();
    }

    void SaveVoiceCloud(object sender, RoutedEventArgs e)
    {
        if (VoiceBusy || running != null) return;
        try
        {
            bool clear = sender == ClearVoiceCloudButton;
            if(settings.VoiceOutputBackend==VoiceTtsBackends.Bailian){
                if(sender==ImportBailianVoiceButton)models.ImportBailianVoiceSynthesis((string)ImportBailianVoiceButton.Tag);
                else models.SaveVoiceSynthesis(clear?models.CurrentVoiceSynthesis.Workspace:VoiceCloudWorkspace.Text,
                    settings.ActiveVoiceOutputModel,clear?"":VoiceCloudKeyInput.Password,clear);
            }else if(VoiceTtsBackends.IsExternal(settings.VoiceOutputBackend)){
                if(sender==ImportBailianVoiceButton)models.ImportExternalVoiceSynthesis(settings.VoiceOutputBackend,(string)ImportBailianVoiceButton.Tag);
                else models.SaveExternalVoiceSynthesis(settings.VoiceOutputBackend,clear?"":VoiceCloudKeyInput.Password,clear);
            }else return;
            VoiceCloudWorkspace.Text = models.CurrentVoiceSynthesis.Workspace;
            VoiceCloudKeyInput.Clear();
            Feedback.Text = clear ? "语音合成密钥已清除。" : "语音合成配置已保存。";
            RefreshModelStatusCache();
            RefreshHomeReadiness();
            ShowVoiceReport();
        }
        catch (HubException ex) { Feedback.Text = ex.Message; }
    }

    TtsModelStore? LocalStore => VoiceModelStore ?? (externalAudio ? null : TtsModelStore.Default);

    void ClearVoiceModel(object sender, RoutedEventArgs e)
    {
        if (VoiceBusy || running != null || settings.UsesCloudVoiceOutput) return;
        try
        {
            localVoiceModel.Reset();
            LocalStore?.ClearUserModels();
            Feedback.Text = "已清理用户目录的轻量语音包。";
        }
        catch (Exception) { Feedback.Text = "清理失败，请检查目录权限和文件占用。"; }
        RefreshVoiceDevices();
    }

    void VoiceLabels()
    {
        VoiceOutputSpeedText.Text = settings.UsesCloudVoiceOutput&&!VoiceTtsCatalog.SupportsCloudSpeed(settings.ActiveVoiceOutputModel) ? "自然语速" : FormattableString.Invariant($"{settings.VoiceOutputSpeedPercent / 100d:F2}x");
        VoiceOutputVolumeText.Text = $"{settings.VoiceOutputVolume}%";
        VoiceOutputMonitorVolumeText.Text = $"{settings.VoiceOutputMonitorVolume}%";
        VoiceOutputMonitorVolumeSlider.IsEnabled = !externalAudio||settings.VoiceOutputMonitor;
        if(!externalAudio)
        {
            var selection=Applied(settings);
            VoiceDeviceLabel.Text="播报到";
            LocalVolumeLabel.Text="本机音量";GameVolumeLabel.Text="游戏音量";
            LocalVolumeLabel.Visibility=LocalVolumePanel.Visibility=selection.WantsLocal?Visibility.Visible:Visibility.Collapsed;
            GameVolumeLabel.Visibility=GameVolumePanel.Visibility=selection.WantsGame?Visibility.Visible:Visibility.Collapsed;
            VoiceOutputMonitorVolumeText.Text=$"{VoiceOutputMonitorVolumeSlider.Value:F0}%";
            VoiceDestinationSummary.Content=DestinationLabel(selection);
        }
    }

    void VoiceSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || refreshing || changingVoice) return;
        if (externalAudio && VoiceOutputDeviceCombo.SelectedItem is VoiceOutputChoice device) settings.VoiceOutputDevice = device.Id;
        if (VoiceOutputVoiceCombo.SelectedItem is VoicePreset voice)
        {
            settings.SetVoiceOutputPreset(voice.Id);
        }

        if(sender==VoiceOutputSpeedSlider&&VoiceOutputSpeedSlider.IsEnabled)
            settings.VoiceOutputSpeedPercent = (int)VoiceOutputSpeedSlider.Value;
        settings.VoiceOutputVolume = (int)VoiceOutputVolumeSlider.Value;
        if(externalAudio)
        {
            settings.VoiceOutputMonitor = VoiceOutputMonitorToggle.IsChecked == true;
            settings.VoiceOutputMonitorVolume = (int)VoiceOutputMonitorVolumeSlider.Value;
        }
        else settings.LocalSpeechVolume=(int)VoiceOutputMonitorVolumeSlider.Value;

        VoiceLabels();
        RefreshAudioOptions();
        RefreshCaptionHints();
        Persist();
    }

    void ToggleVoiceOutput(object sender, RoutedEventArgs e)
    {
        bool enabled = VoiceOutputToggle.IsChecked == true;
        if (CaptionsActive && live is { VoiceOutputSupported: true }) live.VoiceOutputEnabled = enabled;
        else if (running == null && settings.SupportsVoiceOutput && TrySave(settings with { VoiceOutputEnabled = enabled }))
        {
            settings.VoiceOutputEnabled = enabled;
            if (enabled)
            {
                voiceCardExpanded = sarRouteExpanded = true;
                voiceModel = InspectModel(false);
            }
            if (!enabled) localVoiceModel.Reset();
            Feedback.Text = enabled ? "请在翻译设置中检查语音包和输出设备。" : "";
        }
        ConfigureCaptionKeys();
        RefreshCaptionHints();
        RefreshAudioOptions();
    }

    string VoiceDirection()
    {
        string dict = DictationKeyLabel;
        string voice = TalkKey.Choices.First(k => k.Code == settings.EffectiveVoiceOutputKey).ShortLabel;
        return settings.EffectiveVoiceOutputKey == settings.DictationKey
            ? $"按住 {dict} · 松开语音播报并复制英文" : $"按住 {dict} 仅复制\n按住 {voice} 语音播报英文";
    }
    List<VoiceOutputChoice> OutputDevices()
    {
        try { return ListVoiceOutputDevices?.Invoke() ?? (externalAudio ? [] : syntheticSar?listPlaybackDevices().Select(x=>new VoiceOutputChoice(x.Id,x.Label,x.Adapter,false)).ToList():AudioChoice.VoiceOutputDevices()); }
        catch (Exception ex) { appLog.Error("tts.devices_failed", ex); return []; }
    }

    TtsModelInspection InspectModel(bool hashes) =>
        (settings.UsesCloudVoiceOutput ? null : LocalStore?.Inspect(hashes)) ?? new(TtsModelStatus.Missing, null, null);

    void ShowVoiceDevices(List<VoiceOutputChoice> devices)
    {
        voiceDevices = devices;
        bool wasRefreshing = refreshing;
        refreshing = true;
        try
        {
            var choices = devices.ToList();
            if(!externalAudio){VoiceLabels();return;}
            string target=settings.VoiceOutputDevice;
            var selected = choices.FirstOrDefault(d => d.Id == target);
            if (selected == null)
            {
                selected = new(target, string.IsNullOrEmpty(target)
                    ? "请选择语音输出设备" : "上次选择的设备已断开，请重新选择", "", false);
                choices.Insert(0, selected);
            }
            VoiceOutputDeviceCombo.ItemsSource = choices;
            VoiceOutputDeviceCombo.SelectedItem = selected;
        }
        finally { refreshing = wasRefreshing; }
    }

    void RefreshVoiceDevices()
    {
        if (settings.JapanMode || VoiceBusy) return;
        ShowVoiceDevices(OutputDevices());
        voiceModel = InspectModel(false);
        ShowVoiceReport();
    }

    VoiceOutputReport ShowVoiceReport()
    {
        var adapter = (Device.SelectedItem as AudioChoice)?.Adapter ?? "";
        bool cloud = settings.UsesCloudVoiceOutput;
        bool configured = cloud && ttsCloudConfigured;
        RefreshHomeReadiness();
        var report = externalAudio ?
            InspectVoiceOutput?.Invoke(settings, voiceModel, voiceDevices, adapter) ?? VoiceOutputCheck.Evaluate(settings, voiceModel, voiceDevices, adapter, configured) :
            EvaluateSarVoice(settings,voiceModel,voiceDevices,configured);
        VoiceOutputBackendCombo.IsEnabled = VoiceCloudConfigPanel.IsEnabled = !VoiceBusy;
        ClearVoiceModelButton.Visibility = !cloud && LocalStore?.HasUserFiles() == true ? Visibility.Visible : Visibility.Collapsed;
        ClearVoiceModelButton.IsEnabled = !VoiceBusy;
        ClearVoiceCloudButton.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        if (!configured || VoiceCloudKeyInput.Password.Length == 0 && !VoiceCloudKeyInput.IsKeyboardFocused)
        {
            VoiceCloudSaved.Visibility = ReplaceVoiceCloudButton.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
            VoiceCloudKeyInput.Visibility = configured ? Visibility.Collapsed : Visibility.Visible;
        }
        ImportBailianVoiceButton.Visibility = Visibility.Collapsed;
        if(cloud&&settings.HasSupportedVoiceBackend&&!configured){
            string? label=settings.VoiceOutputBackend==VoiceTtsBackends.Bailian
                ?models.FindImportableBailianSource()?.SourceLabel:models.FindImportableExternalVoiceSource(settings.VoiceOutputBackend);
            if(label!=null){
                ImportBailianVoiceButton.Content=$"导入{label}的{VoiceTtsBackends.Name(settings.VoiceOutputBackend)}配置";
                ImportBailianVoiceButton.Tag=label;ImportBailianVoiceButton.Visibility=Visibility.Visible;
            }
        }
        VoiceOutputStatusBadge.Text = !settings.HasSupportedVoiceBackend ? "合成方式暂不支持" : cloud ? (configured ? "云端已配置" : "未配置密钥") : voiceModel.Status switch
        {
            TtsModelStatus.Ready => "轻量包已安装",
            TtsModelStatus.Corrupted => "需重新下载",
            _ => "未安装"
        };
        VoiceOutputTitle.Text = report.Title;
        VoiceOutputGuideCard.SetResourceReference(Border.BackgroundProperty, report.IsWarning ? "WarningBg" : "SurfaceSubtle");
        VoiceOutputGuideCard.SetResourceReference(Border.BorderBrushProperty, report.IsWarning ? "WarningBorder" : "Line");
        VoiceOutputTitle.SetResourceReference(TextBlock.ForegroundProperty, report.IsWarning ? "WarningInk" : "Ink");
        VoiceOutputGuide.Text = report.State switch
        {
            VoiceOutputState.ModelMissing or VoiceOutputState.ModelCorrupted => report.Guide +
                @" 离线时将完整语音包放入程序目录的 models\tts\kitten-en-v1\，或 %LocalAppData%\Wayu\models\tts\kitten-en-v1\。",
            VoiceOutputState.Ok when !externalAudio => "",
            VoiceOutputState.Ok or VoiceOutputState.LoopbackWithTeamInput => report.Guide +
                " 请在语音设备中一键配置并在游戏内手动选择瓦语麦克风；试听只走已选实体耳机，本机播报不会自动开麦。",
            _ => report.Guide
        };
        TestVoiceOutputButton.IsEnabled = voicePreview != null || (externalAudio?report.Passed:CachedVoiceModelReady()) && voiceModelDownloading == null;
        DownloadVoiceModelButton.IsEnabled = voicePreview == null;
        GamePttHint.Text = GameKeyWarning();
        if(!externalAudio)VoiceOutputGuideCard.Visibility=report.Passed?Visibility.Collapsed:Visibility.Visible;
        return report;
    }

    async Task<VoiceOutputReport> CheckVoiceOutputAsync(CancellationToken ct)
    {
        var result = await Task.Run(() => (Devices: OutputDevices(), Model: InspectModel(true)), ct).WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        ShowVoiceDevices(result.Devices);
        voiceModel = result.Model;
        if (voiceModel.Status != TtsModelStatus.Ready) localVoiceModel.Reset();
        return ShowVoiceReport();
    }

    bool PreviewModelReady()=>settings.HasSupportedVoiceBackend&&
        (settings.UsesCloudVoiceOutput?models.VoiceSynthesisConfigured():voiceModel.Status==TtsModelStatus.Ready);

    string? ChoosePreviewOutput()
    {
        var choices=voiceDevices.Where(d=>!d.Virtual&&!VoiceOutputCheck.IsVirtualAudioAdapter(d.Adapter)&&
            !d.Muted&&d.Volume>=TeamListenCheck.MinVolume).ToArray();
        var selected=choices.FirstOrDefault(d=>d.Id==Applied(settings).LocalOutput);
        if(selected!=null)return selected.Id;
        if(choices.Length==0)return null;
        var dialog=new Window{Owner=this,Title="选择试听设备",Width=420,SizeToContent=SizeToContent.Height,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false,ResizeMode=ResizeMode.NoResize};
        var panel=new StackPanel{Margin=new Thickness(16)};
        var picker=new ComboBox{ItemsSource=choices,DisplayMemberPath="Label",Margin=new Thickness(0,0,0,12)};
        var button=new Button{Content="试听",IsDefault=true,HorizontalAlignment=HorizontalAlignment.Right,IsEnabled=false};
        picker.SelectionChanged+=(_,_)=>button.IsEnabled=picker.SelectedItem!=null;
        button.Click+=(_,_)=>dialog.DialogResult=true;
        panel.Children.Add(picker);panel.Children.Add(button);dialog.Content=panel;
        return dialog.ShowDialog()==true?(picker.SelectedItem as VoiceOutputChoice)?.Id:null;
    }

    ISpeechSynthesizer OpenVoiceModel()
    {
        if (CreateTts != null) return CreateTts();
        if (settings.UsesCloudVoiceOutput) return models.CreateCloudVoiceSynthesis(VoiceCloudClient) ?? throw new InvalidOperationException();
        if (voiceModel is not { Status: TtsModelStatus.Ready, Directory: { } dir }) throw new InvalidOperationException();
        return localVoiceModel.Rent(dir);
    }

    async void TestVoiceOutput(object sender, RoutedEventArgs e)
    {
        if (voicePreview != null) { voicePreview.Cancel(); return; }
        if (settings.JapanMode || running != null || downloading != null || voiceModelDownloading != null) return;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
        voicePreview = source;
        var ct = source.Token;
        TestVoiceOutputButton.Content = "停止";
        DownloadVoiceModelButton.IsEnabled = false;
        RefreshUpdateActions();
        try
        {
            var report = await CheckVoiceOutputAsync(ct);
            if (externalAudio?!report.Passed:!PreviewModelReady()) { Feedback.Text = report.Summary; return; }
            var o = settings with { };
            if(!externalAudio)
            {
                var physical=ChoosePreviewOutput();
                if(string.IsNullOrEmpty(physical)||!voiceDevices.Any(x=>!x.Virtual&&x.Id==physical))
                {Feedback.Text="请选择已核实的实体耳机后试听。";return;}
                o.VoiceOutputDevice=physical;

                o.VoiceOutputMonitor=false;
                o.GameVoiceKey=0;
            }
            Feedback.Text = "正在合成试听语音…";
            var player = VoicePlayer ?? VoiceOutputPlayer.Windows;
            float previewGain=(externalAudio?o.VoiceOutputVolume:Applied(settings).LocalVolume)/100f;
            await Task.Run(async () =>
            {
                var key = VoiceSynthesisCache.KeyFor(o, TtsTextNormalizer.Normalize("Two mid, one B"));
                if (!voiceCache.TryGet(key, out var audio))
                {
                    using var tts = OpenVoiceModel();
                    if(externalAudio&&StreamingVoicePlayback.CanUse(StreamingVoice,key,tts,player))
                    {
                        var request=new VoicePlaybackRequest(default,o.VoiceOutputDevice,o.VoiceOutputVolume/100f,
                            o.VoiceOutputMonitor?AudioChoice.ResolveMonitorDevice(o.TeamListenOutput,voiceDevices)?.Id:null,
                            o.VoiceOutputMonitorVolume/100f){RenderCompat=()=>appLog.Debug("tts.render_compat","enabled=True")};
                        await StreamingVoicePlayback.PlayAsync((IStreamingSpeechSynthesizer)tts,(IStreamingVoiceOutputPlayer)player,
                            request,key,voiceCache,null,0,null,ct,m=>appLog.Info("tts.stream",m.Fields));
                        return;
                    }
                    audio = await tts.SynthesizeAsync(key.NormalizedText, new(key.VoiceId, key.SpeedPercent), ct);
                    ct.ThrowIfCancellationRequested();
                    if (audio.IsEmpty) throw new InvalidOperationException();
                    voiceCache.Put(key, audio);
                }
                await player.PlayAsync(new(audio, o.VoiceOutputDevice, previewGain,
                    o.VoiceOutputMonitor ? AudioChoice.ResolveMonitorDevice(o.TeamListenOutput, voiceDevices)?.Id : null, o.VoiceOutputMonitorVolume / 100f){RenderCompat=()=>appLog.Debug("tts.render_compat","enabled=True")}, ct);
            }, ct);
            Feedback.Text = "试听完成。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Feedback.Text = "已停止试听。"; }
        catch (Exception ex)
        {
            appLog.Error("tts.preview_failed", ex, ex.Data["renderStage"] is string stage ? $"stage={stage}" : "");
            Feedback.Text = settings.VoiceOutputBackend==VoiceTtsBackends.Tencent ?
                ExternalCloudTtsSynthesizer.TokenHubUserFailure(ex)??"试听失败，请检查合成配置和输出设备。" :
                "试听失败，请检查合成配置和输出设备。";
        }
        finally
        {
            voicePreview = null;
            TestVoiceOutputButton.Content = "试听";
            RefreshUpdateActions();
            ShowVoiceReport();
        }
    }

    async void DownloadVoiceModel(object sender, RoutedEventArgs e) => await DownloadVoiceModelAsync();

    internal Task DownloadVoiceModelAsync()
    {
        if (voiceModelDownloading != null) { voiceModelDownloading.Cancel(); return voiceDownloadWork; }
        return voiceDownloadWork = RunVoiceDownloadAsync();
    }

    async Task RunVoiceDownloadAsync()
    {
        if (closing || settings.JapanMode || running != null || voicePreview != null ||
            downloading != null || languageDownloading != null) return;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
        voiceModelDownloading = source;
        localVoiceModel.Reset();
        ShowVoiceReport();
        long start = Environment.TickCount64;
        string Fields() => $"ttsPack={VoiceTtsCatalog.LocalPackId} files={VoiceTtsCatalog.LocalFiles.Length} ms={Environment.TickCount64 - start}";
        void Progress(int percent)
        {
            if (voiceModelDownloading != source) return;
            VoiceModelProgress.Value = percent;
            VoiceModelProgressText.Text = $"{percent}%";
        }
        Progress(0);
        VoiceModelDownloadPanel.Visibility = Visibility.Visible;
        TestVoiceOutputButton.IsEnabled = false;
        DownloadVoiceModelButton.Content = "取消下载";
        RefreshUpdateActions();
        var progress = new Progress<int>(Progress);
        appLog.Info("tts.download_start", Fields());
        try
        {
            var loader = VoiceModelDownloader ?? new TtsModelDownloader(VoiceModelStore ?? TtsModelStore.Default);
            await Task.Run(() => loader.DownloadAsync(progress, source.Token), source.Token);
            voiceModel = await Task.Run(() => InspectModel(true), source.Token);
            if (voiceModel.Status != TtsModelStatus.Ready) throw new InvalidOperationException();
            appLog.Info("tts.download_ok", Fields());
            Feedback.Text = "语音包已安装并通过校验。";
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            appLog.Info("tts.download_canceled", Fields());
            Feedback.Text = "已取消语音包下载。";
        }
        catch (Exception ex)
        {
            appLog.Error("tts.download_failed", ex, Fields());
            Feedback.Text = "语音包下载或校验失败，请检查网络和磁盘后重试。";
        }
        finally
        {
            voiceModelDownloading = null;
            VoiceModelDownloadPanel.Visibility = Visibility.Collapsed;
            DownloadVoiceModelButton.Content = "下载轻量语音包";
            RefreshUpdateActions();
            ShowVoiceReport();
        }
    }
}
