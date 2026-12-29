using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Wayu;

internal sealed class CancelFadeSampleProvider : ISampleProvider
{
    readonly float[] samples;
    readonly float gain;
    readonly CancellationToken cancel;
    readonly int fadeSamples;
    int position, fadeRemaining = -1;

    internal CancelFadeSampleProvider(float[] samples, int sampleRate, float gain, CancellationToken cancel)
    {
        this.samples = samples;
        this.gain = Math.Clamp(gain, 0f, 1.5f);
        this.cancel = cancel;
        fadeSamples = Math.Max(1, sampleRate / 100); // 10ms 线性淡出防爆音
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(Span<float> buffer)
    {
        if (position >= samples.Length || fadeRemaining == 0) return 0;
        if (cancel.IsCancellationRequested && fadeRemaining < 0)
            fadeRemaining = Math.Min(fadeSamples, samples.Length - position);

        int written = 0;
        while (written < buffer.Length && position < samples.Length)
        {
            float s = samples[position++] * gain;
            if (fadeRemaining >= 0)
            {
                if (fadeRemaining == 0) break;
                s *= (float)--fadeRemaining / fadeSamples;
            }
            buffer[written++] = Math.Clamp(s, -0.98f, 0.98f);
        }
        return written;
    }
}

internal sealed class MultiChannelSampleProvider : ISampleProvider
{
    readonly ISampleProvider mono;
    readonly int channels;
    float[] scratch = [];

    internal MultiChannelSampleProvider(ISampleProvider mono, int channels)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 2);
        this.mono = mono;
        this.channels = channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(mono.WaveFormat.SampleRate, channels);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(Span<float> buffer)
    {
        int frames = buffer.Length / channels;
        if (frames == 0) return 0;
        if (scratch.Length < frames) scratch = new float[frames];
        int read = mono.Read(scratch.AsSpan(0, frames));
        if (read == 0) return 0;
        for (int i = 0; i < read; i++)
        {
            int dst = i * channels;
            float v = scratch[i];
            buffer[dst] = v;     // Front Left
            buffer[dst + 1] = v; // Front Right
            for (int ch = 2; ch < channels; ch++) buffer[dst + ch] = 0f;
        }
        return read * channels;
    }
}

internal readonly record struct VoicePlaybackRequest(
    SynthesizedAudio Audio,
    string OutputDeviceId,
    float OutputGain,
    string? MonitorDeviceId,
    float MonitorGain)
{
    internal Action? MonitorFailed { get; init; }
    internal bool IsolateReader {get;init;}
    internal StreamingVoiceBuffer? Stream { get; init; }
    internal Func<CancellationToken,Task<IAsyncDisposable>>? StartPrimary { get; init; }
    internal Action<IAsyncDisposable>? EndPrimary { get; init; }
    internal Action? RenderCompat { get; init; }
    internal Action? PrimaryStarted { get; init; } internal string? RouteEpoch { get; init; }
}

internal interface IVoiceOutputPlayer
{
    Task PlayAsync(VoicePlaybackRequest request, CancellationToken ct);
}

internal interface IPrimaryLeaseVoiceOutputPlayer : IVoiceOutputPlayer { }

internal interface IStreamingVoiceOutputPlayer : IPrimaryLeaseVoiceOutputPlayer
{
    Task PlayStreamAsync(VoicePlaybackRequest request, CancellationToken ct);
}

