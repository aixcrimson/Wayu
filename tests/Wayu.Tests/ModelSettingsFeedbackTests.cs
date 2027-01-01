using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Wayu.Tests;

public partial class WindowsTests
{
    static void ClickUi(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    [Fact]
    public void InputsCleanOnlyRecognizedCredentialsAndBeijingUrls()
    {
        Assert.Equal("demo", Providers.CleanKeyInput("\r\n bEaReR  demo \n"));
        Assert.Equal("ws-test", Providers.CleanBailianWorkspace(" HTTPS://WS-Test.cn-beijing.maas.aliyuncs.com/compatible-mode/v1 "));
        Assert.Equal("ws-test", Providers.CleanBailianWorkspace(" WS-TEST "));
        Assert.NotEqual("ws-test", Providers.CleanBailianWorkspace("https://ws-test.cn-beijing.maas.aliyuncs.com.example.org/path"));
        Assert.NotEqual("ws-test", Providers.CleanBailianWorkspace("http://ws-test.cn-beijing.maas.aliyuncs.com/path"));
    }

    [Fact]
    public Task TestedSnapshotExpiresAndExplicitSyncUsesIndependentCredentials() => ui.RunAsync(_ =>
    {
        var o = new Options { Services = ModelAccounts.Defaults() };
        var vault = new MemoryVault();
        var w = new MainWindow(o, _ => { }, vault, () => [], supportFiles: syntheticSupport);
        UseOfflineProbes(w);
        try
        {
            ClickUi(w.NavModels);
            Assert.Equal(Visibility.Visible, w.SpeechSummary.Visibility);
            Assert.Equal(Visibility.Collapsed, w.SpeechCard.Visibility);
            w.ModelPresetPicker.SelectedIndex = 2;
            Assert.Equal(Visibility.Visible, w.SpeechCard.Visibility);
            var card = w.TranslationCard;
            Assert.Equal(Visibility.Collapsed, card.More.Visibility);
            card.Workspace.Text = "https://WS-SAMPLE.cn-beijing.maas.aliyuncs.com/compatible-mode/v1";
            card.KeyInput.Password = "Bearer mock-1";
            ClickUi(card.Test);
            Assert.Equal(Visibility.Visible, card.SaveTestedButton.Visibility);
            card.KeyInput.Password = "Bearer mock-2";
            Assert.Equal(Visibility.Collapsed, card.SaveTestedButton.Visibility);
            Assert.Empty(vault.Values);
            Assert.Equal(Visibility.Visible, card.SaveSyncButton.Visibility);
            ClickUi(card.SaveSyncButton);
            Assert.Equal("ws-sample", o.Services!.Speech.Workspace);
            Assert.NotEqual(o.Services.Speech.Credential, o.Services.Translation.Credential);
            Assert.Equal(2, vault.Values.Count);
            Assert.All(vault.Values.Values, value => Assert.Equal("mock-2", value));
            ClickUi(card.Replace);
            card.KeyInput.Password = "mock-3";
            ClickUi(card.Test);
            ClickUi(card.SaveTestedButton);
            Assert.False(card.Changed);
            Assert.Contains("mock-3", vault.Values.Values);
            Assert.Contains("mock-2", vault.Values.Values);
        }
        finally { w.Close(); }
    }, 15);

    [Fact]
    public Task VoiceDraftProtectsSecretsAndSavesOnLeave() => ui.RunAsync(_ =>
    {
        var o = new Options { Services = ModelAccounts.Defaults() };
        var vault = new MemoryVault();
        var w = new MainWindow(o, _ => { }, vault, () => [], supportFiles: syntheticSupport);
        try
        {
            ClickUi(w.NavModels);
            string? opened = null;
            w.OpenVoiceUrl = url => opened = url;
            foreach (var provider in new[] { "silicon", "deepseek", "tencent", "bailian" })
            {
                w.VoiceOutputBackendCombo.SelectedValue = provider;
                ClickUi(w.GetVoiceKeyButton);
                Assert.StartsWith("https://", opened);
                if (provider == "deepseek") Assert.Equal(Visibility.Visible, w.FixedSpeedHint.Visibility);
            }
            Assert.False(w.SaveVoiceCloudButton.IsEnabled);
            w.VoiceCloudWorkspace.Text = "https://WS-SAMPLE.cn-beijing.maas.aliyuncs.com/path";
            w.VoiceCloudKeyInput.Password = " bearer demo-voice ";
            Assert.True(w.SaveVoiceCloudButton.IsEnabled);
            w.VoiceOutputBackendCombo.SelectedValue = "silicon";
            Assert.Equal("bailian", w.VoiceOutputBackendCombo.SelectedValue);
            Assert.True(w.VoiceCloudChanged);
            w.ToggleTranslation();
            Assert.Contains("保存或撤销", w.Feedback.Text);
            Assert.Empty(vault.Values);
            ClickUi(w.NavSettings);
            Assert.Equal(Visibility.Visible, w.DiscardPanel.Visibility);
            ClickUi(w.SaveDraftButton);
            Assert.True(w.NavSettings.IsChecked);
            Assert.Equal("ws-sample", o.VoiceSynthesis!.Workspace);
            Assert.Equal("demo-voice", Assert.Single(vault.Values.Values));
            Assert.False(w.VoiceCloudChanged);
            Assert.Empty(w.VoiceCloudKeyInput.Password);
            ClickUi(w.NavModels);
            ClickUi(w.ReplaceVoiceCloudButton);
            Assert.True(w.VoiceCloudChanged);
            ClickUi(w.CancelVoiceCloudButton);
            Assert.False(w.VoiceCloudChanged);
            Assert.Equal(Visibility.Visible, w.VoiceCloudSaved.Visibility);
            Assert.DoesNotContain("demo-voice", JsonSerializer.Serialize(o));
        }
        finally { w.Close(); }
    }, 15);

    [Fact]
    public Task PresetStagesAllThreeCardsUntilExplicitSave() => ui.RunAsync(_ =>
    {
        var o = new Options { Services = ModelAccounts.Defaults(), DictationEnabled = true, VoiceOutputEnabled = true };
        var vault = new MemoryVault();
        int writes = 0;
        var w = new MainWindow(o, _ => writes++, vault, () => [], supportFiles: syntheticSupport);
        try
        {
            ClickUi(w.NavModels);
            w.ModelPresetPicker.SelectedIndex = 3;
            Assert.Equal("silicon", w.VoiceOutputBackendCombo.SelectedValue);
            Assert.Equal("bailian", o.VoiceOutputBackend);
            Assert.True(w.VoiceCloudChanged);
            Assert.Equal(0, writes);
            w.TranslationCard.KeyInput.Password = "demo-mt";
            w.SpeechCard.KeyInput.Password = "demo-asr";
            w.VoiceCloudKeyInput.Password = "demo-tts";
            ClickUi(w.NavHome);
            ClickUi(w.SaveDraftButton);
            Assert.True(w.NavHome.IsChecked);
            Assert.Equal("silicon", o.VoiceOutputBackend);
            Assert.Equal(3, vault.Values.Count);
            Assert.False(w.VoiceCloudChanged);
        }
        finally { w.Close(); }
    }, 15);

    [Theory]
    [InlineData(778)]
    [InlineData(794)]
    [InlineData(1040)]
    public Task QuickPlansAndReverseCopyStayDraftUntilSaved(int width) => ui.RunAsync(_ =>
    {
        var options = new Options { Services = ModelAccounts.Defaults() };
        var vault = new MemoryVault();
        int saves = 0;
        var w = new MainWindow(options, _ => saves++, vault, () => [], supportFiles: syntheticSupport);
        try
        {
            ClickUi(w.QuickSetupButton);
            Assert.True(w.NavModels.IsChecked);
            var mt = w.TranslationCard;
            var speech = w.SpeechCard;
            string? opened = null;
            mt.OpenUrl = url => opened = url;
            foreach (var (id, url) in new[] {
                ("deepseek", "https://platform.deepseek.com/api_keys"),
                ("silicon", "https://cloud.siliconflow.cn/account/ak"),
                ("tencent", "https://console.cloud.tencent.com/tokenhub/apikey?regionId=1"),
                ("bailian", "https://bailian.console.aliyun.com/") })
            {
                mt.SelectPresetVendor(id);
                ClickUi(mt.GetKeyLink);
                Assert.Equal(url, opened);
            }
            ClickUi(mt.Undo);
            w.ModelPresetPicker.SelectedIndex = 2;
            Assert.Equal(0, w.ModelPresetPicker.SelectedIndex);
            Assert.Equal(0, saves);
            Assert.Equal(ModelAccounts.Defaults(), options.Services);
            RenderPanel((FrameworkElement)w.Content, width, 673, "QuickPlan");
            Assert.True(mt.Workspace.ActualWidth > 180);
            Assert.Equal(3, mt.Workspace.TabIndex);
            Assert.Equal(22, mt.GetKeyLink.MinHeight);
            Assert.Equal("使用语音的百炼配置", mt.Copy.Content);
            Assert.Equal("使用翻译的百炼配置", speech.Copy.Content);
            Assert.Equal(Visibility.Collapsed, mt.Destination.Visibility);
            mt.Workspace.Text = "bad space";
            Assert.False(mt.ValidateDraft(out var error));
            Assert.Contains("业务空间", error);
            Assert.Equal(Visibility.Visible, mt.Destination.Visibility);
            mt.Workspace.Clear();
            speech.Workspace.Text = "ws-ui-bailian";
            speech.KeyInput.Password = "fake-speech";
            Assert.True(speech.TrySave());
            Assert.Equal(Visibility.Visible, mt.Copy.Visibility);
            ClickUi(mt.Copy);
            Assert.Equal(speech.Workspace.Text, mt.Workspace.Text);
            Assert.True(mt.Copying);
            Assert.Equal("使用语音识别密钥", mt.Copy.Content);
            Assert.Equal("使用翻译密钥", speech.Copy.Content);
            mt.Workspace.Text = "ws-other-space";
            Assert.False(mt.Copying);
            Assert.Equal(Visibility.Collapsed, mt.Copy.Visibility);
            mt.Workspace.Clear();
            ClickUi(mt.Copy);
            ClickUi(speech.Replace);
            speech.KeyInput.Password = "demo-new";
            ClickUi(w.NavSettings);
            ClickUi(w.SaveDraftButton);
            Assert.Contains("复制来源", w.DraftNotice.Text);
            Assert.True(w.NavModels.IsChecked);
            Assert.True(speech.TrySave());
            Assert.False(mt.Copying);
            ClickUi(mt.Copy);
            ClickUi(w.NavSettings);
            ClickUi(w.SaveDraftButton);
            Assert.True(w.NavSettings.IsChecked);
            Assert.NotEqual(Guid.Empty, options.Services!.Translation.Credential);
            Assert.NotEqual(options.Services.Speech.Credential, options.Services.Translation.Credential);
        }
        finally { w.Close(); }
    }, 15);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public Task SaveDraftValidatesBothAndPreservesTargetOnFailure(int failAt) => ui.RunAsync(_ =>
    {
        var vault = new MemoryVault { FailWriteAt = failAt };
        var w = new MainWindow(new Options { Services = ModelAccounts.Defaults() }, _ => { }, vault,
            () => [], supportFiles: syntheticSupport);
        try
        {
            ClickUi(w.NavModels);
            w.ModelPresetPicker.SelectedIndex = 3;
            w.TranslationCard.KeyInput.Password = "demo-text";
            ClickUi(w.NavHome);
            ClickUi(w.SaveDraftButton);
            Assert.True(w.NavModels.IsChecked);
            Assert.Empty(vault.Values);
            w.SpeechCard.KeyInput.Password = "fake-speech";
            ClickUi(w.SaveDraftButton);
            if (failAt != 0)
            {
                Assert.True(w.NavModels.IsChecked);
                Assert.Equal(Visibility.Visible, w.DiscardPanel.Visibility);
                Assert.Equal(failAt == 1, w.TranslationCard.Changed);
                Assert.True(w.SpeechCard.Changed);
                Assert.Contains("保存失败", w.DraftNotice.Text);
                vault.FailWriteAt = 0;
                ClickUi(w.SaveDraftButton);
            }
            Assert.True(w.NavHome.IsChecked);
            Assert.False(w.TranslationCard.Changed || w.SpeechCard.Changed);
        }
        finally { w.Close(); }
    }, 15);

    static int VisibleRecommendations(DependencyObject visual)
    {
        if (visual is UIElement { Visibility: not Visibility.Visible }) return 0;
        int count = visual is TextBlock { Text: "推荐" } ? 1 : 0;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            count += VisibleRecommendations(VisualTreeHelper.GetChild(visual, i));
        return count;
    }

    [Fact]
    public Task ModelSettingsFeedbackSeparatesPopupAndClosedFieldOnFullPage() => ui.RunAsync(_ =>
    {
        // Run the same page interactions against local candidate DLLs in separately staged test runners.
        string variant = Environment.GetEnvironmentVariable("WAYU_UI_FEEDBACK_VARIANT") ?? "current";
        bool legacyCandidate = variant == "old", publicBuild = variant == "public";
        var window = new MainWindow(new Options { Services = ModelAccounts.Defaults() }, _ => { },
            new MemoryVault(), () => [], supportFiles: new SupportFiles("no-support-assets", _ => { }));
        var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        window.Content = null;
        using var host = new HwndSource(new HwndSourceParameters("WayuModelFeedbackTest", 1040, 695)
        {
            WindowStyle = unchecked((int)0x80000000), // hidden, never activates
            ExtendedWindowStyle = 0x08000080
        });
        try
        {
            host.RootVisual = root;
            ClickUi(window.NavModels);
            RenderPanel(root, 1040, 695, $"Feedback-{variant}-ModelPage", 1.25);
            var card = window.TranslationCard;
            var speech = window.SpeechCard;
            Assert.Equal(Visibility.Visible, window.ModelsPanel.Visibility);
            Assert.Contains("DeepSeek", card.Vendor.Items.Cast<string>());
            Assert.Equal(!publicBuild, card.Vendor.Items.Cast<string>().Contains("硅基流动"));
            void Pump() { root.Dispatcher.Invoke(DispatcherPriority.ContextIdle, () => { }); root.UpdateLayout(); }
            Popup Open(ModelCard on)
            {
                on.Model.ApplyTemplate();
                var popup = Assert.IsType<Popup>(on.Model.Template.FindName("PART_Popup", on.Model));
                popup.Child.Opacity = 0;
                popup.Child.IsHitTestVisible = false;
                on.Model.IsDropDownOpen = true;
                Pump();
                popup.Child.UpdateLayout();
                Assert.True(popup.IsOpen);
                return popup;
            }
            void AssertOutside(ModelCard on, int count)
            {
                Pump();
                Assert.Equal(count, VisibleRecommendations((DependencyObject)on.Model.Parent));
            }
            void KeyPress(ModelCard on, Key key) => on.Model.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, host, Environment.TickCount, key)
                { RoutedEvent = Keyboard.KeyDownEvent });
            void MousePick(ModelCard on, int index)
            {
                var item = Assert.IsType<ComboBoxItem>(on.Model.ItemContainerGenerator.ContainerFromIndex(index));
                item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Mouse.MouseDownEvent });
                item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Mouse.MouseUpEvent });
                Pump();
                Assert.False(on.Model.IsDropDownOpen);
                Assert.Equal(index, on.Model.SelectedIndex);
            }

            Assert.True(card.Model.IsEditable);
            var editPopup = Open(card);
            Assert.Equal(publicBuild ? 0 : 2, VisibleRecommendations(editPopup.Child));
            MousePick(card, 1);
            Assert.Equal("deepseek-v4-pro", card.Model.Text);
            AssertOutside(card, publicBuild ? 0 : 1);
            RenderPanel(root, 1040, 695, $"Feedback-{variant}-MouseEditableClosed", 1.25);

            Open(card);
            KeyPress(card, Key.Up);
            KeyPress(card, Key.Enter);
            Pump();
            Assert.False(card.Model.IsDropDownOpen);
            Assert.Equal("deepseek-flash", card.Model.Text);
            AssertOutside(card, publicBuild ? 0 : 1);

            if (publicBuild) return;
            card.Vendor.SelectedItem = "硅基流动";
            Pump();
            Assert.False(card.Model.IsEditable);
            var siliconPopup = Open(card);
            Assert.Equal(legacyCandidate ? 2 : 1, VisibleRecommendations(siliconPopup.Child));
            AssertOutside(card, 1);
            MousePick(card, 1);
            Assert.Equal("tencent/Hunyuan-MT-7B", card.Model.Text);
            AssertOutside(card, legacyCandidate ? 1 : 0);
            RenderPanel(root, 1040, 695, $"Feedback-{variant}-MouseSiliconClosed", 1.25);

            Open(card);
            KeyPress(card, Key.Home);
            KeyPress(card, Key.Enter);
            Pump();
            Assert.False(card.Model.IsDropDownOpen);
            Assert.Equal("deepseek-ai/DeepSeek-V4.1-Flash", card.Model.Text);
            AssertOutside(card, 1);
            FocusManager.SetIsFocusScope(root, true);
            FocusManager.SetFocusedElement(root, card.Model);
            Assert.True(card.Model.IsFocused);
            FocusManager.SetFocusedElement(root, speech.Vendor);
            Assert.False(card.Model.IsFocused);
            Assert.True(speech.Vendor.IsFocused);
            speech.Vendor.SelectedItem = "硅基流动";
            Pump();
            AssertOutside(card, 1);
            Assert.Equal(0, VisibleRecommendations(Open(speech).Child));
            MousePick(speech, 1);
            Assert.Equal("FunAudioLLM/SenseVoiceSmall", speech.Model.Text);
            AssertOutside(speech, 0);
            card.Vendor.SelectedItem = "DeepSeek";
            AssertOutside(card, 1);
        }
        finally { host.RootVisual = null; window.Close(); }
    }, 20);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BailianFirstVisitRecallsOnlyTheSavedServiceWithoutChangingActiveSettings(bool voice) => ui.RunAsync(_ =>
    {
        var options = new Options { Services = ModelAccounts.Defaults() };
        var vault = new MemoryVault();
        var store = new ModelStore(options, vault, _ => { });
        var blank = Providers.Bailian.Preset(voice);
        var saved = blank with { Workspace = "ws-test", Address = Providers.BailianBase("ws-test") };
        store.Save(ModelEndpoint.Resolve(saved, voice), "test-bailian-key", false);
        options.Services = options.Services!.Change(voice, blank);
        var window = new MainWindow(options, _ => { }, vault, () => [], supportFiles: new SupportFiles("no-support-assets", _ => { }));
        try
        {
            ClickUi(window.NavModels);
            var card = voice ? window.SpeechCard : window.TranslationCard;
            Assert.Equal("ws-test", card.Workspace.Text);
            Assert.Equal(Visibility.Visible, card.Stored.Visibility);
            Assert.Equal(Visibility.Collapsed, card.KeyInput.Visibility);
            Assert.Equal(blank, options.Services!.For(voice));
            Assert.Equal(Visibility.Collapsed, (voice ? window.TranslationCard : window.SpeechCard).Stored.Visibility);
            ClickUi(card.Undo);
            Assert.False(card.Changed);
            card.Vendor.SelectedItem = Providers.DeepSeek.Name;
            card.Vendor.SelectedItem = Providers.Bailian.Name;
            Assert.Equal(Visibility.Visible, card.Stored.Visibility);
            card.Workspace.Text = "ws-other";
            Assert.Equal(Visibility.Collapsed, card.Stored.Visibility);
        }
        finally { window.Close(); }
    }, 20);

    [Fact]
    public Task ModelSettingsFeedbackSaveOnlyAppliesChangedRememberedChoiceInBothCards() => ui.RunAsync(_ =>
    {
        string variant = Environment.GetEnvironmentVariable("WAYU_UI_FEEDBACK_VARIANT") ?? "current";
        bool publicBuild = variant == "public";
        const string priorMt = "deepseek", priorSpeech = "bailian";
        string nextVendor = publicBuild ? "tencent" : "silicon";
        var options = new Options { Services = ModelAccounts.Defaults() };
        var vault = new MemoryVault();
        var seed = new ModelStore(options, vault, _ => { });
        foreach (bool voice in new[] { false, true })
        {
            var next = Providers.Find(nextVendor, voice)!.Preset(voice);
            seed.Save(ModelEndpoint.Resolve(next, voice), "test-remembered-credential", false);
            string selectedVendor = voice ? priorSpeech : priorMt;
            var prior = Providers.Find(selectedVendor, voice)!.Preset(voice);
            if (voice) prior = prior with { Workspace = "ws-model-feedback", Address = Providers.BailianBase("ws-model-feedback") };
            seed.Save(ModelEndpoint.Resolve(prior, voice), "test-active-credential", false);
        }
        var remembered = options.SavedModels!.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        var originalVault = vault.Values.OrderBy(x => x.Key).ToArray();
        string? savedJson = null;
        var window = new MainWindow(options, o => savedJson = JsonSerializer.Serialize(o), vault, () => [],
            supportFiles: new SupportFiles("no-support-assets", _ => { }));
        var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        void AssertButton(ModelCard card, bool enabled)
        {
            Assert.Equal("已保存", card.KeyStatus.Text);
            Assert.Equal(Visibility.Visible, card.Stored.Visibility);
            Assert.Equal(Visibility.Visible, card.Save.Visibility);
            Assert.Equal(enabled, card.Save.IsEnabled);
            Assert.Equal(enabled, card.Changed);
            Assert.Empty(card.KeyInput.Password);
        }
        try
        {
            ClickUi(window.NavModels);
            foreach (bool voice in new[] { false, true })
            {
                var card = voice ? window.SpeechCard : window.TranslationCard;
                var active = options.Services!.For(voice);
                var historical = remembered[(voice ? "asr:" : "mt:") + nextVendor];
                AssertButton(card, false);
                string originalName = Providers.Find(active.Provider, voice)!.Name;
                string otherName = Providers.Find(nextVendor, voice)!.Name;
                card.Vendor.SelectedItem = otherName;
                AssertButton(card, true);
                Assert.Equal(active, options.Services.For(voice));
                RenderPanel(root, 1040, 695, $"Feedback-{variant}-RememberedDraft-{voice}", 1.25);
                card.Vendor.SelectedItem = originalName;
                AssertButton(card, false);
                card.Vendor.SelectedItem = otherName;
                AssertButton(card, true);
                ClickUi(card.Undo);
                Assert.Equal(originalName, card.Vendor.SelectedItem);
                AssertButton(card, false);
                card.Vendor.SelectedItem = otherName;
                ClickUi(card.Save);
                Assert.Equal(historical, options.Services.For(voice));
                AssertButton(card, false);
                ClickUi(window.NavHome);
                ClickUi(window.NavModels);
                AssertButton(card, false);
                RenderPanel(root, 1040, 695, $"Feedback-{variant}-RememberedApplied-{voice}", 1.25);
                Assert.Equal(!publicBuild && !voice ? 1 : 0, VisibleRecommendations((DependencyObject)card.Model.Parent));
            }
            var restored = JsonSerializer.Deserialize<Options>(savedJson!)!;
            var reopened = new MainWindow(restored, _ => { }, vault, () => [], supportFiles: new SupportFiles("no-support-assets", _ => { }));
            try
            {
                ClickUi(reopened.NavModels);
                RenderPanel((FrameworkElement)reopened.Content, 1040, 695, $"Feedback-{variant}-Reopened", 1.25);
                foreach (bool voice in new[] { false, true })
                {
                    var active = restored.Services!.For(voice);
                    var card = voice ? reopened.SpeechCard : reopened.TranslationCard;
                    Assert.Equal(nextVendor, active.Provider);
                    Assert.Equal(active.Model, card.Model.Text);
                    AssertButton(card, false);
                    Assert.Equal(!publicBuild && !voice ? 1 : 0, VisibleRecommendations((DependencyObject)card.Model.Parent));
                }
            }
            finally { reopened.Close(); }
            Assert.Equal(originalVault, vault.Values.OrderBy(x => x.Key));
            Assert.DoesNotContain("test-remembered-credential", savedJson);
        }
        finally { window.Close(); }
    }, 20);
}
