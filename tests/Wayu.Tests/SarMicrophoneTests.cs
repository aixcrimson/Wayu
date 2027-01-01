using System.Runtime.InteropServices;
using System.Text.Json;
using NAudio.Wave;
using Wayu;

namespace Wayu.Tests;

public class SarMicrophoneTests
{
    [Fact]
    public void DeviceDoesNotDependOnPttTranslationOrRetiredOption()
    {
        var route=new AudioRouting{Mode=SarRouteMode.SendOnly};
        var o=Options.Decode("""{"GameMicPassthrough":false,"GameVoiceKey":0,"DictationEnabled":false}""")
            with{Microphone="physical",GameVoiceInputPlan=new(GameDeviceKind.SarTx),AudioRouting=route};
        Assert.DoesNotContain("GameMicPassthrough",JsonSerializer.Serialize(o));
        Assert.Equal("physical",SarMicBridge.Device(o,route));
        Assert.Equal("physical",SarMicBridge.Device(o with{GameVoiceKey='V',DictationEnabled=true},route));
        Assert.Equal("physical",SarMicBridge.Device(o with{JapanMode=true},route));
        Assert.Null(SarMicBridge.Device(o with{Microphone=""},route));
        Assert.Null(SarMicBridge.Device(o with{GameVoiceInputPlan=null},route));
        Assert.Null(SarMicBridge.Device(o,route with{TxName="changed"}));
        Assert.Null(SarMicBridge.Device(o,route with{Mode=SarRouteMode.LocalOnly}));
    }

    sealed class Input : IAudioRecorder
    {
        public CaptureState State=>CaptureState.Capturing;
        public void Start(CaptureDataAvailableHandler receive,Action<bool> stopped)
        {
            short[] pcm=[222,333];
            receive(MemoryMarshal.AsBytes(pcm.AsSpan()),0,0,0);
        }
        public void Stop(){}
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ClientConnectSuppressionResumeDeviceChangeAndShutdown()
    {
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int ready=0;
        var devices=new System.Collections.Concurrent.ConcurrentQueue<string>();
        SarMicStream? live=null;
        var bridge=new SarMicBridge(()=>Volatile.Read(ref ready)==1,
            allowed=>{var stream=new SarMicStream(1,allowed);Volatile.Write(ref live,stream);return stream;},
            stream=>{stream.Close();Interlocked.CompareExchange(ref live,null,stream);},
            id=>{devices.Enqueue(id);return new Input();});
        bridge.ConfigureDevice("first");
        var task=bridge.RunAsync(stop.Token);
        async Task Wait(Func<bool> done)
        {
            while(!done())await Task.Delay(5,stop.Token);
        }
        try
        {
            await Task.Delay(40,stop.Token);
            Assert.Empty(devices);
            Volatile.Write(ref ready,1);
            await Wait(()=>devices.Count==1);
            var first=Volatile.Read(ref live)!;
            Volatile.Write(ref ready,0);
            short[] outPcm=new short[480];
            first.Fill(outPcm,2,1);
            Assert.All(outPcm,x=>Assert.Equal(0,x));
            await Wait(()=>Volatile.Read(ref live)==null);
            Volatile.Write(ref ready,1);
            await Wait(()=>devices.Count==2);
            bridge.ConfigureDevice("second");
            await Wait(()=>devices.Count==3);
            Assert.Equal(new[]{"first","first","second"},devices);
            bridge.ConfigureDevice(null);
            await Wait(()=>Volatile.Read(ref live)==null);
        }
        finally{stop.Cancel();await task;}
        Assert.Null(live);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void FreshMicFramesOnceWithZeroPadding(int channels)
    {
        var press=new SarMicStream(1,()=>true);
        short[] signal=[123,-456,789];
        press.Receive(MemoryMarshal.AsBytes(signal.AsSpan()),0,0,0);
        short[] tx=new short[480];
        press.Fill(tx,channels,1);
        Assert.Equal(signal.SelectMany(s=>Enumerable.Repeat(s,channels)),tx.Take(3*channels));
        Assert.All(tx.Skip(3*channels),s=>Assert.Equal(0,s));
        press.Fill(tx,channels,1);
        Assert.All(tx,s=>Assert.Equal(0,s));
        Assert.Equal(789,press.Peak);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void NoQueuedAudioAfterSuppressionTtsOrGenerationLoss(int mode)
    {
        bool held=true;
        var press=new SarMicStream(1,()=>held);
        short[] signal=[123,-456,789],tx=new short[480];
        press.Receive(MemoryMarshal.AsBytes(signal.AsSpan()),0,0,0);
        if(mode==0)held=false;
        if(mode==1)press.Close();
        press.Fill(tx,2,mode==2?3u:1u);
        Assert.All(tx,s=>Assert.Equal(0,s));
        held=true;
        press.Fill(tx,2,1);
        Assert.All(tx,s=>Assert.Equal(0,s));
        Assert.False(press.Live);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void InverseStereoReachesBothHeadsetAndAsr(int channels)
    {
        var rx=new SarRxQueue(19200);
        var monitor=new SarMonitorSamples(rx,48000,channels,()=>0);
        var block=Enumerable.Range(0,240).SelectMany(i=>new[]{(short)(i%48<24?6000:-6000),(short)(i%48<24?-6000:6000)}).ToArray();
        SarSignal.RepairPhase(block);
        for(int i=0;i<16;i++)Assert.True(rx.Write(block,240,2));
        var mono=new short[80];
        Assert.Equal(80,new SarSpeechResampler().Convert(block,mono));
        Assert.True(SarSignal.Peak(mono)>4000);
        float[] output=new float[2400*channels];
        Assert.Equal(output.Length,monitor.Read(output));
        Assert.True(monitor.TakePeak()>4000);
        Assert.Equal(0,monitor.TakePeak());
        Assert.Equal(0,monitor.Underflows);
        Assert.True(output.Max()>.1f);
    }

    [Fact]
    public void SilentTtsCannotBeReportedAsSent()
    {
        Assert.Throws<System.IO.InvalidDataException>(()=>SarVoicePlayer.Convert(new(new float[480],48000),1,default));
        Assert.Throws<System.IO.InvalidDataException>(()=>SarVoicePlayer.Convert(new([.5f,.5f],48000),0,default));
        Assert.True(SarSignal.Peak(SarVoicePlayer.Convert(new([.5f,-.5f],48000),1,default))>16000);
    }
}