internal sealed class VoiceOutputPlayer(Func<VoicePlaybackRequest, string, float, bool, CancellationToken, Task>? play = null)
    : IStreamingVoiceOutputPlayer
{
    internal static VoiceOutputPlayer Windows { get; } = new();
    readonly SemaphoreSlim gate = new(1, 1);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string,Task> draining = new(StringComparer.OrdinalIgnoreCase);
    readonly Func<VoicePlaybackRequest, string, float, bool, CancellationToken, Task> playOne = play ?? PlaySingleDeviceAsync;
    readonly bool injected=play!=null;

    internal static ISampleProvider AdaptChannels(ISampleProvider mono, int targetChannels) => targetChannels switch
    {
        <= 1 => mono,
        2 => new MonoToStereoSampleProvider(mono),
        _ => new MultiChannelSampleProvider(mono, targetChannels)
    };

    public Task PlayStreamAsync(VoicePlaybackRequest request,CancellationToken ct)
        => request.Stream != null ? PlayAsync(request,ct) : throw new ArgumentException();

    public async Task PlayAsync(VoicePlaybackRequest request, CancellationToken ct)
    {
        if (request.Audio.IsEmpty && request.Stream == null) return;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        using var pair = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var primaryStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var onStart=request.PrimaryStarted;
        request=request with {PrimaryStarted=()=>{primaryStarted.TrySetResult();onStart?.Invoke();}};
        try
        {
            if(draining.TryGetValue(request.OutputDeviceId,out var old) && !old.IsCompleted)
                throw new InvalidOperationException("Previous device still stopping.");
            foreach(var done in draining.Where(kv=>kv.Value.IsCompleted).Select(kv=>kv.Key).ToArray())draining.TryRemove(done,out _);
            var monitor = MonitorAsync();
            try
            {
                await PlayEndpointAsync(request.OutputDeviceId, request.OutputGain, false).ConfigureAwait(false);
            }
            catch { pair.Cancel(); throw; }
            finally
            {
                if(!monitor.IsCompleted && await Task.WhenAny(monitor,Task.Delay(120)).ConfigureAwait(false)!=monitor)
                {
                    if(!pair.IsCancellationRequested)request.MonitorFailed?.Invoke();
                    pair.Cancel();
                }
                await monitor.ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
        }
        finally { gate.Release(); }

        async Task PlayEndpointAsync(string id, float gain, bool monitor)
        {
            // Keep all COM/player lifetime on the worker, including slow driver cleanup.
            // The caller must be able to release the playback gate even if Stop blocks.
            var token = pair.Token;
            var work = Task.Run(()=>injected?WithPrimaryLeaseAsync(request,monitor,token,()=>playOne(request,id,gain,monitor,token)):playOne(request,id,gain,monitor,token),token);
            try { await work.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                try { await work.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    draining[id]=work;
                    _ = work.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                }
                throw;
            }
        }

        async Task MonitorAsync()
        {
            if (string.IsNullOrEmpty(request.MonitorDeviceId) || request.MonitorGain < .01f ||
                request.OutputDeviceId.Equals(request.MonitorDeviceId, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                if(draining.TryGetValue(request.MonitorDeviceId,out var old) && !old.IsCompleted)throw new InvalidOperationException();
                await primaryStarted.Task.WaitAsync(pair.Token).ConfigureAwait(false);
                await PlayEndpointAsync(request.MonitorDeviceId, request.MonitorGain, true).ConfigureAwait(false);
            }
            catch { if (!pair.IsCancellationRequested) request.MonitorFailed?.Invoke(); }
        }
    }

    static async Task WithPrimaryLeaseAsync(VoicePlaybackRequest request,bool monitor,CancellationToken ct,Func<Task> play)
    {
        IAsyncDisposable? lease=null;bool normal=false;
        try{
            if(!monitor&&request.StartPrimary!=null)lease=await request.StartPrimary(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if(!monitor){request.PrimaryStarted?.Invoke();request.Stream?.NotifyStarted();}
            await play().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();normal=true;
        }finally{
            if(lease!=null){
                if(!normal)(lease as IAbortPttLease)?.ReleaseNow();
                try{await lease.DisposeAsync().ConfigureAwait(false);}
                finally{request.EndPrimary?.Invoke(lease);}
            }
        }
    }


    static async Task PlaySingleDeviceAsync(VoicePlaybackRequest request, string id, float gain, bool monitor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string stage="render_device";
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var endpoint = RenderSetup.Endpoint(devices,id);
            if (!SarWindowsIdentity.Physical(endpoint, DataFlow.Render))
                throw new InvalidOperationException();
            stage="render_mix";
            using var client = endpoint.CreateAudioClient();
            var mix = client.MixFormat;
            var audio = request.Audio;
            var reader=request.Stream?.Reader(gain,monitor,ct,requireStart:true,abortOwnerOnUnderrun:!request.IsolateReader);
            ISampleProvider pipeline = reader is null ? new CancelFadeSampleProvider(audio.Samples, audio.SampleRate, gain, ct) : reader;
            int sampleRate=request.Stream==null?audio.SampleRate:VoiceTtsCatalog.SampleRate;
            if (sampleRate != mix.SampleRate) pipeline = new WdlResamplingSampleProvider(pipeline, mix.SampleRate);
            var source = new SampleToWaveProvider(AdaptChannels(pipeline, mix.Channels));
            stage="render_init";
            await using var player = RenderSetup.Open(endpoint,mix,source,ct,out bool compat);
            var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            player.PlaybackStopped += (_, args) => stopped.TrySetResult(args.Exception);

            ct.ThrowIfCancellationRequested();
            await WithPrimaryLeaseAsync(request,monitor,ct,async()=>
            {
                stage="render_play";
                player.Play();
                try
                {
                    if(request.Stream!=null && await Task.WhenAny(stopped.Task,request.Stream.Terminal).WaitAsync(TimeSpan.FromSeconds(19),ct).ConfigureAwait(false)==request.Stream.Terminal)
                        ct.ThrowIfCancellationRequested();
                    var error=await stopped.Task.WaitAsync(TimeSpan.FromMilliseconds(request.Stream==null?audio.DurationMs+4000:(reader?.RemainingMs??0)+4000),ct).ConfigureAwait(false);
                    if(error!=null)throw error;
                    if(reader?.Failed==true)throw new HubException("音频缓冲欠载。",reason:"tts_underrun");
                    if(reader!=null&&!reader.Finished)throw new HubException("设备未播放完整音频。",reason:"invalid_response");
                }
                catch(OperationCanceledException)when(ct.IsCancellationRequested)
                {
                    if(await Task.WhenAny(stopped.Task,Task.Delay(25))!=stopped.Task)player.Stop();
                    throw;
                }
            }).ConfigureAwait(false);
            if(compat)request.RenderCompat?.Invoke();
        }
        catch(CoreAudioException error)
        {
            error.Data["renderStage"] ??= stage;
            throw;
        }
    }
}