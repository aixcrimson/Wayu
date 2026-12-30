using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Wayu;

internal sealed record AudioChoice(string Id, string Label, string Adapter = "", bool IsDefault = false)
{
    static bool IsVbAudioCable(string adapter) =>
        adapter.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) &&
        adapter.Contains("Cable", StringComparison.OrdinalIgnoreCase);

    static string TryReadDefaultId(MMDeviceEnumerator devices, DataFlow flow, Role role, bool excludeCable)
    {
        if (!devices.TryGetDefaultAudioEndpoint(flow, role, out var device) || device == null) return "";
        using (device)
            return excludeCable && IsVbAudioCable(device.DeviceFriendlyName) ? "" : device.ID;
    }

    public static List<AudioChoice> Devices()
    {
        List<AudioChoice> list = [];
        using var devices = new MMDeviceEnumerator();
        string defaultMic = TryReadDefaultId(devices, DataFlow.Capture, Role.Communications, excludeCable: true);
        if (defaultMic.Length == 0)
            defaultMic = TryReadDefaultId(devices, DataFlow.Capture, Role.Multimedia, excludeCable: true);
        foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            using (device)
            {
                var adapter = device.DeviceFriendlyName;
                if (!SarWindowsIdentity.Physical(device, DataFlow.Capture)) continue;
                list.Add(new(device.ID, device.FriendlyName, adapter,
                    string.Equals(device.ID, defaultMic, StringComparison.OrdinalIgnoreCase)));
            }
        return list;
    }

    internal static List<VoiceOutputChoice> VoiceOutputDevices()
    {
        List<VoiceOutputChoice> list = [];
        using var devices = new MMDeviceEnumerator();
        string defaultId = TryReadDefaultId(devices, DataFlow.Render, Role.Multimedia, false);
        foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            using (device)
            {
                var adapter = device.DeviceFriendlyName;
                if (!SarWindowsIdentity.Physical(device, DataFlow.Render)) continue;
                var item = new VoiceOutputChoice(device.ID, device.FriendlyName, adapter,false,device.ID==defaultId);
                try
                {
                    var volume = device.AudioEndpointVolume;
                    item = item with { Muted = volume.Mute, Volume = volume.MasterVolumeLevelScalar };
                }
                catch { item = item with { Volume = -1 }; }
                list.Add(item);
            }
        return [.. list.OrderByDescending(d => d.Virtual).ThenByDescending(d => !d.Virtual && d.IsDefault)
            .ThenBy(d => d.Label)];
    }

    public static List<PlaybackChoice> PlaybackDevices()
    {
        List<PlaybackChoice> list = [];
        using var devices = new MMDeviceEnumerator();
        string defaultRender = TryReadDefaultId(devices, DataFlow.Render, Role.Multimedia, excludeCable: true);
        if (defaultRender.Length == 0)
            defaultRender = TryReadDefaultId(devices, DataFlow.Render, Role.Communications, excludeCable: true);
        foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            using (device)
            {
                var adapter = device.DeviceFriendlyName;
                if (!SarWindowsIdentity.Physical(device, DataFlow.Render)) continue;
                list.Add(new(device.ID, device.FriendlyName, adapter,
                    string.Equals(device.ID, defaultRender, StringComparison.OrdinalIgnoreCase)));
            }
        return list;
    }

    public static void OpenSoundRecordingSettings() =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("control.exe", "mmsys.cpl,,1")
        {
            UseShellExecute = true
        });

    public static void OpenMicrophonePrivacySettings() =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:privacy-microphone")
        {
            UseShellExecute = true
        });
}

internal enum TeamListenState { Unknown, Ok, MicrophoneAccessDenied, EndpointMuted, TargetUnavailable }

internal sealed record PlaybackChoice(string Id, string Label, string Adapter = "", bool IsDefault = false);

internal sealed record TeamListenReport(
    TeamListenState State,
    string Badge,
    string Title,
    string Guide,
    string Summary,
    string? LogReason)
{
    public bool Passed => State == TeamListenState.Ok;
    public bool IsWarning => State is not (TeamListenState.Unknown or TeamListenState.Ok);
}

