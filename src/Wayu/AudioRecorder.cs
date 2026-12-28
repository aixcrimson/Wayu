using System.Runtime.ExceptionServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Wayu;

// A new session must not reopen an input that is still shutting down. Separate
// slots let the cable keep working while a microphone driver is unresponsive.
internal sealed class RecorderSlot(bool microphone, Func<string, bool, IAudioRecorder> open)
{
    internal static readonly RecorderSlot Microphone = new(true, (id, mic) => new WasapiInput(id, mic));
    int busy;
    internal bool Busy => Volatile.Read(ref busy) != 0;
    internal bool MicrophoneInput => microphone;
    internal IAudioRecorder Open(string id) => open(id, microphone);
    internal bool TryEnter() => Interlocked.Exchange(ref busy, 1) == 0;
    internal void Leave() => Volatile.Write(ref busy, 0);
}

// One per press or cable connection. Keep slow driver operations off the
// authorization loop. On timeout only this object (without the gate) can remain
// attached to the driver, never a detector or a subsequent recording.
internal sealed class AudioRecorder(RecorderSlot slot, int startupMs = 5000, int closeMs = 1000)
{
    readonly TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    volatile VoiceGate? target;
    volatile bool started, stopping, cleanStop;
    Exception? failure;
    internal volatile bool Failed;
    internal volatile string Stage = "endpoint";

    void Receive(ReadOnlySpan<byte> data, AudioClientBufferFlags flags, long position, long qpc) =>
        target?.Samples(data, flags, position, qpc);

    void Stopped(bool ok)
    {
        cleanStop = stopping && ok;
        if (!cleanStop) Failed = true;
        finish.TrySetResult();
    }

    async Task DriveAsync(string id)
    {
        try
        {
            if (finish.Task.IsCompleted) return;
            Stage = "build";
            await using var input = slot.Open(id);
            // Opening can take longer than the entire press.
            if (finish.Task.IsCompleted || target?.Poll() != true) return;
            Stage = "start";
            input.Start(Receive, Stopped);
            // NAudio 3.0.1 writes Capturing after its asynchronous Start.
            // An earlier Stop can be overwritten. Reject samples immediately
            // at the gate, but issue Stop once the device has left Starting.
            while (target != null && input.State == CaptureState.Starting) await Task.Delay(5);
            if (input.State == CaptureState.Stopped) throw new InvalidOperationException();
            started = true;
            Stage = slot.MicrophoneInput ? "first_packet" : "capture";
            await finish.Task;
            if (input.State is CaptureState.Capturing or CaptureState.Starting)
            {
                Stage = "stop";
                stopping = true;
                input.Stop();
            }
            Stage = "close";
        }
        catch (Exception ex) { failure = ex; Failed = true; }
        finally { slot.Leave(); }
    }

    internal async Task RunAsync(string id, VoiceGate gate, CancellationToken ct,
        Action? observe = null, LogScope log = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!slot.TryEnter()) { Failed = true; throw new InvalidOperationException(); }
        target = gate;
        long start = Environment.TickCount64;
        var driver = Task.Run(() => DriveAsync(id));
        try
        {
            while (gate.Poll(log.Detailed) && !driver.IsCompleted && !Failed)
            {
                ct.ThrowIfCancellationRequested();
                if (started)
                {
                    if (Stage == "first_packet" && gate.HasPackets) Stage = "capture";
                    observe?.Invoke();
                }
                // A cable can legitimately be idle. A pressed microphone must
                // deliver a packet, including a real silent packet, to be ready.
                if ((!started || slot.MicrophoneInput && !gate.HasPackets) &&
                    Environment.TickCount64 - start >= startupMs) throw new TimeoutException();
                await Task.Delay(slot.MicrophoneInput ? 10 : 40, ct);
            }
            finish.TrySetResult();
            await driver.WaitAsync(TimeSpan.FromMilliseconds(closeMs), ct);
            ct.ThrowIfCancellationRequested();
            if (failure != null) ExceptionDispatchInfo.Throw(failure);
            if (Failed || started && !cleanStop) throw new InvalidOperationException();
            if (gate.AwaitingStop) gate.CompleteRelease();
        }
        catch { Failed = true; throw; }
        finally
        {
            target = null;
            finish.TrySetResult();
        }
    }
}
