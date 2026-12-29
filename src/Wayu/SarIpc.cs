using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Security.Cryptography;

namespace Wayu;

// Same-user, same-session audio-only protocol. No credentials, text or logs.
// The native clock never performs pipe or disk IO.
internal sealed record SarHostIntent(AudioRouting Route,bool Japan,bool EnableTx,string MicId,
    int GameKey,bool Background)
{
    internal bool Valid=>Route is {Valid:true} && MicId!=null &&
        (!EnableTx||!Japan&&Route.Send(false)) &&
        (MicId.Length==0||EnableTx&&SarWire.ValidDeviceId(MicId)) &&
        (GameKey==0||EnableTx&&TalkKey.ValidPtt(GameKey));
}
internal sealed record SarHostStatus(bool Healthy, bool CanReceive,bool CanSend,
    bool RxActive,bool RxAudible,bool TxAudible,bool TxFlowReady,bool RxMuted,
    bool ListenMuted,bool TxMuted,bool MicFaulted,AudioRouting? Route,string? Rx,string? Tx,
    long RxFrames,long Skipped,long MonitorDrops,int MonitorUnderflows,long SpeechDrops,
    bool Background,bool Faulted=false,int RxPeak=0,int ListenPeak=0,int SpeechPeak=0,long Generation=0,long MicFrames=0,long MicReports=0,int MicPeak=0,long MicLastMs=0,long MicErrors=0,
    bool RxDefaultConflict=false,bool TxDefaultConflict=false,int MonitorError=0,bool MonitorCompat=false);