internal static class TeamListenCheck
{
    internal const float MinVolume = 0.01f;
    internal static bool IsMicrophoneAccessAllowed()
    {
        static bool Denied(Microsoft.Win32.RegistryKey root, string subKey)
        {
            using var key = root.OpenSubKey(subKey, writable: false);
            return string.Equals(key?.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase);
        }
        const string store = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        return !Denied(Microsoft.Win32.Registry.LocalMachine, store) &&
               !Denied(Microsoft.Win32.Registry.CurrentUser, store) &&
               !Denied(Microsoft.Win32.Registry.CurrentUser, store + @"\NonPackaged");
    }

}

internal enum Permit { Capture, Released, Invalid, TooLong, Gap }

// Both actions share a microphone. Latch the intent on down, then require all
// enabled keys up before accepting a new recording.
internal sealed class MicrophoneKeys(Options config, Func<int, bool> held, SideButtonState? side = null,
    LogScope log = default, SideButtonState? voiceSide = null, Action? blockedVoiceKey = null)
{
    // Bindings stay fixed for the session. Only the enabled flag changes live.
    readonly int voiceKey = config.SupportsVoiceOutput ? config.EffectiveVoiceOutputKey : 0;
    readonly HashSet<int> enabledKeys = [];
    int activeKey;
    bool armed, first = true, polling, blockedVoiceDown;
    SideButtonState.Press? press;
    long endedAt;
    string? via;
    internal bool VoiceOutput { get; private set; }
    internal int Number { get; private set; }
    internal long PressedAt { get; private set; }
    internal string EndFields => $" heldMs={(endedAt == 0 ? Environment.TickCount64 : endedAt) - PressedAt}" +
        (via == null ? "" : $" via={via}");

    public Source? Next(CancellationToken? voiceToken = null)
    {
        if (!config.DictationEnabled) return null;
        bool voice = voiceKey != 0 && (voiceToken is { } vt ? !vt.IsCancellationRequested : config.VoiceOutputEnabled);
        int dict = config.DictationKey;
        int count = 0, key = 0;
        bool polled = false, blocked = first;
        SideButtonState.Press? candidate = null;
        void Read(int code, SideButtonState? state, bool enabled)
        {
            if (code == 0) return;
            if (!enabled) { enabledKeys.Remove(code); return; }
            bool added = enabledKeys.Add(code);
            // Snapshot before polling so a later raw down cannot replace this press.
            var raw = state?.CurrentOrNext;
            bool down = held(code);
            if (!down && raw is not { RawDown: true, State: Permit.Capture }) return;
            blocked |= added;
            count++;
            key = code;
            candidate = raw;
            polled = down;
        }
        Read(dict, side, true);
        if (voiceKey != dict)
        {
            if (voice)
            {
                blockedVoiceDown = false;
                Read(voiceKey, voiceSide, true);
            }
            else
            {
                Read(voiceKey, voiceSide, false);
                if (voiceKey != 0 && blockedVoiceKey != null)
                {
                    bool blockedDown = held(voiceKey) ||
                        voiceSide?.CurrentOrNext is { RawDown: true, State: Permit.Capture };
                    if (blockedDown && !blockedVoiceDown && !first)
                    {
                        blockedVoiceDown = true;
                        log.Info("hotkey.blocked", "source=Dictation reason=tts_unsupported");
                        blockedVoiceKey();
                    }
                    else if (!blockedDown) blockedVoiceDown = false;
                    else if (first) blockedVoiceDown = true;
                }
            }
        }
        first = false;
        if (count == 0) { armed = true; return null; }
        if (blocked) log.Debug("hotkey.blocked", "source=Dictation reason=held");
        bool accept = armed && !blocked && count == 1;
        armed = false;
        if (!accept) return null;
        activeKey = key;
        VoiceOutput = voice && key == voiceKey;
        press = candidate;
        polling = polled;
        PressedAt = Environment.TickCount64;
        endedAt = 0;
        via = null;
        Number++;
        log.Info("hotkey.down", $"source=Dictation raw={!polling} press={Number}" +
            (config.CanVoiceOutput || voice ? $" voiceOutput={VoiceOutput}" : ""));
        return Source.Dictation;
    }

    public Permit Check()
    {
        bool down = held(activeKey);
        if (press != null)
        {
            var state = press.Check(Environment.TickCount);
            if (state != Permit.Capture) return End(state, state == Permit.Released ? "raw" : press.InvalidReason);
        }
        // Once Windows reports a held key, a release wins even if its matching
        // window message is still queued. Never switch to a newer raw press.
        if (down) polling = true;
        else if (polling || press == null) return End(Permit.Released, "poll");
        return Permit.Capture;
    }

    Permit End(Permit state, string origin)
    {
        if (via == null)
        {
            endedAt = Environment.TickCount64;
            via = origin;
        }
        return state;
    }
}

