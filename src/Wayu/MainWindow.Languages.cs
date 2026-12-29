using System.Windows;
using System.Windows.Automation;

namespace Wayu;

public partial class MainWindow
{
    async void SwitchMode(object sender, RoutedEventArgs e)
    {
        bool japan = sender == JapanMode;
        if (!ready || settings.JapanMode == japan) return;
        if (running != null || pickingArea || VoiceBusy || routeChanging)
        {
            Feedback.Text = VoiceBusy ? "请先结束试听或下载。" : "请先暂停翻译再切换模式";
        }
        else if(!externalAudio&&!japan&&sarHost?.Endpoints.Tx==null&&settings.AudioRouting?.Send(false)==true&&
            MessageBox.Show(this,"切回港服将重新准备瓦语麦克风，请核对游戏语音输入。","切换港服",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)
        { }
        else if (TrySave(settings with { JapanMode = japan }))
        {
            settings.JapanMode = japan;
            if (japan)
            {
                ocrPool.Reset();
                localVoiceModel.Reset();
            }
            translationMemory.Clear();
            ApplyMode();
            if(!externalAudio&&settings.AudioRouting is {Valid:true} plan&&(sarHost!=null||AudioRouting.ShouldRestore(plan,japan)))
            {
                await RebuildSarAsync(plan,false,false);
                draft=null;LoadDevices(false);RefreshSarStatus();
            }
            else Feedback.Text = "";
            return;
        }
        JapanMode.IsChecked = settings.JapanMode;
        HongKongMode.IsChecked = !settings.JapanMode;
    }

    void ApplyMode()
    {
        bool jp = settings.JapanMode;
        JapanMode.IsChecked = jp;
        HongKongMode.IsChecked = !jp;
        ChatToggle.IsChecked = settings.ReadsChat;
        ChatToggle.IsEnabled = ChatJump.IsEnabled = ChatCard.IsEnabled = AreaButton.IsEnabled = !jp;
        ChatToggle.Content = jp ? "文字聊天（日服暂未开放）" : "文字聊天";
        ChatToggle.ToolTip = jp ? "日服不读取屏幕" : "读取聊天选区\n英语占一半或以上的私聊也可能发送给翻译服务";
        ChatFilterSlot.Visibility = jp ? Visibility.Collapsed : Visibility.Visible;
        DictationToggle.Content = DictationLabel.Text = settings.DictationLabel;
        AutomationProperties.SetName(DictationButton, settings.DictationLabel + "快捷键");
        VoiceOutputSlot.Visibility = VoiceOutputToggle.Visibility = VoiceOutputKeyLabel.Visibility = VoiceOutputKeyButton.Visibility =
            VoiceOutputCard.Visibility = GamePttLabel.Visibility = GamePttButton.Visibility = GamePttHint.Visibility = jp ? Visibility.Collapsed : Visibility.Visible;
        if(!externalAudio)RefreshSarModeVisibility();
        if (jp) GamePttHint.Text = "";
        else if (ready && (SettingsPanel.Visibility == Visibility.Visible || ModelsPanel.Visibility == Visibility.Visible)) RefreshVoiceDevices();
        TranslationCard.SetMode(jp);
        SpeechCard.SetMode(jp);
        RefreshChatArea();
        RefreshCaptionHints();
        RefreshAudioOptions();
        RenderSample();
    }

    bool JapaneseAsrUnavailable => settings.JapanMode && models.Current.Speech.Protocol == "hy";
}