internal sealed record SarRequest(string Op)
{
    public int Protocol {get;init;}=SarIpc.Protocol;
    public SarHostIntent? Intent {get;init;}
    public bool Rebuild {get;init;}
    public byte[]? Pcm {get;init;}
    public bool RequireActive {get;init;}
    public int Key {get;init;}
    public int OtherKey {get;init;}
    public bool Force {get;init;}
    public long Ticket {get;init;}
}
internal sealed record SarReply(bool Ok)
{
    public int Protocol {get;init;}=SarIpc.Protocol;
    public string? Error {get;init;}
    public SarHostStatus? Status {get;init;}
    public byte[]? Pcm {get;init;}
    public bool Gap {get;init;}
    public long Position {get;init;}
    public long Ticket {get;init;}
    public bool First {get;init;}
    public bool Done {get;init;}
    public bool Failed {get;init;}
}
internal static class SarIpc
{
    internal const int Protocol=1, MaxFrame=2_100_000, MaxPcm=1_440_000;
    internal const string HostExe="Wayu.AudioHost.exe";
    internal static readonly string[] HostFiles=[HostExe,"Wayu.AudioHost.dll","Wayu.AudioHost.deps.json",
        "Wayu.AudioHost.runtimeconfig.json","NAudio.Core.dll","NAudio.Wasapi.dll","System.Numerics.Tensors.dll"];
    internal static string Root=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Wayu","audio-host");
    internal static string Sid=>WindowsIdentity.GetCurrent().User?.Value??throw new UnauthorizedAccessException();
    internal static string Scope(string? fixture=null)=>"Wayu.Audio."+Sid+"."+Process.GetCurrentProcess().SessionId+(fixture==null?"":".test."+fixture);
    internal static string PipeName(string? fixture=null)=>Scope(fixture)+".v"+Protocol;
    internal static string MutexName(string? fixture=null)=>@"Local\"+Scope(fixture);
    internal static bool FixtureName(string? id)=>id is {Length:32}&&id.All(char.IsAsciiHexDigit);
    internal static NamedPipeServerStream Server(string name)
    {
        var security=new PipeSecurity();
        // Explicit user DACL accommodates the existing elevated UI and ordinary
        // login-started host. No broad Everyone or service SID permissions.
        var owner=new SecurityIdentifier(Sid);security.SetOwner(owner);
        security.SetAccessRuleProtection(true,false);
        security.AddAccessRule(new PipeAccessRule(owner,PipeAccessRights.FullControl,AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
            PipeAccessRights.FullControl,AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.FirstPipeInstance,4096,4096,security);
    }
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle h,out uint pid);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle h,out uint pid);
    internal static bool PeerSession(PipeStream pipe,bool server,out int pid)
    {
        pid=0;
        if(!(server?GetNamedPipeClientProcessId(pipe.SafePipeHandle,out uint n):GetNamedPipeServerProcessId(pipe.SafePipeHandle,out n))||n==0)return false;
        try{using var p=Process.GetProcessById((int)n);pid=p.Id;return p.SessionId==Process.GetCurrentProcess().SessionId;}
        catch{return false;}
    }
    internal static NamedPipeClientStream Client(string name)=>new(".",name,PipeDirection.InOut,PipeOptions.Asynchronous,
        TokenImpersonationLevel.Identification);
    internal static async Task Write<T>(PipeStream pipe,T message,CancellationToken ct)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(message);
        if(bytes.Length is <2 or >MaxFrame)throw new InvalidDataException("Audio IPC size");
        byte[] prefix=new byte[4];BinaryPrimitives.WriteInt32LittleEndian(prefix,bytes.Length);
        await pipe.WriteAsync(prefix,ct).ConfigureAwait(false);
        await pipe.WriteAsync(bytes,ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);
    }
    internal static async Task<T> Read<T>(PipeStream pipe,CancellationToken ct)
    {
        byte[] prefix=new byte[4];await pipe.ReadExactlyAsync(prefix,ct).ConfigureAwait(false);
        int n=BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if(n is <2 or >MaxFrame)throw new InvalidDataException("Audio IPC frame");
        byte[] bytes=new byte[n];await pipe.ReadExactlyAsync(bytes,ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes)??throw new InvalidDataException("Audio IPC value");
    }
    internal static string RuntimeDirectory(string root,string source)
    {
        string hash;
        using(var h=IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            foreach(string name in HostFiles)
            {
                string path=Path.Combine(source,name);
                if(!File.Exists(path)||File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Incomplete audio host package.");
                using var f=File.OpenRead(path);h.AppendData(SHA256.HashData(f));
            }
            hash=Convert.ToHexString(h.GetHashAndReset());
        }
        string dest=Path.Combine(root,"bin-"+hash);
        Directory.CreateDirectory(root);
        if(File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))throw new IOException("Audio host profile link.");
        Directory.CreateDirectory(dest);
        if(File.GetAttributes(dest).HasFlag(FileAttributes.ReparsePoint))throw new IOException("Audio host runtime link.");
        foreach(string name in HostFiles)
        {
            string src=Path.Combine(source,name),target=Path.Combine(dest,name);
            if(!File.Exists(target))File.Copy(src,target,false);
            if(File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))throw new IOException("Audio host runtime file link.");
            using var a=File.OpenRead(src);using var b=File.OpenRead(target);
            if(!SHA256.HashData(a).SequenceEqual(SHA256.HashData(b)))throw new IOException("Audio host runtime mismatch.");
        }
        return dest;
    }
    internal static SarHostIntent? ReadIntent(string root)
    {
        try{
            string p=Path.Combine(root,"intent.json");
            var f=new FileInfo(p);
            if(!f.Exists||f.Length is <2 or >16384||f.Attributes.HasFlag(FileAttributes.ReparsePoint))return null;
            var saved=JsonSerializer.Deserialize<SarHostIntent>(File.ReadAllBytes(p));
            return saved is {Valid:true,Background:true}?saved:null;
        }catch{return null;}
    }
    internal static void SaveIntent(string root,SarHostIntent? intent)
    {
        string p=Path.Combine(root,"intent.json");
        if(intent is not {Valid:true,Background:true}){if(File.Exists(p))File.Delete(p);return;}
        Directory.CreateDirectory(root);
        if(File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))throw new IOException("Audio host profile link.");
        string temp=Path.Combine(root,"intent-"+Guid.NewGuid().ToString("N")+".tmp");
        try{
            using(var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {JsonSerializer.Serialize(f,intent);f.Flush(true);}
            File.Move(temp,p,true);
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
}

internal sealed class SarRpcConnection(NamedPipeClientStream pipe) : IDisposable
{
    readonly SemaphoreSlim serial=new(1,1);
    readonly CancellationTokenSource lost=new();
    internal CancellationToken Token=>lost.Token;
    internal bool Connected=>!lost.IsCancellationRequested&&pipe.IsConnected;
    internal async Task<SarReply> Call(SarRequest request,CancellationToken ct=default,int timeoutMs=3500)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct,lost.Token);
        deadline.CancelAfter(timeoutMs);
        bool entered=false;
        try{
            await serial.WaitAsync(deadline.Token).ConfigureAwait(false);entered=true;
            await SarIpc.Write(pipe,request,deadline.Token).ConfigureAwait(false);
            var reply=await SarIpc.Read<SarReply>(pipe,deadline.Token).ConfigureAwait(false);
            if(reply.Protocol!=SarIpc.Protocol)throw new InvalidDataException("Audio host protocol");
            return reply;
        }catch{if(entered)Dispose();throw;}
        finally{if(entered)serial.Release();}
    }
    public void Dispose(){if(!lost.IsCancellationRequested){lost.Cancel();pipe.Dispose();}}
}