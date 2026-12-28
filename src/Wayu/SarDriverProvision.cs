using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace Wayu;

internal enum SarProvisionState { Ready, Missing, ExistingUnavailable }
internal enum SarProvisionResult { Ready, ExistingUnavailable, Cancelled, RestartRequired, InvalidPackage, Failed }

// Driver installation is a separate, optional operation. It never starts the
// audio host, prepares endpoints, changes defaults, or installs on a normal update.
internal static class SarDriverProvision
{
    internal const string MsiName = "SynchronousAudioRouter-0.14.0.433-x64.msi";
    internal const string MsiSha = "CC3A22C972927CE7C0773118D79EF2E0369B700D12607AEBC77959C552255DE6";
    internal const string UpgradeCode = "{8CAE7FD4-4469-4CC1-BA9A-76C00FBB5E05}";

    [DllImport("msi.dll", CharSet=CharSet.Unicode)]
    static extern uint MsiEnumRelatedProductsW(string upgrade, uint reserved, uint index, StringBuilder product);

    internal static SarProvisionState Classify(bool verified, bool evidence) =>
        verified ? SarProvisionState.Ready : evidence ? SarProvisionState.ExistingUnavailable : SarProvisionState.Missing;

    internal static SarProvisionState Inspect()
    {
        try { _ = SarInstallIdentity.VerifiedDriver(); return SarProvisionState.Ready; }
        catch
        {
            // A different build, partial install, pending reboot, corrupt or
            // inaccessible device is not an invitation to downgrade/overwrite it.
            try
            {
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var service = machine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\SynchronousAudioRouter");
                using var setup = machine.OpenSubKey(@"SOFTWARE\Synchronous Audio Router");
                string driver = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"drivers",SarWire.Service+".sys");
                bool evidence = service != null || setup != null || File.Exists(driver) ||
                    MsiEnumRelatedProductsW(UpgradeCode,0,0,new StringBuilder(39)) != 259;
                return Classify(false,evidence);
            }
            catch { return SarProvisionState.ExistingUnavailable; }
        }
    }

    internal static bool ShouldGuide(SarProvisionState state,bool shown,bool needsVoice) =>
        state == SarProvisionState.Missing && !shown && needsVoice;

    // Deny replacement/writes through the verified file's entire MSI execution.
    // The expected digest is an immutable production constant; fixture tests
    // call this primitive with synthetic bytes and an injected launch delegate.
    internal static FileStream OpenVerified(string root,string digest)
    {
        string folder = Path.Combine(Path.GetFullPath(root),"drivers");
        string path = Path.Combine(folder,MsiName);
        foreach(string item in new[]{Path.GetFullPath(root),folder,path})
            if((File.GetAttributes(item)&FileAttributes.ReparsePoint)!=0)throw new IOException("Unexpected SAR package link.");
        var stream = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        try
        {
            if(stream.Length<=0 || stream.Length>8*1024*1024 ||
                Convert.ToHexString(SHA256.HashData(stream))!=digest)throw new InvalidDataException("SAR package integrity.");
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    internal static ProcessStartInfo StartInfo(string path)
    {
        var info=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"msiexec.exe"))
        {UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(path)!};
        foreach(string arg in new[]{"/i",path,"/passive","/norestart"})info.ArgumentList.Add(arg);
        return info;
    }

    static async Task<int> Launch(string path)
    {
        using var p=Process.Start(StartInfo(path))??throw new IOException("MSI launch failed.");
        await p.WaitForExitAsync().ConfigureAwait(false);
        return p.ExitCode;
    }

    internal static SarProvisionResult ExitResult(int code,SarProvisionState after) => code switch
    {
        3010 or 1641 => SarProvisionResult.RestartRequired,
        1602 => SarProvisionResult.Cancelled,
        0 when after == SarProvisionState.Ready => SarProvisionResult.Ready,
        _ => SarProvisionResult.Failed
    };

    internal static Task<SarProvisionResult> InstallAsync() =>
        Task.Run(()=>InstallAsync(AppContext.BaseDirectory,MsiSha,Inspect,Launch));

    internal static async Task<SarProvisionResult> InstallAsync(string root,string sha,
        Func<SarProvisionState> inspect,Func<string,Task<int>> launch)
    {
        var before=inspect();
        if(before==SarProvisionState.Ready)return SarProvisionResult.Ready;
        if(before!=SarProvisionState.Missing)return SarProvisionResult.ExistingUnavailable;
        FileStream package;
        try{package=OpenVerified(root,sha);}
        catch{return SarProvisionResult.InvalidPackage;}
        using(package)
        {
            // Never execute for an existing/unverifiable driver, even if that
            // state changed while verifying the package or waiting for consent.
            before=inspect();
            if(before==SarProvisionState.Ready)return SarProvisionResult.Ready;
            if(before!=SarProvisionState.Missing)return SarProvisionResult.ExistingUnavailable;
            try
            {
                int result=await launch(package.Name).ConfigureAwait(false);
                return ExitResult(result,result==0?inspect():SarProvisionState.ExistingUnavailable);
            }
            catch{return SarProvisionResult.Failed;}
        }
    }
}
