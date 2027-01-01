using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;

namespace Wayu.Tests;

public partial class WindowsTests
{
    [Fact]
    public Task LanguageHeaderFitsAndPreservesPreference() => ui.RunAsync(_ =>
    {
        var o = new Options { TextEnabled = true, DictationEnabled = true };
        bool fail = false;
        var w = new MainWindow(o, _ => { if (fail) throw new IOException(); }, new MemoryVault(), () => [], supportFiles: syntheticSupport);
        try
        {
            var root = (FrameworkElement)w.Content;
            void Check(string name)
            {
                RenderPanel(root, 778, 535, name);
                double edge = 0;
                foreach (FrameworkElement item in new FrameworkElement[] { w.PageTitle, w.Direction, w.IncomingJapaneseToggle, w.ModeNav })
                {
                    var rect = new Rect(item.TranslatePoint(new Point(), root), item.RenderSize);
                    Assert.True(rect.Left >= edge && rect.Right <= root.ActualWidth && rect.Top >= 0 &&
                        rect.Bottom <= root.ActualHeight && rect.Width > 0, $"{name} {item.Name} {rect} after {edge}");
                    if (item is System.Windows.Controls.TextBlock label)
                    {
                        var copy = new System.Windows.Controls.TextBlock { Text = label.Text, FontFamily = label.FontFamily,
                            FontWeight = label.FontWeight, FontSize = label.FontSize };
                        copy.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        Assert.True(copy.DesiredSize.Width <= rect.Width + 1, $"{label.Text} {copy.DesiredSize.Width} > {rect.Width}");
                    }
                    edge = rect.Right;
                }
                Assert.Equal(60, w.IntentBar.ActualHeight);
                Assert.Equal(o.ListenJapanese, w.IncomingJapaneseToggle.IsChecked);
                Assert.Equal(!o.OutgoingJapanese, w.IncomingJapaneseToggle.IsEnabled);
                Assert.Equal(o.OutgoingJapanese, w.Preview.Reply!.JapaneseOutput);
            }
            Check("English");
            ClickUi(w.JapanMode);
            Check("Japanese");
            Assert.False(o.IncomingJapanese);
            ClickUi(w.HongKongMode);
            fail = true;
            w.IncomingJapaneseToggle.IsChecked = true;
            ClickUi(w.IncomingJapaneseToggle);
            Assert.False(w.IncomingJapaneseToggle.IsChecked);
            fail = false;
            w.IncomingJapaneseToggle.IsChecked = true;
            ClickUi(w.IncomingJapaneseToggle);
            Assert.True(o.IncomingJapanese);
            Check("Mixed");
            ClickUi(w.JapanMode);
            ClickUi(w.HongKongMode);
            Check("Restored");
            Assert.True(o.IncomingJapanese);
        }
        finally { w.Close(); }
    }, 15);

    [Fact]
    public async Task ProbeLanguageChangesOnlyInvalidateTheirService()
    {
        var checks = new StartupConnections();
        var services = new ModelServices("demo");
        var scheduler = new ModelScheduler();
        int speech = 0, translation = 0;
        Task<StartupConnections.Failure?> Start(bool team, bool mt, bool tts) =>
            checks.CheckAsync(services, (team, mt, tts), (client, _) =>
            {
                if (client.Voice) speech++; else translation++;
                return Task.FromResult(("ok", 1L));
            }, scheduler, default, default);
        Assert.Null(await Start(false, false, false));
        Assert.Null(await Start(false, true, false));
        Assert.Equal((1, 2), (speech, translation));
        Assert.Null(await Start(true, true, false));
        Assert.Null(await Start(true, true, true));
        Assert.Equal((2, 2), (speech, translation));
    }

