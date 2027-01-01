using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;

namespace Wayu.Tests;

public partial class WindowsTests
{
    [Fact]
    public Task TrayPreservesUnsavedSecretsAndNotifiesOnce() => ui.RunAsync(_ =>
    {
        var o = new Options { Services = ModelAccounts.Defaults() };
        int notices = 0;
        Assert.DoesNotContain("TrayHideNoticeSeen", JsonSerializer.Serialize(o));
        var w = new MainWindow(o, value => Assert.DoesNotContain("draft-secret", JsonSerializer.Serialize(value)),
            new MemoryVault(), () => [], supportFiles: syntheticSupport);
        try
        {
            ClickUi(w.NavModels);
            w.TranslationCard.KeyInput.Password = w.SpeechCard.KeyInput.Password = w.VoiceCloudKeyInput.Password = "draft-secret";
            ClickUi(w.NavHome);
            w.HideToTray(() => notices++);
            w.HideToTray(() => notices++);
            Assert.True(o.TrayHideNoticeSeen);
            Assert.Equal(1, notices);
            Assert.Equal(Visibility.Visible, w.DiscardPanel.Visibility);
            Assert.Equal("draft-secret", w.TranslationCard.KeyInput.Password);
            Assert.Equal("draft-secret", w.SpeechCard.KeyInput.Password);
            Assert.Equal("draft-secret", w.VoiceCloudKeyInput.Password);
        }
        finally { w.Close(); }
    }, 15);

    [Fact]
    public Task DialogRejectsReentryAndCompletesOnCancellationOrClose() => ui.RunAsync(_ =>
    {
        var w = new MainWindow(new(), _ => { }, new MemoryVault(), () => [], supportFiles: syntheticSupport);
        var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        w.ConfirmDialogHandler = (_, _) => blocked.Task;
        using var ct = new CancellationTokenSource();
        var first = w.ConfirmDialogAsync(new("标题", "正文"), ct.Token);
        Assert.False(w.Workspace.IsEnabled);
        Assert.False(w.ConfirmDialogAsync(new("重复", "")).GetAwaiter().GetResult());
        ct.Cancel();
        WaitFor(() => first.IsCompleted);
        Assert.False(first.GetAwaiter().GetResult());
        Assert.True(w.Workspace.IsEnabled);
        Assert.False(w.ConfirmDialogAsync(new("已取消", ""), ct.Token).GetAwaiter().GetResult());
        Assert.Equal(Visibility.Collapsed, w.DialogLayer.Visibility);
        w.UpdateLayer.Visibility = Visibility.Visible;
        Assert.False(w.ConfirmDialogAsync(new("互斥", "")).GetAwaiter().GetResult());
        w.UpdateLayer.Visibility = Visibility.Collapsed;
        var closing = w.ConfirmDialogAsync(new("关闭", ""));
        w.Close();
        WaitFor(() => closing.IsCompleted);
        Assert.False(closing.GetAwaiter().GetResult());
    }, 15);

