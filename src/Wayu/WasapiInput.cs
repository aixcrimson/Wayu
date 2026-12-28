using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Wayu;

// The device owns its callback until disposal has joined the capture thread.
internal interface IAudioRecorder : IAsyncDisposable
{
    CaptureState State { get; }
    void Start(CaptureDataAvailableHandler receive, Action<bool> stopped);
    void Stop();
}

internal sealed class WasapiInput : IAudioRecorder
{
    readonly MMDevice endpoint;
    readonly WasapiRecorder recorder;
    readonly int sampleRate;
    volatile bool stopping;

    internal WasapiInput(string id, bool microphone, int rate=16000)
    {
        using var devices = new MMDeviceEnumerator();
        sampleRate=rate;
        endpoint = devices.GetDevice(id);
        try
        {
            if (!microphone || !SarWindowsIdentity.Physical(endpoint, DataFlow.Capture)) throw new InvalidOperationException();
            recorder = new WasapiRecorderBuilder().WithDevice(endpoint).WithSharedMode().WithBufferLength(30)
                .WithFormat(new WaveFormat(sampleRate, 16, 1)).Build();
        }
        catch { endpoint.Dispose(); throw; }
    }

    public CaptureState State => recorder.CaptureState;

    public void Start(CaptureDataAvailableHandler receive, Action<bool> stopped)
    {
        if (recorder.WaveFormat.SampleRate!=sampleRate || recorder.WaveFormat is not { BitsPerSample: 16, Channels: 1 })
            throw new NotSupportedException();
        recorder.RecordingStopped += (_, args) => stopped(args.Exception == null);
        recorder.DataAvailable += (data, flags, position, qpc) =>
        {
            // A stalled NAudio 3.0.1 start can publish Capturing after Stop.
            // StopRecording only sets a state flag. Never join on this thread.
            if (stopping && recorder.CaptureState == CaptureState.Capturing) recorder.StopRecording();
            receive(data, flags, position, qpc);
        };
        recorder.StartRecording();
    }

    public void Stop()
    {
        stopping = true;
        recorder.StopRecording();
    }

    public async ValueTask DisposeAsync()
    {
        try { await recorder.DisposeAsync(); }
        finally { endpoint.Dispose(); }
    }
}
