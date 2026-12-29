using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.IO;

namespace Wayu;

internal sealed class SarVoicePlayer(SarHostClient host,LogScope log=default) : IStreamingVoiceOutputPlayer
{
    internal const string Target="sar:WayuTx";

    public Task PlayStreamAsync(VoicePlaybackRequest request,CancellationToken ct)=>
        request.Stream!=null?PlayCore(request,ct):throw new ArgumentException();
    public Task PlayAsync(VoicePlaybackRequest request,CancellationToken ct)=>
        request.Stream==null?PlayCore(request,ct):throw new ArgumentException();

    async Task PlayCore(VoicePlaybackRequest request,CancellationToken ct)
    {
        if(request.OutputDeviceId!=Target||!host.CanSend)
            throw new IOException("SAR send route unverified.");
        if(request.Stream==null&&request.Audio.IsEmpty)return;
        using var joined=CancellationTokenSource.CreateLinkedTokenSource(ct,host.Token);
        var token=joined.Token;
        await host.PlaybackGate.WaitAsync(token).ConfigureAwait(false);
        IAsyncDisposable? lease=null;
        long work=0;SarHostClient.SpeechReservation? reservation=null;

        SarRings? shared=null;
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
            shared=reservation.Acquire();
            var stream=request.Stream;
            var audio=request.Audio;
            if(shared?.Valid!=true&&stream!=null)
            {
                await stream.Terminal.WaitAsync(token).ConfigureAwait(false);
                audio=stream.ToAudio();stream=null;
            }
            short[] pcm=stream==null?Convert(audio,request.OutputGain,token):[];
            if(!host.CanSend||host.TxMuted)throw new IOException("SAR route unavailable or muted.");
            // PTT may be needed for a game to open its capture stream. First
            // acquire only after preroll and route verification.
            if(request.StartPrimary!=null)
            {
                lease=await request.StartPrimary(token).ConfigureAwait(false);
                // An already-open capture endpoint says nothing about the game's
                // PTT gate. Keep a short silent lead even with a stable stream.
                await Task.Delay(120,token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if(shared?.Valid==true)
            {
                work=shared.Prepare();
                using var stop=CancellationTokenSource.CreateLinkedTokenSource(token,reservation.Token);
                using var abort=stop.Token.Register(()=>shared.End(work,false));
                var writer=new Writer(stream,pcm,request.OutputGain,stop.Token);
                writer.Prime(shared);
                await reservation.BeginStream(work,request.StartPrimary==null,stop.Token).ConfigureAwait(false);
                await Task.Run(()=>writer.Pump(shared,work,request.PrimaryStarted),stop.Token).ConfigureAwait(false);
            }
            else
            {
                work=await reservation.BeginSend(pcm,request.StartPrimary==null,token);
                await WaitFor(false,1100);
                request.PrimaryStarted?.Invoke();
                await WaitFor(true,audio.DurationMs+1000);
            }
            token.ThrowIfCancellationRequested();
            if(host.TxMuted)throw new IOException("SAR microphone muted.");
            normal=true;
            if(stream==null)log.Info("sar.tts",$"samples={pcm.Length} peak={SarSignal.Peak(pcm)} ptt={lease!=null}");

        }
        finally
        {
            try
            {
            if(work!=0&&reservation!=null){if(!normal)shared?.End(work,false);await reservation.Cancel(work);}
            if(lease!=null)
            {
                if(!normal)(lease as IAbortPttLease)?.ReleaseNow();
                try{await lease.DisposeAsync().ConfigureAwait(false);}
                finally{request.EndPrimary?.Invoke(lease);}
            }
            joined.Cancel();
            }
            finally{shared?.Dispose();reservation?.Dispose();host.PlaybackGate.Release();}
        }
    }

    internal sealed class Writer
    {
        readonly StreamingVoiceBuffer? stream;
        readonly StreamingVoiceBuffer.StreamReader? reader;
        readonly WdlResamplingSampleProvider? resampler;
        readonly CancellationToken ct;
        readonly short[] pcm;
        readonly float[] block=new float[960];
        int offset;
        internal Writer(StreamingVoiceBuffer? stream,short[] samples,float gain,CancellationToken ct)
        {
            this.ct=ct;this.stream=stream;
            pcm=stream==null?samples:new short[block.Length];
            if(stream!=null)
            {
                reader=stream.Reader(gain,monitor:false,cancel:ct,requireStart:false,abortOwnerOnUnderrun:false);
                resampler=new(reader,48000);
            }
        }
        internal void Prime(SarRings ring)
        {
            if(stream==null)
            {
                offset+=ring.Write(pcm.AsSpan(offset));
                if(offset==pcm.Length)ring.Finish();
                return;
            }
            // WDL pulls ahead. Never turn not-yet-published audio into silence
            // simply because there is still room in the one-second ring.
            while(ring.Written-ring.Consumed<9600&&(stream.CompleteSuccessfully||reader!.RemainingMs>=40))
            {
                ct.ThrowIfCancellationRequested();
                int n=resampler!.Read(block);
                if(reader!.Failed)throw new IOException("SAR stream interrupted.");
                if(n==0)
                {
                    if(!reader.Finished)throw new IOException("Incomplete SAR stream.");
                    ring.Finish();return;
                }
                for(int i=0;i<n;i++)pcm[i]=(short)Math.Round(Math.Clamp(block[i],-.98f,.98f)*32767);
                if(ring.Write(pcm.AsSpan(0,n))!=n)throw new IOException();
            }
        }
        internal void Pump(SarRings ring,long ticket,Action? started)
        {
            long start=Environment.TickCount64;
            bool first=false;
            while(true)
            {
                ct.ThrowIfCancellationRequested();
                if(ring.Canceled(ticket))throw new IOException("SAR playback stopped.");
                var state=ring.State;
                if(!first&&state is SarTxState.First or SarTxState.Done){first=true;started?.Invoke();}
                if(state==SarTxState.Done)return;
                if(Environment.TickCount64-start>(first?16000:1100))throw new TimeoutException();
                if(!ring.Eof)Prime(ring);
                if(!first||ring.Eof)ring.Changed.WaitOne(50);
                else ring.Space.WaitOne(10);
            }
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
