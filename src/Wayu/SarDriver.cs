// SAR 0.14.0.433 managed control boundary. No model, game or microphone dependencies.
// Source contract: upstream v0.14.0 driver/docs/behavior.md, pinned 0.14.0.433.
using System.Buffers.Binary;
using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
namespace Wayu;

internal static class SarWire
{
    internal const int Cell=65536, AudioArea=Cell*4, Total=AudioArea+Cell, Period=480, Frames=240, Rate=48000;
    internal const uint SetLayout=0x22C007, Create=0x22C00B, Wait=0x22C00C;
    internal static readonly Guid ControlClass=new("C16E8D6C-C4CC-4C76-B11C-79B8414EA968");
    internal const string HardwareId=@"SW\{0BCFFA5C-E754-48CF-A783-A64C0DC0BB2C}";
    internal const string Service="SynchronousAudioRouter", DriverSha="68CA9444FA0094180F36B19338D3878E12C82AD87125FAC83EEE6476BEC7C971",InfSha="78173057586044E033D022FAF2D539B7C92D94CB57F3CED7CE386A20C167C454";
    internal const string RxId="WayuRx",TxId="WayuTx";
    internal const float MinVolume=.01f;
    internal static bool ValidDeviceId(string? id)=>id is {Length:>0 and <=1024} &&
        id==id.Trim()&&!id.Any(char.IsControl);
    internal static byte[] Layout(){byte[] b=new byte[20];int[] a=[AudioArea,Period,Rate,2,2];for(int i=0;i<a.Length;i++)BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(i*4),a[i]);return b;}
    internal static byte[] Endpoint(int index,string name)
    {
        if(index is <0 or >1||string.IsNullOrWhiteSpace(name)||name.Length>63||name.Any(char.IsControl)||name!=name.Trim())
            throw new InvalidDataException("Invalid endpoint request.");
        byte[] b=new byte[268];BinaryPrimitives.WriteInt32LittleEndian(b,2-index);BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4),index);BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8),2);
        Encoding.Unicode.GetBytes(index==0?RxId:TxId,b.AsSpan(12,126));Encoding.Unicode.GetBytes(name,b.AsSpan(140,126));return b;
    }
    internal readonly record struct Reg(uint Gen,int Pos,int Offset,int Length,int Notify,int Channels)
    {
        internal bool Running=>(Gen&1)!=0;
        internal int Bytes=>Period*Channels;
        internal bool Shape => Channels is 1 or 2&&Notify is >=0 and <=2&&Offset>=0&&Offset<AudioArea&&Offset%Cell==0&&Length>=2*Bytes&&Length<=AudioArea-Offset&&Length%(2*Channels)==0&&Pos>=0&&Pos<Length&&Pos%(2*Channels)==0;
        internal bool Valid=>Running&&Shape;
        internal bool Disjoint(Reg o)=>Offset+Length<=o.Offset||o.Offset+o.Length<=Offset;
        internal int Advance=>(Pos+Bytes)%Length;
        internal bool Wake=>Notify>0&&(Pos+Bytes>=Length||(Notify==2&&Pos<Length/2&&Pos+Bytes>=Length/2));
    }
}