    [Fact]
    public Task DialogKeyboardAndTrayHideReturnToWorkspace() => ui.RunAsync(_ =>
    {
        var o = new Options { Services = ModelAccounts.Defaults(), TrayHideNoticeSeen = true };
        var w = new MainWindow(o, _ => { }, new MemoryVault(), () => [], supportFiles: new("empty", _ => { }))
            { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        try
        {
            w.Show();
            var source = PresentationSource.FromVisual(w)!;
            void Press(UIElement element, Key key) => element.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                source, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            var first = w.ConfirmDialogAsync(new("删除", "确认？"));
            Assert.Equal(Visibility.Visible, w.DialogLayer.Visibility);
            Press(w.DialogCancel, Key.Escape);
            WaitFor(() => first.IsCompleted);
            Assert.False(first.GetAwaiter().GetResult());
            var pick = w.PickChoiceDialogAsync(new ChoicePrompt<string>("选择", "", ["A", "B"], "B"), default);
            w.DialogChoices.IsDropDownOpen = true;
            Press(w.DialogLayer, Key.Escape);
            Assert.False(pick.IsCompleted);
            w.DialogChoices.IsDropDownOpen = false;
            Press(w.DialogChoices, Key.Enter);
            WaitFor(() => pick.IsCompleted);
            Assert.Equal("B", pick.GetAwaiter().GetResult());
            Assert.True(w.Workspace.IsEnabled);
            var support = new SupportWindow(new("empty", _ => { }), null);
            bool closed = false;
            support.Closed += (_, _) => closed = true;
            Press(support, Key.Escape);
            Assert.True(closed);
            var last = w.ConfirmDialogAsync(new("隐藏", ""));
            w.Close();
            WaitFor(() => last.IsCompleted);
            Assert.False(last.GetAwaiter().GetResult());
            Assert.Equal(Visibility.Collapsed, w.DialogLayer.Visibility);
        }
        finally
        {
            var exit = w.ExitAsync();
            WaitFor(() => exit.IsCompleted);
            exit.GetAwaiter().GetResult();
        }
    }, 15);

    [Fact]
    public Task SarDraftRefreshAndBlockedStart() => ui.RunAsync(_ =>
    {
        var o = new Options { Services = ModelAccounts.Defaults(), TextEnabled = false, DictationEnabled = true };
        bool fail = false;
        var w = new MainWindow(o, _ => { }, new MemoryVault(), () => fail ? throw new IOException() : [],
            supportFiles: syntheticSupport, listPlaybackDevices: () => [new("out", "耳机")]);
        UseOfflineProbes(w);
        try
        {
            w.SarRxName.Text = " 瓦语扬声器 ";
            Assert.False(w.HasPendingSarChanges);
            w.SarTxName.Text = "自定义";
            w.ListenOutput.SelectedIndex = 0;
            Assert.Equal(Visibility.Visible, w.DiscardSarDraftButton.Visibility);
            ClickUi(w.DiscardSarDraftButton);
            Assert.False(w.HasPendingSarChanges);
            Assert.Null(w.ListenOutput.SelectedItem);
            Assert.Equal("瓦语麦克风", w.SarTxName.Text);
            ClickUi(w.RefreshDevicesButton);
            Assert.Equal("设备已刷新。", w.Feedback.Text);
            fail = true;
            ClickUi(w.RefreshDevicesButton);
            Assert.Contains("无法列出", w.Feedback.Text);
            fail = false;
            w.SarRxName.Text = " 新名称 ";
            w.ToggleTranslation();
            WaitFor(() => Equals(w.StartButton.Content, "开始翻译"));
            Assert.Equal("新名称", o.AudioRouting?.RxName);
            Assert.False(w.HasPendingSarChanges);
            Assert.Contains("请选择本人麦克风", w.Feedback.Text);
            Assert.Equal(Visibility.Visible, w.TeamListenCard.Visibility);
            w.ShowListenReport(MainWindow.SarReport("Windows 禁止桌面应用访问麦克风。"), default);
            Assert.Equal(Visibility.Visible, w.OpenMicPrivacyButton.Visibility);
            w.ShowListenReport(MainWindow.SarReport("本人麦克风已静音或音量为零。"), default);
            Assert.Equal(Visibility.Visible, w.ListenSoundButton.Visibility);
            Assert.Equal(Visibility.Collapsed, w.OpenMicPrivacyButton.Visibility);
            w.GameVoiceInput.SelectedItem = w.GameVoiceInput.Items.Cast<GameDeviceChoice>().Single(x => x.Plan.Kind == GameDeviceKind.SarTx);
            w.ConfirmDialogHandler = (_, _) => throw new InvalidOperationException();
            w.ToggleTranslation();
            WaitFor(() => Equals(w.StartButton.Content, "开始翻译"));
            Assert.Contains("确认创建", w.Feedback.Text);
            Assert.True(w.HasPendingSarChanges);
        }
        finally { w.Close(); }
    }, 15);

    [Fact]
    public Task PreviewHonorsExplicitOutputAndNeverSilentlyReplacesIt() => ui.RunAsync(_ =>
    {
        var o = new Options { Services = ModelAccounts.Defaults(), TeamListenOutput = "ear", LocalSpeechOutput = "out" };
        List<VoiceOutputChoice> devices = [new("ear","耳机","",false), new("out","默认","",false,true),
            new("muted","静音","",false) { Muted = true }, new("virtual","虚拟","",true)];
        var w = new MainWindow(o, _ => { }, new MemoryVault(), () => [], supportFiles: syntheticSupport)
            { ListVoiceOutputDevices = () => devices };
        int calls = 0;
        w.PickDeviceDialogHandler = (prompt, _) =>
        {
            calls++;
            Assert.Equal("out", prompt.Selected.Id);
            Assert.All(prompt.Choices, d => Assert.False(d.Virtual || d.Muted));
            return Task.FromResult<VoiceOutputChoice?>(null);
        };
        string? Choose() => w.ChoosePreviewOutputAsync(default).GetAwaiter().GetResult();
        try
        {
            ClickUi(w.RefreshDevicesButton);
            Assert.Equal("out", Choose());
            o.LocalSpeechOutput = "";
            Assert.Equal("ear", Choose());
            o.TeamListenOutput = "";
            Assert.Null(Choose());
            devices.RemoveAt(0);
            Assert.Equal("out", Choose());
            o.LocalSpeechOutput = "muted";
            Assert.Null(Choose());
            o.LocalSpeechOutput = "missing";
            Assert.Null(Choose());
            Assert.Equal(3, calls);
        }
        finally { w.Close(); }
    }, 15);

    [Fact]
    public Task UndoRestoresOnlyResetFieldsAndExpiresAfterEdits() => ui.RunAsync(_ =>
    {
        var o = new Options { Services = ModelAccounts.Defaults(), Font = 23, Locked = false, Left = 100, Top = 200 };
        o.Apply(new(2, 3, 200, 100), 1920, 1080, "screen");
        var w = new MainWindow(o, _ => { }, new MemoryVault(), () => [], supportFiles: syntheticSupport);
        try
        {
            ClickUi(w.ResetCaptionsButton);
            Assert.Equal(Visibility.Visible, w.UndoFeedbackButton.Visibility);
            o.SupportCollapsed = true;
            ClickUi(w.UndoFeedbackButton);
            Assert.Equal(23, o.Font);
            Assert.False(o.Locked);
            Assert.Equal(100, o.Left);
            Assert.True(o.SupportCollapsed);
            ClickUi(w.ResetCaptionsButton);
            w.FontSlider.Value = 22;
            Assert.Equal(Visibility.Collapsed, w.UndoFeedbackButton.Visibility);
            ClickUi(w.ResetArea);
            Assert.Null(o.Chat);
            ClickUi(w.UndoFeedbackButton);
            Assert.Equal(new Region(2, 3, 200, 100), o.Chat);
            Assert.Equal("screen", o.ChatDisplay);
            Assert.Equal(1920, o.ScreenW);
        }
        finally { w.Close(); }
    }, 15);

    [Fact]
    public Task CleanupAndUndoTimeoutsAndProviderChanges() => ui.RunAsync(_ =>
    {
        var o = new Options { Services = ModelAccounts.Defaults(), VoiceOutputBackend = VoiceTtsBackends.Local,
            TextEnabled = false, DictationEnabled = false, TeamVoiceEnabled = false };
        var w = new MainWindow(o, _ => { }, new MemoryVault(), () => [], supportFiles: new("empty", _ => { }));
        try
        {
            ClickUi(w.ClearVoiceModelButton);
            w.VoiceOutputBackendCombo.SelectedValue = VoiceTtsBackends.Bailian;
            Assert.Equal("清理模型", w.ClearVoiceModelButton.Content);
            ClickUi(w.ClearVoiceCloudButton);
            w.VoiceCloudModelCombo.SelectedValue = VoiceTtsCatalog.BailianQwen3Tts;
            Assert.Equal("清除密钥", w.ClearVoiceCloudButton.Content);
            ClickUi(w.ClearVoiceCloudButton);
            w.ToggleTranslation();
            Assert.Equal(Visibility.Collapsed, w.CancelClearCloud.Visibility);
            ClickUi(w.ResetCaptionsButton);
            ClickUi(w.ClearVoiceCloudButton);
            Assert.Equal(Visibility.Visible, w.CancelClearCloud.Visibility);
            Assert.Equal(Visibility.Visible, w.UndoFeedbackButton.Visibility);
            var frame = new System.Windows.Threading.DispatcherFrame();
            var delay = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(6200) };
            delay.Tick += (_, _) => { delay.Stop(); frame.Continue = false; };
            delay.Start();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            Assert.Equal(Visibility.Collapsed, w.CancelClearCloud.Visibility);
            Assert.Equal(Visibility.Collapsed, w.UndoFeedbackButton.Visibility);
        }
        finally { w.Close(); }
    }, 15);

