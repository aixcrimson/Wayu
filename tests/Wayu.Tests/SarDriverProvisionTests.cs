using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Wayu.Tests;

public sealed class SarDriverProvisionTests : IDisposable
{
    readonly string root=Path.Combine(Path.GetTempPath(),"wayu-driver-fixture-"+Guid.NewGuid().ToString("N"));
    readonly string sha;
    string Package => Path.Combine(root,"drivers",SarDriverProvision.MsiName);
    public SarDriverProvisionTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Package)!);
        File.WriteAllBytes(Package,[1,2,3,4,5]);
        sha=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Package)));
    }
    public void Dispose(){File.Delete(Package);Directory.Delete(Path.GetDirectoryName(Package)!);Directory.Delete(root);}

    [Theory]
    [InlineData(true,true,0)]
    [InlineData(true,false,0)]
    [InlineData(false,true,2)]
    [InlineData(false,false,1)]
    public void ClassifiesOnlyVerifiedDriver(bool verified,bool evidence,int state) =>
        Assert.Equal((SarProvisionState)state,SarDriverProvision.Classify(verified,evidence));

    [Fact]
    public void GuideOnlyOnceForMissingVirtualFeatureAndPersistNoPermission()
    {
        var old=Options.Decode("""{"CableVoiceEnabled":true,"TeamInput":"legacy","Microphone":"mic","DictationEnabled":true,"TeamListenOutput":"head","TextEnabled":true}""");
        Assert.False(old.SarInstallGuideSeen);
        Assert.True(SarDriverProvision.ShouldGuide(SarProvisionState.Missing,old.SarInstallGuideSeen,old.TeamVoiceEnabled));
        Assert.False(SarDriverProvision.ShouldGuide(SarProvisionState.Ready,false,true));
        Assert.False(SarDriverProvision.ShouldGuide(SarProvisionState.ExistingUnavailable,false,true));
        Assert.False(SarDriverProvision.ShouldGuide(SarProvisionState.Missing,false,false));
        var after=Options.Decode(JsonSerializer.Serialize(old with{SarInstallGuideSeen=true}));
        Assert.True(after.SarInstallGuideSeen);
        Assert.False(SarDriverProvision.ShouldGuide(SarProvisionState.Missing,after.SarInstallGuideSeen,true));
        Assert.Equal("mic",after.Microphone);Assert.Equal("legacy",after.TeamInput);
        Assert.True(after.TextEnabled&&after.DictationEnabled&&after.TeamVoiceEnabled);
        Assert.Null(after.AudioRouting);Assert.Null(after.AudioHostBackground);Assert.False(after.AudioHostLogin);
        var a=AudioSelections.Resolve(after,["head"]) with{GameOutput=new(GameDeviceKind.SarRx),LocalOutput="head"};
        var pending=a.Apply(after,after.AudioRouting);
        Assert.Null(pending.AudioRouting);Assert.True(AudioSelections.Resolve(pending,["head"]).WantsRx);
        Assert.Equal((false,true),a.EnabledInputs(pending,false,true));
    }

    [Fact]
    public async Task ExistingOrInvalidPackageCannotLaunchInstaller()
    {
        int calls=0;
        Task<int> Launch(string _){calls++;return Task.FromResult(0);}
        async Task Check(SarProvisionState state,SarProvisionResult expected) =>
            Assert.Equal(expected,await SarDriverProvision.InstallAsync(root,sha,()=>state,Launch));
        await Check(SarProvisionState.Ready,SarProvisionResult.Ready);
        await Check(SarProvisionState.ExistingUnavailable,SarProvisionResult.ExistingUnavailable);
        File.AppendAllText(Package,"tamper");
        await Check(SarProvisionState.Missing,SarProvisionResult.InvalidPackage);
        File.Delete(Package);
        await Check(SarProvisionState.Missing,SarProvisionResult.InvalidPackage);
        Assert.Equal(0,calls);
    }

    [Theory]
    [InlineData(0,true,0)]
    [InlineData(0,false,5)]
    [InlineData(3010,false,3)]
    [InlineData(1641,false,3)]
    [InlineData(1602,false,2)]
    [InlineData(1603,false,5)]
    public async Task ResultAndVerifiedFileLock(int exitCode,bool becomesReady,int expected)
    {
        bool launched=false;
        SarProvisionState Inspect()=>launched&&becomesReady?SarProvisionState.Ready:SarProvisionState.Missing;
        Task<int> Launch(string path)
        {
            Assert.Equal(Package,path);
            Assert.Throws<IOException>(()=>File.Open(path,FileMode.Open,FileAccess.Write,FileShare.None));
            var info=SarDriverProvision.StartInfo(path);
            Assert.False(info.UseShellExecute);
            Assert.Equal(new[]{"/i",path,"/passive","/norestart"},info.ArgumentList);
            Assert.EndsWith("msiexec.exe",info.FileName,StringComparison.OrdinalIgnoreCase);
            launched=true;
            return Task.FromResult(exitCode);
        }
        Assert.Equal((SarProvisionResult)expected,await SarDriverProvision.InstallAsync(root,sha,Inspect,Launch));
        Assert.True(launched);
    }

    [Fact]
    public async Task DriverAppearingDuringVerificationSkipsInstallation()
    {
        int inspected=0;
        var result=await SarDriverProvision.InstallAsync(root,sha,
            ()=>++inspected==1?SarProvisionState.Missing:SarProvisionState.ExistingUnavailable,
            _=>throw new InvalidOperationException("must not launch"));
        Assert.Equal(SarProvisionResult.ExistingUnavailable,result);
        Assert.Equal(2,inspected);
    }
}
