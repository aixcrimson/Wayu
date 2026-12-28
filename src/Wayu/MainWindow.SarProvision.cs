using System.Windows;

namespace Wayu;

public partial class MainWindow
{
    SarProvisionState? driverState;
    bool driverInstalling;

    async void GuideSarAfterFirstRender(object? sender,EventArgs e)
    {
        ContentRendered-=GuideSarAfterFirstRender;
        if(externalAudio||syntheticSar||closing)return;
        var state=await InspectSarDriverAsync();
        if(closing||running!=null||routeChanging)return;
        var selection=Applied(settings);
        if(!SarDriverProvision.ShouldGuide(state,settings.SarInstallGuideSeen,
            settings.TeamVoiceEnabled||!settings.JapanMode&&(selection.WantsTx||settings.CanVoiceOutput&&selection.WantsGame)))return;
        // Offer once. Declining does not disable features or force the user
        // to acknowledge it every time; the inline install action remains.
        if(TrySave(settings with{SarInstallGuideSeen=true}))settings.SarInstallGuideSeen=true;
        await OfferSarInstallationAsync(state);
    }

    async Task<SarProvisionState> InspectSarDriverAsync()
    {
        if(syntheticSar||externalAudio)return SarProvisionState.Ready;
        var state=await Task.Run(SarDriverProvision.Inspect);
        driverState=state;
        if(!closing)RefreshSarStatus();
        return state;
    }

    void RefreshDriverButton()
    {
        if(externalAudio||syntheticSar)return;
        InstallSarButton.Visibility=driverState==SarProvisionState.Missing?Visibility.Visible:Visibility.Collapsed;
        InstallSarButton.IsEnabled=!driverInstalling&&running==null&&!routeChanging;
    }

    async void InstallSarClick(object sender,RoutedEventArgs e)
    {
        if(driverInstalling||routeChanging||running!=null||closing)return;
        await OfferSarInstallationAsync(await InspectSarDriverAsync());
    }

    async Task<bool> OfferSarInstallationAsync(SarProvisionState state)
    {
        if(state==SarProvisionState.Ready)return true;
        if(state!=SarProvisionState.Missing)
        {Feedback.Text="检测到 SAR，但设备未就绪。请重启或查看接线教程；其他功能可正常使用。";return false;}
        if(closing||driverInstalling||routeChanging||running!=null)return false;
        if(MessageBox.Show(this,
            "队友字幕和游戏内英文播报需要 SAR 虚拟声卡。安装包已包含官方驱动，无需联网。只看文字、按键复制或耳机试听可跳过。\n\n请在对局外安装，可能需要重启电脑。是否现在安装？",
            "安装 SAR 虚拟声卡",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)
        {Feedback.Text="已跳过 SAR。可在「翻译设置 → 语音设备」随时安装。";return false;}
        driverInstalling=true;
        WorkspaceHeader.IsEnabled=WorkspaceBody.IsEnabled=false;
        StartButton.IsEnabled=false;
        Feedback.Text="正在校验并安装 SAR…";
        try
        {
            if(AudioHostStartup.Running())
            {Feedback.Text="有音频服务正在运行，请在对局外停用虚拟设备后重试。";return false;}
            var result=await SarDriverProvision.InstallAsync();
            if(closing)return false;
            await InspectSarDriverAsync();
            Feedback.Text=result switch
            {
                SarProvisionResult.Ready=>"SAR 安装完成。请选好设备后点「一键配置」。",
                SarProvisionResult.RestartRequired=>"SAR 需要重启电脑后生效。其他功能仍可使用。",
                SarProvisionResult.Cancelled=>"已取消 SAR 安装，其他功能不受影响。",
                SarProvisionResult.InvalidPackage=>"随包 SAR 文件缺失或校验失败，请下载完整安装包。",
                SarProvisionResult.ExistingUnavailable=>"检测到已有 SAR，未重复安装。请重启或查看接线教程。",
                _=>"SAR 安装未完成，可稍后重试；其他功能不受影响。"
            };
            if(result==SarProvisionResult.Ready)
            {LoadDevices(false);RefreshVoiceDevices();RefreshCaptionHints();SelectPage(NavSettings);ScrollToCard(AudioCard);}
            return result==SarProvisionResult.Ready;
        }
        finally
        {
            driverInstalling=false;
            if(!closing&&running==null)WorkspaceHeader.IsEnabled=WorkspaceBody.IsEnabled=StartButton.IsEnabled=true;
            if(!closing)RefreshDriverButton();
        }
    }
}
