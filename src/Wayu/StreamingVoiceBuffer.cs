using System.Buffers.Binary;
using System.Diagnostics;
using NAudio.Wave;

namespace Wayu;

internal readonly record struct StreamCompletion(ModelUsage Usage,long PcmBytes);
internal interface IStreamingSpeechSynthesizer : ISpeechSynthesizer
{
    bool SupportsStreaming { get; }
    Task<StreamCompletion> ProduceAsync(string normalizedText, SpeechSynthesisOptions options,
        Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask> append, CancellationToken ct);
}

// A single network producer; independent device cursors. Published samples never
// change, and none of the audio callbacks take a lock or wait on the producer.
internal sealed class StreamingVoiceBuffer : IDisposable
{
    internal const int MaxRawBytes = 8*1024*1024;
    const int Rate = VoiceTtsCatalog.SampleRate, BlockSize=4096, Capacity=MaxRawBytes/2;
    const int Preroll=Rate/10, Hold=Rate/50, Tail=Rate/25, Fade=Rate/200, MaxGap=Rate/5;
    readonly float[]?[] blocks = new float[(Capacity+BlockSize-1)/BlockSize][];
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<Exception> fault = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CancellationToken ct;
    readonly CancellationTokenRegistration registration;
    readonly long start=Environment.TickCount64;
    int length, published, firstEffective=-1,lastEffective=-1, state; // 0 receiving; 1 complete; 2 failed/canceled
    long firstPcm=-1,readyMs=-1,firstOutput=-1;
    int gaps, gapFrames;
    internal StreamingVoiceBuffer(CancellationToken ct)
    {
        this.ct=ct;
        registration=ct.Register(()=>Fail(new OperationCanceledException(ct)));
    }
    internal Task Ready => ready.Task;
    internal Task Started => started.Task;
    internal Task Terminal => terminal.Task;
    internal Task<Exception> Fault=>fault.Task;
    internal bool CompleteSuccessfully=>Volatile.Read(ref state)==1;
    internal long FirstPcmMs=>Interlocked.Read(ref firstPcm);
    internal long BufferReadyMs=>Interlocked.Read(ref readyMs);
    internal long FirstOutputMs=>Interlocked.Read(ref firstOutput);
    internal int AudioMs=>(int)((long)Volatile.Read(ref published)*1000/Rate);
    internal bool Cacheable=>CompleteSuccessfully&&Volatile.Read(ref published)<=1024*1024;
    internal int Underruns=>Volatile.Read(ref gaps);
    internal int GapMs=>Volatile.Read(ref gapFrames)*1000/Rate;
    void Set(int index,float value)
    {
        var block=blocks[index/BlockSize]??=new float[BlockSize];
        block[index%BlockSize]=value;
    }
    float Get(int i)=>blocks[i/BlockSize]![i%BlockSize];
    internal void Append(ReadOnlyMemory<byte> bytes)
    {
        ct.ThrowIfCancellationRequested();
        if(Volatile.Read(ref state)!=0)throw new OperationCanceledException();
        if(bytes.IsEmpty)return;
        if(bytes.Length%2!=0)throw new HubException("语音 PCM 对齐失败。",reason:"invalid_response");
        int count=bytes.Length/2;
        if(count>Capacity-length-Tail)throw new HubException("语音数据过大。",reason:"response_too_large");
        Interlocked.CompareExchange(ref firstPcm,Environment.TickCount64-start,-1);
        var span=bytes.Span;
        for(int i=0;i<count;i++){
            float s=BinaryPrimitives.ReadInt16LittleEndian(span.Slice(i*2,2))/32768f;
            if(Math.Abs(s)>.002f){if(firstEffective<0)firstEffective=length;lastEffective=length;}
            Set(length,Math.Clamp(s,-.98f,.98f)*Math.Min(1f,length/(float)Fade));length++;
        }
        Volatile.Write(ref published,Math.Max(0,length-Hold));
        if(firstEffective>=0&&firstEffective<Volatile.Read(ref published)&&Volatile.Read(ref published)>=Preroll)SignalReady();
    }
    void SignalReady()
    {
        Interlocked.CompareExchange(ref readyMs,Environment.TickCount64-start,-1);
        ready.TrySetResult();
    }
    internal void NotifyStarted()=>started.TrySetResult();
    internal void Complete()
    {
        ct.ThrowIfCancellationRequested();
        if(lastEffective<0)throw new HubException("云端未返回有效语音。",reason:"invalid_response");
        // Fade only samples still held back, then add any missing silence tail.
        int fadeFrom=Math.Max(Volatile.Read(ref published),length-Fade);
        for(int i=fadeFrom;i<length;i++)Set(i,Get(i)*(length-i-1)/(float)Math.Max(1,length-fadeFrom));
        int end=Math.Max(length,lastEffective+1+Tail);
        for(int i=length;i<end;i++)Set(i,0);
        length=end;
        // Publish completion and samples in order; readers inspect state again when reaching end.
        Volatile.Write(ref published,length);
        if(Interlocked.CompareExchange(ref state,1,0)!=0)throw new OperationCanceledException();
        terminal.TrySetResult();
        SignalReady();
    }
    internal void Fail(Exception ex)
    {
        if(Interlocked.CompareExchange(ref state,2,0)!=0)return;
        fault.TrySetResult(ex);ready.TrySetException(ex);started.TrySetException(ex);terminal.TrySetResult();
    }
    internal SynthesizedAudio ToAudio()
    {
        if(!CompleteSuccessfully)throw new InvalidOperationException();
        float[] result=new float[length];
        for(int i=0;i<length;i++)result[i]=Get(i);
        return new(result,Rate);
    }
    internal StreamReader Reader(float gain,bool monitor,CancellationToken cancel,bool requireStart=false,bool abortOwnerOnUnderrun=true)=>new(this,gain,monitor,cancel,requireStart,abortOwnerOnUnderrun);
    internal sealed class StreamReader(StreamingVoiceBuffer owner,float gain,bool monitor,CancellationToken cancel,bool requireStart,bool abortOwnerOnUnderrun):ISampleProvider
    {
        int cursor,missing;long gapStart;
        internal bool Failed {get;private set;}
        internal bool Finished=>owner.CompleteSuccessfully&&Volatile.Read(ref cursor)>=Volatile.Read(ref owner.published);
        internal int RemainingMs=>(int)((long)Math.Max(0,Volatile.Read(ref owner.published)-Volatile.Read(ref cursor))*1000/Rate);
        public WaveFormat WaveFormat {get;}=WaveFormat.CreateIeeeFloatWaveFormat(Rate,1);
        public int Read(Span<float> dest)
        {
            if(cancel.IsCancellationRequested&&!abortOwnerOnUnderrun)Failed=true;
            if(cancel.IsCancellationRequested||owner.ct.IsCancellationRequested||Volatile.Read(ref owner.state)==2||Failed)return 0;
            if(requireStart&&!owner.Started.IsCompletedSuccessfully){dest.Clear();return dest.Length;}
            int count=0;float g=Math.Clamp(gain,0,1.5f);bool valid=false;
            // A terminal publish can race the first snapshot. Read the final
            // samples too before reporting a short read to the device.
            while(count<dest.Length){
                int take=Math.Min(dest.Length-count,Volatile.Read(ref owner.published)-cursor);
                for(int i=0;i<take;i++){float s=Math.Clamp(owner.Get(cursor++)*g,-.98f,.98f);dest[count++]=s;valid|=Math.Abs(s)>.002f;}
                if(!owner.CompleteSuccessfully||cursor>=Volatile.Read(ref owner.published))break;
            }
            if(valid&&!monitor)Interlocked.CompareExchange(ref owner.firstOutput,Environment.TickCount64-owner.start,-1);
            if(count>0){missing=0;gapStart=0;}
            if(count==dest.Length||owner.CompleteSuccessfully)return count;
            if(Volatile.Read(ref owner.state)==2||cancel.IsCancellationRequested)return count;
            if(gapStart==0){gapStart=Stopwatch.GetTimestamp();if(!monitor)Interlocked.Increment(ref owner.gaps);}
            int fill=Math.Min(dest.Length-count,MaxGap-missing);
            if(fill>0&&Stopwatch.GetElapsedTime(gapStart).TotalMilliseconds<200){
                dest.Slice(count,fill).Clear();missing+=fill;if(!monitor)Interlocked.Add(ref owner.gapFrames,fill);return count+fill;
            }
            Failed=true;
            if(!abortOwnerOnUnderrun)return 0;
            if(!monitor)owner.Fail(new HubException("语音流暂时中断。",reason:"tts_underrun"));
            return count;
        }
    }
    public void Dispose()
    {
        registration.Dispose();
        if(Volatile.Read(ref state)==0)Fail(new OperationCanceledException());
        // Observe unsignaled paths too; no unobserved exceptions from a canceled preview.
        if(ready.Task.IsFaulted)_=ready.Task.Exception;
        if(started.Task.IsFaulted)_=started.Task.Exception;
    }
}