internal readonly record struct VoiceStats(int Packets, long ReceivedMs, long SilentMs, int VoicedFrames,
    int Segments, int Gaps, int Discarded, Permit? End)
{
    public string Fields => $"packets={Packets} receivedMs={ReceivedMs} silentMs={SilentMs} voicedFrames={VoicedFrames} segments={Segments} gaps={Gaps} discarded={Discarded}";
}

// Both polling and WASAPI callbacks check authorization. The first close is final for this recorder.
internal sealed class VoiceGate
{
    readonly Utterances phrases;
    readonly Func<Permit> permission;
    readonly bool onRelease, waitForStop;
    readonly Func<long> now;
    readonly AudioBuffer? buffer;
    // The gate lock protects permission, counters and the packet ring. Only the
    // consumer and diagnostic snapshots need the separate processing lock.
    readonly object sync = new(), processing;
    internal const int PacketStallMs = 250;
    const int TimestampToleranceMs = 40;
    const long SampleTicks = TimeSpan.TicksPerSecond / 16000;
    long lastPacketAt, expectedQpc, lastPosition;
    long? maxPacketGapMs, releaseGapMs;
    bool closed, awaitingStop, detailed;
    Permit? endReason;
    long receivedSamples, silentSamples, processedSamples;
    int packets, segments, gaps, clockGaps, discarded, discardedOnGap, rejectedSegment;
    readonly long started;
    bool firstGap;
    long firstPacketMs;

    // Real recorders always use the bounded buffer. Direct replay uses the
    // same consumer synchronously with a caller-controlled packet clock.
    public VoiceGate(IVoiceDetector detector, Action<Clip> emit, Func<Permit> permission, bool onRelease = false,
        SegmentCounter? counter = null, int press = 0, long? pressedAt = null, bool detailed = false,
        bool waitForStop = false, Func<long>? clock = null, bool buffered = false, int bufferMs = 256,
        ITeamPauseAdvisor? pauseAdvisor = null, int minTeamSpeechMs = 0)
    {
        this.permission = permission;
        this.onRelease = onRelease;
        this.waitForStop = (waitForStop || buffered) && onRelease;
        this.detailed = detailed;
        now = clock ?? (static () => Environment.TickCount64);
        started = pressedAt ?? now();
        processing = buffered ? new() : sync;
        phrases = new(detector, clip =>
        {
            lock (sync)
            {
                var state = permission();
                bool approved = onRelease ? endReason == Permit.Released && state == Permit.Released
                    : (!closed || endReason == Permit.Released) && state is Permit.Capture or Permit.Released;
                if (!approved)
                {
                    if (onRelease) endReason = Permit.Invalid;
                    rejectedSegment = clip.Segment;
                    discarded++;
                    return;
                }
                segments++;
            }
            emit(clip);
        }, onRelease, counter, press, pauseAdvisor, minTeamSpeechMs) { Detailed = detailed };
        if (buffered) buffer = new(sync, bufferMs, Consume, CheckIdle);
    }

    public VoiceStats Stats => Snapshot.Stats;
    internal bool HasPackets => Volatile.Read(ref packets) > 0;
    internal bool AwaitingStop { get { lock (sync) return awaitingStop; } }
    internal int Gaps => Volatile.Read(ref gaps) + Volatile.Read(ref clockGaps);
    internal int ShortDropped { get { lock (processing) return phrases.ShortDropped; } }
    internal AudioSnapshot Snapshot => ReadStats(false);

