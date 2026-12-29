using System.Windows;
using System.Windows.Controls;

namespace Wayu;

public partial class MainWindow
{
    internal static string TeamStartNotice(int error,bool blocked)=>error!=0?MonitorFailure:
        blocked?"所选功能均未就绪，请配置设备。":"队友语音待配置";
    readonly StartupConnections connections = new();
    internal Func<LiveSession, LiveSession.PreparedInputs> PrepareSession { get; init; } = session => session.PrepareInputs();
    internal Func<LiveSession, LiveSession.PreparedInputs, CancellationToken, Task> RunSession { get; init; } =
        (session, inputs, _) => session.RunAsync(inputs);

    void StartOrStop(object sender, RoutedEventArgs e) => ToggleTranslation();

    // The button, global shortcut and automatic resume after calibration share this gate.
    // A second press cancels the entire attempt, including checks that have not returned yet.
    internal void ToggleTranslation()
    {
        if (closing || pickingArea || routeChanging || driverInstalling) return;
        if (running != null) { _ = StopAsync(); return; }
        if (downloading != null || VoiceBusy)
        {
            Feedback.Text = VoiceBusy ? "请等待语音包下载或试听完成，也可先取消。" : "请等待程序更新完成。";
            return;
        }
        TranslationCard.Cancel();
        SpeechCard.Cancel();
        var log = appLog.NewSession();
        if (TranslationCard.Changed || SpeechCard.Changed)
        {
            BlockStart(log, "reason=unsaved", NavModels, "请先保存或撤销模型配置改动，再开始翻译。",
                TranslationCard.Changed ? TranslationCard : SpeechCard);
            return;
        }
        bool audio = settings.TeamVoiceEnabled || settings.NeedsMicrophone;
        if (!settings.ReadsChat && !audio)
        {
            BlockStart(log, "reason=no_source", NavHome, settings.JapanMode
                ? "请至少开启队友语音或中译日中的一项。" : "请至少开启文字聊天、队友语音或中译英中的一项。");
            return;
        }
        if (!Persist())
        {
            BlockStart(log, "reason=unsaved", NavHome, Feedback.Text);
            return;
        }
        ModelServices? services=null;
        if(externalAudio&&(services=GetServices(log,audio))==null)return;
        worker = CheckAndRunAsync(log, services);
    }

    ModelServices? GetServices(LogScope log, bool audio)
    {
        bool voice = false;
        try
        {
            RefreshModelStatusCache();
            RefreshHomeReadiness();
            var translation = models.Client(false);
            if (translation.Configured) translation.ValidateCredential();
            else translationMemory.Clear();
            voice = true;
            var speech = audio ? models.Client(true) : null;
            if (speech?.Configured == true) speech.ValidateCredential();
            var services = new ModelServices(translation, speech);
            services.LogConfiguration(log);
            if (translation.Configured && speech is not { Configured: false }) return services;

            voice = translation.Configured;
            string key = KeyLabel(voice);
            string kind = voice ? "语音识别" : "翻译";
            string missing = $"请在「{kind}」中填写 {key} 并保存。可点「{(voice ? "测试语音" : "测试翻译")}」单独检查。";
            if (!voice && speech is { Configured: false }) missing += "还需配置「语音识别」。";
            BlockStart(log, $"reason=missing_key stage={(voice ? "asr" : "translation")}", NavModels,
                missing, voice ? SpeechCard : TranslationCard);
            if (!translation.Configured) TranslationCard.Report($"请填写{KeyLabel(false)}并保存。", error: true);
            if (speech is { Configured: false }) SpeechCard.Report($"请填写{KeyLabel(true)}并保存。", error: true);
        }
        catch (HubException ex)
        {
            if (!voice) translationMemory.Clear();
            ModelServices.LogConfiguration(log, models.Current, audio);
            BlockStart(log, $"stage={(voice ? "asr" : "translation")} reason=initialize_failed",
                NavModels, ex.Message, voice ? SpeechCard : TranslationCard);
        }
        return null;
    }

    string KeyLabel(bool voice) => models.Current.For(voice).Provider switch
    {
        "bailian" => "业务空间 ID 和 API 密钥",
        "tencent" => "广州地域的 API 密钥",
        Providers.SiliconId => "硅基流动 API 密钥",
        _ => "DeepSeek API 密钥"
    };

    void BlockStart(LogScope log, string fields, RadioButton page, string message, FrameworkElement? section = null)
    {
        log.Warn("session.blocked", fields);
        SelectPage(page);
        Feedback.Text = message;
        // A just-opened page has not measured its cards yet. Queue the scroll
        // after SelectPage's reset, including for a hidden tray window.
        if (section != null) ScrollToCard(section);
        if (!IsVisible || WindowState == WindowState.Minimized) tray?.ReportBlocked(page.Content.ToString()!);
    }

