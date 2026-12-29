using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Wayu;

public partial class MainWindow : Window
{
    readonly Options settings;
    readonly Action<Options> save;
    readonly ModelStore models;
    RadioButton? afterDiscard;
    readonly Func<List<AudioChoice>> listDevices;
    readonly Func<List<PlaybackChoice>> listPlaybackDevices;
    readonly Func<string, string> readListenTarget;
    readonly Func<string, bool, string, bool, bool, TeamListenReport> inspectTeamListen;
    TeamListenReport teamListen = TeamListenCheck.Evaluate("", false, default);
    bool teamInputAvailable;
    HashSet<string> availableMics = [];
    readonly LogScope appLog;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    bool ready, closing, refreshing, pickingArea;
    PauseShortcut? pauseShortcut, areaShortcut;
    SupportWindow? support;
    readonly SupportFiles supportFiles;
    string? sidebarGroup;
    long? lastLatency;
    Caption[] rows = [];
    Overlay? overlay;
    TrayIcon? tray;
    readonly TranslationMemory translationMemory = new();
    readonly ModelScheduler modelScheduler = new();
    readonly ModelPool<LocalOcr> ocrPool = new(() => new(), ocr => ocr.ClearCache());
    readonly ModelPool<SileroModel> vadPool = new(() => new());
    LiveSession? live;
    CancellationTokenSource? running;
    Task? worker;
    readonly Timeline timeline = new(Timeline.HistoryCapacity);
    readonly DispatcherTimer replyTimer = new();
    long fadeAt;
    double replyOpacity = 1;
    readonly DispatcherTimer captionKeyTimer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    bool historyOpen, lockKeyDown;
    int VisibleCount => historyOpen ? Timeline.HistoryCapacity : Timeline.DefaultCapacity;
    internal Action OpenSoundSettings { get; init; } = AudioChoice.OpenSoundRecordingSettings;
    internal Action OpenMicPrivacySettings { get; init; } = AudioChoice.OpenMicrophonePrivacySettings;
    internal Func<string, string, string, TeamAudioSetupResult>? ConfigureTeamAudio { get; init; }
    internal Func<int, bool> CaptionKeyHeld { get; init; } = TalkKey.Held;
    internal Func<Window, Options, (Region Box, int Width, int Height, string Device)?> PickChatArea { get; init; } = (owner, options) => Calibration.Pick(owner, options);
    internal Func<Window, Options, (Region Box, int Width, int Height, string Device)?>? PickChatAreaFromHotkey { get; init; }
    public MainWindow() : this(Options.Load(), options => options.Save(), new Vault(), log: App.Log)
    {
        ContentRendered += CheckOnFirstRender;
        ContentRendered += GuideSarAfterFirstRender;
        SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)!;
            AttachPauseShortcut(PauseShortcut.Attach(source, ToggleTranslation));
            AttachAreaShortcut(PauseShortcut.Attach(source, TriggerAreaSelection, PauseShortcut.AreaIdBase));
        };
    }
    internal MainWindow(Options settings, Action<Options> save, IModelVault vault,
        Func<List<AudioChoice>>? listDevices = null, LogScope log = default, SupportFiles? supportFiles = null,
        Func<string, bool, string, bool, bool, TeamListenReport>? inspectTeamListen = null, LanguagePackUpdater? languageUpdater = null,
        Func<List<PlaybackChoice>>? listPlaybackDevices = null, Func<string, string>? readListenTarget = null, bool sarUi = false)
    {
        this.settings = settings;
        this.save = save;
        models = new ModelStore(settings, vault, save);
        externalAudio = listDevices != null && !sarUi;
        syntheticSar=sarUi;
        this.listDevices = listDevices ?? AudioChoice.Devices;
        this.listPlaybackDevices = listPlaybackDevices ?? (listDevices == null ? AudioChoice.PlaybackDevices : static () => []);
        this.readListenTarget = readListenTarget ?? (static _ => "");
        this.inspectTeamListen = inspectTeamListen ?? ((id, available, _, checkTeam, checkMic) => TeamListenCheck.Evaluate(id, available, default, checkTeam, checkMic));
        ConfigureTeamAudio = static (_, _, _) => new(false, "", "", [], "当前环境未连接测试配置接口。");
        this.supportFiles = supportFiles ?? SupportFiles.Installed;
        this.languageUpdater = languageUpdater ?? LanguagePackUpdater.Production();
        appLog = log;
        InitializeComponent();
        InitializeSarUi();
        WorkspaceTheme.Apply(this, settings.LightTheme);
        SelectTheme();
        RefreshSupport();
        VersionLabel.Text = $"v{App.DisplayVersion}";
        UpdateSummary.Text = $"当前版本  v{App.DisplayVersion}";
        RefreshLanguageVersion();
        CheckOnStartup.IsChecked = settings.AutoCheckUpdates;
        TranslationCard.Attach(false, models, () => ModelSaved(speech: false), log);
        SpeechCard.Attach(true, models, () => ModelSaved(speech: true), log);
        Feedback.Text = models.Warning ?? settings.ProfileNotice ?? "";
        Logs.Attach(appLog.Writer, Confirm, error => Feedback.Text = error);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        MaxHeight = SystemParameters.WorkArea.Height;
        NavHome.IsChecked = true;
        ChatToggle.IsChecked = settings.TextEnabled;
        ChatNickname.Text = settings.ChatNickname;
        TeamVoiceToggle.IsChecked = settings.TeamVoiceEnabled;
        if (!TalkKey.Valid(settings.DictationKey))
        {
            settings.DictationEnabled = false;
            settings.DictationKey = TalkKey.Mouse4;
        }
        DictationToggle.IsChecked = settings.DictationEnabled;
        DictationButton.ItemsSource = TalkKey.Choices.Skip(1);
        DictationButton.SelectedItem = TalkKey.Choices.First(k => k.Code == settings.DictationKey);
        RefreshModelStatusCache();
        if (settings.CanVoiceOutput) voiceModel = InspectModel(false);
        InitializeVoiceSettings();
        PauseButton.ItemsSource = PauseShortcut.Choices;
        PauseButton.SelectedItem = PauseShortcut.Choices.FirstOrDefault(k => k.Code == settings.PauseKey) ?? PauseShortcut.Choices[0];
        settings.PauseKey = ((TalkKey)PauseButton.SelectedItem).Code;
        AreaButton.ItemsSource = PauseShortcut.Choices;
        AreaButton.SelectedItem = PauseShortcut.Choices.FirstOrDefault(k => k.Code == settings.AreaKey) ?? PauseShortcut.Choices[0];
        settings.AreaKey = ((TalkKey)AreaButton.SelectedItem).Code;
        TalkKey[] lockKeys = [new(0, "不绑定"), .. TalkKey.CaptionChoices];
        LockButton.ItemsSource = lockKeys;
        var defaultLockKey = lockKeys.Single(k => k.Code == Options.DefaultLockKey);
        LockButton.ToolTip = $"按一次切换锁定位置，默认 {defaultLockKey.Label}";
        LockButton.SelectedItem = lockKeys.FirstOrDefault(k => k.Code == settings.LockKey) ?? lockKeys[0];
        settings.LockKey = ((TalkKey)LockButton.SelectedItem).Code;
        HistoryButton.ItemsSource = TalkKey.CaptionChoices;
        var defaultHistoryKey = TalkKey.CaptionChoices.Single(k => k.Code == Options.DefaultHistoryKey);
        HistoryButton.ToolTip = $"按住回看最近 8 条字幕，默认 {defaultHistoryKey.Label}";
        var historyKey = TalkKey.CaptionChoices.FirstOrDefault(k => k.Code == settings.HistoryKey);
        if (historyKey == null) settings.HistoryEnabled = false; // Older settings used 0 for off.
        HistoryToggle.IsChecked = settings.HistoryEnabled;
        HistoryButton.SelectedItem = historyKey ?? defaultHistoryKey;
        settings.HistoryKey = ((TalkKey)HistoryButton.SelectedItem).Code;
        RefreshCaptionHints();
        RefreshAudioOptions();
        RefreshCaptionControls();
        LoadDevices();
        RefreshLabels();
        timer.Tick += Tick;
        replyTimer.Tick += (_, _) => PollReply(Environment.TickCount64);
        captionKeyTimer.Tick += (_, _) => PollCaptionKeys();
        ApplyMode();
        ready = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WorkspaceTheme.UpdateTitleBar(this, settings.LightTheme);
        tray = new TrayIcon(RestoreFromTray, StopAsync, ExitAsync);
        Application.Current.SessionEnding += SessionEnding;
    }

    void SelectTheme()
    {
        LightMode.IsChecked = settings.LightTheme;
        DarkMode.IsChecked = !settings.LightTheme;
    }

    void SwitchTheme(object sender, RoutedEventArgs e)
    {
        bool light = sender == LightMode;
        if (light != settings.LightTheme && TrySave(settings with { LightTheme = light }))
        {
            settings.LightTheme = light;
            WorkspaceTheme.Apply(this, light);
            if (support != null) WorkspaceTheme.Apply(support, light);
        }
        SelectTheme();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        HideUpdates();
        TranslationCard.Reset();
        SpeechCard.Reset();
        ClearDiscard();
        if (!closing && tray != null)
        {
            e.Cancel = true;
            support?.Close();
            Persist();
            hiddenToTray = true;
            Hide();
            appLog.Info("window.hidden", $"running={live != null}");
        }
        base.OnClosing(e);
    }

    bool hiddenToTray, previewDirty;

    internal void RestoreFromTray()
    {
        if (closing || pickingArea) return;
        hiddenToTray = false;
        if (previewDirty) RenderPreview();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        appLog.Info("window.restored");
    }

    void SessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        closing = true;
        confirmation?.Stop();
        running?.Cancel();
        Persist();
    }

    internal Task ExitAsync() => ExitCoreAsync(updating: false);

    async Task ExitCoreAsync(bool updating)
    {
        if (closing) return;
        closing = true;
        try
        {
            voicePreview?.Cancel();
            voiceModelDownloading?.Cancel();
            await StopAsync();
            await CloseSarHostAsync(updating);
            await voiceDownloadWork;
            Persist();
        }
        finally { Close(); }
    }

    protected override void OnClosed(EventArgs e)
    {
        if(sarHost!=null){try{sarHost.Dispose();}catch(Exception ex){appLog.Error("audio.setup_failed",ex);}sarHost=null;}
        TranslationCard.Detach();
        SpeechCard.Detach();
        pauseShortcut?.Dispose();
        areaShortcut?.Dispose();
        updateLifetime.Cancel();
        localVoiceModel.Reset();
        updateLifetime.Dispose();
        Application.Current.SessionEnding -= SessionEnding;
        confirmation?.Stop();
        timer.Stop();
        captionKeyTimer.Stop();
        replyTimer.Stop();
        tray?.Dispose();
        tray = null;
        ocrPool.Dispose();
        vadPool.Dispose();
        base.OnClosed(e);
    }
    void RefreshSupport()
    {
        sidebarGroup = supportFiles.ReadGroup();
        SidebarNumber.Content = sidebarGroup ?? "暂未提供";
        SidebarNumber.FontSize = sidebarGroup is { Length: > 10 } ? 12 : 14;
        CopySidebarGroup.IsEnabled = sidebarGroup != null;
        bool folded = settings.SupportCollapsed;
        SidebarGroup.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;
        SidebarWeChat.Content = folded ? null : supportFiles.ReadCode("wechat");
        SidebarAlipay.Content = folded ? null : supportFiles.ReadCode("alipay");
        FoldSupport.Content = folded ? "\uE70D" : "\uE70E";
        string action = folded ? "展开赞赏码和群号" : "收起赞赏码和群号";
        FoldSupport.ToolTip = action + "，下次启动保持此状态";
        System.Windows.Automation.AutomationProperties.SetName(FoldSupport, action);
    }

    void ToggleSupport(object sender, RoutedEventArgs e)
    {
        settings.SupportCollapsed = !settings.SupportCollapsed;
        if (!Persist()) settings.SupportCollapsed = !settings.SupportCollapsed;
        RefreshSupport();
    }

    // Expire only the confirmation we posted. Never clear a later error or warning.
    DispatcherTimer? confirmation;
    DispatcherTimer? sessionWarningTimer;
    string? sessionWarningText;
    string? previousFeedback;
    internal TimeSpan SessionWarningDuration { get; set; } = TimeSpan.FromSeconds(8);

    void Confirm(string message)
    {
        ClearSessionWarning(clearText: false);
        Feedback.Text = message;
        confirmation?.Stop();
        var delay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        confirmation = delay;
        delay.Tick += (_, _) =>
        {
            delay.Stop();
            if (confirmation != delay) return;
            confirmation = null;
            if (Feedback.Text == message) Feedback.Text = "";
        };
        delay.Start();
    }

    internal void ShowSessionWarning(string message)
    {
        if (sessionWarningText == null || Feedback.Text != sessionWarningText)
            previousFeedback = confirmation == null ? Feedback.Text : "";
        confirmation?.Stop();
        confirmation = null;
        sessionWarningTimer?.Stop();
        sessionWarningText = message;
        Feedback.Text = message;
        var delay = new DispatcherTimer { Interval = SessionWarningDuration };
        sessionWarningTimer = delay;
        delay.Tick += (_, _) =>
        {
            delay.Stop();
            if (sessionWarningTimer != delay) return;
            ClearSessionWarning();
        };
        delay.Start();
    }

    void ClearSessionWarning(bool clearText = true)
    {
        sessionWarningTimer?.Stop();
        sessionWarningTimer = null;
        var previous = sessionWarningText;
        sessionWarningText = null;
        if (clearText && previous != null && Feedback.Text == previous) Feedback.Text = previousFeedback ?? "";
        previousFeedback = null;
    }

    internal void ShowPersistentWarning(string message)
    {
        ClearSessionWarning(clearText: false);
        confirmation?.Stop();
        confirmation = null;
        Feedback.Text = message;
    }

    void CopySidebarNumber(object sender, RoutedEventArgs e)
    {
        if (sidebarGroup == null) return;
        if (supportFiles.TryCopy(sidebarGroup)) Confirm("已复制 QQ 群号。");
        else Feedback.Text = "复制失败，请重试。";
    }

    void OpenSupport(object sender, RoutedEventArgs e)
    {
        if (support == null)
        {
            RefreshSupport();
            support = new SupportWindow(supportFiles, sidebarGroup, SidebarWeChat.Content as BitmapSource,
                SidebarAlipay.Content as BitmapSource) { Owner = this };
            WorkspaceTheme.Apply(support, settings.LightTheme);
            support.SourceInitialized += (sender, _) => WorkspaceTheme.UpdateTitleBar((Window)sender!, settings.LightTheme);
            support.Closed += (_, _) => support = null;
            support.Show();
        }
        else support.Activate();
        if (sender == SidebarWeChat) support.ShowCode(support.WeChat);
        else if (sender == SidebarAlipay) support.ShowCode(support.Alipay);
        else support.ShowAll();
    }

    internal void AttachPauseShortcut(PauseShortcut shortcut)
    {
        pauseShortcut = shortcut;
        RefreshPauseBinding();
    }
    internal void AttachAreaShortcut(PauseShortcut shortcut)
    {
        areaShortcut = shortcut;
        RefreshAreaBinding();
    }
    void ChangePauseKey(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || PauseButton.SelectedItem is not TalkKey key) return;
        int previous = settings.PauseKey;
        settings.PauseKey = key.Code;
        if (Persist()) return;
        settings.PauseKey = previous;
        ready = false;
        PauseButton.SelectedItem = PauseShortcut.Choices.Single(k => k.Code == previous);
        ready = true;
        RefreshPauseBinding();
    }
    void ChangeAreaKey(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || AreaButton.SelectedItem is not TalkKey key) return;
        int previous = settings.AreaKey;
        settings.AreaKey = key.Code;
        if (Persist()) return;
        settings.AreaKey = previous;
        ready = false;
        AreaButton.SelectedItem = PauseShortcut.Choices.Single(k => k.Code == previous);
        ready = true;
        RefreshAreaBinding();
    }
    // A session can temporarily disable voice output.
    bool GamePttTarget=>externalAudio||Applied(settings).WantsGame&&Applied(settings).WantsTx;
    internal Options ShortcutSettings => settings with {
        VoiceOutputEnabled=VoiceOutputOn,GameVoiceKey=GamePttTarget?settings.GameVoiceKey:0};
    void RefreshPauseBinding()
    {
        string conflict = PauseShortcut.Conflict(ShortcutSettings);
        if (pauseShortcut?.Bind(conflict == "" ? settings.PauseKey : 0) == false)
            conflict = "已被占用";
        PauseHint.Text = conflict;
        PauseWarning.Content = $"启停键{conflict}";
        RefreshPauseWarning();
        string shortcut = conflict == "" && settings.PauseKey != 0 ? ((TalkKey)PauseButton.SelectedItem).Label : "";
        AutomationProperties.SetHelpText(StartButton, shortcut);
        StartButton.ToolTip = shortcut.Length > 0 ? $"全局快捷键  ·  {shortcut}\n{Privacy}" : Privacy;
    }
    void RefreshAreaBinding()
    {
        if (settings.JapanMode)
        {
            areaShortcut?.Bind(0);
            AreaKeyHint.Text = "日服已停用";
            return;
        }
        string conflict = PauseShortcut.AreaConflict(ShortcutSettings);
        if (areaShortcut?.Bind(conflict == "" ? settings.AreaKey : 0) == false)
            conflict = "已被占用";
        AreaKeyHint.Text = conflict;
        const string guide = "框住频道、昵称和正文，避开右侧滚动条和底部待输入行";
        SelectArea.ToolTip = conflict == "" && settings.AreaKey != 0
            ? $"全局快捷键  ·  {((TalkKey)AreaButton.SelectedItem).Label}（{guide}）" : $"{guide}。";
    }
    void RefreshPauseWarning() => PauseWarning.Visibility =
        Home.Visibility == Visibility.Visible && PauseHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    string Privacy => "首次使用或更改配置后会自动测试所需接口，可能计费。\n" + (settings.JapanMode
        ? "日服不读取屏幕\n切换窗口后仍会采集 语音和译文请求可能计费"
        : "切换窗口后仍会采集\n选区内英语占一半或以上的聊天和有效语音可能上传并计费");

    void SelectPage(RadioButton selected)
    {
        if (selected != NavModels && ModelsPanel.Visibility == Visibility.Visible)
        {
            TranslationCard.Cancel();
            SpeechCard.Cancel();
            if (TranslationCard.Changed || SpeechCard.Changed)
            {
                NavModels.IsChecked = true;
                afterDiscard = selected;
                DraftNotice.Text = "模型配置尚未保存。";
                DiscardPanel.Visibility = Visibility.Visible;
                return;
            }
        }
        ClearDiscard();
        selected.IsChecked = true;
        bool home = selected == NavHome;
        Home.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
        RefreshPauseWarning();
        PageTitle.Text = home ? "翻译工作台" : selected.Content.ToString();
        SettingsPanel.Visibility = selected == NavSettings ? Visibility.Visible : Visibility.Collapsed;
        if ((selected == NavSettings || selected == NavModels) && running == null) RefreshVoiceDevices();
        if (selected == NavModels && ModelsPanel.Visibility != Visibility.Visible)
        {
            TranslationCard.OnPageOpened();
            SpeechCard.OnPageOpened();
        }
        ModelsPanel.Visibility = selected == NavModels ? Visibility.Visible : Visibility.Collapsed;
        Logs.Visibility = selected == NavLogs ? Visibility.Visible : Visibility.Collapsed;
        Scroller.Visibility = selected == NavLogs ? Visibility.Collapsed : Visibility.Visible;
        Scroller.ScrollToTop();
        Feedback.Text = selected == NavModels ? ModelHint :
            selected == NavSettings && running != null ? "暂停后可修改录音键、设备和翻译设置。" : "";
    }
    void OpenSystemSoundSettings(object sender, RoutedEventArgs e)
    {
        try
        {
            OpenSoundSettings();
            Feedback.Text = externalAudio?"配置 CABLE Output 侦听后，请重新检测。":"检查瓦语虚拟端点与实体设备后，请重新检测。";
        }
        catch (Exception ex)
        {
            appLog.Error("audio.sound_panel_failed", ex);
            Feedback.Text = "无法打开系统声音面板，请按 Win + R 输入 mmsys.cpl 后回车，打开「录制」页。";
        }
    }
    void OpenMicrophonePrivacySettings(object sender, RoutedEventArgs e)
    {
        try
        {
            OpenMicPrivacySettings();
            Feedback.Text = "允许桌面应用访问麦克风后，请重新检测。";
        }
        catch (Exception ex)
        {
            appLog.Error("audio.mic_privacy_failed", ex);
            Feedback.Text = "无法打开麦克风隐私设置，请打开 Windows「设置 → 隐私（或隐私和安全性）→ 麦克风」开启桌面应用权限。";
        }
    }
    string ModelHint => running != null ? "暂停后可修改或测试模型。" :
        models.Warning ?? "";

    void PresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || running != null || ModelPresetPicker.SelectedIndex <= 0) return;
        int index = ModelPresetPicker.SelectedIndex;
        ModelPresetPicker.SelectedIndex = 0;
        TranslationCard.SelectPresetVendor(index switch { 2 => "bailian", 3 => "silicon", _ => "deepseek" });
        SpeechCard.SelectPresetVendor(index switch { 3 => "silicon", 4 => "deepseek", _ => "bailian" });
    }

    bool savingDraft;
    void SaveDraft(object sender, RoutedEventArgs e)
    {
        var target = afterDiscard ?? NavModels;
        var cards = new[] { TranslationCard, SpeechCard }.Where(c => c.Changed).ToArray();
        if (cards.Length == 2 && cards.Any(c => c.Copying))
        {
            DraftNotice.Text = "请先单独保存复制来源，再重新复制密钥。";
            return;
        }
        foreach (var card in cards)
            if (!card.ValidateDraft(out var error))
            {
                card.Report(error, true);
                DraftNotice.Text = "请检查" + card.Title.Text + "配置。";
                ScrollToCard(card);
                return;
            }
        savingDraft = true;
        try
        {
            foreach (var card in cards)
                if (!card.TrySave())
                {
                    DraftNotice.Text = (card != cards[0] ? "翻译已保存，" : "") + card.Title.Text + "保存失败。";
                    ScrollToCard(card);
                    return;
                }
        }
        finally { savingDraft = false; }
        ClearDiscard();
        SelectPage(target);
    }

    void ClearDiscard()
    {
        afterDiscard = null;
        DiscardPanel.Visibility = Visibility.Collapsed;
    }
    void KeepDraft(object sender, RoutedEventArgs e) => ClearDiscard();
    void DiscardDraft(object sender, RoutedEventArgs e)
    {
        TranslationCard.Reset();
        SpeechCard.Reset();
        RefreshModelStatusCache();
        RefreshLabels();
        SelectPage(afterDiscard ?? NavModels);
    }

    void ModelSaved(bool speech)
    {
        if (!savingDraft) ClearDiscard();
        RefreshModelStatusCache();
        RefreshAudioOptions();
        RefreshLabels();
        if (!speech)
        {
            translationMemory.CheckModel(models.Current.Translation);
            SpeechCard.Refresh();
        }
        else TranslationCard.Refresh();
        if (models.Warning == null) Confirm(speech ? "语音识别配置已保存。" : "翻译配置已保存。");
        else Feedback.Text = models.Warning;
    }
    void OpenModels(object sender, RoutedEventArgs e)
    {
        SelectPage(NavModels);
        if (translationConfigured && !speechConfigured) SpeechCard.BringIntoView();
    }
    void Navigate(object sender, RoutedEventArgs e)
    {
        var page = (RadioButton)sender;
        if (page == NavHome && Home.Visibility == Visibility.Visible ||
            page == NavSettings && SettingsPanel.Visibility == Visibility.Visible ||
            page == NavModels && ModelsPanel.Visibility == Visibility.Visible ||
            page == NavLogs && Logs.Visibility == Visibility.Visible) return;
        SelectPage(page);
    }
    void OpenSettings(object sender, RoutedEventArgs e) => SelectPage(NavSettings);

    void JumpToSection(object sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: string name } && FindName(name) is FrameworkElement section)
        {
            if (section == AudioCard && ModelsPanel.Visibility == Visibility.Visible)
                SelectPage(NavSettings);
            ScrollToCard(section);
        }
    }

    void ScrollToCard(FrameworkElement section)
    {
        if (section == VoiceOutputCard)
        {
            voiceCardExpanded = true;
            RefreshVoiceCard();
            UpdateLayout();
        }
        var panel = ModelsPanel.IsAncestorOf(section) ? ModelsPanel : SettingsPanel;
        if (panel.Visibility != Visibility.Visible || !panel.IsAncestorOf(section)) return;
        Scroller.UpdateLayout();
        Scroller.ScrollToVerticalOffset(section.TranslatePoint(new Point(), panel).Y);
    }

    void WorkspaceResized(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        bool compact = e.NewSize.Width < 980;
        WorkspaceHeader.Width = compact ? 88 : 148;
        BrandName.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    void SourceCardResized(object sender, SizeChangedEventArgs e)
    {
        bool narrow = Sources.Columns == 1 && e.NewSize.Width < 350;
        DictationIcon.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        int inset = narrow ? 6 : 16;
        SourceCard.Padding = new Thickness(inset, 12, inset, 12);
    }

    void HomeResized(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || e.NewSize.Width <= 0) return;
        // Reserve 405 DIP for the unscaled caption board plus its padding and the column gap.
        // Use the scroller width, independent of whether the vertical scrollbar is visible.
        bool compact = e.NewSize.Width < 780;
        Home.ColumnDefinitions[1].MinWidth = compact ? 0 : 468;
        Grid.SetColumnSpan(ControlColumn, compact ? 2 : 1);
        Sources.Columns = compact ? 3 : 1;
        Grid.SetColumn(PreviewColumn, compact ? 0 : 1);
        Grid.SetColumnSpan(PreviewColumn, compact ? 2 : 1);
        Grid.SetRow(PreviewColumn, compact ? 1 : 0);
        PreviewColumn.Margin = compact ? new Thickness(0, 12, 0, 0) : new Thickness(12, 0, 0, 0);
        DockPanel.SetDock(ServiceHeader, compact ? Dock.Right : Dock.Top);
        ServiceTitle.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ServiceDetails.Columns = compact ? 2 : 1;
        RefreshHomeReadiness();
        TranslationSummary.Margin = compact ? new Thickness(0, 0, 24, 0) : new Thickness(0);
        ServiceDetails.Margin = compact ? new Thickness(0, 0, 12, 0) : new Thickness(0, 4, 0, 0);
    }

    void RefreshLabels()
    {
        var services = models.Current;
        var mt = Providers.Find(services.Translation.Provider, false)!;
        var asr = Providers.Find(services.Speech.Provider, true)!;
        HomeTranslationModel.Text = services.Translation.Model;
        HomeVoiceModel.Text = services.Speech.Model;
        HomeTranslationModel.ToolTip = $"{mt.Name}  ·  {services.Translation.Model}";
        HomeVoiceModel.ToolTip = $"{asr.Name}  ·  {services.Speech.Model}";
        bool readyForVoice = !(settings.TeamVoiceEnabled || settings.DictationEnabled) || speechConfigured;
        CloudStatus.Content = !translationConfigured ? "配置翻译服务" :
            !readyForVoice ? "配置语音识别" : "模型配置  ·  已保存";
        RefreshHomeReadiness();
        RefreshChatArea();
    }
    void RefreshChatArea()
    {
        ChatLabel.Text = settings.Chat is Region c ? $"{c.Width} × {c.Height} 像素" : "主屏左下角 · 自动缩放";
        ChatToggleDetail.Text = settings.JapanMode ? "日服暂未开放" : settings.Chat == null ? "主屏左下角" : ChatLabel.Text;
        ChatLabel.ToolTip = settings.Chat is Region box
            ? $"屏幕 {settings.ScreenW} × {settings.ScreenH}    左上角 ({box.X}, {box.Y})" : null;
        ResetArea.IsEnabled = settings.Chat != null;
    }
    void SaveNickname(object sender, RoutedEventArgs e)
    {
        if (settings.ChatNickname != ChatNickname.Text.Trim()) Persist();
    }

    bool Persist()
    {
        if (!ready) return false;
        settings.ChatNickname = ChatNickname.Text.Trim();
        RefreshCaptionHints();
        if (overlay?.CaptionPosition is { } position && double.IsFinite(position.X) && double.IsFinite(position.Y))
        {
            settings.Left = position.X; settings.Top = position.Y;
        }
        return TrySave(settings);
    }
    bool TrySave(Options value)
    {
        try { save(value); return true; }
        catch (Exception ex)
        {
            appLog.Error("settings.save_failed", ex);
            Feedback.Text = "无法保存设置，请检查本机目录权限。";
            return false;
        }
    }
    IReadOnlyList<AudioChoice> LoadDevices(bool refreshReport = true)
    {
        try
        {
            var devices = listDevices();
            ShowDevices(devices);
            if (refreshReport && TeamListenCard.Visibility == Visibility.Visible) RunTeamListenCheck(logWarning: false);
            return devices;
        }
        catch (Exception ex)
        {
            DeviceListFailed(ex, appLog);
            return [];
        }
    }
    void ShowDevices(IReadOnlyList<AudioChoice> devices)
    {
        if(!externalAudio){ShowSarDevices(devices);return;}
        refreshing = true;
        try
        {
            var cables = devices.Where(d => d.Cable).ToList();
            if (string.IsNullOrEmpty(settings.TeamInput) && cables.Count == 1) settings.TeamInput = cables[0].Id;
            if (!cables.Any(d => d.Id == settings.TeamInput))
                cables.Insert(0, new(settings.TeamInput, !string.IsNullOrEmpty(settings.TeamInput) ? "上次选择的声道已断开，请重新选择"
                    : cables.Count == 0 ? "未找到 VB-CABLE，请安装后刷新" : "请选择 CABLE Output"));
            Device.ItemsSource = cables;
            Device.SelectedItem = cables.First(d => d.Id == settings.TeamInput);
            var inputs = devices.Where(d => !d.Cable).ToList();
            availableMics = inputs.Select(d => d.Id).ToHashSet();
            if (string.IsNullOrEmpty(settings.Microphone) && inputs.FirstOrDefault(d => d.IsDefault) is { } defaultMic)
                settings.Microphone = defaultMic.Id;
            if (!inputs.Any(d => d.Id == settings.Microphone))
                inputs.Insert(0, new(settings.Microphone, string.IsNullOrEmpty(settings.Microphone) ? "请选择本人麦克风" : "上次使用的麦克风不可用"));
            Mic.ItemsSource = inputs;
            Mic.SelectedItem = inputs.First(d => d.Id == settings.Microphone);
            teamInputAvailable = devices.Any(d => d.Cable && d.Id.Length > 0 && d.Id == settings.TeamInput);

            List<PlaybackChoice> outputs;
            try { outputs = listPlaybackDevices(); }
            catch (Exception ex)
            {
                appLog.Error("audio.playback_devices_failed", ex);
                outputs = [];
            }
            string micAdapter = inputs.FirstOrDefault(d => d.Id == settings.Microphone)?.Adapter ?? "";
            string currentListen = teamInputAvailable ? readListenTarget(settings.TeamInput) : "";
            string preferredOutput = TeamAudioSetup.PickPreferredRender(
                outputs, settings.TeamListenOutput, currentListen, micAdapter);
            if (!string.IsNullOrEmpty(preferredOutput)) settings.TeamListenOutput = preferredOutput;
            var outputList = outputs.ToList();
            string selectedOutputId = outputList.Any(o => o.Id == settings.TeamListenOutput) ? settings.TeamListenOutput : "";
            if (string.IsNullOrEmpty(selectedOutputId))
                outputList.Insert(0, new("", outputList.Count == 0 ? "未检测到可用耳机或扬声器" : "请选择收听耳机"));
            ListenOutput.ItemsSource = outputList;
            ListenOutput.SelectedItem = outputList.First(o => o.Id == selectedOutputId);
        }
        finally { refreshing = false; }
        RefreshHomeReadiness();
    }
    void DeviceListFailed(Exception ex, LogScope log)
    {
        refreshing = true;
        try
        {
            Device.ItemsSource=Mic.ItemsSource=ListenOutput.ItemsSource=null;
            if(!externalAudio)
            {
                sarCapture=[];sarPlayback=[];GameVoiceInput.ItemsSource=EnglishDestination.ItemsSource=null;
                GameOutputHint.Text=GameInputHint.Text=MicHint.Text=ListenHint.Text=EnglishHint.Text="设备不可用";
            }
        }
        finally { refreshing = false; }
        availableMics.Clear();
        teamInputAvailable = false;
        RefreshHomeReadiness();
        teamListen = TeamListenCheck.Evaluate("", false, default);
        TeamListenCard.Visibility = TeamListenPassHint.Visibility = OpenMicPrivacyButton.Visibility = Visibility.Collapsed;
        log.Error("audio.devices_failed", ex);
        Feedback.Text = "暂时无法列出录音设备，请稍后刷新。";
    }
    void RunTeamListenCheck(bool logWarning)
    {
        if(!externalAudio){RefreshSarStatus();return;}
        if (Device.SelectedItem is AudioChoice selected)
            teamInputAvailable = selected.Cable && selected.Id.Length > 0 && selected.Id == settings.TeamInput;
        else
            teamInputAvailable = false;
        // When nothing is enabled, still allow setting up the devices in advance.
        bool setup = !settings.TeamVoiceEnabled && !settings.NeedsMicrophone;
        bool checkTeam = settings.TeamVoiceEnabled || setup && teamInputAvailable;
        bool checkMic = settings.NeedsMicrophone || setup && !string.IsNullOrEmpty(settings.Microphone);
        ShowListenReport(InspectAudio(settings, teamInputAvailable, checkTeam, checkMic, appLog), logWarning ? appLog : default);
    }
    TeamListenReport InspectAudio(Options config, bool available, bool checkTeam, bool checkMic, LogScope log)
    {
        if(!externalAudio)return InspectSar(config,checkTeam,checkMic);
        string team = checkTeam ? config.TeamInput : "";
        string mic = checkMic ? config.Microphone : "";
        try { return inspectTeamListen(team, checkTeam && available, mic, checkTeam, checkMic); }
        catch (Exception ex)
        {
            log.Error("audio.listen_check_failed", ex);
            return TeamListenCheck.Evaluate(team, checkTeam && available, default, checkTeam, checkMic);
        }
    }
    void ShowListenReport(TeamListenReport report, LogScope log)
    {
        teamListen = report;
        if (teamListen.Passed)
        {
            TeamListenCard.Visibility = Visibility.Collapsed;
            OpenMicPrivacyButton.Visibility = Visibility.Collapsed;
            TeamListenPassHint.ToolTip = teamListen.Title;
            TeamListenPassHint.Visibility = Visibility.Visible;
            return;
        }
        TeamListenPassHint.Visibility = Visibility.Collapsed;
        bool warn = teamListen.IsWarning;
        string bg = warn ? "WarningBg" : "SurfaceSubtle";
        string border = warn ? "WarningBorder" : "Line";
        string ink = warn ? "WarningInk" : "Muted";
        TeamListenCard.SetResourceReference(Border.BackgroundProperty, bg);
        TeamListenCard.SetResourceReference(Border.BorderBrushProperty, border);
        TeamListenBadge.SetResourceReference(Border.BorderBrushProperty, border);
        TeamListenBadgeText.SetResourceReference(TextBlock.ForegroundProperty, ink);
        TeamListenBadgeText.Text = teamListen.Badge;
        TeamListenTitle.Text = teamListen.Title;
        TeamListenTitle.SetResourceReference(TextBlock.ForegroundProperty, warn ? "WarningInk" : "Ink");
        TeamListenGuide.Text = teamListen.Guide;
        OpenMicPrivacyButton.Visibility = teamListen.State == TeamListenState.MicrophoneAccessDenied
            ? Visibility.Visible : Visibility.Collapsed;
        TeamListenCard.Visibility = Visibility.Visible;
        if (teamListen.LogReason != null)
            log.Warn("audio.listen_warn", $"reason={teamListen.LogReason}");
    }
    void AutoConfigureAudio(object sender, RoutedEventArgs e)
    {
        if(!externalAudio){ConfigureSar();return;}
        if (running != null) return;
        LoadDevices(refreshReport: false);
        if (Device.ItemsSource == null) return;
        string targetRender = ListenOutput.SelectedItem is PlaybackChoice chosen && chosen.Id.Length > 0
            ? chosen.Id : settings.TeamListenOutput;
        TeamAudioSetupResult result;
        try
        {
            result = ConfigureTeamAudio!.Invoke(settings.TeamInput, targetRender, settings.Microphone);
        }
        catch (Exception ex)
        {
            appLog.Error("audio.setup_failed", ex);
            Feedback.Text = "一键配置失败，请点「打开声音设置」按步骤手动配置。";
            RunTeamListenCheck(logWarning: false);
            return;
        }
        if (!result.Succeeded)
        {
            Feedback.Text = result.Message;
            RunTeamListenCheck(logWarning: false);
            return;
        }
        if (!string.IsNullOrEmpty(result.TeamInputId)) settings.TeamInput = result.TeamInputId;
        if (!string.IsNullOrEmpty(result.TargetRenderId)) settings.TeamListenOutput = result.TargetRenderId;
        appLog.Info("audio.setup_ok", $"count={result.Actions.Count}");
        LoadDevices(refreshReport: false);
        Persist();
        RefreshLabels();
        // Force a team-route verification after configuring VB-CABLE even if the user hasn't enabled the home toggle yet.
        ShowListenReport(InspectAudio(settings, teamInputAvailable, checkTeam: true, checkMic: settings.NeedsMicrophone, appLog), appLog);
        if (teamListen.Passed) Confirm(result.Message);
        else if (teamListen.State == TeamListenState.MicrophoneAccessDenied)
            Feedback.Text = "音频声道已配置，请点下方「打开麦克风权限」开启桌面应用访问权限。";
        else Feedback.Text = teamListen.Summary;
    }
    void CheckTeamListen(object sender, RoutedEventArgs e)
    {
        if (running == null)
        {
            LoadDevices(refreshReport: false);
            if (Device.ItemsSource == null) return;
            Persist();
        }
        RunTeamListenCheck(logWarning: true);
        if (teamListen.Passed) Confirm(teamListen.Summary);
        else Feedback.Text = teamListen.Summary;
    }
    void RefreshDevices(object sender, RoutedEventArgs e)
    {
        if(!externalAudio){LoadDevices(false);RefreshVoiceDevices();RefreshSarStatus();return;}
        bool wasVisible = TeamListenCard.Visibility == Visibility.Visible;
        var devices = LoadDevices();
        RefreshVoiceDevices();
        if (Device.ItemsSource == null) return;
        if (!wasVisible) TeamListenPassHint.Visibility = Visibility.Collapsed;
        var problem = AudioChoice.Validate(settings, devices);
        if (problem != null) Feedback.Text = problem;
        else Confirm(wasVisible && teamListen.Passed ? teamListen.Summary : "设备已刷新。");
        Persist();
    }
    string DictationKeyLabel => ((TalkKey)DictationButton.SelectedItem).ShortLabel;
    void ToggleChineseFilter(object sender, RoutedEventArgs e)
    {
        bool chat = sender == ChatFilterToggle;
        var next = settings with { };
        if (chat) next.ChatChineseFilter = ChatFilterToggle.IsChecked == true;
        else next.TeamVoiceChineseFilter = TeamVoiceFilterToggle.IsChecked == true;
        if ((chat ? settings.ReadsChat : settings.TeamVoiceEnabled) && TrySave(next))
        {
            settings.ChatChineseFilter = next.ChatChineseFilter;
            settings.TeamVoiceChineseFilter = next.TeamVoiceChineseFilter;
            if (live?.Translator.Plan is { } plan)
            {
                plan.ChatChineseFilter = next.ChatChineseFilter;
                plan.TeamVoiceChineseFilter = next.TeamVoiceChineseFilter;
            }
        }
        RefreshAudioOptions();
    }
    string IncomingHint()
    {
        if (!settings.ReadsChat && !settings.TeamVoiceEnabled) return "请至少开启一项采集功能";
        if (settings.ReadsChat && settings.TeamVoiceEnabled &&
            settings.ChatChineseFilter != settings.TeamVoiceChineseFilter)
            return settings.ChatChineseFilter ? "仅队友语音保留未翻译的原文" : "仅文字聊天保留未翻译的原文";
        bool filter = settings.ReadsChat ? settings.ChatChineseFilter : settings.TeamVoiceChineseFilter;
        return filter ? "隐藏未翻译的原文" : "未翻译的内容显示原文";
    }
    void RefreshAudioOptions()
    {
        ChatFilterToggle.IsEnabled = settings.ReadsChat;
        ChatFilterToggle.IsChecked = settings.ChatChineseFilter;
        TeamVoiceFilterToggle.IsEnabled = settings.TeamVoiceEnabled;
        TeamVoiceFilterToggle.IsChecked = settings.TeamVoiceChineseFilter;
        Mic.IsEnabled = externalAudio?settings.NeedsMicrophone:running==null;
        if(!externalAudio)
        {
            Device.IsEnabled=GameVoiceInput.IsEnabled=EnglishDestination.IsEnabled=ListenOutput.IsEnabled=
                AutoConfigureAudioButton.IsEnabled=SarSettings.IsEnabled=running==null&&!routeChanging;
        }
        bool voice = VoiceOutputOn;
        VoiceOutputToggle.IsChecked = externalAudio||live?.VoiceOutputSupported==true?voice:settings.VoiceOutputEnabled;
        ModelPresetBar.IsEnabled = VoiceOutputCard.IsEnabled = running == null;
        RefreshVoiceCard();
        RefreshRouteExpansion();
        VoiceOutputToggle.IsEnabled = settings.SupportsVoiceOutput &&
            (running == null || CaptionsActive && live?.VoiceOutputSupported == true);
        VoiceOutputToggle.ToolTip = !settings.DictationEnabled ? "请先开启中译英。" :
            running != null && live?.VoiceOutputSupported != true ? "暂停后可开启英文语音输出。" :
            "在本机合成英文并播到所选设备。翻译时可临时关闭。";
        if (ready && !settings.JapanMode && ModelsPanel.Visibility == Visibility.Visible) ShowVoiceReport();
        TemporaryVoiceHint.Visibility = live != null && voice != settings.CanVoiceOutput
            ? Visibility.Visible : Visibility.Collapsed;
        DictationButton.ToolTip = settings.JapanMode ? "开启中译日后，按住说中文，松开复制日文。" :
            "开启中译英后，按住说中文，松开复制英文。";
        RefreshHomeReadiness();
    }

    bool? voiceCardExpanded;
    void ToggleVoiceCard(object sender, RoutedEventArgs e)
    {
        voiceCardExpanded = VoiceOutputBody.Visibility != Visibility.Visible;
        RefreshVoiceCard();
    }
    void RefreshVoiceCard()
    {
        bool expanded = voiceCardExpanded ?? (externalAudio || settings.VoiceOutputEnabled);
        VoiceOutputBody.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ToggleVoiceCardButton.Content = expanded ? "收起" : "展开配置";
    }

    bool translationConfigured, speechConfigured, ttsCloudConfigured;
    void RefreshModelStatusCache()
    {
        translationConfigured = models.Configured(false);
        speechConfigured = models.Configured(true);
        ttsCloudConfigured = settings.UsesCloudVoiceOutput && models.VoiceSynthesisConfigured();
    }

    bool CachedVoiceModelReady() => settings.HasSupportedVoiceBackend &&
        (settings.UsesCloudVoiceOutput ? ttsCloudConfigured : voiceModel.Status == TtsModelStatus.Ready);

    void QuickSetup(object sender, RoutedEventArgs e)
    {
        if (QuickSetupButton.CommandParameter is not FrameworkElement card) return;
        SelectPage(card == AudioCard ? NavSettings : NavModels);
        ScrollToCard(card);
    }

    void RefreshHomeReadiness()
    {
        bool audio = settings.TeamVoiceEnabled || settings.DictationEnabled;
        HomeTranslationStatus.Text = "待填密钥";
        HomeTranslationStatus.Visibility = translationConfigured ? Visibility.Collapsed : Visibility.Visible;
        HomeVoiceStatus.Visibility = speechConfigured ? Visibility.Collapsed : Visibility.Visible;
        HomeVoiceStatus.Text = audio ? "待填密钥" : ServiceDetails.Columns == 2 ? "未启用" : "未启用（可跳过）";
        HomeVoiceStatus.SetResourceReference(TextBlock.ForegroundProperty, audio ? "WarningInk" : "Muted");
        RefreshDirection();
        QuickSetupButton.Visibility = Visibility.Collapsed;
        QuickSetupButton.CommandParameter = null;
        if (running != null || !(settings.ReadsChat || audio)) return;
        var steps = new List<(string Text, string Button, FrameworkElement Card)>();
        if (!translationConfigured) steps.Add(("填写翻译 API 密钥", "去填写", TranslationCard));
        if (audio && !speechConfigured) steps.Add(("填写语音识别密钥", "去填写", SpeechCard));
        bool apply = draft != null && (settings.TeamVoiceEnabled && draft.WantsRx && ListenOutput.SelectedItem != null ||
            settings.CanVoiceOutput && (draft.WantsTx || draft.WantsLocal && draft.LocalOutput.Length > 0));
        if (settings.TeamVoiceEnabled && (externalAudio ? !teamInputAvailable : !ReceiveReady(settings)))
        {
            if (driverState == SarProvisionState.Missing) steps.Add(("安装 SAR 并配置队友声道", "去配置", AudioCard));
            else if (draft?.WantsRx != true || ListenOutput.SelectedItem == null) steps.Add(("配置队友声道", "去配置", AudioCard));
        }
        if (settings.DictationEnabled)
        {
            if (Mic.SelectedItem is not AudioChoice mic || mic.Id.Length == 0 || externalAudio && !availableMics.Contains(mic.Id))
                steps.Add(("选择本人麦克风", "去选择", AudioCard));
            else if (draft != null && settings.Microphone != mic.Id) apply = true;
        }
        if (apply) steps.Add(("应用语音设备", "去应用", AudioCard));
        if (settings.CanVoiceOutput && !CachedVoiceModelReady()) steps.Add(("配置英文语音输出", "去配置", VoiceOutputCard));
        if (steps.Count == 0) return;
        var first = steps[0];
        DirectionHint.Text = (steps.Count == 1 ? "还差一步：" : $"还差 {steps.Count} 步：先") + first.Text;
        QuickSetupButton.Content = first.Button;
        QuickSetupButton.CommandParameter = first.Card;
        QuickSetupButton.Visibility = Visibility.Visible;
    }

    void RefreshDirection()
    {
        bool voice = VoiceOutputOn;
        if (settings.JapanMode)
        {
            Direction.Text = settings.TeamVoiceEnabled ? (JapaneseAsrUnavailable ? "英语 → 简体中文" : "日语 / 英语 → 简体中文") : settings.DictationEnabled ? "中文 → 日语" : "日服模式";
            DirectionHint.Text = settings.TeamVoiceEnabled && JapaneseAsrUnavailable ? "腾讯语音未列出日语支持，建议切换模型" :
                !settings.DictationEnabled ? IncomingHint() : $"按住 {DictationKeyLabel} · 松开复制日文";
            return;
        }
        Direction.Text = !settings.DictationEnabled ? "英语  →  简体中文" :
            settings.TextEnabled || settings.TeamVoiceEnabled ? "英语  ↔  简体中文" : "中文  →  英语";
        DirectionHint.Text = !settings.DictationEnabled ? IncomingHint() :
            voice ? VoiceDirection() : $"按住 {DictationKeyLabel} · 松开复制英文";
    }
    void OptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || refreshing) return;
        if(!externalAudio&&(sender==Device||sender==Mic||sender==ListenOutput)){DeviceSelectionChanged(sender,e);return;}
        if (externalAudio && Device.SelectedItem is AudioChoice d)
        {
            settings.TeamInput = d.Id;
            teamInputAvailable = d.Cable && d.Id.Length > 0;
        }
        if (externalAudio && ListenOutput.SelectedItem is PlaybackChoice output) settings.TeamListenOutput = output.Id;
        if (externalAudio && Mic.SelectedItem is AudioChoice mic) settings.Microphone = mic.Id;
        if (DictationButton.SelectedItem is TalkKey dictation) settings.DictationKey = dictation.Code;
        if (VoiceOutputKeyButton.SelectedItem is TalkKey voice) settings.VoiceOutputKey = voice.Code;
        if (sender==GamePttButton&&GamePttButton.SelectedItem is TalkKey ptt) settings.GameVoiceKey=ptt.Code;
        RefreshAudioOptions();
        if (sender == Device || sender == Mic || sender == ListenOutput)
        {
            if (TeamListenCard.Visibility == Visibility.Visible) RunTeamListenCheck(logWarning: false);
            else TeamListenPassHint.Visibility = Visibility.Collapsed;
        }
        Persist(); RefreshLabels();
    }
    void SaveToggle(object sender, RoutedEventArgs e)
    {
        if (!settings.JapanMode) settings.TextEnabled = ChatToggle.IsChecked == true;
        if (!settings.TeamVoiceEnabled && TeamVoiceToggle.IsChecked == true) sarRouteExpanded = true;
        settings.TeamVoiceEnabled = TeamVoiceToggle.IsChecked == true;
        settings.DictationEnabled = DictationToggle.IsChecked == true;
        if (sender == DictationToggle || sender == TeamVoiceToggle)
            TeamListenCard.Visibility = TeamListenPassHint.Visibility = Visibility.Collapsed;
        RefreshAudioOptions();
        if (sender == DictationToggle && running == null) RenderSample();
        if (!Persist()) return;
        RefreshLabels();
        Feedback.Text = settings.NeedsMicrophone && settings.Microphone.Length == 0 ? "请在翻译设置中选择麦克风。" :
            settings.TeamVoiceEnabled && (externalAudio?settings.TeamInput.Length==0:sarHost?.CanReceive!=true) ? "请在翻译设置中配置瓦语队友声道。" : "";
    }
    void RefreshCaptionControls()
    {
        LockToggle.IsChecked = settings.Locked;
        FontSlider.Value = settings.Font;
        OpacitySlider.Value = settings.BackgroundOpacity;
        ApplyBackground();
    }
    void ResetCaptions(object sender, RoutedEventArgs e)
    {
        if (!ready || closing) return;
        // Save once before moving the live window. Persist would capture its old coordinates.
        var restored = settings with { };
        restored.CopyCaptionAppearance(new());
        if (!TrySave(restored)) return;
        settings.CopyCaptionAppearance(restored);
        RefreshCaptionControls();
        overlay?.Lock(settings.Locked);
        Render(rows, resetPosition: true);
        Confirm("字幕已恢复默认并锁定。");
    }
    void LockClick(object sender, RoutedEventArgs e) => SetPositionLocked(LockToggle.IsChecked == true);
    void SetPositionLocked(bool locked)
    {
        settings.Locked = locked;
        LockToggle.IsChecked = locked;
        overlay?.Lock(locked);
        if (overlay?.Board.ReserveReply == true) overlay.Render(rows, settings.Font, historyOpen);
        live?.Log.Info("caption.lock", $"locked={locked}");
        Confirm(locked ? "字幕已锁定。" : "可拖动字幕调整位置。");
        Persist();
    }
    void FontChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready || e.NewValue == settings.Font) return;
        settings.Font = e.NewValue;
        Render(rows); Persist();
    }
    void OpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready || e.NewValue == settings.BackgroundOpacity) return;
        settings.BackgroundOpacity = (int)e.NewValue;
        ApplyBackground();
        Persist();
    }
    void PickBackground(object sender, RoutedEventArgs e)
    {
        if (!ready || sender is not RadioButton { Background: SolidColorBrush brush }) return;
        var color = brush.Color;
        SetBackgroundColor($"#{color.R:X2}{color.G:X2}{color.B:X2}");
    }
    void ChooseBackground(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            Color = System.Drawing.ColorTranslator.FromHtml(settings.CaptionBackground)
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        var color = dialog.Color;
        SetBackgroundColor($"#{color.R:X2}{color.G:X2}{color.B:X2}");
    }
    void SetBackgroundColor(string hex)
    {
        if (hex == settings.CaptionBackground) return;
        settings.CaptionBackground = hex;
        ApplyBackground();
        Persist();
    }
    void ApplyBackground()
    {
        var brush = CaptionBoard.Color(settings.CaptionBackground, settings.BackgroundOpacity);
        BackgroundText.Text = settings.CaptionBackground;
        OpacityText.Text = $"{settings.BackgroundOpacity}%";
        foreach (var choice in BackgroundChoices.Children.OfType<RadioButton>())
            choice.IsChecked = choice.Background is SolidColorBrush swatch && swatch.Color == brush.Color;
        Preview.Background = brush;
        if (overlay != null) overlay.Board.Background = brush;
    }
    bool CaptionsActive => live != null && running is { IsCancellationRequested: false };
    bool RecordingKey(int key) => key != 0 && settings.DictationEnabled &&
        (key == settings.DictationKey ||
         VoiceOutputOn && (key == settings.EffectiveVoiceOutputKey || GamePttTarget && settings.AutoGamePtt && key == settings.GamePttKey));
    bool HistoryKeyInUse => settings.HistoryEnabled && RecordingKey(settings.HistoryKey);
    string LockKeyConflict => RecordingKey(settings.LockKey) ? "与录音键冲突" :
        settings.HistoryEnabled && settings.LockKey == settings.HistoryKey ? "与回看键冲突" : "";

    void ToggleHistory(object sender, RoutedEventArgs e)
    {
        settings.HistoryEnabled = HistoryToggle.IsChecked == true;
        ConfigureCaptionKeys();
        Persist();
    }
    void HistoryKeyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || HistoryButton.SelectedItem is not TalkKey key) return;
        settings.HistoryKey = key.Code;
        ConfigureCaptionKeys();
        Persist();
    }
    void LockKeyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || LockButton.SelectedItem is not TalkKey key) return;
        settings.LockKey = key.Code;
        ConfigureCaptionKeys();
        Persist();
    }
    string GameKeyWarning()=>!settings.JapanMode&&GamePttTarget&&settings.AutoGamePtt&&!VoiceOutputCheck.ValidPtt(settings)?"开麦键冲突":"";
    void RefreshCaptionHints()
    {
        GamePttHint.Text=GameKeyWarning();
        IntentBar.Tag=GamePttTarget&&settings.AutoGamePtt&&!settings.JapanMode;
        LockKeyHint.Text = LockKeyConflict;
        HistoryButton.IsEnabled = settings.HistoryEnabled;
        HistoryHint.Text = HistoryKeyInUse ? "与录音键冲突" : "";
        RefreshPauseBinding();
        RefreshAreaBinding();
        PreviewHint.Text = !settings.HistoryEnabled || HistoryKeyInUse ? "最近 3 条 · 仅最新一条显示原文" :
            historyOpen ? "最近 8 条 · 松开收起" : $"最近 3 条 · 按住 {((TalkKey)HistoryButton.SelectedItem).Label} 回看 8 条";
    }
    void ConfigureCaptionKeys()
    {
        captionKeyTimer.IsEnabled = CaptionsActive && (settings.HistoryEnabled || overlay != null && settings.LockKey != 0);
        // A key already held when the window appears or the binding changes is not a new press.
        lockKeyDown = true;
        PollCaptionKeys();
    }
    internal void PollCaptionKeys()
    {
        bool active = CaptionsActive;
        bool down = active && overlay != null && settings.LockKey != 0 && CaptionKeyHeld(settings.LockKey);
        bool pressed = down && !lockKeyDown && LockKeyConflict.Length == 0;
        lockKeyDown = down;
        if (pressed) SetPositionLocked(!settings.Locked);
        bool open = active && settings.HistoryEnabled && !HistoryKeyInUse && CaptionKeyHeld(settings.HistoryKey);
        if (open == historyOpen) return;
        historyOpen = open;
        if (open) SetReply(null);
        live?.Log.Debug("caption.history", $"expanded={open}");
        RefreshCaptionHints();
        Render(timeline.Recent(VisibleCount));
    }
    void RenderSample()
    {
        // The sample belongs only to the paused preview. It has no clipboard or send status.
        bool japan = settings.JapanMode;
        Preview.Reply = settings.DictationEnabled
            ? new Message(0, 0, Source.Dictation, "我", "我来下包，帮我架枪", japan ? "設置するからカバーして" : "Cover me, I'm planting")
            {
                JapaneseOutput = japan,
                OriginalLanguage = CaptionLanguage.Chinese,
                TranslationLanguage = japan ? CaptionLanguage.Japanese : CaptionLanguage.Neutral
            }
            : null;
        Render(CaptionBoard.Sample(japan));
    }
    void Render(Caption[] captions, bool resetPosition = false)
    {
        rows = captions;
        if (hiddenToTray && overlay != null) previewDirty = true;
        else RenderPreview();
        overlay?.Render(rows, settings.Font, historyOpen, resetPosition);
        SetReplyOpacity(replyOpacity);
    }

    void RenderPreview()
    {
        previewDirty = false;
        FontText.Text = $"{settings.Font:0} px";
        bool hasReplyArea = Preview.ReserveReply || Preview.HasReplyLine;
        // Size the viewport for three sample rows and a reply, independent of the
        // current messages. Longer captions and history scroll inside it.
        PreviewArea.Height = Math.Max(224, 12 * settings.Font + 8);
        Preview.Render(rows, settings.Font, hideReply: historyOpen);
        if (hasReplyArea && !historyOpen) PreviewScroll.ScrollToTop();
        else PreviewScroll.ScrollToEnd();
    }
    internal void ReserveReplyArea(bool enabled)
    {
        Preview.ReserveReply = enabled;
        if (overlay != null) overlay.Board.ReserveReply = enabled;
        Render(rows);
    }
    void UpdateReply()
    {
        if (historyOpen) return;
        Preview.UpdateReply();
        overlay?.UpdateReply();
        SetReplyOpacity(replyOpacity);
    }
    void SetReplyOpacity(double value)
    {
        replyOpacity = value;
        Preview.SetReplyOpacity(value);
        overlay?.Board.SetReplyOpacity(value);
    }
    void SetReply(Message? message)
    {
        Preview.Reply = message;
        if (overlay != null) overlay.Board.Reply = message;
        replyOpacity = 1;
        replyTimer.Stop();
    }
    internal void ShowVoiceOutputResult(long id, VoiceOutputResult result)
    {
        if (Preview.Reply is not { } reply || reply.Id != id) return;
        Preview.Reply = reply with { VoiceOutput = result };
        if (overlay != null) overlay.Board.Reply = Preview.Reply;
        UpdateReply();
    }
    void StartReplyTimer()
    {
        const int displayMs = 5000;
        fadeAt = Environment.TickCount64 + displayMs;
        replyTimer.Interval = TimeSpan.FromMilliseconds(displayMs);
        replyTimer.Start();
    }
    internal void PollReply(long now)
    {
        if (running == null || Preview.Reply == null || Preview.Phase == ReplyPhase.Speaking) return;
        if (now < fadeAt)
        {
            replyTimer.Interval = TimeSpan.FromMilliseconds(fadeAt - now);
            return;
        }
        replyTimer.Interval = TimeSpan.FromMilliseconds(16);
        const int fadeMs = 250;
        if (now - fadeAt < fadeMs)
        {
            SetReplyOpacity(1 - (now - fadeAt) / (double)fadeMs);
            return;
        }
        SetReply(null);
        UpdateReply();
    }
    internal void SetReplyPhase(ReplyPhase phase, bool render = true)
    {
        if (phase == ReplyPhase.Speaking) replyTimer.Stop();
        if (phase == ReplyPhase.Idle && Preview.Reply is { PendingTranslation: false } && !historyOpen &&
            !replyTimer.IsEnabled) StartReplyTimer();
        if (Preview.Phase == phase)
        {
            if (phase == ReplyPhase.Idle && Preview.Reply?.PendingTranslation == true)
            {
                SetReply(null);
                if (render) UpdateReply();
            }
            return;
        }
        if (phase is ReplyPhase.Preparing or ReplyPhase.Recording ||
            phase == ReplyPhase.Idle && Preview.Reply?.PendingTranslation == true)
            SetReply(null);
        Preview.Phase = phase;
        if (overlay != null) overlay.Board.Phase = phase;
        if (render) UpdateReply();
    }
    internal void RefreshChatAuthor(ChatAuthor author)
    {
        int slot = Array.FindIndex(rows, row => row.Message.Author == author);
        if (slot >= 0) Render(timeline.Recent(VisibleCount));
        live?.Log.Info("caption.refresh", $"msg={author.Id} source=Chat slot={slot} overlay={overlay?.IsVisible == true}" +
            $" self={author.Name == "我"} channel={LogScope.Channel(author.CurrentRoute?.Channel)} previewVisible={Preview.IsVisible}" +
            (slot >= 0 ? "" : timeline.Contains(author.Id) ? " reason=history" : " reason=not_listed"));
    }
    internal int DisplayMessage(Message message, bool preview = false)
    {
        if (!preview) ClearSessionWarning();
        if (message.Source == Source.Dictation)
        {
            if (message.PendingTranslation)
            {
                if (historyOpen || Preview.Phase != ReplyPhase.Translating) return -1;
                SetReply(message);
                UpdateReply();
                live?.CaptionRendered(message, 0, overlay?.IsVisible == true, previewVisible: Preview.IsVisible, partial: true);
                return 0;
            }
            if (historyOpen)
            {
                live?.CaptionRendered(message, -1, overlay?.IsVisible == true, previewVisible: Preview.IsVisible);
                return -1;
            }
            bool duplicate = Preview.Reply?.Id == message.Id && !Preview.Reply.PendingTranslation;
            SetReplyPhase(message.ExpectsVoiceOutput ? ReplyPhase.Speaking : ReplyPhase.Idle, render: false);
            SetReply(message);
            UpdateReply();
            if (!message.ExpectsVoiceOutput) StartReplyTimer();
            live?.CaptionRendered(message, 0, overlay?.IsVisible == true, duplicate, Preview.IsVisible);
            return 0;
        }
        bool pendingBefore = timeline.IsPending(message.Id);
        bool known = timeline.Contains(message.Id);
        bool duplicateRow = known && !pendingBefore;
        var captions = timeline.Add(message, VisibleCount);
        int slot = Array.FindIndex(captions, row => row.Message.Id == message.Id);
        if (slot >= 0 || known) Render(captions);
        live?.CaptionRendered(message, slot, overlay?.IsVisible == true, duplicateRow, Preview.IsVisible,
            inHistory: slot < 0 && timeline.Contains(message.Id), partial: preview);
        return slot;
    }
    void ShowOverlay(bool readsChat)
    {
        if (settings.DictationEnabled) ReserveReplyArea(true);
        var window = new Overlay(settings);
        window.Board.Background = Preview.Background;
        window.Board.ReserveReply = settings.DictationEnabled;
        if (!window.PrepareForCapture(readsChat))
        {
            window.Close();
        }
        else
        {
            overlay = window;
            // Layout and position the HWND before Show so a reserved reply area does not flash at the top-left.
            window.Render(rows, settings.Font, historyOpen);
            window.Show();
            window.DragCompleted += () =>
            {
                live?.Log.Info("caption.drag");
                window.Render(rows, settings.Font, historyOpen);
                Persist();
            };
            window.DisplayChanged += () =>
            {
                live?.Log.Info("overlay.display");
                window.Render(rows, settings.Font, historyOpen);
            };
        }
        ConfigureCaptionKeys();
    }
    void CloseOverlay()
    {
        captionKeyTimer.Stop();
        lockKeyDown = false;
        SetReply(null);
        SetReplyPhase(ReplyPhase.Idle, render: false);
        historyOpen = false;
        Preview.ReserveReply = false;
        timeline.Clear();
        Persist();
        overlay?.Close(); overlay = null;
    }
    void ShowState(string value, bool active)
    {
        StateText.Text = value;
        Light.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, active ? "SuccessInk" : "Muted");
        StatePill.SetResourceReference(Border.BackgroundProperty, active ? "SuccessBg" : "SurfacePressed");
        StateText.SetResourceReference(TextBlock.ForegroundProperty, active ? "SuccessInk" : "InkSecondary");
        tray?.Update(value, active ? "暂停翻译" : running != null ? "取消检测" : null);
    }
    void Tick(object? sender, EventArgs e)
    {
        if(!externalAudio&&IsVisible&&SettingsPanel.Visibility==Visibility.Visible)RefreshSarStatus();
        if (live == null) return;
        var n = live.Translator.Stats;
        ChatCount.Text = live.ChatRows.ToString();
        VoiceCount.Text = live.VoiceSegments.ToString();
        ScanCount.Text = $"{live.Scans} 次";
        CloudCount.Text = $"{n.Calls} 次";
        AudioDuration.Text = $"{n.AudioMs / 1000.0:0.0} 秒";
        FailCount.Text = $"{n.Dropped} 次";
        Timings.Visibility = Visibility.Visible;
        Timings.Text = $"耗时（ms）    识别 {live.OcrMs}    排队 {n.LastQueueMs}    转写 {n.LastAsrMs}    翻译 {n.LastMtMs}    语音上屏 {lastLatency?.ToString() ?? "—"}";
    }

    void UsePreset(object sender, RoutedEventArgs e)
    {
        if (settings.JapanMode || closing || running != null || pickingArea) return;
        SaveChatArea(null, 0, 0);
    }

    void SaveChatArea(Region? box, int width, int height, string display = "")
    {
        var previous = (settings.Chat, settings.ScreenW, settings.ScreenH, settings.ChatDisplay);
        if (box == null) settings.ResetAreas();
        else settings.Apply(box, width, height, display);
        if (!Persist())
        {
            (settings.Chat, settings.ScreenW, settings.ScreenH, settings.ChatDisplay) = previous;
            return;
        }
        RefreshChatArea();
        if (box == null)
        {
            appLog.Info("calibration.reset");
            Confirm("已恢复主屏左下角预设。");
        }
        else
        {
            appLog.Info("calibration.applied", $"screen={width}x{height} box={box.X},{box.Y},{box.Width},{box.Height}");
            Confirm("聊天区域已保存。");
        }
    }

    void EditChatArea(object sender, RoutedEventArgs e)
    {
        if (settings.JapanMode || closing || running != null || pickingArea) return;
        _ = PickAreaAsync(fromHotkey: false);
    }

    internal void TriggerAreaSelection()
    {
        if (settings.JapanMode || downloading != null) return;
        if (closing || pickingArea || running != null && !CaptionsActive) return;
        _ = PickAreaAsync(fromHotkey: true);
    }

    async Task PickAreaAsync(bool fromHotkey)
    {
        pickingArea = true;
        bool wasRunning = fromHotkey && running != null;
        bool visible = IsVisible;
        try
        {
            if (wasRunning)
            {
                await StopAsync();
                if (closing) return;
            }
            var selected = fromHotkey
                ? (PickChatAreaFromHotkey != null
                    ? PickChatAreaFromHotkey(this, settings)
                    : Calibration.Pick(this, settings, fromHotkey: true))
                : PickChatArea(this, settings);
            if (closing) return;
            if (selected is { } area) SaveChatArea(area.Box, area.Width, area.Height, area.Device);
            else Confirm("已取消框选。");
        }
        catch (Exception ex)
        {
            appLog.Error("calibration.failed", ex);
            Feedback.Text = "无法调整聊天区域，请检查屏幕分辨率后重试。";
        }
        finally
        {
            pickingArea = false;
            if (!closing && visible && !IsVisible) { Show(); Activate(); }
            if (!closing && wasRunning) ToggleTranslation();
        }
    }

    LiveSession CreateSession(Options config, ModelServices services, LogScope log, CancellationToken ct)
    {
        void Update(Action apply) => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => { if (!ct.IsCancellationRequested) apply(); });
        SessionDiagnostics? diagnostics = null;
        void PostCaption(long id, Source source, Action apply)
        {
            var work = diagnostics?.Track();
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            {
                using (work)
                {
                    if (ct.IsCancellationRequested)
                    {
                        if (diagnostics != null) diagnostics[source].Skipped++;
                        log.Info("caption.skipped", $"msg={id} reason=canceled source={source}");
                    }
                    else apply();
                }
            });
        }
        var owner = new WindowInteropHelper(this).Handle;
        var session = new LiveSession(config, services, m => PostCaption(m.Id, m.Source, () =>
            {
                DisplayMessage(m);
                if (m.SoundEnd is long end)
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { if (!ct.IsCancellationRequested) lastLatency = Environment.TickCount64 - end; });
            }), s => Update(() => ShowState(s, true)), s => Update(() => ShowPersistentWarning(s)), ct)
        {
            Log = log,
            ChatAuthorChanged = author => PostCaption(author.Id, Source.Chat, () => RefreshChatAuthor(author)),
            RentOcr = ocrPool.Rent,
            RentVoice = vadPool.Rent,
            ReplyClipboard = new WindowsReplyClipboard(owner),
            OutputDevices = OutputDevices,
            CreateTts = config.CanVoiceOutput ? OpenVoiceModel : null,
            VoiceCache = voiceCache,
            StreamingVoice = StreamingVoice,
            SarHost = externalAudio?null:sarHost,
            Delivery = !externalAudio&&config.CanVoiceOutput?DeliveryFor(config,log):null,
            VoicePlayer = externalAudio&&config.CanVoiceOutput?VoicePlayer??VoiceOutputPlayer.Windows:null,
            PttHolder = externalAudio && config.CanVoiceOutput && config.AutoGamePtt ? PttHolder ?? PttKeyHolder.Windows : null,
            ReplyVoiceFinished = (id, result) => Update(() => ShowVoiceOutputResult(id, result)),
            ListenForSideButton = () => Dispatcher.Invoke(() =>
                !ct.IsCancellationRequested && HwndSource.FromHwnd(owner) is { } window
                    ? SideButtonListener.Listen(window, config, log) : null),
            ReplyPhaseChanged = (request, phase) => Update(() =>
            {
                if (request.Current) SetReplyPhase(phase);
            })
        };
        session.Translator.TransientWarning = s => Update(() => ShowSessionWarning(s));
        session.Translator.ShowPending = m => PostCaption(m.Id, m.Source, () => DisplayMessage(m, preview: true));
        diagnostics = session.Translator.Diagnostics;
        return session;
    }

    void BeginTranslation(LiveSession session, Options config, LogScope log, CancellationToken ct, string audioNotice)
    {
        live = session;
        live.Translator.UseMemory(translationMemory, modelScheduler);
        if(!externalAudio){var targets=Applied(config);log.Info("audio.selection",$"englishTarget={targets.Destination} gameVoiceOutputKind={targets.GameOutput.Kind} gameVoiceInputKind={targets.GameInput.Kind}");}
        log.Info("session.start", $"text={config.TextEnabled} voice={config.TeamVoiceEnabled} cloud=True" +
            $" teamVoice={config.TeamVoiceEnabled}" +
            $" dictation={config.DictationEnabled} microphone={config.NeedsMicrophone} detailed={log.Detailed}" +
            $" voiceOutput={config.CanVoiceOutput} ttsBackend={config.VoiceOutputBackend} ttsModel={config.ActiveVoiceOutputModel} voiceOutputAutoPtt={config.CanVoiceOutput && config.AutoGamePtt&&(externalAudio||Applied(config).WantsGame&&Applied(config).WantsTx)}" +
            $" voiceOutputMonitor={config.CanVoiceOutput && (externalAudio?config.VoiceOutputMonitor:Applied(config).WantsLocal&&Applied(config).WantsGame)}");
        timeline.Clear(); lastLatency = null;
        Preview.Reply = null;
        Render([]); ShowOverlay(config.ReadsChat); ShowState("翻译中", true);
        StartButton.Content = "暂停翻译";
        PreviewTitle.Text = "实时字幕";
        ClearSessionWarning(clearText: false);
        Feedback.Text = audioNotice;
        if (overlay == null)
        {
            log.Warn("overlay.exclusion_failed");
            Feedback.Text = "系统无法从采集画面中排除字幕窗。本次仅在主页显示字幕，暂停后可重试。";
        }
        else
        {
            log.Info("overlay.ready", $"excluded={config.ReadsChat} visible={overlay.IsVisible} locked={overlay.Locked}");
            overlay.IsVisibleChanged += (_, args) =>
            {
                if (!ct.IsCancellationRequested) log.Info("overlay.visibility", $"visible={args.NewValue}");
            };
        }
        RefreshAudioOptions();
        RefreshCaptionHints();
        SetLanguageSession(live.Translator.Plan.Snapshot);
        Tick(null, EventArgs.Empty);
        timer.Start();
    }
}