    // A progress report can wait for the next tick. Never block the key and
    // recorder control loop on an in-flight detector call just to log levels.
    internal bool TryReadStats(bool finishWindow, out AudioSnapshot snapshot)
    {
        snapshot = default;
        if (!Monitor.TryEnter(processing)) return false;
        try { snapshot = ReadStats(finishWindow); return true; }
        finally { Monitor.Exit(processing); }
    }

    internal AudioSnapshot ReadStats(bool finishWindow)
    {
        lock (processing)
        lock (sync)
        {
            var snapshot = new AudioSnapshot(new(packets, receivedSamples / 16, silentSamples / 16,
                phrases.VoicedFrames, segments, Gaps, discarded + phrases.ClockDrops, endReason), firstGap,
                firstPacketMs, phrases.Levels, discardedOnGap + phrases.ClockDrops, rejectedSegment,
                phrases.Window, maxPacketGapMs, releaseGapMs, buffer?.PeakBufferedMs ?? 0,
                buffer?.Overruns ?? 0, buffer?.DroppedSamples ?? 0);
            if (finishWindow) phrases.Window = default;
            return snapshot;
        }
    }

    void DropBuffer()
    {
        if (phrases.HasSpeech) discarded++;
        phrases.Discard();
    }

    void SetDetail(bool enabled)
    {
        if (enabled == phrases.Detailed) return;
        phrases.Levels.EndRun(false);
        phrases.Window = default;
        phrases.Detailed = enabled;
    }

    void Consume(AudioPacket packet, ReadOnlySpan<short> pcm)
    {
        lock (processing)
        {
            SetDetail(packet.Detailed);
            if (onRelease && packet.StartSample != processedSamples)
                throw new InvalidOperationException("Non-contiguous microphone samples.");
            if (packet.Gap)
            {
                if (phrases.HasSpeech) discardedOnGap++;
                DropBuffer();
            }
            if (pcm.IsEmpty) return;
            phrases.Gate(true);
            phrases.FeedPacket(pcm, packet.Arrived, packet.Position, packet.Qpc);
            processedSamples = packet.StartSample + pcm.Length;
            Volatile.Write(ref clockGaps, phrases.ClockGaps);
        }
    }

    void CheckIdle(long at)
    {
        lock (processing) phrases.PollAt(at);
    }

    public bool Poll(bool? detailed = null)
    {
        lock (sync)
        {
            if (closed) return false;
            buffer?.Check();
            if (detailed is bool enabled) this.detailed = enabled;
            var at = now();
            if (!Allowed(at)) return false;
            if (buffer == null)
            {
                SetDetail(this.detailed);
                CheckIdle(at);
            }
            else if (!onRelease && packets != 0) buffer.Poll(at);
            return true;
        }
    }

    bool Allowed(long at)
    {
        if (closed) return false;
        var state = permission();
        if (onRelease && at - started > Utterances.MaxPressMs)
            state = Permit.TooLong;
        if (onRelease && state == Permit.Released && packets > 0)
        {
            releaseGapMs = at - lastPacketAt;
            if (releaseGapMs >= PacketStallMs) return Interrupt();
        }
        return state == Permit.Capture || Close(state);
    }

    bool Close(Permit state)
    {
        closed = true;
        endReason = state;
        awaitingStop = waitForStop && state == Permit.Released;
        if (buffer != null) buffer.Stop(discard: !awaitingStop);
        else if (!awaitingStop)
        {
            if (state == Permit.Released) phrases.Gate(false);
            else DropBuffer();
        }
        return false;
    }

    bool Interrupt()
    {
        gaps++;
        return Close(Permit.Gap);
    }

    // No new samples after release. Let the consumer finish only the authorized
    // prefix while the device stops. Late flags can still veto the whole press.
    internal void CompleteRelease()
    {
        lock (sync) if (!awaitingStop) return;
        buffer?.Join();
        lock (processing)
        lock (sync)
        {
            if (!awaitingStop) return;
            buffer?.Check();
            awaitingStop = false;
            // No incoming packets can advance receivedSamples after Close.
            if (processedSamples != receivedSamples)
            {
                Interrupt();
                DropBuffer();
            }
            else if (permission() != Permit.Released)
            {
                endReason = Permit.Invalid;
                DropBuffer();
            }
            else phrases.Gate(false);
        }
    }

