using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Wayu;

// One capture stream, one generation, one short queue. Nothing enters ASR, storage or the clipboard.
internal sealed class SarMicStream(uint generation,Func<bool> authorized)
{
    readonly SarRxQueue queue=new(4800);
    int closed;
    long until=Environment.TickCount64+1200;
    internal int Peak {get;private set;}
    internal long Frames {get;private set;}
    internal bool Live=>Volatile.Read(ref closed)==0&&Environment.TickCount64<=Volatile.Read(ref until);
    internal void Close()=>Interlocked.Exchange(ref closed,1);
    internal void Refresh()=>Volatile.Write(ref until,Environment.TickCount64+60);

    internal void Receive(ReadOnlySpan<byte> bytes,AudioClientBufferFlags flags,long position,long qpc)
    {
        if(!Live||!authorized()){Close();return;}
        if((flags&AudioClientBufferFlags.Silent)!=0||bytes.IsEmpty)return;
        if((bytes.Length&1)!=0||!queue.Write(MemoryMarshal.Cast<byte,short>(bytes),bytes.Length/2,1))Close();
    }

    internal void Fill(Span<short> dst,int channels,uint current)
    {
        dst.Clear();
        if(current!=generation||!Live||!authorized()){Close();return;}
        int n=queue.Read(dst,SarWire.Frames);
        if(channels==1)for(int i=0;i<n;i++)dst[i]=dst[i*2];
        dst[(n*channels)..].Clear();
        if(!Live||!authorized()){dst.Clear();Close();return;}
        Frames+=n;
        Peak=Math.Max(Peak,SarSignal.Peak(dst[..(n*channels)]));
    }
}

// The virtual device owns this worker even while translation is paused.
// A changed device invalidates the old stream before the next device is opened.
internal sealed class SarMicBridge(Func<bool> ready,Func<Func<bool>,SarMicStream?> attach,
    Action<SarMicStream> detach,Func<string,IAudioRecorder> open)
{
    sealed record Selection(string Id,Action<long,int,long>? Meter,Action<Exception>? Error);
    volatile Selection? selected;
    internal volatile bool Faulted;
#if !WAYU_AUDIO_HOST
    internal static string? Device(Options o,AudioRouting route)=>
        !o.JapanMode&&GameDevicePlan.ValidId(o.Microphone)&&
        o.GameVoiceInputPlan is {Kind:GameDeviceKind.SarTx,DeviceId:""}&&route.Send(false)&&
        o.AudioRouting is {Valid:true} plan&&plan.Send(false)&&plan.TxName==route.TxName?o.Microphone:null;

    internal void Configure(string? id,LogScope log)=>ConfigureDevice(id,
        (samples,peak,ms)=>log.Info("sar.mic",$"samples={samples} peak={peak} heldMs={ms}"),
        ex=>log.Error("sar.mic_failed",ex));
#endif
    internal void ConfigureDevice(string? id,Action<long,int,long>? meter=null,Action<Exception>? error=null)
    {
        if(selected?.Id==id)return;
        selected=id==null?null:new(id,meter,error);
        Faulted=false;
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while(!ct.IsCancellationRequested)
            {
                await Task.Delay(15,ct).ConfigureAwait(false);
                var source=selected;
                if(source==null||!ready())continue;
                bool Current()=>!ct.IsCancellationRequested&&ReferenceEquals(source,selected)&&ready();
                var stream=attach(Current);
                if(stream==null)continue;
                long start=Environment.TickCount64;
                bool failed=false;
                try
                {
                    await using var mic=open(source.Id);
                    if(!Current()||!stream.Live)continue;
                    stream.Refresh();
                    int stopped=0;
                    mic.Start(stream.Receive,_=>{Interlocked.Exchange(ref stopped,1);stream.Close();});
                    try
                    {
                        Faulted=false;
                        while(stream.Live&&Current())
                        {
                            stream.Refresh();
                            await Task.Delay(10,ct).ConfigureAwait(false);
                        }
                        if(Volatile.Read(ref stopped)!=0&&Current())throw new InvalidOperationException();
                    }
                    finally{stream.Close();mic.Stop();}
                }
                catch(Exception ex)
                {
                    if(ct.IsCancellationRequested)return;
                    if(Current())
                    {
                        if(!Faulted)source.Error?.Invoke(ex);
                        Faulted=failed=true;
                    }
                }
                finally
                {
                    detach(stream);
                    if(!failed)source.Meter?.Invoke(stream.Frames,stream.Peak,Environment.TickCount64-start);
                }
                if(failed)await Task.Delay(2000,ct).ConfigureAwait(false);
            }
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
    }
}

// One producer per meter. A concurrent read resets the current reporting window.
internal sealed class SarPeak
{
    int value;
    internal void Observe(int n)
    {
        if(n>Volatile.Read(ref value))Interlocked.Exchange(ref value,n);
    }
    internal int Take()=>Interlocked.Exchange(ref value,0);
}

internal static class SarSignal
{
    // Near inverse stereo would disappear on a mono headset and in the ASR downmix.
    internal static void RepairPhase(Span<short> stereo)
    {
        long sum=0,power=0;
        for(int i=0;i<stereo.Length;i+=2)
        {
            long l=stereo[i],r=stereo[i+1];
            sum+=(l+r)*(l+r);power+=l*l+r*r;
        }
        if(sum*32>=power)return;
        for(int i=0;i<stereo.Length;i+=2)stereo[i+1]=stereo[i];
    }
    internal static int Peak(ReadOnlySpan<short> samples)
    {
        int peak=0;
        foreach(short s in samples)peak=Math.Max(peak,Math.Abs((int)s));
        return peak;
    }
}
