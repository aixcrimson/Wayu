using System.Runtime.Intrinsics;
using NAudio.Wave;
using System.Runtime.InteropServices;

namespace Wayu;

// Single clock producer, single consumer. Never block the SAR hardware clock
// on speech inference or on a physical audio device. Positions are frame units.
internal sealed class SarRxQueue(int capacity)
{
    readonly short[] ring = new short[checked(capacity * 2)];
    long write, read, lost;
    internal long Lost => Volatile.Read(ref lost);
    internal int Depth => (int)Math.Clamp(Volatile.Read(ref write)-Volatile.Read(ref read),0,capacity);

    internal bool Write(ReadOnlySpan<short> source,int frames,int channels)
    {
        long w=write,r=Volatile.Read(ref read);
        if(frames<=0||channels is <1 or >2||source.Length<frames*channels||w-r>capacity-frames)
        { Interlocked.Add(ref lost,Math.Max(0,frames)); return false; }
        for(int i=0;i<frames;i++)
        {
            int at=(int)((w+i)%capacity)*2;
            ring[at]=source[i*channels];
            ring[at+1]=source[i*channels+channels-1];
        }
        Volatile.Write(ref write,w+frames);
        return true;
    }

    internal int Read(Span<short> target,int frames)
    {
        long r=read;
        int n=(int)Math.Min(Math.Min(frames,target.Length/2),Volatile.Read(ref write)-r);
        for(int i=0;i<n;i++)
        {
            int at=(int)((r+i)%capacity)*2;
            target[i*2]=ring[at];target[i*2+1]=ring[at+1];
        }
        Volatile.Write(ref read,r+n);
        return n;
    }

    internal void Discard() => Volatile.Write(ref read,Volatile.Read(ref write));
}

// Fixed-size lowpass (windowed sinc) before 3:1 decimation. It is reset on
// a generation change or bounded queue loss. All DSP is on the ASR worker.
internal sealed class SarSpeechResampler
{
    const int Taps=63;
    static readonly double[] Coeff=MakeCoefficients();
    // Mirrored ring keeps the oldest-to-newest window contiguous, plus one padding lane.
    readonly double[] history=new double[2*Taps];
    int at,phase;
    static double[] MakeCoefficients()
    {
        double[] h=new double[Taps];
        const double cutoff=6900d/48000;
        for(int i=0;i<h.Length;i++)
        {
            int x=i-(Taps-1)/2;
            double sinc=x==0?2*cutoff:Math.Sin(2*Math.PI*cutoff*x)/(Math.PI*x);
            h[i]=sinc*(.54-.46*Math.Cos(2*Math.PI*i/(Taps-1)));
        }
        double sum=h.Sum();for(int i=0;i<h.Length;i++)h[i]/=sum;
        Array.Reverse(h);
        Array.Resize(ref h, Taps + 1);
        return h;
    }

    double Filter()
    {
        var window = history.AsSpan(at, Taps + 1);
        if (!Vector256.IsHardwareAccelerated)
        {
            double value = 0;
            for (int j = 0; j < Taps; j++) value += window[j] * Coeff[j];
            return value;
        }
        var sum = Vector256<double>.Zero;
        for (int j = 0; j < Coeff.Length; j += Vector256<double>.Count)
            sum += Vector256.Create<double>(window.Slice(j, 4)) * Vector256.Create<double>(Coeff.AsSpan(j, 4));
        return Vector256.Sum(sum);
    }

    internal void Reset(){Array.Clear(history);at=phase=0;}
    internal int Convert(ReadOnlySpan<short> stereo,Span<short> mono)
    {
        int n=0;
        for(int i=0;i+1<stereo.Length;i+=2)
        {
            history[at+Taps]=history[at]=((int)stereo[i]+stereo[i+1])*.5;at=(at+1)%Taps;
            if(++phase!=3)continue;phase=0;
            double v=Filter();
            if(n>=mono.Length)throw new ArgumentException("Speech destination too short.");
            mono[n++]=(short)Math.Clamp(Math.Round(v),short.MinValue,short.MaxValue);
        }
        return n;
    }
}

// WASAPI callback uses its independent clock. Target 40ms (80ms polling), ±300ppm small
// water-level correction, and bounded startup / underflow refill; never
// consume the queue from the producer thread. No audio sample is persisted.
internal sealed class SarMonitorSamples : ISampleProvider
{
    readonly SarRxQueue rx;
    readonly int channels,rate;
    readonly short[] pair=new short[4];
    const int MaxTarget=9600;
    int targetFrames=1920;
    internal void SetTargetFrames(int frames)=>Volatile.Write(ref targetFrames,frames);
    int initial,underflows;
    double fraction;
    bool ready;
    long generation;
    readonly Func<long> currentGeneration;
    internal SarMonitorSamples(SarRxQueue rx,int rate,int channels,Func<long> currentGeneration)
    {
        if(rate is <8000 or >384000||channels is <1 or >32)throw new ArgumentOutOfRangeException();
        this.rx=rx; this.rate=rate;this.channels=channels;this.currentGeneration=currentGeneration;
        WaveFormat=WaveFormat.CreateIeeeFloatWaveFormat(rate,channels);
    }
    public WaveFormat WaveFormat{get;}
    internal int Underflows=>Volatile.Read(ref underflows);
    internal int Depth=>rx.Depth;
    readonly SarPeak output=new();
    internal int TakePeak()=>output.Take();
    internal double CorrectionPpm{get;private set;}
    public int Read(Span<float> buffer)
    {
        int frames=buffer.Length/channels;buffer.Clear();
        long now=currentGeneration();
        if(generation!=now){rx.Discard();generation=now;ready=false;initial=0;fraction=0;CorrectionPpm=0;}
        int needed=(int)Math.Ceiling(frames*48000d/rate)+2;
        int target=Math.Clamp(Volatile.Read(ref targetFrames),1920,MaxTarget);
        if(!ready)
        {
            // A large WASAPI callback must be able to consume a complete block.
            if(rx.Depth<Math.Min(MaxTarget,Math.Max(target,needed+480)))return frames*channels;
            if(rx.Read(pair,2)!=2)return frames*channels;
            ready=true;initial=2;fraction=0;
        }
        int steadyTarget=Math.Min(MaxTarget,Math.Max(target,Math.Min(4800,needed)+480));
        CorrectionPpm=Math.Clamp((rx.Depth-steadyTarget)*.8,-300,300);
        double step=48000d/rate*(1+CorrectionPpm/1_000_000);
        for(int i=0;i<frames;i++)
        {
            if(initial!=2)break;
            float l=(float)((pair[0]+(pair[2]-pair[0])*fraction)/32768);
            float r=(float)((pair[1]+(pair[3]-pair[1])*fraction)/32768);
            output.Observe((int)(32768*Math.Max(Math.Abs(l),Math.Abs(r))));
            if(channels==1)buffer[i]=(l+r)*.5f;
            else{buffer[i*channels]=l;buffer[i*channels+1]=r;}
            fraction+=step;
            while(fraction>=1)
            {
                pair[0]=pair[2];pair[1]=pair[3];
                if(rx.Read(pair.AsSpan(2,2),1)!=1)
                {initial=0;ready=false;Interlocked.Increment(ref underflows);break;}
                fraction-=1;
            }
        }
        return frames*channels;
    }
}