    [Theory]
    [InlineData(778, 535, true, 1.0)]
    [InlineData(906, 673, false, 1.5)]
    [InlineData(906, 673, true, 1.75)]
    [InlineData(1040, 695, true, 1.25)]
    [InlineData(1040, 695, false, 2.0)]
    public Task StartupKeepsWorkspaceInPlace(int width, int height, bool voice, double scale) => ui.RunAsync(app =>
    {
        var options = new Options { Services = ModelAccounts.Defaults(), TeamVoiceEnabled = voice, DictationEnabled = voice,
            GameVoiceOutputPlan = new(GameDeviceKind.SarRx), Microphone = "mic", SupportCollapsed = true };
        var vault = new MemoryVault();
        var window = new MainWindow(options, _ => { }, vault,
            () => [new("mic", "麦克风")],
            supportFiles: new("empty", _ => { }))
        {
            ReceiveReadyOverride = _ => true,
            CaptionKeyHeld = _ => false,
            PrepareSession = _ => new(),
            RunSession = (_, _, ct) => Task.Delay(Timeout.Infinite, ct)
        };
        UseOfflineProbes(window);
        var probe = new TaskCompletionSource<(string, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.TranslationCard.Probe = (_, _) => probe.Task;
        var root = (FrameworkElement)window.Content;
        FrameworkElement[] anchors = [window.StartButton, window.SessionBar, window.Scroller, window.ChatToggle,
            window.VoiceOutputToggle, window.TeamVoiceToggle, window.IntentBar, window.ServiceSummary,
            window.PreviewColumn, window.CaptionSettings, window.Statistics];
        Rect[] Layout(string stage)
        {
            // The first overlay can reset the detached test tree to the host monitor's DPI.
            if (VisualTreeHelper.GetDpi(root).DpiScaleX != scale)
            {
                VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
                foreach (var element in VisualChildrenOf<UIElement>(root)) element.InvalidateMeasure();
            }
            RenderPanel(root, width, height, $"Motion-{scale}-{stage}", scale);
            return anchors.Select(el => new Rect(el.TranslatePoint(new Point(), root), el.RenderSize)).ToArray();
        }
        try
        {
            // Resolve templates and responsive columns before measuring the final window size.
            root.Measure(new Size(width + 16, height + 16));
            root.Arrange(new Rect(0, 0, width + 16, height + 16));
            root.UpdateLayout();
            Layout("Initial");
            if (width == 778) window.Scroller.ScrollToVerticalOffset(135);
            var before = Layout("Missing");
            Assert.Contains("填写翻译 API 密钥", window.DirectionHint.Text);
            Assert.Equal("deepseek-flash", window.HomeTranslationModel.Text);
            Assert.Equal(Providers.QwenAudioAsr, window.HomeVoiceModel.Text);
            Assert.True(window.HomeVoiceModel.ActualWidth > 50 && window.HomeTranslationModel.ActualWidth > 50);
            window.TranslationCard.KeyInput.Password = "demo-text";
            Assert.True(window.TranslationCard.TrySave());
            Check("TranslationSaved");
            if (voice) Assert.Contains("填写语音识别密钥", window.DirectionHint.Text);
            window.SpeechCard.Workspace.Text = "ws-test-space";
            window.SpeechCard.KeyInput.Password = "mock-speech";
            Assert.True(window.SpeechCard.TrySave());
            window.DictationToggle.IsChecked = true;
            ClickUi(window.DictationToggle);
            window.Mic.SelectedIndex = -1;
            ClickUi(window.DictationToggle);
            Check("MissingMic");
            Assert.Contains("选择本人麦克风", window.DirectionHint.Text);
            window.Mic.SelectedIndex = 0;
            window.DictationToggle.IsChecked = voice;
            ClickUi(window.DictationToggle);
            Check("Ready");
            Assert.Equal(Visibility.Collapsed, window.QuickSetupButton.Visibility);
            window.TemporaryVoiceHint.Visibility = Visibility.Visible;
            Check("TemporaryVoice");
            window.TemporaryVoiceHint.Visibility = Visibility.Collapsed;
            if (width == 778) Assert.True(window.Scroller.VerticalOffset > 0);
            void Check(string stage)
            {
                var current = Layout(stage);
                Assert.Equal(60, window.IntentBar.ActualHeight);
                for (int i = 0; i < anchors.Length; i++)
                    Assert.True(before[i] == current[i], $"{stage} {anchors[i].Name}: {before[i]} -> {current[i]}");
            }
            ClickUi(window.NavHome);
            Check("SamePage");
            window.DictationToggle.IsChecked = !voice;
            ClickUi(window.DictationToggle);
            Check("ChangeSource");
            window.DictationToggle.IsChecked = voice;
            ClickUi(window.DictationToggle);
            Check("RestoreSource");
            Assert.Equal("开始翻译", window.TrayAction);
            ClickUi(window.StartButton);
            Check("Checking");
            WaitFor(() => window.Feedback.Text.Contains("正在检测模型连接"));
            Check("Connecting");
            Assert.Equal("取消检测", window.TrayAction);
            probe.SetResult(("测试", 5L));
            WaitUntilStarted(window);
            Assert.Single(app.Windows.OfType<Overlay>()).Opacity = 0;
            Check("Started");
            Assert.Equal("暂停翻译", window.TrayAction);
            Assert.Null(window.FindName("DirectSendToggle"));
            foreach (var row in CaptionBoard.Sample())
                window.DisplayMessage(row.Message with { Translation = new string('测', 100) });
            Check("LongCaptions");
            Assert.True(window.PreviewScroll.ScrollableHeight > 0);
            window.Feedback.Text = "系统无法从采集画面中排除字幕窗。本次仅在主页显示字幕，暂停后可重试。";
            Check("Warning");
            StopSession(window);
            Check("Paused");
            ClickUi(window.FoldSupport);
            Check("ExpandSupport");
            ClickUi(window.FoldSupport);
            Check("CollapseSupport");
        }
        finally
        {
            probe.TrySetResult(("测试", 5L));
            if (Equals(window.StartButton.Content, "暂停翻译")) StopSession(window);
            window.Close();
        }
    }, 20);

    [Fact]
    public Task StartupCancelAndSuccessPreserveTheSelectedPageAndScrollPosition() => ui.RunAsync(app =>
    {
        var options = new Options();
        var window = new MainWindow(options, _ => { }, TranslationVault(options), () => [], supportFiles: new("empty", _ => { }))
        {
            CaptionKeyHeld = _ => false,
            PrepareSession = _ => new(),
            RunSession = (_, _, ct) => Task.Delay(Timeout.Infinite, ct)
        };
        var root = (FrameworkElement)window.Content;
        var probe = new TaskCompletionSource<(string, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.TranslationCard.Probe = (_, ct) => probe.Task.WaitAsync(ct);
        try
        {
            foreach (var page in new[] { window.NavSettings, window.NavModels, window.NavLogs })
            {
                ClickUi(page);
                if (page == window.NavModels) ClickUi(window.VoiceOutputJump);
                RenderPanel(root, 778, 535, page.Name);
                if (page != window.NavLogs) window.Scroller.ScrollToVerticalOffset(80);
                root.UpdateLayout();
                var offset = window.Scroller.VerticalOffset;
                if (page != window.NavLogs) Assert.True(offset > 0, page.Name);
                void Check()
                {
                    root.UpdateLayout();
                    Assert.True(page.IsChecked);
                    if (page != window.NavLogs) Assert.Equal(offset, window.Scroller.VerticalOffset);
                    else Assert.Equal(Visibility.Visible, window.Logs.Visibility);
                }
                if (page == window.NavSettings)
                {
                    window.ToggleTranslation();
                    WaitFor(() => window.Feedback.Text.Contains("正在检测模型连接"));
                    Check();
                    ClickUi(window.StartButton);
                    AwaitBlocked(window);
                    Check();
                    probe.SetResult(("测试", 5L));
                }
                window.ToggleTranslation();
                WaitUntilStarted(window);
                Assert.Single(app.Windows.OfType<Overlay>()).Opacity = 0;
                Check();
                StopSession(window);
                Check();
            }
        }
        finally
        {
            probe.TrySetResult(("测试", 5L));
            if (Equals(window.StartButton.Content, "暂停翻译")) StopSession(window);
            window.Close();
        }
    }, 20);

    static void AwaitBlocked(MainWindow window)
    {
        WaitFor(() => !Equals(window.StartButton.Content, "取消检测"));
        WaitUntilStopped(window);
        Assert.Equal("已暂停", window.StateText.Text);
        Assert.True(window.ModePicker.IsEnabled && window.TranslationCard.Fields.IsEnabled && window.SpeechCard.Fields.IsEnabled);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("invalid")]
    [InlineData("vault")]
    [InlineData("voice")]
    public Task ExplicitStartPreflightsAllCardsBeforeConnecting(string scenario) => ui.RunAsync(_ =>
    {
        var o = new Options { Services = ModelAccounts.Defaults() };
        var vault = new MemoryVault { FailWriteAt = scenario == "vault" ? 1 : 0 };
        int probes = 0, prepared = 0;
        var w = new MainWindow(o, _ => { }, vault, () => [], supportFiles: new("empty", _ => { }))
        {
            PrepareSession = _ => { prepared++; return new(); },
            RunSession = (_, _, token) => Task.Delay(Timeout.Infinite, token),
            CaptionKeyHeld = _ => false
        };
        w.TranslationCard.Probe = w.SpeechCard.Probe = (_, _) =>
        {
            probes++;
            Assert.NotEqual(Guid.Empty, o.Services!.Translation.Credential);
            return Task.FromResult(("模拟", 1L));
        };
        try
        {
            ClickUi(w.NavModels);
            w.TranslationCard.KeyInput.Password = scenario == "invalid" ? "bad key" : " Bearer demo-mt ";
            if (scenario == "voice") w.VoiceCloudKeyInput.Password = "bad key";
            ClickUi(w.StartButton);
            if (scenario == "valid")
            {
                WaitUntilStarted(w);
                Assert.Equal((1, 1), (prepared, probes));
                Assert.Contains("demo-mt", vault.Values.Values);
                Assert.False(w.TranslationCard.Changed);
                StopSession(w);
            }
            else
            {
                AwaitBlocked(w);
                Assert.True(w.NavModels.IsChecked);
                Assert.True(w.TranslationCard.Changed);
                Assert.Empty(vault.Values);
                Assert.Equal((0, 0), (prepared, probes));
                if (scenario == "voice") Assert.NotEmpty(w.VoiceCloudResult.Text);
            }
        }
        finally { w.Close(); }
    }, 15);

    [Fact]
    public Task StartupRequiresSavedTranslationEvenForTextAndNeverProbesADraft() => ui.RunAsync(_ =>
    {
        var options = new Options { ChatChineseFilter = false };
        int prepared = 0, probes = 0;
        var window = new MainWindow(options, _ => { }, new MemoryVault(), () => [], supportFiles: new("empty", _ => { }))
        {
            PrepareSession = _ => { prepared++; return new(); },
            RunSession = (_, _, ct) => Task.Delay(Timeout.Infinite, ct)
        };
        window.TranslationCard.Probe = window.SpeechCard.Probe = (_, _) => { probes++; return Task.FromResult(("测试", 1L)); };
        try
        {
            ClickUi(window.StartButton);
            AwaitBlocked(window);
            Assert.True(window.NavModels.IsChecked);
            Assert.Contains("DeepSeek API 密钥", window.Feedback.Text);
            Assert.DoesNotContain("语音识别", window.Feedback.Text);
            window.TranslationCard.KeyInput.Password = "private-draft";
            window.ToggleTranslation();
            AwaitBlocked(window);
            Assert.Contains("保存或撤销", window.Feedback.Text);
            Assert.True(window.TranslationCard.Changed);
            Assert.Equal((0, 0), (prepared, probes));
        }
        finally { window.Close(); }
    }, 20);

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public Task StartupChecksOnlyEnabledInputsAndRechecksDevicesAfterPause(bool team, bool mic, bool text) => ui.RunAsync(app =>
    {
        var options = new Options { TextEnabled = text, TeamVoiceEnabled = team, DictationEnabled = mic,
            GameVoiceOutputPlan = new(GameDeviceKind.SarRx), Microphone = "mic" };
        var vault = new MemoryVault();
        vault.Values[ModelStore.LegacyTarget] = "mock";
        int lists = 0, starts = 0, prepared = 0, mt = 0, asr = 0;
        bool denied = false, muted = false;
        int micChecks = 0;
        var window = new MainWindow(options, _ => { }, vault, () =>
        {
            Interlocked.Increment(ref lists);
            return [new("mic", "麦克风")];
        }, supportFiles: new("empty", _ => { }))
        {
            ReceiveReadyOverride = _ => !denied,
            MicProblemOverride = o =>
            {
                Assert.Equal("mic", o.Microphone);
                Interlocked.Increment(ref micChecks);
                return denied ? "Windows 禁止桌面应用访问麦克风。" : muted ? "本人麦克风已静音或音量为零。" : null;
            },
            CaptionKeyHeld = _ => false,
            PrepareSession = session =>
            {
                Interlocked.Increment(ref prepared);
                Assert.Equal((team, mic, text), (session.ReadsTeam, session.ReadsMicrophone, session.ReadsChat));
                return new();
            },
            RunSession = (_, _, ct) =>
            {
                Interlocked.Increment(ref starts);
                return Task.Delay(Timeout.Infinite, ct);
            }
        };
        window.TranslationCard.Probe = (_, _) => { mt++; return Task.FromResult(("测试", 1L)); };
        window.SpeechCard.Probe = (_, _) => { asr++; return Task.FromResult(("测试", 1L)); };
        int before = lists;
        void Start(int count)
        {
            ClickUi(window.StartButton);
            WaitUntilStarted(window);
            Assert.Single(app.Windows.OfType<Overlay>()).Opacity = 0;
            WaitFor(() => Volatile.Read(ref starts) == count);
            StopSession(window);
        }
        try
        {
            RenderPanel((FrameworkElement)window.Content, 778, 535, "StartupReady");
            Start(1);
            bool audio = team || mic;
            Assert.Equal((1, audio ? 1 : 0), (mt, asr));
            if (mic && !text)
            {
                denied = true;
                window.ToggleTranslation();
                AwaitBlocked(window);
                Assert.True(window.NavSettings.IsChecked);
                Assert.Equal(Visibility.Visible, window.OpenMicPrivacyButton.Visibility);
                Assert.Contains("禁止桌面应用访问麦克风", window.Feedback.Text);
                Assert.Equal((1, 1), (prepared, starts));
                var root = (FrameworkElement)window.Content;
                RenderPanel(root, 778, 535, "StartupPermission");
                Assert.InRange(window.TeamListenTitle.TranslatePoint(new Point(), window.Scroller).Y, 0, window.Scroller.ViewportHeight);
                denied = false;
                muted = true;
                window.ToggleTranslation();
                AwaitBlocked(window);
                Assert.Equal(Visibility.Visible, window.ListenSoundButton.Visibility);
                Assert.Contains("已静音", window.Feedback.Text);
                Assert.Equal((1, 1), (prepared, starts));
                muted = false;
            }
            Start(2);
            Assert.Equal((1, audio ? 1 : 0), (mt, asr));
            Assert.Equal(2, prepared);
            Assert.True(lists - before >= 2);
            Assert.Equal(mic ? text ? 2 : 4 : 0, micChecks);
        }
        finally
        {
            if (Equals(window.StartButton.Content, "暂停翻译")) StopSession(window);
            window.Close();
        }
    }, 30);

    [Fact]
    public Task StartupCancelDuringLocalCheckIgnoresLateFailuresAndLeavesNoSession() => ui.RunAsync(_ =>
    {
        var options = new Options();
        int probes = 0, starts = 0;
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var window = new MainWindow(options, _ => { }, TranslationVault(options), () => [], supportFiles: new("empty", _ => { }))
        {
            PrepareSession = _ =>
            {
                entered.Set();
                finish.Wait(TimeSpan.FromSeconds(5));
                throw new LiveSession.InputException(true, "请重新框选。");
            },
            RunSession = (_, _, _) => { starts++; return Task.CompletedTask; }
        };
        window.TranslationCard.Probe = (_, _) => { probes++; return Task.FromResult(("结果", 1L)); };
        try
        {
            window.ToggleTranslation();
            WaitFor(() => entered.IsSet);
            ClickUi(window.StartButton);
            Assert.Equal("正在取消", window.StateText.Text);
            finish.Set();
            AwaitBlocked(window);
            Assert.True(window.NavHome.IsChecked);
            Assert.Empty(window.Feedback.Text);
            Assert.Equal((0, 0), (probes, starts));
        }
        finally { finish.Set(); window.Close(); }
    }, 20);

    [Fact]
    public Task StartupWaitsForBothServicesAndCannotStartFromLateOrFailedChecks() => ui.RunAsync(app =>
    {
        var dir = Directory.CreateTempSubdirectory("WayuStartup-");
        try
        {
            using var writer = new LogWriter(dir.FullName);
            var vault = new MemoryVault();
            vault.Values[ModelStore.LegacyTarget] = "mock";
            var options = new Options { TeamVoiceEnabled = true, GameVoiceOutputPlan = new(GameDeviceKind.SarRx) };
            int starts = 0, selections = 0, mt = 0, asr = 0;
            bool badRegion = true, listen = false;
            options.TextEnabled = false;
            var window = new MainWindow(options, _ => { }, vault, () => [], new(writer), new("empty", _ => { }))
            {
                ReceiveReadyOverride = _ => listen,
                CaptionKeyHeld = _ => false,
                PickChatAreaFromHotkey = (_, _) => { selections++; return null; },
                PrepareSession = _ => badRegion ? throw new LiveSession.InputException(true, "请重新框选。") : new(),
                RunSession = (_, _, ct) =>
                {
                    Interlocked.Increment(ref starts);
                    return Task.Delay(Timeout.Infinite, ct);
                }
            };
            var first = new TaskCompletionSource<(string, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<(string, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.TranslationCard.Probe = (_, _) => { mt++; return Task.FromResult(("测试", 1L)); };
            window.SpeechCard.Probe = (_, _) => ++asr == 1 ? first.Task : second.Task;
            try
            {
                RenderPanel((FrameworkElement)window.Content, 778, 535, "StartupAllReady");
                window.ToggleTranslation();
                AwaitBlocked(window);
                Assert.Equal(MainWindow.TeamStartNotice(0, true), window.Feedback.Text);
                options.TextEnabled = true;
                window.ChatToggle.IsChecked = true;
                listen = true;
                window.ToggleTranslation();
                AwaitBlocked(window);
                Assert.Contains("框选", window.Feedback.Text);
                RenderPanel((FrameworkElement)window.Content, 778, 535, "StartupRegion");
                Assert.InRange(window.SelectArea.TranslatePoint(new Point(), window.Scroller).Y, 0, window.Scroller.ViewportHeight);
                Assert.Equal((0, 0, 0), (mt, asr, starts));
                badRegion = false;
                ClickUi(window.StartButton);
                WaitFor(() => asr == 1);
                Assert.Equal("正在检测", window.StateText.Text);
                Assert.Equal("取消检测", window.StartButton.Content);
                Assert.True(window.StartButton.IsEnabled);
                Assert.False(window.ModePicker.IsEnabled || window.TranslationCard.Fields.IsEnabled);
                Assert.Empty(app.Windows.OfType<Overlay>());
                RenderPanel((FrameworkElement)window.Content, 778, 535, "StartupTesting");
                window.TriggerAreaSelection();
                Assert.Equal(0, selections);
                window.ToggleTranslation();
                AwaitBlocked(window);
                first.SetResult(("private-late", 100L));
                window.ToggleTranslation();
                WaitFor(() => asr == 2);
                second.SetException(new HttpRequestException("private-http"));
                AwaitBlocked(window);
                Assert.True(window.NavModels.IsChecked);
                Assert.Contains("语音识别检测失败", window.Feedback.Text);
                Assert.Equal(window.Feedback.Text, window.SpeechCard.Result.Text);
                Assert.Empty(window.TranslationCard.Result.Text);
                Assert.DoesNotContain("private", window.Feedback.Text);
                RenderPanel((FrameworkElement)window.Content, 778, 535, "StartupFailure");
                Assert.InRange(window.SpeechCard.TranslatePoint(new Point(), window.Scroller).Y, 0, window.Scroller.ViewportHeight);
                Assert.Equal((2, 2, 0), (mt, asr, starts));
                Assert.DoesNotContain(writer.Recent(), e => e.Code is "session.start" or "session.stop" or "log.invalid");
                second = new();
                second.SetResult(("private-test", 3L));
                window.ToggleTranslation();
                WaitUntilStarted(window);
                Assert.Single(app.Windows.OfType<Overlay>()).Opacity = 0;
                WaitFor(() => Volatile.Read(ref starts) == 1);
                Assert.Equal((2, 3), (mt, asr));
                StopSession(window);
                var entries = writer.Recent();
                Assert.Equal(4, entries.Count(e => e.Code == "session.blocked"));
                Assert.Single(entries, e => e.Code == "session.start");
                Assert.Single(entries, e => e.Code == "session.stop");
                Assert.Contains(entries, e => e.Code == "connection.reused" && e.Matches("stage=translation"));
                Assert.DoesNotContain(entries, e => e.Code == "log.invalid" || e.ToString().Contains("private"));
            }
            finally
            {
                if (Equals(window.StartButton.Content, "暂停翻译")) StopSession(window);
                window.Close();
            }
        }
        finally
        {
            foreach (var file in dir.GetFiles()) file.Delete();
            dir.Delete();
        }
    }, 35);

    [Theory]
    [InlineData("cloud", "密钥")]
    [InlineData("missing", "语音包")]
    [InlineData("unavailable", "输出设备不可用")]
    [InlineData("muted", "静音")]
    public Task VoiceOutputFaultLeavesTranslationAvailable(string fault, string hint) => ui.RunAsync(_ =>
    {
        var root = Directory.CreateTempSubdirectory("Wayu-Voice-");
        string user = root.FullName;
        var spec = new TtsModelFileSpec("stub", 1,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(new byte[] { 1 })), ["https://hf.co/stub"]);
        if (fault != "missing") File.WriteAllBytes(Path.Combine(user, "stub"), [1]);
        var options = new Options { TextEnabled = false, TeamVoiceEnabled = true, GameVoiceOutputPlan = new(GameDeviceKind.SarRx),
            Microphone = "mic", DictationEnabled = true, VoiceOutputEnabled = true, VoiceOutputBackend = fault == "cloud" ? "bailian" : "local", LocalSpeechOutput = "output" };
        var vault = new MemoryVault();
        vault.Values[ModelStore.LegacyTarget] = "mock";
        int probes = 0, prepared = 0;
        var window = new MainWindow(options, _ => { }, vault,
            () => [new("mic", "麦克风")],
            supportFiles: new("empty", _ => { }))
        {
            ReceiveReadyOverride = _ => true,
            VoiceModelStore = new(user, user, [spec]),
            ListVoiceOutputDevices = () => [new VoiceOutputChoice("output", "test", "speaker", fault == "unavailable")
                { Muted = fault == "muted" }],
            PrepareSession = _ => { prepared++; return new(); },
            RunSession = (_, _, ct) => Task.Delay(Timeout.Infinite, ct)
        };
        window.TranslationCard.Probe = window.SpeechCard.Probe = (_, _) => { probes++; return Task.FromResult(("测试", 1L)); };
        try
        {
            RenderPanel((FrameworkElement)window.Content, 778, 535, "VoicePreflight");
            ClickUi(window.ToggleVoiceCardButton);
            Assert.Equal(Visibility.Collapsed, window.VoiceOutputBody.Visibility);
            window.ToggleTranslation();
            WaitUntilStarted(window);
            Assert.Equal(1, prepared);
            Assert.Equal(2, probes);
            Assert.Contains(hint, window.VoiceOutputTitle.Text);
            StopSession(window);
        }
        finally { window.Close(); root.Delete(true); }
    }, 15);

    [Fact]
    public async Task VoiceOutputProbeSharesStartupAndRechecksChangedCredentials()
    {
        var checks = new StartupConnections();
        var o = new Options { DictationEnabled = true, VoiceOutputEnabled = true };
        var endpoint = new BailianTtsEndpoint(BailianTtsEndpoint.DefaultProfile() with { Workspace = "llm-test" });
        var handler = new BailianTtsSynthesizerTests.Handler(_ => BailianTtsSynthesizerTests.StreamResponse());
        using var client = new HttpClient(handler);
        var gate = new TaskCompletionSource<(string, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new ModelScheduler();
        var cache = new VoiceSynthesisCache();
        var services = new ModelServices("demo");
        Task<StartupConnections.Failure?> Start(string key) => checks.CheckAsync(services, false, (_, _) => gate.Task,
            scheduler, default, default, new BailianTtsSynthesizer(endpoint, key, client), o, cache);
        var first = Start("key-one");
        Assert.Equal(2, scheduler.Active);
        Assert.Equal(1, handler.Calls);
        gate.SetResult(("ok", 10));
        Assert.Null(await first);
        Assert.True(cache.TryGet(VoiceSynthesisCache.KeyFor(o, TtsTextNormalizer.Normalize("Two mid, one B")), out _));
        Assert.Null(await Start("key-one"));
        Assert.Equal(1, handler.Calls);
        Assert.Null(await Start("key-two"));
        Assert.Equal(2, handler.Calls);
    }


    [Fact]
    public Task SiliconVoicePreviewUsesExplicitSeparateSlotAndNoImplicitFallback()=>ui.RunAsync(_=>{
        var o=new Options { Services=ModelAccounts.Defaults(),VoiceOutputDevice="wire" };
        var vault=new MemoryVault();var seed=new ModelStore(o,vault,_=>{});
        seed.Save(ModelEndpoint.Resolve(Providers.Silicon.Preset(true),true),"mock-silicon-key",false);
        var handler=new BailianTtsSynthesizerTests.Handler(req=>{
            Assert.Equal("https://api.siliconflow.cn/v1/audio/speech",req.RequestUri!.AbsoluteUri);
            Assert.Equal("mock-silicon-key",req.Headers.Authorization!.Parameter);
            var r=new System.Net.Http.HttpResponseMessage{Content=new ByteArrayContent(WaveTtsPayloadTests.Pcm(1200))};
            r.Content.Headers.ContentType=new("application/octet-stream");return r;
        });
        using var http=new HttpClient(handler);int plays=0;
        var w=new MainWindow(o,_=>{},vault,()=>[],supportFiles:new("empty",_=>{})){
            ListVoiceOutputDevices=()=>[new("wire","wire","virtual",true),new("ear","headphones","speaker",false,true)],
            VoiceCloudClient=http,VoicePlayer=new VoiceOutputPlayer((_,_,_,_,_)=>{Interlocked.Increment(ref plays);return Task.CompletedTask;})
        };
        try{
            ClickUi(w.NavModels);
            w.VoiceOutputBackendCombo.SelectedValue="silicon";
            Assert.Equal("silicon",o.VoiceOutputBackend);
            Assert.Equal(Visibility.Collapsed,w.VoiceCloudWorkspaceRow.Visibility);
            Assert.Equal(Visibility.Visible,w.ImportBailianVoiceButton.Visibility);
            Assert.Equal(0,handler.Calls);Assert.False(seed.VoiceSynthesisConfigured());
            ClickUi(w.ImportBailianVoiceButton);
            Assert.True(seed.VoiceSynthesisConfigured());Assert.Null(o.VoiceSynthesis);Assert.Empty(w.VoiceCloudKeyInput.Password);
            w.VoiceOutputVoiceCombo.SelectedIndex=1;
            w.VoiceOutputBackendCombo.SelectedValue="local";
            w.VoiceOutputBackendCombo.SelectedValue="silicon";
            Assert.Equal("anna",o.ActiveVoiceOutputVoice);
            for(int i=0;i<2;i++){
                ClickUi(w.TestVoiceOutputButton);WaitFor(()=>Equals(w.TestVoiceOutputButton.Content,"试听"));
                Assert.Equal("试听完成。",w.Feedback.Text);
            }
            Assert.Equal(1,handler.Calls);Assert.True(plays>=2);
            ClickUi(w.ClearVoiceCloudButton);
            Assert.Equal("确认清除？", w.ClearVoiceCloudButton.Content);
            ClickUi(w.CancelClearCloud);
            Assert.Equal("清除密钥", w.ClearVoiceCloudButton.Content);
            ClickUi(w.ClearVoiceCloudButton);
            ClickUi(w.ClearVoiceCloudButton);Assert.False(seed.VoiceSynthesisConfigured());Assert.True(seed.Configured(true));
        }finally{w.Close();}
    },20);


    [Fact]
    public Task DeepSeekVoicePreviewUsesNativeRateAndSeparateProviderSlot()=>ui.RunAsync(_=>{
        var o=new Options{Services=ModelAccounts.Defaults(),VoiceOutputDevice="wire",VoiceOutputSpeedPercent=120};
        var vault=new MemoryVault();var seed=new ModelStore(o,vault,_=>{});
        seed.Save(ModelEndpoint.Resolve(Providers.DeepSeek.Preset(false),false),"fixture-key",false);
        using var ws=new TokenHubTtsTests.FakeSocket(TokenHubTtsTests.Binary(WaveTtsPayloadTests.Pcm(1200)),TokenHubTtsTests.Text("{\"event\":\"finish\",\"code\":\"success\"}"));
        int plays=0;
        var w=new MainWindow(o,_=>{},vault,()=>[],supportFiles:new("empty",_=>{})){
            ListVoiceOutputDevices=()=>[new("wire","wire","virtual",true),new("ear","headphones","speaker",false,true)],
            CreateTts=()=>new ExternalCloudTtsSynthesizer(new ExternalVoiceEndpoint(seed.CurrentExternalVoiceSynthesis("deepseek")),"fixture-key",socketFactory:()=>ws),
            VoicePlayer=new VoiceOutputPlayer((_,_,_,_,_)=>{Interlocked.Increment(ref plays);return Task.CompletedTask;})
        };
        try{
            ClickUi(w.NavModels);Assert.Equal(5,w.VoiceOutputBackendCombo.Items.Count);
            w.VoiceOutputBackendCombo.SelectedValue="deepseek";
            Assert.Equal("deepseek",o.VoiceOutputBackend);Assert.False(w.VoiceOutputSpeedSlider.IsEnabled);
            Assert.Equal(100,o.EffectiveVoiceOutputSpeed);Assert.Equal(Visibility.Collapsed,w.VoiceCloudWorkspaceRow.Visibility);
            Assert.Equal(Visibility.Visible,w.ImportBailianVoiceButton.Visibility);
            Assert.False(seed.VoiceSynthesisConfigured());ClickUi(w.ImportBailianVoiceButton);
            Assert.True(seed.VoiceSynthesisConfigured());Assert.Null(o.VoiceSynthesis);w.VoiceOutputVoiceCombo.SelectedIndex=1;
            for(int i=0;i<2;i++){
                ClickUi(w.TestVoiceOutputButton);WaitFor(()=>Equals(w.TestVoiceOutputButton.Content,"试听"));
                Assert.Equal("试听完成。",w.Feedback.Text);
            }
            Assert.Equal(1,ws.Connects);Assert.Equal(2,ws.Sent.Count);Assert.Contains("voice_id=stella",ws.Uri!.Query);Assert.True(plays>=2);
            ClickUi(w.ClearVoiceCloudButton);
            Assert.Equal("确认清除？", w.ClearVoiceCloudButton.Content);
            ClickUi(w.CancelClearCloud);
            Assert.Equal("清除密钥", w.ClearVoiceCloudButton.Content);
            ClickUi(w.ClearVoiceCloudButton);
            ClickUi(w.ClearVoiceCloudButton);Assert.False(seed.VoiceSynthesisConfigured());Assert.True(seed.Configured(false));
        }finally{w.Close();}
    },20);


    [Fact]
    public Task TokenHubVoicePreviewRequiresExplicitKeyAndReportsBillingFailure()=>ui.RunAsync(_=>{
        var o=new Options{Services=ModelAccounts.Defaults(),VoiceOutputDevice="wire",VoiceOutputSpeedPercent=120,VoiceOutputMonitor=false};
        var vault=new MemoryVault();var seed=new ModelStore(o,vault,_=>{});
        seed.Save(ModelEndpoint.Resolve(Providers.Tencent.Preset(false),false),"fixture-key",false);
        using var ws=new TokenHubTtsTests.FakeSocket(TokenHubTtsTests.Text(TokenHubTtsTests.Handshake),
            TokenHubTtsTests.Binary(WaveTtsPayloadTests.Pcm(4800)),TokenHubTtsTests.Text(TokenHubTtsTests.Eof));
        using var denied=new TokenHubTtsTests.RejectedSocket(402);
        int plays=0;bool fail=false;
        var w=new MainWindow(o,_=>{},vault,()=>[],supportFiles:new("empty",_=>{})){
            ListVoiceOutputDevices=()=>[new("wire","wire","virtual",true),new("ear","headphones","speaker",false,true)],
            CreateTts=()=>new ExternalCloudTtsSynthesizer(new ExternalVoiceEndpoint(seed.CurrentExternalVoiceSynthesis("tencent")),"fixture-key",
                socketFactory:()=>fail?denied:ws),
            VoicePlayer=new VoiceOutputPlayer((_,_,_,_,_)=>{Interlocked.Increment(ref plays);return Task.CompletedTask;})
        };
        try{
            ClickUi(w.NavModels);Assert.Equal(5,w.VoiceOutputBackendCombo.Items.Count);
            w.VoiceOutputBackendCombo.SelectedValue="tencent";
            Assert.Equal("tencent",o.VoiceOutputBackend);Assert.Equal(100,o.EffectiveVoiceOutputSpeed);
            Assert.False(w.VoiceOutputSpeedSlider.IsEnabled);Assert.Equal(Visibility.Collapsed,w.VoiceCloudWorkspaceRow.Visibility);
            Assert.Equal(Visibility.Visible,w.ImportBailianVoiceButton.Visibility);
            Assert.False(seed.VoiceSynthesisConfigured());Assert.Equal(0,ws.Connects);
            Assert.Contains("后付费",w.VoiceCloudNotice.Text);ClickUi(w.ImportBailianVoiceButton);
            Assert.True(seed.VoiceSynthesisConfigured());Assert.Null(o.VoiceSynthesis);
            for(int i=0;i<2;i++){
                ClickUi(w.TestVoiceOutputButton);WaitFor(()=>Equals(w.TestVoiceOutputButton.Content,"试听"));
                Assert.Equal("试听完成。",w.Feedback.Text);
            }
            Assert.Equal(1,ws.Connects);Assert.Single(ws.Sent);Assert.Contains("voiceId=English_Trustworth_Man",ws.Uri!.Query);
            Assert.Equal(2,plays);
            w.VoiceOutputVoiceCombo.SelectedIndex=1;fail=true;
            ClickUi(w.TestVoiceOutputButton);WaitFor(()=>Equals(w.TestVoiceOutputButton.Content,"试听"));
            Assert.Contains("计费条件",w.Feedback.Text);Assert.Contains("402",w.Feedback.Text);
            Assert.Equal(1,denied.Connects);Assert.Equal(0,denied.Sends);Assert.Equal(2,plays);
            ClickUi(w.ClearVoiceCloudButton);
            Assert.Equal("确认清除？", w.ClearVoiceCloudButton.Content);
            ClickUi(w.CancelClearCloud);
            Assert.Equal("清除密钥", w.ClearVoiceCloudButton.Content);
            ClickUi(w.ClearVoiceCloudButton);
            ClickUi(w.ClearVoiceCloudButton);Assert.False(seed.VoiceSynthesisConfigured());Assert.True(seed.Configured(false));
        }finally{w.Close();}
    },20);

    [Fact]
    public Task VoiceOutputImportAndPreviewUseIndependentCredentialsAndCache() => ui.RunAsync(_ =>
    {
        var o = new Options { Services = ModelAccounts.Defaults(), VoiceOutputDevice = "wire", GameVoiceKey='V' };
        var vault = new MemoryVault();
        var seed = new ModelStore(o, vault, _ => { });
        var profile = Providers.Bailian.Preset(true) with { Workspace = "llm-test", Address = Providers.BailianBase("llm-test") };
        seed.Save(ModelEndpoint.Resolve(profile, true), "mock-credential", false);
        var handler = new BailianTtsSynthesizerTests.Handler(_ => BailianTtsSynthesizerTests.StreamResponse());
        using var client = new HttpClient(handler);
        int plays = 0;
        var w = new MainWindow(o, _ => { }, vault, () => [], supportFiles: new("empty", _ => { }))
        {
            ListVoiceOutputDevices = () => [new("wire", "wire", "virtual", true), new("ear", "headphones", "speaker", false, true)],
            VoiceCloudClient = client,
            VoicePlayer = new VoiceOutputPlayer((request, id, _, _, _) => { Assert.Equal("ear", id); Assert.Null(request.MonitorDeviceId); Interlocked.Increment(ref plays); return Task.CompletedTask; })
        };
        try
        {
            ClickUi(w.NavModels);
            Assert.Equal(Visibility.Visible, w.ImportBailianVoiceButton.Visibility);
            ClickUi(w.ImportBailianVoiceButton);
            Assert.Equal("llm-test", w.VoiceCloudWorkspace.Text);
            Assert.Empty(w.VoiceCloudKeyInput.Password);
            Assert.Equal("云端已配置", w.VoiceOutputStatusBadge.Text);
            w.VoiceOutputVoiceCombo.SelectedIndex = 1;
            w.VoiceOutputBackendCombo.SelectedValue = "local";
            w.VoiceOutputVoiceCombo.SelectedIndex = 2;
            w.VoiceOutputBackendCombo.SelectedValue = "bailian";
            Assert.Equal("Brian_v3.1", o.ActiveVoiceOutputVoice);
            Assert.Equal("Bella", o.VoiceOutputVoice);
            for (int i = 0; i < 2; i++)
            {
                ClickUi(w.TestVoiceOutputButton);
                WaitFor(() => Equals(w.TestVoiceOutputButton.Content, "试听"));
                Assert.Equal("试听完成。", w.Feedback.Text);
            }
            Assert.Equal(2, plays);
            Assert.Equal(1, handler.Calls);
            ClickUi(w.ClearVoiceCloudButton);
            Assert.Equal("确认清除？", w.ClearVoiceCloudButton.Content);
            ClickUi(w.CancelClearCloud);
            Assert.Equal("清除密钥", w.ClearVoiceCloudButton.Content);
            ClickUi(w.ClearVoiceCloudButton);
            ClickUi(w.ClearVoiceCloudButton);
            Assert.True(seed.Configured(true));
            Assert.False(seed.VoiceSynthesisConfigured());
        }
        finally { w.Close(); }
    }, 15);

    [Fact]
    public Task LocalWindowPreviewUsesStreamingAndReplaysCache() => ui.RunAsync(_ =>
    {
        var o=new Options{Services=ModelAccounts.Defaults(),VoiceOutputDevice="wire",GameVoiceKey='V'};
        var vault=new MemoryVault();
        var seed=new ModelStore(o,vault,_=>{});
        seed.SaveVoiceSynthesis("llm-test",VoiceTtsCatalog.DefaultCloudModel,"mock-tts-key",false);
        var handler=new BailianTtsSynthesizerTests.Handler(_=>BailianTtsSynthesizerTests.StreamResponse());
        using var client=new HttpClient(handler);int streams=0,complete=0,ptt=0;
        var w=new MainWindow(o,_=>{},vault,()=>[],supportFiles:new("empty",_=>{}))
        {
            StreamingVoice=true,
            ListVoiceOutputDevices=()=>[new("ear","headphones","speaker",false)],
            VoiceCloudClient=client,
            PttHolder=new PttKeyHolder(keys=>{++ptt;return 1;},_=>1),
            VoicePlayer=new VoiceOutputPlayer(async(r,id,_,monitor,ct)=>{
                Assert.Equal("ear", id); Assert.Null(r.MonitorDeviceId);
                if(r.Stream!=null){Interlocked.Increment(ref streams);await StreamingVoiceTests.Consume(r,monitor,ct);}
                else{Assert.False(r.Audio.IsEmpty);Interlocked.Increment(ref complete);}
            })
        };
        try{
            ClickUi(w.NavModels);
            for(int i=0;i<2;i++){
                ClickUi(w.TestVoiceOutputButton);
                WaitFor(()=>Equals(w.TestVoiceOutputButton.Content,"试听"));
                Assert.Equal("试听完成。",w.Feedback.Text);
            }
            Assert.Equal(1,streams);Assert.Equal(1,complete);Assert.Equal(1,handler.Calls);Assert.Equal(0,ptt);
        }finally{w.Close();}
    },15);


    sealed class PendingVoiceDownload : HttpMessageHandler
    {
        internal volatile bool Started;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Started = true;
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public Task VoiceDownloadBlocksInstallAndStartup() => ui.RunAsync(_ =>
    {
        var root = Directory.CreateTempSubdirectory("Wayu-Voice-");
        var store = new TtsModelStore(root.FullName, root.FullName);
        var pending = new PendingVoiceDownload();
        using var http = new HttpClient(pending);
        int installs = 0;
        var version = new Version(99, 2, 0);
        var release = new PublicRelease(version, "模拟更新") { Package = new(version, 12, new string('a', 64)) };
        var w = new MainWindow(new() { VoiceOutputBackend = "local" }, _ => { }, new MemoryVault(), () => [], supportFiles: new("empty", _ => { }))
        {
            VoiceModelStore = store,
            VoiceModelDownloader = new(store, http),
            QueryLatest = _ => Task.FromResult<PublicRelease?>(release),
            InstallPackage = (_, _, _) => { installs++; return Task.CompletedTask; }
        };
        try
        {
            ClickUi(w.UpdateButton);
            var task = w.DownloadVoiceModelAsync();
            WaitFor(() => pending.Started);
            Assert.Equal(Visibility.Visible, w.VoiceModelDownloadPanel.Visibility);
            w.ToggleTranslation();
            Assert.Contains("下载", w.Feedback.Text);
            Assert.True(w.InstallUpdateAsync().IsCompletedSuccessfully);
            Assert.Equal(0, installs);
            Assert.False(w.InstallUpdate.IsEnabled);
            ClickUi(w.DownloadVoiceModelButton);
            WaitFor(() => task.IsCompleted);
            Assert.True(task.IsCompletedSuccessfully);
            Assert.Empty(root.GetFiles());
        }
        finally { w.Close(); root.Delete(true); }
    }, 15);
}
