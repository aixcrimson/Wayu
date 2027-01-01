using System.Runtime.InteropServices;
using System.Diagnostics;
using System.IO;
using System.Xml.Linq;

namespace Wayu;

internal static class AudioHostStartup
{
    internal static string TaskName=>"WayuAudioHost-"+SarIpc.Sid;
    // A limited interactive-token task; never elevate an executable from a
    // user-writable directory without consent. The user opts in from settings.
    internal static string TaskXml(string executable,string sid)
    {
        XNamespace x="http://schemas.microsoft.com/windows/2004/02/mit/task";
        return new XDocument(new XElement(x+"Task",new XAttribute("version","1.3"),
            new XElement(x+"Triggers",new XElement(x+"LogonTrigger",new XElement(x+"Enabled","true"),new XElement(x+"UserId",sid))),
            new XElement(x+"Principals",new XElement(x+"Principal",new XAttribute("id","User"),
                new XElement(x+"UserId",sid),new XElement(x+"LogonType","InteractiveToken"),new XElement(x+"RunLevel","LeastPrivilege"))),
            new XElement(x+"Settings",new XElement(x+"MultipleInstancesPolicy","IgnoreNew"),
                new XElement(x+"DisallowStartIfOnBatteries","false"),new XElement(x+"StopIfGoingOnBatteries","false"),
                new XElement(x+"AllowHardTerminate","true"),new XElement(x+"StartWhenAvailable","true"),
                new XElement(x+"ExecutionTimeLimit","PT0S"),new XElement(x+"Enabled","true"),
                new XElement(x+"RestartOnFailure",new XElement(x+"Interval","PT1M"),new XElement(x+"Count",3))),
            new XElement(x+"Actions",new XAttribute("Context","User"),new XElement(x+"Exec",
                new XElement(x+"Command",executable),new XElement(x+"Arguments","--serve"),
                new XElement(x+"WorkingDirectory",Path.GetDirectoryName(executable)))))).ToString();
    }
    static async Task<int> Scheduler(params string[] args)
    {
        var si=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"schtasks.exe"))
        {UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden};
        foreach(var a in args)si.ArgumentList.Add(a);
        using var p=Process.Start(si)??throw new IOException("Task Scheduler unavailable.");
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
        return p.ExitCode;
    }
    static string? QueryXml()
    {
        object? service=null,folder=null,task=null;
        try
        {
            service=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            dynamic api=service;api.Connect();folder=api.GetFolder("\\");
            try{task=((dynamic)folder).GetTask(TaskName);}
            catch(Exception ex)when(ex.HResult==unchecked((int)0x80070002)){return null;}
            return (string)((dynamic)task).Xml;
        }
        finally
        {
            foreach(var value in new[]{task,folder,service})
                if(value!=null&&Marshal.IsComObject(value))Marshal.FinalReleaseComObject(value);
        }
    }
    internal static async Task<bool> Enabled()=>await Task.Run(QueryXml)!=null;
    internal static async Task<bool> RefreshAuthorizedTarget(string executable)
    {
        string? xml=await Task.Run(QueryXml);
        if(xml==null)return false;
        var d=XDocument.Parse(xml);XNamespace x="http://schemas.microsoft.com/windows/2004/02/mit/task";
        var command=d.Descendants(x+"Command").SingleOrDefault()?.Value;
        var principal=d.Descendants(x+"Principal").SingleOrDefault();
        if(command==null||principal?.Element(x+"RunLevel")?.Value!="LeastPrivilege"||
            !string.Equals(principal.Element(x+"UserId")?.Value,SarIpc.Sid,StringComparison.OrdinalIgnoreCase)||
            !Path.GetFullPath(command).StartsWith(Path.GetFullPath(SarIpc.Root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||
            Path.GetFileName(command)!=SarIpc.HostExe)return false;
        return string.Equals(command,executable,StringComparison.OrdinalIgnoreCase)||await Set(true,executable);
    }
    internal static async Task<bool> Set(bool enabled,string executable)
    {
        if(!enabled)return !await Enabled()||await Scheduler("/Delete","/TN",TaskName,"/F")==0&&!await Enabled();
        if(!File.Exists(executable)||Path.GetFileName(executable)!=SarIpc.HostExe||
            !Path.GetFullPath(executable).StartsWith(Path.GetFullPath(SarIpc.Root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            return false;
        string tmp=Path.Combine(SarIpc.Root,"task-"+Guid.NewGuid().ToString("N")+".xml");
        try
        {
            File.WriteAllText(tmp,TaskXml(executable,SarIpc.Sid),new System.Text.UnicodeEncoding(false,true));
            return await Scheduler("/Create","/TN",TaskName,"/XML",tmp,"/F")==0&&await Enabled();
        }
        finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
    internal static bool Running()
    {
        try{using var m=Mutex.OpenExisting(SarIpc.MutexName());return true;}
        catch(WaitHandleCannotBeOpenedException){return false;}
        catch(UnauthorizedAccessException){return true;}
    }
    internal static async Task<bool> StopAndRemove()
    {
        // Uninstall/explicit disable only. The driver may be shared; never remove it.
        if(!await Set(false,""))return false;
        if(Running())
        {
            using var pipe=SarIpc.Client(SarIpc.PipeName());
            try{
                await pipe.ConnectAsync(2000);
                if(!SarIpc.PeerSession(pipe,false,out _))return false;
                using var rpc=new SarRpcConnection(pipe);
                if(!(await rpc.Call(new("stop"),timeoutMs:8000)).Ok)return false;
            }catch{return false;}
            for(int i=0;i<40&&Running();i++)await Task.Delay(100);
            if(Running())return false;
        }
        return RemoveRuntimeFiles(SarIpc.Root);
    }
    // Called only after Task Scheduler and the owned process have stopped.
    // Unknown files and reparse points are never recursively removed.
    internal static bool RemoveRuntimeFiles(string root)
    {
        if(!Directory.Exists(root))return true;
        if(File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))return false;
        SarIpc.SaveIntent(root,null);
        foreach(string dir in Directory.EnumerateDirectories(root,"bin-*",SearchOption.TopDirectoryOnly))
        {
            string name=Path.GetFileName(dir);
            if(name.Length!=68||!name.AsSpan(4).ToString().All(char.IsAsciiHexDigit)||
                File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))continue;
            foreach(string file in SarIpc.HostFiles)
            {
                string p=Path.Combine(dir,file);
                if(File.Exists(p)&&!File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))File.Delete(p);
            }
            if(!Directory.EnumerateFileSystemEntries(dir).Any())Directory.Delete(dir);
        }
        if(!Directory.EnumerateFileSystemEntries(root).Any())Directory.Delete(root);
        return true;
    }
}