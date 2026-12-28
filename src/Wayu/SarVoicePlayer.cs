using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.IO;

namespace Wayu;

// SAR is deliberately whole-sentence-only. The independent primary-lease
// capability prevents premature PTT without pretending to support streaming.
internal sealed class SarVoicePlayer(SarHostClient host,LogScope log=default) : IPrimaryLeaseVoiceOutputPlayer
{
    readonly SemaphoreSlim exclusive=new(1,1);

    internal const string Target="sar:WayuTx";

    public async Task PlayAsync(VoicePlaybackRequest request,CancellationToken ct)
    {
        if(request.Stream!=null||request.OutputDeviceId!=Target||!host.CanSend)
            throw new IOException("SAR send route unverified.");
        if(request.Audio.IsEmpty)return;
        using var joined=CancellationTokenSource.CreateLinkedTokenSource(ct,host.Token);
        var token=joined.Token;
        await exclusive.WaitAsync(token).ConfigureAwait(false);
        IAsyncDisposable? lease=null;
        long work=0;SarHostClient.SpeechReservation? reservation=null;

        bool normal=false;
        async Task WaitFor(bool done,int limit)
        {
            long start=Environment.TickCount64;
            while(true)
            {
                token.ThrowIfCancellationRequested();
                var status=await reservation!.Status(work);
                if(status.Failed)throw new OperationCanceledException(token);
                if(done?status.Done:status.First)return;
                if(Environment.TickCount64-start>=limit)throw new TimeoutException();
                await Task.Delay(10,token);
            }
        }

        try
        {
            if(request.RouteEpoch!=null&&host.RouteStamp!=request.RouteEpoch)throw new IOException("Stale audio route.");
            reservation=host.ReserveSpeech();
            if(request.RouteEpoch!=null&&host.RouteStamp!=request.RouteEpoch)throw new IOException("Stale audio route.");
            short[] pcm=Convert(request.Audio,request.OutputGain,token);
            if(!host.CanSend||host.TxMuted)throw new IOException("SAR route unavailable or muted.");
            // PTT may be needed for a game to open its capture stream. First
            // acquire only after the whole utterance and route are ready.
            if(request.StartPrimary!=null)
            {
                lease=await request.StartPrimary(token).ConfigureAwait(false);
                // An already-open capture endpoint says nothing about the game's
                // PTT gate. Keep a short silent lead even with a stable stream.
                await Task.Delay(120,token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            work=await reservation.BeginSend(pcm,request.StartPrimary==null,token);
            await WaitFor(false,1100);
            request.PrimaryStarted?.Invoke();
            await WaitFor(true,request.Audio.DurationMs+1000);
            token.ThrowIfCancellationRequested();
            if(host.TxMuted)throw new IOException("SAR microphone muted.");
            normal=true;
            log.Info("sar.tts",$"samples={pcm.Length} peak={SarSignal.Peak(pcm)} ptt={lease!=null}");

        }
        finally
        {
            try
            {
            if(work!=0&&reservation!=null)await reservation.Cancel(work);
            if(lease!=null)
            {
                if(!normal)(lease as IAbortPttLease)?.ReleaseNow();
                try{await lease.DisposeAsync().ConfigureAwait(false);}
                finally{request.EndPrimary?.Invoke(lease);}
            }
            joined.Cancel();
            }
            finally{reservation?.Dispose();exclusive.Release();}
        }
    }

    internal static short[] Convert(SynthesizedAudio audio,float gain,CancellationToken ct)
    {
        if(audio.SampleRate is <8000 or >96000||audio.DurationMs>15000)throw new InvalidDataException("Invalid SAR speech format.");
        var source=new CancelFadeSampleProvider(audio.Samples,audio.SampleRate,gain,ct);
        ISampleProvider p=audio.SampleRate==48000?source:new WdlResamplingSampleProvider(source,48000);
        var samples=new List<short>(Math.Min(720000,audio.DurationMs*48+480));
        float[] block=new float[960];
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            int n=p.Read(block);if(n==0)break;
            if(n<0||n>block.Length||samples.Count+n>720000)throw new InvalidDataException("SAR speech too long.");
            for(int i=0;i<n;i++)
            {
                if(!float.IsFinite(block[i]))throw new InvalidDataException("Invalid SAR PCM.");
                samples.Add((short)Math.Round(Math.Clamp(block[i],-.98f,.98f)*32767));
            }
        }
        if(samples.Count==0||!samples.Exists(s=>s!=0))throw new InvalidDataException("Empty SAR PCM.");
        return [..samples];
    }
}