    bool MissingAudio(long at, long position, long qpc)
    {
        // Shared mode device positions can use a different native sample rate.
        if (position > 0 && position < lastPosition) return true;
        if (expectedQpc > 0 && qpc > 0)
            return Math.Abs(qpc - expectedQpc) > TimestampToleranceMs * TimeSpan.TicksPerMillisecond;
        return at - lastPacketAt >= PacketStallMs;
    }

    public void Samples(ReadOnlySpan<byte> data, AudioClientBufferFlags flags, long devicePosition, long qpc)
    {
        long end = now();
        lock (sync)
        {
            if (closed && !awaitingStop) return;
            bool gap = (flags & AudioClientBufferFlags.DataDiscontinuity) != 0;
            if ((flags & AudioClientBufferFlags.TimestampError) != 0) qpc = devicePosition = 0;
            if (onRelease && packets > 0)
            {
                if (!closed && !data.IsEmpty)
                    maxPacketGapMs = Math.Max(maxPacketGapMs ?? 0, end - lastPacketAt);
                if (gap || MissingAudio(end, devicePosition, qpc))
                {
                    Interrupt();
                    return;
                }
            }
            if (!Allowed(end) || data.IsEmpty) return;
            var pcm = MemoryMarshal.Cast<byte, short>(data);
            if (++packets == 1) firstPacketMs = end - started;
            if (onRelease)
            {
                lastPacketAt = end;
                lastPosition = devicePosition;
                expectedQpc = qpc > 0 ? qpc + pcm.Length * SampleTicks : 0;
            }
            receivedSamples += pcm.Length;
            if (onRelease && receivedSamples > Utterances.MaxPressMs * 16)
            {
                Close(Permit.TooLong);
                return;
            }
            if (gap)
            {
                gaps++;
                if (packets == 1) firstGap = true;
            }
            bool silent = (flags & AudioClientBufferFlags.Silent) != 0;
            if (silent) silentSamples += pcm.Length;
            var packet = new AudioPacket(receivedSamples - pcm.Length, pcm.Length, end, devicePosition, qpc,
                silent, gap, detailed);
            if (buffer == null) Consume(packet, silent ? new short[pcm.Length] : pcm);
            else if (!buffer.Write(packet, pcm, onRelease))
            {
                if (onRelease) Interrupt();
                else if (!gap) gaps++;
            }
        }
    }

    internal void Drain() => buffer?.Drain();

    public void Discard()
    {
        lock (sync)
        {
            closed = true;
            if (awaitingStop) endReason = Permit.Invalid;
            awaitingStop = false;
            buffer?.Stop(discard: true);
        }
        // Never join while holding the lock needed by the consumer to finish.
        buffer?.Join();
        lock (processing) DropBuffer();
    }
}