    async Task<bool> CheckAudioAsync(LogScope log, CancellationToken ct)
    {
        List<AudioChoice> devices;
        try { devices = await Task.Run(listDevices, ct).WaitAsync(ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            DeviceListFailed(ex, log);
            BlockStart(log, "reason=voice_route", NavSettings, Feedback.Text, AudioCard);
            return false;
        }
        ct.ThrowIfCancellationRequested();
        ShowDevices(devices);
        var config = settings with { };
        bool available = teamInputAvailable;
        var report = await Task.Run(() => InspectAudio(config, available, config.TeamVoiceEnabled,
            config.NeedsMicrophone, log), ct).WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        ShowListenReport(report, log);
        var problem = AudioChoice.Validate(config, devices);
        if (problem == null && report.Passed)
        {
            if (!config.CanVoiceOutput) return true;
            var voiceReport = await CheckVoiceOutputAsync(ct);
            if (voiceReport.Passed) return true;
            BlockStart(log, $"reason={voiceReport.LogReason ?? "voice_route"}", NavModels, voiceReport.Summary, VoiceOutputCard);
            return false;
        }
        string guidance = problem ?? report.Summary;
        BlockStart(log, "reason=voice_route", NavSettings, guidance + " 也可在主页关闭不用的功能。",
            config.NeedsMicrophone && !TalkKey.CanDictate(config) ? ShortcutCard : AudioCard);
        return false;
    }

    async Task CheckAndRunAsync(LogScope log, ModelServices? services)
    {
        using var attempt = running = new CancellationTokenSource();
        var ct = attempt.Token;
        StartButton.Content = "取消检测";
        ModePicker.IsEnabled = TranslationCard.Fields.IsEnabled = SpeechCard.Fields.IsEnabled = false;
        WorkspaceHeader.IsEnabled = WorkspaceBody.IsEnabled = false;
        ModelPresetBar.IsEnabled = false;
        RefreshHomeReadiness();
        ShowState("正在检测", false);
        Feedback.Text = "正在检查本次使用的设备和本地模型…";
        Timings.Visibility = Visibility.Collapsed;
        try
        {
            // Apply before taking the session snapshot, including shortcut and calibration starts.
            if(!externalAudio&&draft!=null)
            {
                Feedback.Text="正在应用语音设备…";
                bool applied=await ApplySarSelectionsAsync(starting:true);
                ct.ThrowIfCancellationRequested();
                if(!applied)
                {
                    BlockStart(log,"reason=voice_route",NavSettings,Feedback.Text,AudioCard);
                    return;
                }
            }
            var config=settings with{TextEnabled=settings.ReadsChat};
            string notice="";
            if(externalAudio)
            {
                if(services!.Speech!=null&&!await CheckAudioAsync(log,ct))return;
            }
            else
            {
                // Never require a virtual route or a live game stream for an
                // independently valid physical microphone/physical TTS target.
                if(settings.AudioRouting is {Valid:true} plan&&sarHost?.Healthy!=true&&
                    (plan.Receive(settings.JapanMode)&&settings.TeamVoiceEnabled&&Applied(settings).WantsRx||plan.Send(settings.JapanMode)&&Applied(settings).WantsTx))
                    await RebuildSarAsync(plan,true,false);
                ct.ThrowIfCancellationRequested();
                try
                {
                    var devices=await Task.Run(listDevices,ct).WaitAsync(ct);
                    ShowDevices(devices);
                }
                catch(Exception ex)when(!ct.IsCancellationRequested)
                {DeviceListFailed(ex,log);sarCapture=[];sarPlayback=[];}
                var selection=Applied(config);
                var micProblem=config.NeedsMicrophone?await Task.Run(()=>MicProblem(config),ct).WaitAsync(ct):null;
                var effective=selection.EnabledInputs(config,ReceiveReady(config),micProblem==null);
                int monitorError=config.TeamVoiceEnabled&&!effective.Team?ActiveMonitorError(config):0;
                if(config.TeamVoiceEnabled&&!effective.Team)notice=TeamStartNotice(monitorError,false);
                if(config.NeedsMicrophone&&!effective.Mic)notice+=(notice.Length==0?"":" · ")+(micProblem??"本人麦克风待配置");
                config.TeamVoiceEnabled=effective.Team;
                config.DictationEnabled=effective.Mic;
                if(!config.ReadsChat&&!config.TeamVoiceEnabled&&!config.NeedsMicrophone)
                {BlockStart(log,"reason=voice_route",NavSettings,TeamStartNotice(monitorError,true),AudioCard);return;}
                if(config.CanVoiceOutput)
                {
                    await CheckVoiceOutputAsync(ct);
                    if(!PreviewModelReady())
                    {
                        config.VoiceOutputEnabled=false;
                        notice+=(notice.Length==0?"":" · ")+"英文语音合成待配置";
                    }
                }
                services=GetServices(log,config.TeamVoiceEnabled||config.NeedsMicrophone);
                if(services==null)return;
            }
            ct.ThrowIfCancellationRequested();
            var session = CreateSession(config, services!, log, ct);
            await using var inputs = await Task.Run(() => PrepareSession(session), ct);
            ct.ThrowIfCancellationRequested();

            // Do not spend a player's quota on a setup that cannot run locally.
            Feedback.Text = "正在检测模型连接。只使用内置样本，测试可能计费。";
            var mt = TranslationCard.Probe;
            var asr = SpeechCard.Probe;
            // A cloud TTS connection probe is unnecessary with no currently
            // deliverable target. The user may later confirm the prepared game
            // device; the next valid utterance can use its configured model.
            bool ttsProbe=externalAudio||session.Delivery?.CanDeliver==true;
            var probeConfig=config with{VoiceOutputEnabled=config.CanVoiceOutput&&inputs.Tts!=null&&ttsProbe};
            if(!externalAudio&&config.CanVoiceOutput&&inputs.Tts==null)
            {
                config.VoiceOutputEnabled=false;session.VoiceOutputEnabled=false;
                notice+=(notice.Length==0?"":" · ")+"英文语音合成待配置";
            }
            var failure = await connections.CheckAsync(services!, config.JapanMode,
                (client, token) => (client.Voice ? asr : mt)(client, token), modelScheduler, log, ct,
                inputs.Tts as ICloudSpeechSynthesizer, externalAudio?config:probeConfig, voiceCache);
            ct.ThrowIfCancellationRequested();
            if(failure?.Tts!=null)
            {
                if(externalAudio)
                {
                    BlockStart(log,"stage=tts reason=error",NavModels,failure.Message,VoiceOutputCard);return;
                }
                // Translation and ASR remain valid independently of TTS.
                config.VoiceOutputEnabled=false;session.VoiceOutputEnabled=false;
                inputs.Tts?.Dispose();inputs.Tts=null;
                notice+=(notice.Length==0?"":" · ")+"英文语音检测失败";
                if(failure.Translation==null&&failure.Speech==null)failure=null;
                else failure=failure with{Tts=null};
            }
            if (failure != null)
            {
                BlockStart(log, $"stage={(failure.Voice ? "asr" : "translation")} reason=error",
                    NavModels, failure.Message, failure.Voice ? SpeechCard : TranslationCard);
                if (failure.Translation != null) TranslationCard.Report(failure.Translation, error: true);
                if (failure.Speech != null) SpeechCard.Report(failure.Speech, error: true);
                return;
            }

            WorkspaceHeader.IsEnabled = WorkspaceBody.IsEnabled = true;
            if(externalAudio)notice=services!.Speech!=null&&!teamListen.Passed?teamListen.Summary:"";
            BeginTranslation(session, config, log, ct, notice);
            await Task.Run(() => RunSession(session, inputs, ct), ct);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && (live == null || ex is OperationCanceledException))
        {
            if (live == null) log.Info("session.blocked", "reason=canceled");
            Feedback.Text = "";
        }
        catch (LiveSession.InputException ex)
        {
            BlockStart(log, "stage=prepare reason=initialize_failed", ex.Section == InputSection.VoiceOutput ? NavModels : NavSettings, ex.Message,
                ex.Section switch { InputSection.Chat => ChatCard, InputSection.VoiceOutput => VoiceOutputCard, _ => AudioCard });
        }
        catch (Exception ex)
        {
            log.Error("session.failed", ex);
            if (live == null)
                BlockStart(log, "stage=prepare reason=error", NavHome, "启动检测失败，请检查所选功能的本地模型和设备后重试。");
            else Feedback.Text = "翻译中断，请检查所选功能的本地模型和设备。";
        }
        finally
        {
            ClearSessionWarning(clearText: false);
            attempt.Cancel();
            if(sarHost==null)timer.Stop();
            if (live != null)
            {
                Tick(null, EventArgs.Empty);
                live.LogStop();
                live = null;
                SetLanguageSession(null);
                CloseOverlay();
                RenderSample();
                PreviewTitle.Text = "字幕预览 · 示例";
            }
            if(!externalAudio&&sarHost?.Healthy==false)RefreshSarStatus();
            running = null;
            worker = null;
            ShowState("已暂停", false);
            WorkspaceHeader.IsEnabled = WorkspaceBody.IsEnabled = true;
            ModePicker.IsEnabled = TranslationCard.Fields.IsEnabled = SpeechCard.Fields.IsEnabled = true;
            RefreshAudioOptions();
            StartButton.IsEnabled = true;
            StartButton.Content = "开始翻译";
        }
    }

    Task StopAsync()
    {
        if (running == null) return Task.CompletedTask;
        StartButton.IsEnabled = false;
        if (live == null) ShowState("正在取消", false);
        Feedback.Text = "";
        running.Cancel();
        return worker ?? Task.CompletedTask;
    }
}