internal static class SarNative
{
    const string K="kernel32.dll", C="cfgmgr32.dll", S="setupapi.dll";
    internal const uint Pending=997, Cancelled=995, Timeout=258, Present=2, NoMoreItems=259;
    [StructLayout(LayoutKind.Sequential)] internal struct DevInfo{internal uint Size;internal Guid ClassGuid;internal uint DevInst;internal nuint Reserved;}
    [StructLayout(LayoutKind.Sequential)] internal struct DevProperty { internal Guid Format; internal uint Pid; }
    [DllImport(S,SetLastError=true,CharSet=CharSet.Unicode)][return:MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetupDiGetDevicePropertyW(nint set,ref DevInfo dev,in DevProperty key,out uint type,[Out] byte[] value,uint size,out uint needed,uint flags);
    [StructLayout(LayoutKind.Sequential)] internal struct Overlap{internal nuint Internal,High;internal uint Offset,OffsetHigh;internal nint Event;}
    [StructLayout(LayoutKind.Sequential)] internal struct MemInfo{internal nint Base,AllocationBase;internal uint AllocationProtect;internal ushort Partition,Padding;internal nuint Size;internal uint State,Protect,Type,Reserved;}
    [DllImport(S,SetLastError=true,CharSet=CharSet.Unicode)] internal static extern nint SetupDiGetClassDevsW(in Guid ClassGuid,string? Enumerator,nint Parent,uint Flags);
    [DllImport(S,SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]internal static extern bool SetupDiEnumDeviceInfo(nint set,uint index,ref DevInfo info);
    [DllImport(S,SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]internal static extern bool SetupDiDestroyDeviceInfoList(nint set);
    [DllImport(S,SetLastError=true,CharSet=CharSet.Unicode)][return:MarshalAs(UnmanagedType.Bool)]internal static extern bool SetupDiGetDeviceRegistryPropertyW(nint set,ref DevInfo info,uint property,out uint type,[Out] byte[] value,uint size,out uint required);
    [DllImport(S,SetLastError=true,CharSet=CharSet.Unicode)][return:MarshalAs(UnmanagedType.Bool)]internal static extern bool SetupDiGetDeviceInstanceIdW(nint set,ref DevInfo info,[Out] char[] id,uint length,out uint required);
    [DllImport(C,CharSet=CharSet.Unicode)]internal static extern uint CM_Get_Device_Interface_List_SizeW(out uint size,in Guid type,string? id,uint flags);
    [DllImport(C,CharSet=CharSet.Unicode)]internal static extern uint CM_Get_Device_Interface_ListW(in Guid type,string? id,[Out] char[] chars,uint size,uint flags);
    [DllImport(K,SetLastError=true,CharSet=CharSet.Unicode)]internal static extern SafeFileHandle CreateFileW(string path,uint desired,uint share,nint sec,uint disposition,uint flags,nint template);
    [DllImport(K,SetLastError=true,CharSet=CharSet.Unicode)]internal static extern nint CreateEventW(nint attr,[MarshalAs(UnmanagedType.Bool)]bool manual,[MarshalAs(UnmanagedType.Bool)]bool initial,string? name);
    [DllImport(K,SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]internal static extern bool CloseHandle(nint h);
    [DllImport(K,SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]internal static extern bool ResetEvent(nint h);
    [DllImport(K,SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]internal static extern bool SetEvent(nint h);
    [DllImport(K,SetLastError=true)]internal static extern uint WaitForSingleObject(nint h,uint ms);
    [DllImport(K,SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]internal static extern bool DeviceIoControl(SafeFileHandle h,uint code,nint input,uint inputLen,nint output,uint outputLen,out uint bytes,nint overlap);
    [DllImport(K,SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]internal static extern bool GetOverlappedResult(SafeFileHandle h,nint overlap,out uint bytes,[MarshalAs(UnmanagedType.Bool)]bool wait);
    [DllImport(K,SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]internal static extern bool CancelIoEx(SafeFileHandle h,nint overlap);
    [DllImport(K,SetLastError=true)]internal static extern nuint VirtualQuery(nint address,out MemInfo result,nuint size);
    [DllImport(K,SetLastError=true,CharSet=CharSet.Unicode)]internal static extern nint CreateWaitableTimerExW(nint attrs,string? name,uint flags,uint access);
    [DllImport(K,SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]internal static extern bool SetWaitableTimer(nint timer,in long due,int period,nint callback,nint arg,[MarshalAs(UnmanagedType.Bool)]bool resume);
    internal static void Check(bool ok,string operation){if(!ok)throw new IOException(operation+" failed ("+Marshal.GetLastWin32Error()+").");}
}
internal static class SarInstallIdentity
{
    static readonly Guid Media=new("4D36E96C-E325-11CE-BFC1-08002BE10318");
    static string[] Values(nint set,ref SarNative.DevInfo dev,uint key)
    {
        byte[] b=new byte[8192];if(!SarNative.SetupDiGetDeviceRegistryPropertyW(set,ref dev,key,out var type,b,(uint)b.Length,out var n)||n>b.Length||n%2!=0)return [];
        return Encoding.Unicode.GetString(b,0,(int)n).Split('\0',StringSplitOptions.RemoveEmptyEntries);
    }
    static string DriverProperty(nint set,ref SarNative.DevInfo dev,uint pid)
    {
        var key=new SarNative.DevProperty{Format=new("A8B865DD-2E3D-4094-AD97-E593A70C75D6"),Pid=pid};
        byte[] b=new byte[2048];
        if(!SarNative.SetupDiGetDevicePropertyW(set,ref dev,key,out var type,b,(uint)b.Length,out var n,0)||
            type!=18||n<2||n>b.Length||n%2!=0)throw new InvalidDataException("SAR driver property unavailable.");
        return Encoding.Unicode.GetString(b,0,(int)n).TrimEnd('\0');
    }
    internal static string VerifiedInterface()=>VerifiedDriver().Interface;
    internal static (string Interface,string Instance) VerifiedDriver()
    {
        if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,19041)||!Environment.Is64BitProcess)throw new PlatformNotSupportedException();
        string path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"drivers",SarWire.Service+".sys");
        using(var f=File.OpenRead(path))if(!Convert.ToHexString(SHA256.HashData(f)).Equals(SarWire.DriverSha,StringComparison.Ordinal))throw new InvalidDataException("SAR driver signature-bound digest differs.");
        // Inventory by exact installed media devnode and hardware ID/service, then verify global and per-instance interface lists agree.
        nint set=SarNative.SetupDiGetClassDevsW(Media,null,0,SarNative.Present);
        SarNative.Check(set!=-1,"Enumerate MEDIA devices");
        string? id=null;
        try{
            for(uint i=0;;i++){
                var dev=new SarNative.DevInfo{Size=(uint)Marshal.SizeOf<SarNative.DevInfo>()};
                if(!SarNative.SetupDiEnumDeviceInfo(set,i,ref dev)){if(Marshal.GetLastWin32Error()==SarNative.NoMoreItems)break;SarNative.Check(false,"Enumerate MEDIA device");}
                if(!Values(set,ref dev,1).Contains(SarWire.HardwareId,StringComparer.OrdinalIgnoreCase))continue;
                if(id!=null||!Values(set,ref dev,4).SequenceEqual([SarWire.Service],StringComparer.OrdinalIgnoreCase))throw new InvalidDataException("Ambiguous or different SAR devnode.");
                char[] chars=new char[1024];SarNative.Check(SarNative.SetupDiGetDeviceInstanceIdW(set,ref dev,chars,(uint)chars.Length,out var n),"SAR instance id");
                if(n is <2 or >1024||chars[(int)n-1]!='\0')throw new InvalidDataException("SAR instance id length.");
                id=new string(chars,0,(int)n-1);
                if(DriverProperty(set,ref dev,3)!="0.14.0.433")throw new InvalidDataException("SAR driver version mismatch.");
                string inf=DriverProperty(set,ref dev,5);
                if(!inf.StartsWith("oem",StringComparison.OrdinalIgnoreCase)||!inf.EndsWith(".inf",StringComparison.OrdinalIgnoreCase)||
                    !inf.AsSpan(3,inf.Length-7).ToString().All(char.IsAsciiDigit))throw new InvalidDataException("SAR package name mismatch.");
                string infPath=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"INF",inf);
                using var published=File.OpenRead(infPath);
                if(Convert.ToHexString(SHA256.HashData(published))!=SarWire.InfSha)throw new InvalidDataException("SAR published INF mismatch.");
            }
        }finally{SarNative.SetupDiDestroyDeviceInfoList(set);}
        if(id==null)throw new IOException("SAR is not installed.");
        string[] List(string? target){
            var code=SarNative.CM_Get_Device_Interface_List_SizeW(out var n,SarWire.ControlClass,target,0);
            if(code!=0||n<2||n>32768)throw new InvalidDataException("SAR control interface list size.");
            char[] ch=new char[(int)n];code=SarNative.CM_Get_Device_Interface_ListW(SarWire.ControlClass,target,ch,n,0);
            if(code!=0||ch[^1]!='\0')throw new InvalidDataException("SAR control interface list.");
            return new string(ch).Split('\0',StringSplitOptions.RemoveEmptyEntries);
        }
        var all=List(null);var local=List(id);if(all.Length!=1||local.Length!=1||!string.Equals(all[0],local[0],StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("SAR control interface identity ambiguous.");
        return (local[0],id);
    }
}

internal sealed unsafe class SarIo : IDisposable
{
    readonly SafeFileHandle driver;
    readonly nint ov,eventHandle,input,output;readonly int inSize,outSize;
    bool pending;bool disposed;
    internal SarIo(SafeFileHandle driver,int inSize,int outSize)
    {
        this.driver=driver;this.inSize=inSize;this.outSize=outSize;
        ov=(nint)NativeMemory.AllocZeroed((nuint)sizeof(SarNative.Overlap));
        input=inSize==0?0:(nint)NativeMemory.Alloc((nuint)inSize);
        output=outSize==0?0:(nint)NativeMemory.Alloc((nuint)outSize);
        eventHandle=SarNative.CreateEventW(0,true,false,null);
        if(eventHandle==0){NativeMemory.Free((void*)ov);NativeMemory.Free((void*)input);NativeMemory.Free((void*)output);throw new IOException("SAR I/O event.");}
    }
    internal ReadOnlySpan<byte> Result(uint n)=>n<=outSize?new ReadOnlySpan<byte>((void*)output,(int)n):throw new InvalidDataException("SAR I/O result overflow.");
    internal bool Start(uint code,ReadOnlySpan<byte> bytes,out uint count)
    {
        if(disposed||pending||bytes.Length!=inSize)throw new InvalidOperationException("SAR I/O state.");
        bytes.CopyTo(new Span<byte>((void*)input,inSize));if(outSize>0)new Span<byte>((void*)output,outSize).Clear();
        SarNative.Check(SarNative.ResetEvent(eventHandle),"Reset SAR event");
        *(SarNative.Overlap*)ov=new(){Event=eventHandle};
        if(SarNative.DeviceIoControl(driver,code,input,(uint)inSize,output,(uint)outSize,out count,ov))return true;
        int e=Marshal.GetLastWin32Error();if(e!=SarNative.Pending)throw new IOException("SAR I/O failed ("+e+").");pending=true;return false;
    }
    internal bool Poll(uint wait,out uint count)
    {
        count=0;if(!pending)throw new InvalidOperationException("No SAR I/O pending.");
        uint w=SarNative.WaitForSingleObject(eventHandle,wait);if(w==SarNative.Timeout)return false;
        SarNative.Check(w==0,"Wait SAR completion");
        if(!SarNative.GetOverlappedResult(driver,ov,out count,false)){int err=Marshal.GetLastWin32Error();pending=false;throw new IOException("SAR completion failed ("+err+").");}
        pending=false;return true;
    }
    internal bool CancelConfirmed(out uint got)
    {
        got=0;if(!pending)return true;
        SarNative.CancelIoEx(driver,ov);
        if(SarNative.WaitForSingleObject(eventHandle,2000)!=0)return false;
        bool ok=SarNative.GetOverlappedResult(driver,ov,out got,false);int err=Marshal.GetLastWin32Error();
        if(!ok&&err!=SarNative.Cancelled){got=0;}
        pending=false;return true;
    }
    internal bool Pending=>pending;
    // Never free an overlapped record while Windows might still write to it.
    public void Dispose()
    {
        if(disposed)return;
        if(pending&&!CancelConfirmed(out _))throw new IOException("SAR I/O cancellation is unconfirmed; quarantine process resources.");
        disposed=true;SarNative.CloseHandle(eventHandle);NativeMemory.Free((void*)input);NativeMemory.Free((void*)output);NativeMemory.Free((void*)ov);
    }
}
internal sealed unsafe class SarControl : IDisposable
{
    readonly SafeFileHandle handle;
    internal string InstanceId {get;}
    readonly Dictionary<nint,(int Slot,uint Epoch)> notifications=new(64);
    SarIo? waits;bool disposed,notificationPending;byte* map;
    internal SarControl(string? rx,string? tx)
    {
        if(rx==null&&tx==null)throw new ArgumentException("No SAR endpoint requested.");
        var verified=SarInstallIdentity.VerifiedDriver();InstanceId=verified.Instance;handle=SarNative.CreateFileW(verified.Interface,0xC0000000,3,0,3,0x40000000,0);
        if(handle.IsInvalid)throw new IOException("Open SAR control failed.");
        try{
            using(var io=new SarIo(handle,20,16)){
                if(!io.Start(SarWire.SetLayout,SarWire.Layout(),out uint n)&&!io.Poll(5000,out n))throw new TimeoutException("SAR layout timeout.");
                if(n!=16)throw new InvalidDataException("SAR layout response size.");var b=io.Result(n);ulong addr=BinaryPrimitives.ReadUInt64LittleEndian(b);
                if(addr==0||addr>ulong.MaxValue-SarWire.Total||BinaryPrimitives.ReadUInt32LittleEndian(b[8..])!=SarWire.Total||BinaryPrimitives.ReadUInt32LittleEndian(b[12..])!=SarWire.AudioArea)throw new InvalidDataException("SAR layout response values.");
                VerifyMapped((nuint)addr,(nuint)SarWire.Total);map=(byte*)addr;
            }
            if(rx!=null)CreateEndpoint(0,rx);if(tx!=null)CreateEndpoint(1,tx);
            waits=new(handle,0,512);
        }catch{handle.Dispose();throw;}
    }
    static void VerifyMapped(nuint start,nuint length)
    {
        for(nuint at=start;at<start+length;){
            if(SarNative.VirtualQuery((nint)at,out var m,(nuint)sizeof(SarNative.MemInfo))==0)throw new InvalidDataException("SAR map cannot be queried.");
            nuint begin=(nuint)m.Base;if(m.State!=0x1000||((m.Protect&0xff) is not (4 or 8))||(m.Protect&0x100)!=0||begin>at||m.Size==0||begin>nuint.MaxValue-m.Size||begin+m.Size<=at)throw new InvalidDataException("SAR map bounds/protection.");
            at=begin+m.Size;
        }
    }
    void CreateEndpoint(int slot,string name)
    {
        using var io=new SarIo(handle,268,0);if(!io.Start(SarWire.Create,SarWire.Endpoint(slot,name),out uint n)&&!io.Poll(5000,out n))throw new TimeoutException("SAR endpoint creation timeout.");if(n!=0)throw new InvalidDataException("SAR endpoint response.");
    }
    ref uint Value(int slot,int at)=>ref *(uint*)(map+SarWire.AudioArea+28*slot+4*at);
    internal SarWire.Reg Read(int slot)
    {
        if(disposed||slot is <0 or >1)throw new InvalidOperationException();
        uint gen=Volatile.Read(ref Value(slot,0));return new(gen,(int)Volatile.Read(ref Value(slot,1)),(int)Volatile.Read(ref Value(slot,3)),(int)Volatile.Read(ref Value(slot,4)),(int)Volatile.Read(ref Value(slot,5)),(int)Volatile.Read(ref Value(slot,6)));
    }
    internal bool Copy(int slot,SarWire.Reg r,Span<short> samples)
    {
        if(!r.Valid||samples.Length<r.Bytes/2||Volatile.Read(ref Value(slot,0))!=r.Gen)return false;
        Span<byte> local=MemoryMarshal.AsBytes(samples)[..r.Bytes];var target=new Span<byte>(map+r.Offset,r.Length);
        int first=Math.Min(r.Bytes,r.Length-r.Pos);
        if(slot==0){target.Slice(r.Pos,first).CopyTo(local);target[..(r.Bytes-first)].CopyTo(local[first..]);}
        else{local[..first].CopyTo(target[r.Pos..]);local[first..].CopyTo(target);}
        if(Volatile.Read(ref Value(slot,0))!=r.Gen)return false;
        Volatile.Write(ref Value(slot,1),(uint)r.Advance);
        foreach(var item in notifications)if(item.Value.Slot==slot&&item.Value.Epoch==(r.Gen>>1)&&r.Wake)SarNative.Check(SarNative.SetEvent(item.Key),"SAR notify");
        return true;
    }
    internal void PollNotifications(SarWire.Reg rx,SarWire.Reg tx)
    {
        var io=waits??throw new ObjectDisposedException(nameof(SarControl));
        // A zero-byte completed wait is a wakeup, not successful notification data.
        for(int i=0;i<4;i++){
            uint n;
            if(notificationPending){if(!io.Poll(0,out n))break;notificationPending=false;}
            else if(!io.Start(SarWire.Wait,[],out n)){notificationPending=true;break;}
            if(n>512||n%16!=0)throw new InvalidDataException("SAR notification framing.");
            var b=io.Result(n);for(int k=0;k<n;k+=16){
                nint h=(nint)BinaryPrimitives.ReadUInt64LittleEndian(b[k..]);uint gen=BinaryPrimitives.ReadUInt32LittleEndian(b[(k+8)..]);uint slot=BinaryPrimitives.ReadUInt32LittleEndian(b[(k+12)..]);
                if(h==0||h==-1||notifications.ContainsKey(h))throw new InvalidDataException("SAR notification handle.");
                var r=slot<=1?Read((int)slot):default;
                if(slot>1||notifications.Count>=64||gen>>1!=r.Gen>>1){SarNative.CloseHandle(h);continue;}
                notifications.Add(h,((int)slot,gen>>1));
            }
        }
        Span<nint> stale=stackalloc nint[64];int count=0;
        foreach(var x in notifications){var r=Read(x.Value.Slot);if(x.Value.Epoch!=r.Gen>>1)stale[count++]=x.Key;}
        foreach(nint h in stale[..count]){notifications.Remove(h);SarNative.CloseHandle(h);}
    }
    public void Dispose()
    {
        if(disposed)return;disposed=true;var io=waits;waits=null;
        try{
            if(io!=null&&notificationPending){
                if(!io.CancelConfirmed(out uint got))throw new IOException("SAR Wait cancellation not confirmed.");
                var b=io.Result(got);for(int pos=0;pos+16<=got;pos+=16){
                    nint h=(nint)BinaryPrimitives.ReadUInt64LittleEndian(b[pos..]);if(h!=0&&h!=-1&&!notifications.ContainsKey(h))SarNative.CloseHandle(h);
                }
            }
            io?.Dispose();
        }finally{
            foreach(var h in notifications.Keys)SarNative.CloseHandle(h);notifications.Clear();map=null;handle.Dispose();
        }
    }
}

internal sealed class SarLaneContinuity
{
    uint priorGen;
    int expectedPos,offset,length,channels;
    bool haveRun;
    internal bool Observe(SarWire.Reg r)
    {
        bool fault=haveRun&&(!r.Running||!r.Valid||r.Gen!=priorGen||r.Pos!=expectedPos||r.Offset!=offset||r.Length!=length||r.Channels!=channels);
        if(!r.Valid){haveRun=false;return fault;}
        haveRun=true;priorGen=r.Gen;expectedPos=r.Pos;offset=r.Offset;length=r.Length;channels=r.Channels;
        return fault;
    }
    internal void Published(SarWire.Reg r){expectedPos=r.Advance;}
    internal void Reset(){haveRun=false;}
}