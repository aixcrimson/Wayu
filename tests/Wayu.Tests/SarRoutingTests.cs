using System.Text.Json;
using Wayu;

namespace Wayu.Tests;

public sealed class SarRoutingTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(13)]
    [InlineData(160)]
    [InlineData(480)]
    [InlineData(960)]
    public void SpeechResamplerMatchesScalarRingAcrossChunksAndReset(int chunk)
    {
        const int taps = 63, frames = 4811;
        const double cutoff = 6900d / 48000;
        var h = new double[taps];
        for (int j = 0; j < taps; j++)
        {
            int x = j - 31;
            double sinc = x == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * x) / (Math.PI * x);
            h[j] = sinc * (.54 - .46 * Math.Cos(2 * Math.PI * j / 62));
        }
        double sum = h.Sum();
        var converter = new SarSpeechResampler();
        foreach (bool impulse in new[] { false, true, false })
        {
            converter.Reset();
            var input = new short[2 * frames];
            var expected = new List<short>();
            var history = new double[taps];
            for (int i = 0; i < frames; i++)
            {
                short v = impulse ? (i % 317 == 0 ? short.MinValue : (short)0)
                    : (short)Math.Round(32767 * Math.Sin(i * .1937));
                input[2 * i] = v;
                input[2 * i + 1] = i % 5 == 0 ? (short)0 : v;
                history[i % taps] = (v + input[2 * i + 1]) * .5;
                if (i % 3 != 2) continue;
                double value = 0;
                for (int j = 0; j < taps; j++) value += history[(i + 1 + j) % taps] * (h[j] / sum);
                expected.Add((short)Math.Clamp(Math.Round(value), short.MinValue, short.MaxValue));
            }
            var result = new short[frames];
            int n = 0;
            for (int i = 0; i < frames; i += chunk)
                n += converter.Convert(input.AsSpan(2 * i, 2 * Math.Min(chunk, frames - i)), result.AsSpan(n));
            Assert.Equal(expected.Count, n);
            for (int i = 0; i < n; i++) Assert.InRange(Math.Abs(expected[i] - result[i]), 0, 1);
        }
    }

    [Theory]
    [InlineData(48000,10)]
    [InlineData(44100,50)]
    [InlineData(48000,50)]
    [InlineData(96000,50)]
    public void MonitorWaterLevelRemainsStable(int rate,int ms)
    {
        var queue=new SarRxQueue(19200);
        long generation=0;
        var samples=new SarMonitorSamples(queue,rate,1,()=>generation);
        int target=ms==50?3840:1920;
        if(ms==50)
        {
            samples.SetTargetFrames(target);
            samples.Read(new float[rate/10]);
        }
        var block=new float[rate*ms/1000];
        short[] packet=Enumerable.Repeat((short)8192,240).ToArray();
        for(int i=0;i<target/240;i++)queue.Write(packet,240,1);
        for(int i=0;i<60000/ms;i++)
        {
            samples.Read(block);
            Assert.True(block[0]>0&&block[^1]>0);
            for(int j=0;j<ms/5;j++)queue.Write(packet,240,1);
        }
        Assert.Equal(0,samples.Underflows);
        Assert.Equal(0,queue.Lost);
        Assert.InRange(queue.Depth,target-10,target+10);
        queue.Write(packet,240,1);
        samples.Read(block);
        Assert.True(samples.CorrectionPpm>0);
        generation++;
        samples.Read(block);
        Assert.Equal(0,samples.CorrectionPpm);
        Assert.Equal(0,queue.Depth);
        Assert.All(block,x=>Assert.Equal(0,x));
    }

    [Fact]
    public void OversizedMonitorReadStillStarts()
    {
        var queue=new SarRxQueue(19200);
        var samples=new SarMonitorSamples(queue,48000,1,()=>0);
        queue.Write(Enumerable.Repeat((short)1000,9600).ToArray(),9600,1);
        float[] block=new float[24000];
        samples.Read(block);
        Assert.True(block[0]>0);
    }

    [Fact]
    public void MonitorRejectsStaleResultsAndKeepsPlaybackError()
    {
        var state=new SarAudioHost.MonitorState();
        state.Publish(0,0,true);
        state.Change();
        Assert.False(state.Compat);
        Assert.Equal(0,state.Error);
        var error=new NAudio.CoreAudioApi.CoreAudioException(unchecked((int)0x88890004));
        Assert.Same(error,SarAudioHost.StopError(error));
        Assert.IsType<System.IO.IOException>(SarAudioHost.StopError(null));
        Assert.True(state.Publish(1,error.HResult,false));
        Assert.False(state.Publish(0,0,true));
        Assert.Equal(error.HResult,state.Error);
        Assert.True(state.Publish(1,0,true));
        Assert.False(state.Publish(0,error.HResult,false));
        Assert.True(state.Compat);
        Assert.Equal(0,state.Error);
        Assert.Equal(2,SarAudioHost.UnderflowDelta(2,9));
        Assert.Equal(3,SarAudioHost.UnderflowDelta(8,5));
    }

    [Fact]
    public void MonitorStatusReadsLegacyJsonAndRoundTrips()
    {
        var old=JsonSerializer.Deserialize<SarHostStatus>("{}")!;
        Assert.False(old.MonitorCompat);
        Assert.Equal(0,old.MonitorError);
        var next=old with{MonitorCompat=true,MonitorError=-1};
        Assert.Equal(next,JsonSerializer.Deserialize<SarHostStatus>(JsonSerializer.Serialize(next)));
    }

    [Fact]
    public void LegacyFieldsAreNotRoutingIntent()
    {
        var old=JsonSerializer.Deserialize<Options>("""{"TeamInput":"old-rx","VoiceOutputDevice":"old-tx","CableVoiceEnabled":true}""")!;
        Assert.Null(old.AudioRouting);
        Assert.True(old.TeamVoiceEnabled);
        Assert.Equal("old-rx",old.TeamInput);
        Assert.Equal("old-tx",old.VoiceOutputDevice);
    }

    [Theory]
    [InlineData(SarRouteMode.LocalOnly,false,false,false)]
    [InlineData(SarRouteMode.ReceiveOnly,false,true,false)]
    [InlineData(SarRouteMode.SendOnly,false,false,true)]
    [InlineData(SarRouteMode.Both,false,true,true)]
    [InlineData(SarRouteMode.Both,true,true,true)]
    [InlineData(SarRouteMode.SendOnly,true,false,true)]
    public void JapanSupportsTxWithoutChangingSavedIntent(SarRouteMode mode,bool japan,bool rx,bool tx)
    {
        var route=new AudioRouting{Mode=mode,PhysicalPlayback="headset",KeepPaused=true};
        Assert.True(route.Valid);
        Assert.Equal(rx,route.Receive(japan));
        Assert.Equal(tx,route.Send(japan));
        Assert.Equal(mode,route.Mode);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" 瓦语")]
    [InlineData("瓦语\n扬声器")]
    public void InvalidNamesCannotReachDriver(string name)
    {
        Assert.False(new AudioRouting{Mode=SarRouteMode.Both,PhysicalPlayback="headset",RxName=name}.Valid);
    }

    [Fact]
    public void InvalidVersionDirectionOrNameCollisionMustNotBeAccepted()
    {
        var route=new AudioRouting{Mode=SarRouteMode.Both,PhysicalPlayback="headset"};
        Assert.False((route with {FormatVersion=2}).Valid);
        Assert.False((route with {Mode=(SarRouteMode)99}).Valid);
        Assert.False((route with {TxName=route.RxName}).Valid);
        Assert.False((route with {RxName=new string('a',64)}).Valid);
        Assert.False((route with {PhysicalPlayback=""}).Valid);
    }

    [Fact]
    public void RingContractRejectsUnsafeOrOverlappingLayouts()
    {
        var r=new SarWire.Reg(1,0,0,1920,2,2);
        Assert.True(r.Valid);
        Assert.True(r.Wake);
        Assert.Equal(960,r.Advance);
        Assert.False((r with {Pos=1}).Valid);
        Assert.False((r with {Offset=SarWire.AudioArea}).Valid);
        Assert.False((r with {Offset=65536,Length=int.MaxValue}).Valid);
        Assert.False(r.Disjoint(r));
        Assert.True(r.Disjoint(r with {Offset=65536}));
    }

    [Fact]
    public void SendGenerationAndUnexpectedPositionAreNewFlowNotPermission()
    {
        var lane=new SarLaneContinuity();
        var r=new SarWire.Reg(1,0,0,1920,2,2);
        Assert.False(lane.Observe(r));
        lane.Published(r);
        Assert.False(lane.Observe(r with {Pos=960}));
        lane.Published(r with {Pos=960});
        Assert.True(lane.Observe(r with {Gen=3}));
        lane.Published(r with {Gen=3});
        Assert.True(lane.Observe(r with {Gen=3,Pos=0}));
        Assert.True(lane.Observe(r with {Gen=4}));
    }

    [Fact]
    public void BoundedQueuesStayIndependentAndSignalLoss()
    {
        var listen=new SarRxQueue(240);
        var speech=new SarRxQueue(240);
        short[] mono=Enumerable.Range(0,240).Select(i=>(short)i).ToArray();
        Assert.True(listen.Write(mono,240,1));
        Assert.True(speech.Write(mono,240,1));
        short[] read=new short[480];
        Assert.Equal(240,listen.Read(read,240));
        Assert.Equal((short)239,read[^1]);
        Assert.False(speech.Write(mono,240,1));
        Assert.Equal(240L,speech.Lost);
        Assert.True(listen.Write(mono,240,1));
        speech.Discard();
        Assert.Equal(0,speech.Depth);
    }

    [Fact]
    public void SpeechResamplerHasCorrectRateAndRejectsAboveNyquist()
    {
        double Rms(int frequency)
        {
            var filter=new SarSpeechResampler();
            var stereo=Enumerable.Range(0,4800).SelectMany(i=>Enumerable.Repeat((short)(20000*Math.Sin(2*Math.PI*i*frequency/48000)),2)).ToArray();
            var output=new short[1600];
            Assert.Equal(1600,filter.Convert(stereo,output));
            return Math.Sqrt(output.Skip(100).Average(x=>(double)x*x));
        }
        Assert.InRange(Rms(1000),13000,15000);
        Assert.InRange(Rms(12000),0,100);
    }
    [Theory]
    [InlineData("""{"Mode":"unrecognized","PhysicalPlayback":"headset"}""")]
    [InlineData("42")]
    [InlineData("""{"Mode":"Both","PhysicalPlayback":"headset","FormatVersion":99}""")]
    public void InvalidRoutingCannotDestroyOtherSettings(string route)
    {
        var config=JsonSerializer.Deserialize<Options>("{\"TeamInput\":\"legacy\",\"CaptionBackground\":\"#123456\",\"AudioRouting\":"+route+"}")!;
        Assert.Equal("legacy",config.TeamInput);
        Assert.Equal("#123456",config.CaptionBackground);
        Assert.NotNull(config.AudioRouting);
        Assert.False(config.AudioRouting.Valid);
    }

    [Fact]
    public void RoutingRoundTripPreservesIntentWithoutPersistingDriverState()
    {
        var route=new AudioRouting{Mode=SarRouteMode.Both,PhysicalPlayback="headset",RxName="接收线",TxName="发送线",KeepPaused=true};
        var o=new Options{AudioRouting=route,VoiceOutputDevice="old-output",TeamInput="old-input"};
        var bytes=JsonSerializer.Serialize(o);
        Assert.Equal(route,JsonSerializer.Deserialize<Options>(bytes)!.AudioRouting);
        Assert.DoesNotContain("Generation",bytes);
        Assert.DoesNotContain("Handle",bytes);
    }

    [Fact]
    public void TransmitJobDoesNotConsumeBeforeCommitAndNeverRepeatsOldFrames()
    {
        using var canceled=new CancellationTokenSource();
        var job=new SarAudioHost.SendJob(Enumerable.Range(0,300).Select(i=>(short)(i+1)).ToArray(),canceled.Token);
        short[] b=new short[480];
        job.Bind(1);
        job.Fill(b,2);
        Assert.Equal((short)1,b[0]);Assert.Equal((short)240,b[^1]);
        Array.Clear(b);job.Fill(b,2);Assert.Equal((short)1,b[0]);
        Assert.False(job.Commit());
        Assert.True(job.First.Task.IsCompletedSuccessfully);
        Array.Clear(b);job.Fill(b,2);
        Assert.Equal((short)241,b[0]);Assert.Equal((short)300,b[119]);Assert.Equal((short)0,b[120]);
        Assert.False(job.Commit());
        for(int i=0;i<19;i++){Array.Clear(b);job.Fill(b,2);Assert.All(b,x=>Assert.Equal((short)0,x));Assert.False(job.Commit());}
        Assert.True(job.Commit());Assert.True(job.Done.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public void CanceledJobCannotReportSuccessfulEnding()
    {
        using var cts=new CancellationTokenSource();
        var job=new SarAudioHost.SendJob(new short[480],cts.Token);
        job.Bind(1);Assert.False(job.Commit());cts.Cancel();
        Assert.True(job.Commit());Assert.True(job.Done.Task.IsCanceled);
    }
    [Fact]
    public void DefaultChangesOnlyGateAffectedDirectionAndRecoverWithoutRebinding()
    {
        var guard=new SarDefaultGuard();
        var owned=new SarBoundEndpoints("rx","tx");
        string?[] roles=["p1","p2","p3","m1","m2","m3"];
        for(int i=0;i<6;i++)
        {
            roles[i]="new-user-selection";
            guard.Refresh(owned,()=>roles);
            Assert.False(guard.RxBlocked||guard.TxBlocked);
            roles[i]=i<3?"RX":"TX";
            guard.Refresh(owned,()=>roles);
            Assert.Equal(i<3,guard.RxBlocked);
            Assert.Equal(i>=3,guard.TxBlocked);
            roles[i]=null;
            guard.Refresh(owned,()=>roles);
            Assert.False(guard.RxBlocked||guard.TxBlocked);
        }
        guard.Refresh(owned,()=>{guard.Notify(5,"tx",owned);return roles;});
        Assert.True(guard.TxBlocked);
        guard.Refresh(owned,()=>throw new System.IO.IOException());
        Assert.True(guard.RxBlocked&&guard.TxBlocked);
        guard.Refresh(owned,()=>roles);
        Assert.False(guard.RxBlocked||guard.TxBlocked);
    }

    [Fact]
    public void RxWrapAndEpochResetMarkExactlyTheFirstSurvivingSample()
    {
        using var host=SarRings.Create();Assert.NotNull(host);
        using var client=SarRings.Open(host.Id,host.Epoch);Assert.NotNull(client);
        var epoch=host.ResetRx();
        byte[] data=new byte[320];
        host.Publish([1],false,0);
        Assert.Equal(2,client.Read(data,out bool gap,out _));Assert.True(gap);
        for(short i=1;i<=139;i++)host.Publish([i],i==50,i*160L);
        for(short i=12;i<=139;i++)
        {
            Assert.Equal(2,client.Read(data,out gap,out long pos));
            Assert.Equal(i*160L,pos);Assert.Equal(i,BitConverter.ToInt16(data));
            Assert.Equal(i is 12 or 50,gap);
        }
        host.Publish([1],false,123);
        Assert.True(host.ResetRx()>epoch);
        host.Publish([2],false,456);
        Assert.Equal(2,client.Read(data,out gap,out long p));Assert.True(gap);Assert.Equal(456,p);
    }

    [Fact]
    public async Task ConcurrentFullDuplexWrapPreservesEveryFrameAndCommitBoundary()
    {
        using var host=SarRings.Create();Assert.NotNull(host);
        using var client=SarRings.Open(host.Id,host.Epoch);Assert.NotNull(client);
        host.ResetRx();
        using var limit=new CancellationTokenSource(10000);
        var ct=limit.Token;
        long ticket=client.Prepare();
        var samples=Enumerable.Range(1,720000).Select(i=>(short)i).ToArray();
        var writer=new SarVoicePlayer.Writer(null,samples,1,ct);
        writer.Prime(client);Assert.True(host.Arm(ticket));
        var job=new SarAudioHost.SendJob([],ct,host,ticket);
        var tx=Task.Run(()=>{
            var dst=new short[240];
            for(int i=0;i<3000;i++)
            {
                ct.ThrowIfCancellationRequested();
                job.Fill(dst,1);Assert.Equal(i*240,client.Consumed);
                Assert.True(samples.AsSpan(i*240,240).SequenceEqual(dst));
                Assert.False(job.Commit());
                if(i%50==0&&!client.Eof)writer.Prime(client);
            }
            for(int i=1;i<=20;i++){Array.Clear(dst);job.Fill(dst,1);Assert.Equal(i==20,job.Commit());}
            Assert.Equal(SarTxState.Done,client.State);
        });
        int read=0;
        var rx=Task.Run(()=>{
            short[] frame=new short[160];
            for(int i=0;i<10000;i++)
            {
                while(i-Volatile.Read(ref read)>=120){ct.ThrowIfCancellationRequested();Thread.Yield();}
                frame.AsSpan().Fill((short)i);
                host.Publish(frame,false,i*160L);
            }
        });
        var bytes=new byte[320];
        for(int i=0;i<10000;i++)
        {
            ct.ThrowIfCancellationRequested();
            if(client.Read(bytes,out bool gap,out long pos)==0){client.Received.WaitOne(10);i--;continue;}
            Assert.Equal(i==0,gap);Assert.Equal(i*160L,pos);
            Assert.False(System.Runtime.InteropServices.MemoryMarshal.Cast<byte,short>(bytes).ContainsAnyExcept((short)i));
            Volatile.Write(ref read,i+1);
        }
        await Task.WhenAll(tx,rx);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedJobRejectsSilenceAndUnderrun(bool eof)
    {
        using var ring=SarRings.Create();Assert.NotNull(ring);
        long ticket=ring.Prepare();ring.Write(new short[240]);if(eof){ring.Finish();Assert.False(ring.Arm(ticket));return;}
        Assert.True(ring.Arm(ticket));
        var job=new SarAudioHost.SendJob([],default,ring,ticket);
        var dst=new short[240];job.Fill(dst,1);job.Commit();job.Fill(dst,1);
        Assert.True(job.Done.Task.IsCanceled);Assert.Equal(SarTxState.Failed,ring.State);
        Assert.True(ring.Changed.WaitOne(0));
    }

    [Fact]
    public void StreamingWriterResamplesPendingChunksAndSignalsFirstAndDone()
    {
        using var ring=SarRings.Create();Assert.NotNull(ring);
        using var buffer=new StreamingVoiceBuffer(default);
        var pcm=new byte[12000];
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte,short>(pcm.AsSpan()).Fill(10000);
        buffer.Append(pcm);
        var writer=new SarVoicePlayer.Writer(buffer,[],1,default);
        long ticket=ring.Prepare();
        writer.Prime(ring);
        Assert.True(ring.Arm(ticket));Assert.False(ring.Eof);
        var job=new SarAudioHost.SendJob([],default,ring,ticket);
        var dst=new short[240];
        job.Fill(dst,1);Assert.Equal(SarTxState.Armed,ring.State);
        Assert.False(job.Commit());Assert.Equal(SarTxState.First,ring.State);
        buffer.Append(pcm);buffer.Complete();
        for(int i=0;i<200&&!job.Done.Task.IsCompleted;i++)
        {
            if(!ring.Eof)writer.Prime(ring);
            Array.Clear(dst);job.Fill(dst,1);job.Commit();
        }
        Assert.Equal(SarTxState.Done,ring.State);
        Assert.InRange(ring.Consumed,25900,25940);
        Assert.Equal(ring.Written,ring.Consumed);
    }

    [Fact]
    public void CanceledSharedTicketNeverCommitsOrCancelsItsSuccessor()
    {
        using var ring=SarRings.Create();Assert.NotNull(ring);
        var first=ring.Prepare();
        ring.Write([10,20,30]);ring.Finish();Assert.True(ring.Arm(first));
        var job=new SarAudioHost.SendJob([],default,ring,first);
        job.Fill(new short[240],1);
        ring.End(first,false);
        Assert.True(job.Commit());Assert.True(job.Done.Task.IsCanceled);
        Assert.Equal(0,ring.Consumed);
        Assert.Equal(SarTxState.Failed,ring.State);
        var next=ring.Prepare();
        ring.Write([1]);ring.Finish();Assert.True(ring.Arm(next));
        ring.End(first,false);
        Assert.False(ring.Canceled(next));Assert.Equal(SarTxState.Armed,ring.State);
    }

    [Fact]
    public void PhysicalBusRequiresKnownPrefix()
    {
        foreach(string bus in "USB HDAUDIO BTHENUM BTHHFENUM BTHLEDEVICE PCI ACPI INTELAUDIO AMDACPBUS ACP AMDI2S SDW SOUNDWIRE".Split(' '))
        {
            Assert.True(SarWindowsIdentity.IsPhysicalBus(bus+@"\Device"));
            Assert.True(SarWindowsIdentity.IsPhysicalBus(bus.ToLowerInvariant()+@"\Device"));
        }
        foreach(string? id in new[]{null,"","SWD","ROOT","VMBUS","UMB","SDWX","USBVIRTUAL"})
            Assert.False(SarWindowsIdentity.IsPhysicalBus(id==null?null:id+@"\Device"));
    }

    [Theory]
    [InlineData(8000,1)]
    [InlineData(8000,2)]
    [InlineData(384000,2)]
    public void MonitorSupportsExtremeRates(int rate,int channels)
    {
        var queue=new SarRxQueue(19200);
        var samples=new SarMonitorSamples(queue,rate,channels,()=>0);
        var block=new float[rate/100*channels];
        var packet=Enumerable.Repeat((short)8192,480).ToArray();
        for(int i=0;i<4;i++)queue.Write(packet,480,1);
        for(int i=0;i<100;i++)
        {
            samples.Read(block);
            Assert.True(Array.TrueForAll(block,x=>float.IsFinite(x)&&x>0));
            queue.Write(packet,480,1);
        }
    }

    [Theory]
    [InlineData(7999)]
    [InlineData(384001)]
    public void MonitorRejectsOutOfRange(int rate) =>
        Assert.Throws<ArgumentOutOfRangeException>(()=>new SarMonitorSamples(new SarRxQueue(19200),rate,1,()=>0));
}