    [Fact]
    public Task LocalCleanupRequiresSecondClickAndExportNamesSkipExistingFiles() => ui.RunAsync(_ =>
    {
        var dir = Directory.CreateTempSubdirectory();
        var o = new Options { Services = ModelAccounts.Defaults(), VoiceOutputBackend = VoiceTtsBackends.Local };
        var w = new MainWindow(o, _ => { }, new MemoryVault(), () => [], supportFiles: syntheticSupport)
            { VoiceModelStore = new(dir.FullName, dir.FullName) };
        try
        {
            var file = Path.Combine(dir.FullName, "verified.stamp");
            File.WriteAllText(file, "test");
            ClickUi(w.ClearVoiceModelButton);
            Assert.True(File.Exists(file));
            Assert.Equal("确认清理？", w.ClearVoiceModelButton.Content);
            ClickUi(w.CancelClearModel);
            ClickUi(w.ClearVoiceModelButton);
            Assert.True(File.Exists(file));
            ClickUi(w.NavModels);
            Assert.Equal("清理模型", w.ClearVoiceModelButton.Content);
            ClickUi(w.ClearVoiceModelButton);
            ClickUi(w.ClearVoiceModelButton);
            Assert.False(File.Exists(file));
            foreach (var name in new[] { "test.log", "test-2.log" }) File.WriteAllText(Path.Combine(dir.FullName, name), "");
            Assert.Equal("test-3.log", LogPanel.AvailableName(dir.FullName, "test.log"));
        }
        finally { w.Close(); dir.Delete(true); }
    }, 15);
}