internal sealed class AudioLane(bool microphone, Options config, IVoiceDetector detector, Action<Clip, DictationRequest?> emit,
    Action<string> warn, LogScope log, IReplyClipboard clipboard,
    Func<SideButtonListener?>? listen = null, Action<DictationRequest, ReplyPhase>? phaseChanged = null,
    Func<CancellationToken>? voiceOutputToken = null, SarHostClient? sar = null, Action? blockedVoiceKey = null) : IDisposable
{
    public void Dispose() => detector.Dispose();

    string Input => microphone ? "microphone" : "sar_rx";
    readonly SegmentCounter counter = new();
    string audioStage = "endpoint";

    internal static string EndReason(Permit? state) => state switch
    {
        Permit.Released => "released",
        Permit.Invalid => "invalid",
        Permit.TooLong => "too_long", Permit.Gap => "gap", _ => "error"
    };

    public async Task RunAsync(CancellationToken ct)
    {
        if (microphone && !config.DictationEnabled) return;
        if (microphone && !TalkKey.CanDictate(config)) throw new InvalidOperationException();
        using var side = microphone && (TalkKey.IsSideButton(config.DictationKey) ||
            config.SupportsVoiceOutput && TalkKey.IsSideButton(config.EffectiveVoiceOutputKey))
            ? listen?.Invoke() : null;
        var keys = microphone ? new MicrophoneKeys(config, TalkKey.Held, side?.ForKey(config.DictationKey), log,
            side?.ForKey(config.EffectiveVoiceOutputKey), blockedVoiceKey) : null;
        if (microphone)
            log.Debug("hotkey.ready", $"source=Dictation raw={side != null}");
        if(microphone&&config.GameVoiceInputPlan?.Kind==GameDeviceKind.SarTx&&sar!=null)
            sar.SetTranslationGuard(config.DictationKey,config.SupportsVoiceOutput?config.EffectiveVoiceOutputKey:0);
        try
        {
            using var presses = microphone ? new DictationPresses(clipboard, ct) : null;
            while (!ct.IsCancellationRequested)
            {
                if(!microphone&&sar is {CanReceive:false}){await Task.Delay(250,ct);continue;}
                var voiceToken = keys == null ? null : voiceOutputToken?.Invoke();
                var input = keys == null ? Source.Voice : keys.Next(voiceToken);
                if (input == null) { await Task.Delay(10, ct); continue; }
                string trace = $"input={Input} source={input}" + (keys == null ? "" : $" press={keys.Number}");
                audioStage = "endpoint";
                try
                {
                    var request = presses?.Begin(keys!.Number, keys.VoiceOutput, voiceToken.GetValueOrDefault());
                    bool submitted = false;
                    void Submit(Clip clip)
                    {
                        submitted = true;
                        emit(clip, request);
                    }
                    SarHostClient.SpeechReservation? reservation=null;
                    try
                    {
                        if(microphone&&config.GameVoiceInputPlan?.Kind==GameDeviceKind.SarTx&&sar!=null)reservation=sar.ReserveSpeech();
                        else if(microphone&&config.GameVoiceInputPlan?.Kind==GameDeviceKind.SarTx&&AudioHostStartup.Running())
                            throw new InvalidOperationException("Background microphone isolation unconfirmed.");
                        using var guardLife=reservation!=null?CancellationTokenSource.CreateLinkedTokenSource(ct,reservation.Token):null;
                        await RecordAsync(guardLife?.Token??ct,keys,request,Submit,trace);
                    }
                    finally
                    {
                        reservation?.Dispose();
                        // Do not collapse an existing header between consecutive recordings.
                        // After the gate closes, a submitted clip owns the status until translation finishes.
                        if (request != null && !submitted) phaseChanged?.Invoke(request, ReplyPhase.Idle);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    log.Error("audio.failed", ex, $"{trace} audioStage={audioStage}{keys?.EndFields}");
                    warn(microphone ? "麦克风不可用，请检查设备和录音权限。" : "瓦语队友接收不可用，请重新检查语音路线。");
                    await Task.Delay(3000, ct);
                }
            }
        }
        finally
        {
            if(microphone&&sar!=null)try{sar.SetTranslationGuard(0);}catch{}
        }
    }

    async Task RecordAsync(CancellationToken ct, MicrophoneKeys? keys, DictationRequest? request, Action<Clip> submit,
        string trace)
    {
        var recorder = new AudioRecorder(RecorderSlot.Microphone);
        if (!microphone && sar == null) throw new InvalidOperationException("SAR receive not configured.");
        Permit Permission() => ct.IsCancellationRequested || recorder.Failed
            ? Permit.Invalid : keys?.Check() ?? Permit.Capture;

        var state = Permission();
        if (state != Permit.Capture)
        {
            string reason = ct.IsCancellationRequested ? "canceled" : EndReason(state);
            log.Info("audio.skipped", $"{trace} reason={reason} audioStage={audioStage}{keys?.EndFields}");
            if (request is { Current: true } && state == Permit.Released)
                warn("麦克风尚未就绪，请等出现“录音中”再说话。");
            return;
        }

        if (request != null) phaseChanged?.Invoke(request, ReplyPhase.Preparing);
        string id = config.Microphone;
        if (microphone && string.IsNullOrEmpty(id)) throw new InvalidOperationException();
        long started = Environment.TickCount64;
        var adaptive = microphone ? null : new TeamPauseAdaptive();
        var gate = new VoiceGate(detector, submit, Permission, request != null, counter, request?.Press ?? 0,
            keys?.PressedAt, log.Detailed, waitForStop: true, buffered: true, pauseAdvisor: adaptive,
            minTeamSpeechMs: microphone ? 0 : Utterances.MinTeamSpeechMs);
        var reports = new AudioReports(log, trace, microphone);

        bool opened = false, ready = false;
        long nextReport = 0;
        void Observe()
        {
            if (!opened)
            {
                opened = true;
                log.Info("audio.open", $"{trace} ms={Environment.TickCount64 - started}");
            }
            if (!ready && request != null && gate.HasPackets)
            {
                ready = true;
                phaseChanged?.Invoke(request, ReplyPhase.Recording);
            }
            reports.Poll(gate);
            if (!log.Detailed) nextReport = 0;
            else if (nextReport == 0) nextReport = Environment.TickCount64 + 5000;
            else if (Environment.TickCount64 >= nextReport && gate.TryReadStats(!microphone, out var detail))
            {
                log.Debug("audio.stats", $"{trace} {detail.Fields(true, !microphone)}{keys?.EndFields}");
                nextReport = Environment.TickCount64 + 5000;
            }
        }
        try {
            if (microphone) await recorder.RunAsync(id, gate, ct, Observe, log);
            else await sar!.FeedSpeechAsync(gate, ct, Observe,log);
        }
        finally
        {
            audioStage = recorder.Stage;
            bool deviceFailed = gate.AwaitingStop || recorder.Failed;
            gate.Discard();
            var snapshot = gate.Snapshot;
            var stats = snapshot.Stats;
            string reason = ct.IsCancellationRequested ? "canceled" : deviceFailed ? "device" :
                EndReason(stats.End);
            reports.Close(snapshot, reason, keys?.EndFields);
            if (adaptive is { HasData: true })
                log.Info("audio.adaptive", $"{trace} {adaptive.SummaryFields} shortDropped={gate.ShortDropped}");
            if (!deviceFailed && request is { Current: true } && stats.Segments == 0)
                warn(stats.End switch
                {
                    Permit.TooLong => $"单次{config.DictationLabel}限 15 秒，请松开后分句重说。",
                    Permit.Gap => "麦克风录音中断，未复制，请重说。",
                    Permit.Released when stats.Packets == 0 => "麦克风尚未就绪，请等出现“录音中”再说话。",
                    Permit.Released => "未检测到人声，未复制。",
                    _ => $"{config.DictationLabel}已取消，未复制。"
                });
        }
    }
}

internal sealed record VoiceOutputChoice(
    string Id,
    string Label,
    string Adapter,
    bool Virtual,
    bool IsDefault = false)
{
    internal bool Muted { get; init; }
    internal float Volume { get; init; } = 1;
    public string DisplayLabel => Virtual ? $"[虚拟声道] {Label}" : Label;
}

internal enum VoiceOutputState
{
    Ok,
    CloudNotConfigured,
    ModelMissing,
    ModelCorrupted,
    DeviceMissing,
    DeviceMuted,
    PttKeyConflict,
    Unknown
}

internal sealed record VoiceOutputReport(
    VoiceOutputState State,
    string Badge,
    string Title,
    string Guide,
    string Summary,
    string? LogReason)
{
    internal bool Passed => State == VoiceOutputState.Ok;
    internal bool IsWarning => State is not (VoiceOutputState.Ok or VoiceOutputState.Unknown);
}

internal static class VoiceOutputCheck
{
    internal static bool IsVirtualAudioAdapter(string adapter) =>
        adapter.Contains("VoiceMeeter", StringComparison.OrdinalIgnoreCase) ||
        adapter.Contains("Virtual Audio", StringComparison.OrdinalIgnoreCase) ||
        adapter.Contains("Virtual Cable", StringComparison.OrdinalIgnoreCase) ||
        adapter.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);

    internal static bool ValidPtt(Options o)=>TalkKey.ValidPtt(o.GamePttKey)&&!ConflictsWithWayuShortcuts(o,o.GamePttKey);
    static bool ConflictsWithWayuShortcuts(Options o, int key)
    {
        bool Global(int shortcut) => (shortcut & 255) == key || shortcut > 255 && key is 0xA2 or 0xA3;
        return key == o.DictationKey || key == o.EffectiveVoiceOutputKey ||
            key == o.LockKey ||
            o.HistoryEnabled && key == o.HistoryKey || Global(o.PauseKey) || Global(o.AreaKey);
    }

    internal static string? UnsupportedBackendMessage(Options o) =>
        !o.HasSupportedVoiceBackend ? "当前所选语音合成模型暂不支持，请在「模型配置」切换为已支持的合成方式。" :
        o.OutgoingJapanese && !o.UsesCloudVoiceOutput ? "本地轻量模型仅支持英语语音输出，日语输出请在「模型配置 → 日文语音输出」切换为云端合成。" :
        null;

    internal static VoiceOutputReport Evaluate(Options o, TtsModelInspection model,
        IReadOnlyList<VoiceOutputChoice> targets, bool cloudConfigured = false)
    {
        static VoiceOutputReport Block(VoiceOutputState state, string title, string guide, string reason) =>
            new(state, "需处理", title, guide, title + "。" + guide, reason);
        if (!o.HasSupportedVoiceBackend)
            return Block(VoiceOutputState.CloudNotConfigured, "合成方式暂不支持",
                "当前配置中的语音输出后端尚不可用。请明确选择已支持的合成方式；未自动更换厂商。", "tts_backend_unsupported");
        if (o.OutgoingJapanese && !o.UsesCloudVoiceOutput)
            return Block(VoiceOutputState.CloudNotConfigured, "本地轻量模型仅支持英语语音输出",
                "日语输出请切换为云端合成（阿里云百炼、硅基流动、腾讯云或 DeepSeek）；切回英语输出时保留本地配置。", "tts_backend_unsupported");
        if (o.UsesCloudVoiceOutput && !cloudConfigured)
            return Block(VoiceOutputState.CloudNotConfigured, "未配置合成密钥",
                o.OutgoingJapanese
                    ? "请填写所选合成厂商的独立 API 密钥（百炼还需业务空间），或显式导入同厂商配置。"
                    : "请填写所选合成厂商的独立 API 密钥（百炼还需业务空间），或显式导入同厂商配置；也可切换为本地轻量模型。",
                "tts_key_missing");
        if (!o.UsesCloudVoiceOutput && model.Status is TtsModelStatus.Missing or TtsModelStatus.UnconfiguredCatalog)
            return Block(VoiceOutputState.ModelMissing, "未安装英文语音包", "请下载语音包或离线预置。", "tts_model_missing");
        if (!o.UsesCloudVoiceOutput && model.Status == TtsModelStatus.Corrupted)
            return Block(VoiceOutputState.ModelCorrupted, "语音包校验失败", "请重新下载语音包。", "tts_model_invalid");
        if (!targets.Any(d => d.Id.Length > 0))
            return Block(VoiceOutputState.DeviceMissing, "输出设备不可用", "请刷新并选择已启用的播放设备。", "voice_output_missing");
        static bool Usable(VoiceOutputChoice d) => d.Id.Length > 0 && !d.Muted && d.Volume >= TeamListenCheck.MinVolume;
        if (!targets.Any(Usable))
            return Block(VoiceOutputState.DeviceMuted, "输出设备静音或音量不可用", "请在系统声音设置中检查音量。", "voice_output_muted");
        if (o.AutoGamePtt && !ValidPtt(o) && !targets.Any(d => !d.Virtual && Usable(d)))
            return Block(VoiceOutputState.PttKeyConflict, "开麦键与瓦语快捷键冲突", "请设置独立的键盘按键。", "ptt_conflict");
        return new(VoiceOutputState.Ok, "正常", "语音输出已就绪", "可试听当前音色。", "语音输出检测通过。", null);
    }
}
