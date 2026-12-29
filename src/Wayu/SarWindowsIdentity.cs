// Real endpoint identity and read-only default role monitoring.
using System.Runtime.InteropServices;
using System.IO;
using NAudio.CoreAudioApi;
namespace Wayu;
internal sealed record SarBoundEndpoints(string? Rx,string? Tx);
internal static class SarWindowsIdentity
{
    static readonly PropertyKey SarId=new(new Guid("F4B15B6F-8C3F-48B6-A115-42FDE19EF05B"),0);
    static readonly PropertyKey ShortName=new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),2);
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode)]static extern uint CM_Locate_DevNodeW(out uint dev,string id,uint flags);
    [DllImport("cfgmgr32.dll")]static extern uint CM_Get_Parent(out uint parent,uint dev,uint flags);
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode)]static extern uint CM_Get_Device_IDW(uint dev,[Out] char[] id,uint length,uint flags);
    static string? StringProperty(MMDevice d,PropertyKey p)=>d.Properties.TryGetValue<string>(p,out var value)?value:null;
    internal static string? LogicalId(MMDevice d)=>StringProperty(d,SarId);
    static string? ParentInstance(MMDevice d)
    {
        string instance=@"SWD\MMDEVAPI\"+d.ID;
        if(CM_Locate_DevNodeW(out var dev,instance,0)!=0||CM_Get_Parent(out var parent,dev,0)!=0)return null;
        char[] chars=new char[1024];
        return CM_Get_Device_IDW(parent,chars,(uint)chars.Length,0)==0?new string(chars).TrimEnd('\0'):null;
    }
    // Positive physical identity. No reliance on a mutable friendly name. Unknown virtual buses fail closed.
    internal static bool Physical(MMDevice d,DataFlow direction)
    {
        if(d.DataFlow!=direction||d.State!=DeviceState.Active||!string.IsNullOrEmpty(LogicalId(d)))return false;
        return IsPhysicalBus(ParentInstance(d));
    }

    internal static bool IsPhysicalBus(string? parentInstanceId)
    {
        string? bus=parentInstanceId?.Split('\\',2)[0].ToUpperInvariant();
        return bus is "USB" or "HDAUDIO" or "BTHENUM" or "BTHHFENUM" or "BTHLEDEVICE" or "PCI" or "ACPI"
            or "INTELAUDIO" or "AMDACPBUS" or "ACP" or "AMDI2S" or "SDW" or "SOUNDWIRE";
    }
    internal static string?[] ReadDefaults(MMDeviceEnumerator e)
    {
        string?[] r=new string?[6];
        for(int i=0;i<6;i++)if(e.TryGetDefaultAudioEndpoint((DataFlow)(i/3),(Role)(i%3),out var ep)&&ep!=null)
            using(ep)r[i]=ep.ID;
        return r;
    }
    internal static bool Same(string?[] a,string?[] b)=>a.SequenceEqual(b,StringComparer.OrdinalIgnoreCase);
    internal static bool OwnsDefault(string?[] roles,SarBoundEndpoints binding)=>
        roles.Select((id,i)=>(id,owned:i<3?binding.Rx:binding.Tx))
            .Any(x=>x.owned!=null&&string.Equals(x.id,x.owned,StringComparison.OrdinalIgnoreCase));
    internal static void CheckNoExisting(MMDeviceEnumerator e)
    {
        for(int s=0;s<2;s++)foreach(var d in e.EnumerateAudioEndPoints((DataFlow)s,DeviceState.Active|DeviceState.Disabled))
            using(d){if(LogicalId(d) is SarWire.RxId or SarWire.TxId)throw new IOException("Existing SAR role endpoint must not be taken over.");}
    }
    internal static void CheckNames(MMDeviceEnumerator e,string? rx,string? tx)
    {
        for(int s=0;s<2;s++)
            foreach(var d in e.EnumerateAudioEndPoints((DataFlow)s,DeviceState.Active|DeviceState.Disabled))
                using(d)
                {
                    string? name=StringProperty(d,ShortName);
                    bool Matches(string? want)=>want!=null&&(string.Equals(name,want,StringComparison.OrdinalIgnoreCase)||
                        string.Equals(d.FriendlyName,want,StringComparison.OrdinalIgnoreCase));
                    if(Matches(rx)||Matches(tx))throw new IOException("Requested SAR name already exists.");
                }
    }
    internal static SarBoundEndpoints ReadBound(MMDeviceEnumerator e,string? rxName,string? txName,string expectedInstance)
    {
        string? Check(int slot,string? name)
        {
            if(name==null)return null;string? found=null;
            foreach(var d in e.EnumerateAudioEndPoints((DataFlow)slot,DeviceState.Active))
                using(d){
                    if(LogicalId(d)!=(slot==0?SarWire.RxId:SarWire.TxId))continue;
                    string? parent=ParentInstance(d);
                    if(parent==null)continue; // MMDevice may enumerate before SWD devnode publication.
                    if(!string.Equals(parent,expectedInstance,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("SAR endpoint parent differs from verified driver instance.");
                    if(found!=null||d.DataFlow!=(DataFlow)slot||
                        (!string.Equals(StringProperty(d,ShortName),name,StringComparison.Ordinal)&&!string.Equals(d.FriendlyName,name,StringComparison.Ordinal)&&!d.FriendlyName.StartsWith(name+" (",StringComparison.Ordinal)))
                        throw new InvalidDataException("SAR endpoint does not match newly confirmed identity.");
                    found=d.ID;
                }
            return found;
        }
        for(int i=0;i<25;i++){
            var rx=Check(0,rxName);var tx=Check(1,txName);
            if((rxName==null||rx!=null)&&(txName==null||tx!=null)){
                if(rx!=null&&string.Equals(rx,tx,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("SAR endpoint identity collision.");
                return new(rx,tx);
            }
            Thread.Sleep(100);
        }
        throw new IOException("Newly created SAR endpoints did not enumerate.");
    }

}
internal sealed class SarDefaultGuard
{
    const int Rx=1,Tx=2;
    int conflicts=Rx|Tx;
    readonly object gate=new();
    int revision;
    internal bool RxBlocked=>(Volatile.Read(ref conflicts)&Rx)!=0;
    internal bool TxBlocked=>(Volatile.Read(ref conflicts)&Tx)!=0;
    internal void Notify(int role,string? id,SarBoundEndpoints binding)
    {
        lock(gate)
        {
            revision++;
            if(role is <0 or >=6){Volatile.Write(ref conflicts,Rx|Tx);return;}
            string? own=role<3?binding.Rx:binding.Tx;
            if(own!=null&&string.Equals(id,own,StringComparison.OrdinalIgnoreCase))
                Volatile.Write(ref conflicts,conflicts|(role<3?Rx:Tx));
        }
    }
    // Only a complete snapshot can clear a conflict. A notification racing the
    // snapshot must never be overwritten by its stale result.
    internal void Refresh(SarBoundEndpoints binding,Func<string?[]> read)
    {
        int start;
        lock(gate)start=revision;
        int mask=0;
        try
        {
            var roles=read();
            if(roles.Length!=6)mask=Rx|Tx;
            else for(int i=0;i<6;i++)
            {
                string? own=i<3?binding.Rx:binding.Tx;
                if(own!=null&&string.Equals(roles[i],own,StringComparison.OrdinalIgnoreCase))
                    mask|=i<3?Rx:Tx;
            }
        }
        catch{mask=Rx|Tx;}
        lock(gate)if(start==revision)Volatile.Write(ref conflicts,mask);
    }
}
internal sealed class SarDefaultWatch : IDisposable
{
    readonly MMDeviceNotificationClient notifications;int enabled,revoked,monitorRevoked;
    volatile SarBoundEndpoints binding=new(null,null);
    internal readonly SarDefaultGuard Defaults=new();
    internal void RefreshDefaults(MMDeviceEnumerator e)=>Defaults.Refresh(binding,()=>SarWindowsIdentity.ReadDefaults(e));
    volatile string? physical;
    internal bool Revoked=>Volatile.Read(ref revoked)!=0;
    internal bool MonitorRevoked=>Volatile.Read(ref monitorRevoked)!=0;
    internal SarDefaultWatch(MMDeviceEnumerator e){
        notifications=e.CreateNotificationClient(false);
        notifications.DefaultDeviceChanged+=(_,a)=>{
            Defaults.Notify((int)a.Flow*3+(int)a.Role,a.DeviceId,binding);
        };
        notifications.DeviceRemoved+=(_,a)=>{RevokeDevice(a.DeviceId);};
        notifications.DeviceStateChanged+=(_,a)=>{if(a.NewState!=DeviceState.Active)RevokeDevice(a.DeviceId);};
        notifications.PropertyValueChanged+=(_,a)=>{if(a.PropertyKey.formatId==new Guid("F4B15B6F-8C3F-48B6-A115-42FDE19EF05B")||a.PropertyKey.formatId==new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"))RevokeDevice(a.DeviceId);};
    }
    void RevokeDevice(string id)
    {
        if(Volatile.Read(ref enabled)==0)return;
        if(string.Equals(binding.Rx,id,StringComparison.OrdinalIgnoreCase)||string.Equals(binding.Tx,id,StringComparison.OrdinalIgnoreCase))
            Revoke();
        else if(!string.IsNullOrEmpty(physical)&&string.Equals(physical,id,StringComparison.OrdinalIgnoreCase))
            Interlocked.Exchange(ref monitorRevoked,1);
    }
    void Revoke(){if(Volatile.Read(ref enabled)!=0)Interlocked.Exchange(ref revoked,1);}
    internal void SetMonitor(string playback){physical=playback;Interlocked.Exchange(ref monitorRevoked,0);}
    internal void Arm(SarBoundEndpoints x,MMDeviceEnumerator e,string playback)
    {
        binding=x;SetMonitor(playback);Volatile.Write(ref enabled,1);
        RefreshDefaults(e);
    }
    public void Dispose(){Volatile.Write(ref enabled,0);notifications.Dispose();}
}
