using System.Diagnostics;

namespace Wayu;

internal sealed class ModelLease<T>(T value, Action<T> release) : IDisposable where T : class, IDisposable
{
    Action<T>? callback = release;
    internal T Value { get; } = value;
    internal static ModelLease<T> Owned(T value) => new(value, static item => item.Dispose());
    public void Dispose() => Interlocked.Exchange(ref callback, null)?.Invoke(Value);
}

internal sealed class ModelPool<T>(Func<T> create, Action<T>? onReturn = null, TimeSpan? idleTimeout = null)
    : IDisposable where T : class, IDisposable
{
    readonly Lock gate = new();
    int generation, inUse;
    bool disposed;
    T? idle;
    System.Threading.Timer? timer;

    internal ModelLease<T> Rent()
    {
        T? item;
        int gen;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            gen = generation;
            item = TakeIdle();
            inUse++;
        }
        try { return new(item ?? create(), value => Return(value, gen)); }
        catch { lock (gate) inUse--; throw; }
    }

    T? TakeIdle()
    {
        timer?.Dispose();
        timer = null;
        var item = idle;
        idle = null;
        return item;
    }

    void Return(T value, int gen)
    {
        bool ready = false, retained = false;
        try
        {
            onReturn?.Invoke(value);
            ready = true;
        }
        finally
        {
            lock (gate)
            {
                inUse--;
                if (ready && !disposed && generation == gen && idle == null)
                {
                    // A callback already queued before Rent must not expire a later lease.
                    System.Threading.Timer? expiry = null;
                    expiry = new(_ =>
                    {
                        T? expired;
                        lock (gate) expired = timer == expiry ? TakeIdle() : null;
                        expired?.Dispose();
                    }, null, idleTimeout ?? TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
                    timer = expiry;
                    idle = value;
                    retained = true;
                }
            }
            if (!retained) value.Dispose();
        }
    }

    void Clear(bool close)
    {
        T? item;
        lock (gate)
        {
            disposed |= close;
            generation++;
            item = TakeIdle();
        }
        item?.Dispose();
    }

    internal void Reset() => Clear(false);
    public void Dispose() => Clear(true);
}

internal enum InputSection { Chat, Audio, VoiceOutput }

internal sealed record ChatGeometry(string Display, int ScreenW, int ScreenH, Region? Chat)
{
    internal static ChatGeometry From(Options o) => new(o.ChatDisplay, o.ScreenW, o.ScreenH, o.Chat);
}

public sealed class LiveSession
{
    readonly Options settings;
    readonly Action<string> status;
    readonly Action<string> warn;
    readonly CancellationToken stop;
    public Translator Translator { get; }

    public LiveSession(Options settings, ModelServices services, Action<Message> show,
        Action<string> status, Action<string> warn, CancellationToken stop)
        : this(settings, services, show, status, warn, stop, null) { }

    internal LiveSession(Options settings, ModelServices services, Action<Message> show,
        Action<string> status, Action<string> warn, CancellationToken stop, LanguagePack? resources)
    {
        this.settings = settings;
        chatGeometry = ChatGeometry.From(settings);
        playbackParams = new(settings.VoiceOutputSpeedPercent, settings.VoiceOutputVolume, settings.VoiceOutputMonitorVolume);
        this.status = status;
        this.warn = warn;
        this.stop = stop;
        voiceOutput = settings.CanVoiceOutput ? new() : null;
        Translator = new(services, show, warn, stop) { Plan = new(settings, resources) };
    }
    internal LogScope Log { get => Translator.Log; init => Translator.Log = value; }
    public long OcrMs { get; private set; }
    public int Scans { get; private set; }
    public int ChatRows { get; private set; }
    long started = Environment.TickCount64;
    int frames, stale, rendered, outside, duplicates, noFrame, unchanged, captureErrors, ocrErrors, stopped;
    int ocrReused, ocrInferred, ocrColored, ocrRetries;
    bool black, retryOcr;
    readonly ChatTailRecovery recovery = new();
    int segments, teamSegments, micSegments;
    public int VoiceSegments => Volatile.Read(ref segments);
    long nextScanLog, nextCaptureError, nextBlackLog, nextOcrError;
    (int Lines, int Parsed, int Eligible) lastScan;
    string state = "";
    void State(string code, string value)
    {
        if (code == state) return;
        state = code;
        Log.Info("capture.state", $"state={code}");
        status(value);
    }

    internal void TrackFrame(SkiaSharp.SKBitmap image, long now)
    {
        frames++;
        var pixels = image.GetPixelSpan();
        bool blank = true;
        for (int i = 0; i + 2 < pixels.Length; i += 4 * 17)
            if (pixels[i] > 10 || pixels[i + 1] > 10 || pixels[i + 2] > 10) { blank = false; break; }
        if (blank && (!black || now >= nextBlackLog))
        {
            Log.Warn("capture.black", $"frame={frames}");
            nextBlackLog = now + 5000;
        }
        else if (!blank && black) Log.Info("capture.recovered", $"frame={frames}");
        if (blank) recovery.Reset();
        black = blank;
    }

    internal Action<ChatAuthor>? ChatAuthorChanged { get; init; }
    internal sealed record PendingChat(ChatTracker.ScanPlan Plan, int Eligible, int Scan, long At);

    void LogScan(int lines, IReadOnlyList<ChatLine> rows, long now, ChatTracker.Alignment match, int added,
        int? candidates, bool changed, int reused, int colored, int? inferred, int? rejected, string tail, OcrReview review)
    {
        int eligible = 0, broadcast = 0, system = 0, party = 0;
        ChatEvidence? tailEvidence = null;
        foreach (var row in rows)
        {
            if (row.Eligible) { eligible++; tailEvidence = row.Evidence; }
            switch (ChatLine.NormalizeChannel(row.Channel))
            {
                case "广播": broadcast++; break;
                case "系统": system++; break;
                case "群组": party++; break;
            }
        }
        // Count completed scans, including quiet ones omitted at normal log level.
        // An idle confirmation reuses the scan and never enters LogScan again.
        if (candidates is int count)
        {
            inferred ??= Math.Min(LocalOcr.MaxLines, count) - reused - colored;
            ocrReused += reused;
            ocrInferred += inferred.Value;
            ocrColored += colored;
        }
        var snapshot = (lines, rows.Count, eligible);
        // Report changes immediately and periodically summarize identical OCR snapshots.
        bool report = Scans == 1 || retryOcr || added != 0 || snapshot != lastScan || now >= nextScanLog ||
            review is OcrReview.Body or OcrReview.Author;
        if (report || Log.Detailed)
        {
            string fields = $"scan={Scans} ms={OcrMs} lines={lines} parsed={rows.Count} eligible={eligible} suppressed={eligible - added} new={added}" +
                $" align={match.Kind} matched={match.Matched} retained={match.Retained} history={match.History} recent={match.Recent} registered={match.Registered} broadcast={broadcast} system={system} party={party} invalid={rows.Count - eligible - broadcast - system - party}";
            if (candidates is int boxes)
                fields += $" frame={frames} trigger={(retryOcr ? "retry" : changed ? "change" : "timer")} boxes={boxes} rejected={rejected ?? (Math.Min(LocalOcr.MaxLines, boxes) - lines)} reused={reused} colored={colored} inferred={inferred}";
            fields += $" tail={tail}";
            if (Log.Detailed) fields += LogScope.Confidence(tailEvidence);
            if (review != OcrReview.None) fields += $" review={review}";
            if (report)
            {
                Log.Info("ocr.scan", fields);
                lastScan = snapshot;
                nextScanLog = now + 5000;
            }
            else Log.Debug("ocr.scan", fields);
        }
    }

    void DispatchRows(ChatTracker tracker, ChatLine[] fresh, long at)
    {
        foreach (var line in fresh)
        {
            ChatRows++;
            var chat = line with { Author = tracker.AttachAuthor(line) };
            _ = Translator.ChatAsync(chat, at, Scans);
        }
    }

    void ReviseBody(ChatAuthor author, ChatLine reading) =>
        _ = Translator.CorrectChatAsync(author, reading, Scans, ChatAuthorChanged);

    void LogRevision(ChatMatchKey old, ChatMatchKey next) => Log.ChatCorrected(Scans, old, next);

    internal void AcceptScan(ChatTracker tracker, int lines, IReadOnlyList<ChatLine> rows, long now,
        int? candidates = null, bool changed = true, int reused = 0, int colored = 0,
        int? inferred = null, int? rejected = null)
    {
        var plan = tracker.Evaluate(rows, settings.ChatNickname);
        AcceptScan(tracker, in plan, lines, rows, now, candidates, changed, reused, colored, inferred, rejected);
    }

    void AcceptScan(ChatTracker tracker, in ChatTracker.ScanPlan plan, int lines, IReadOnlyList<ChatLine> rows, long now,
        int? candidates = null, bool changed = true, int reused = 0, int colored = 0,
        int? inferred = null, int? rejected = null, OcrReview review = OcrReview.None, PendingChat? repeated = null)
    {
        Scans++;
        var fresh = tracker.Commit(in plan, out var match, ChatAuthorChanged, ReviseBody, LogRevision);
        LogScan(lines, rows, now, match, fresh.Length, candidates, changed, reused, colored, inferred, rejected, plan.Tail, review);
        if (repeated != null && fresh.Length != 0) LogConfirmation(repeated, plan, match, now, "repeat");
        DispatchRows(tracker, fresh, repeated?.At ?? now);
    }

    // A confirmation may not have a new image. Only real OCR samples own frame, timing and inference counts.
    void LogConfirmation(PendingChat candidate, in ChatTracker.ScanPlan plan, ChatTracker.Alignment match, long now, string kind)
    {
        if (Log.Writer == null) return;
        var original = candidate.Plan.Keys[^1];
        var chosen = plan.Pending[plan.Accepted - 1];
        string fields = $"scan={Scans} pendingScan={candidate.Scan} confirm={kind} ageMs={now - candidate.At}";
        // On a repeat the confirming scan already reports the registration.
        if (kind != "repeat") fields += $" new=1 registered={match.Registered} retained={match.Retained}";
        if (kind == "append") fields += $" confirmedBy={Scans + 1}";
        if (original.Body != chosen.Body) fields += " change=body";
        else if (original.Channel != chosen.Channel) fields += " change=channel";
        else if (original.FromSelf != chosen.FromSelf || original.Speaker != chosen.Speaker) fields += " change=identity";
        Log.Info("ocr.confirm", fields);
    }

    void CommitPending(ChatTracker tracker, ref PendingChat? pending, long now, bool appended = false)
    {
        if (pending is not { } candidate) return;
        pending = null;
        var fresh = tracker.Commit(candidate.Plan, out var match, ChatAuthorChanged, ReviseBody, LogRevision);
        LogConfirmation(candidate, candidate.Plan, match, now, appended ? "append" : "idle");
        DispatchRows(tracker, fresh, candidate.At);
    }

    internal void ProcessChatScan(ChatTracker tracker, ref PendingChat? pending, OcrScan scan,
        IReadOnlyList<ChatLine> rows, long now, bool changed, SkiaSharp.SKBitmap? image = null)
    {
        int lines = scan.Rows.Count(row => row.Text.Length != 0);
        int eligible = 0;
        foreach (var row in rows)
            if (row.Eligible) eligible++;
        var plan = tracker.Evaluate(rows, settings.ChatNickname, pending?.Plan.Keys);
        if (image != null && !black)
        {
            // A visually verified former tail goes through the same append confirmation
            // and history check as a normally decoded pending row.
            var recovered = recovery.Observe(tracker, plan, pending != null, scan, rows, image,
                settings.ChatNickname, now, Scans + 1);
            pending ??= recovered;
        }
        else recovery.Reset();
        bool sameTail = false;
        if (plan.EmitTail && pending is { } previous)
        {
            var previousKey = tracker.PendingReading(previous.Plan.Keys, plan.Keys, settings.ChatNickname);
            sameTail = ChatTracker.SameCandidate(previousKey, plan.Keys[^1]);
            bool appended = ContainsPreviousTail(in plan, previousKey);
            if (appended && previousKey.Body != plan.Keys[^1].Body) sameTail = false;
            // Only a new row before the new tail can confirm the previous frame.
            // A matching row in an aligned history fragment is not evidence of an append.
            if (sameTail ? eligible > previous.Eligible : appended)
            {
                // Carry the stronger identity into the original occurrence before dispatch.
                previous.Plan.Pending[previous.Plan.Accepted - 1] = previousKey;
                if (previousKey.Reading != null) previous.Plan.Players[^1] = previousKey.Reading;
                CommitPending(tracker, ref pending, now, appended: true);
                // Re-evaluate against the updated history before holding or committing this scan.
                plan = tracker.Evaluate(rows, settings.ChatNickname);
            }
        }
        if (!sameTail && pending != null && Log.Detailed)
            Log.Debug("ocr.discard", $"scan={pending.Scan} ageMs={now - pending.At} reason={(plan.EmitTail ? "replaced" : "unconfirmed")}");
        if (plan.EmitTail && !sameTail)
        {
            pending = new(plan, eligible, ++Scans, now);
            LogScan(lines, rows, now, tracker.PreviewPending(in plan), 0,
                scan.Candidates, changed, scan.Reused, scan.Filtered, scan.Inferred, scan.Rejected, plan.Tail, scan.Review);
            return;
        }
        var repeated = sameTail ? pending : null;
        pending = null;
        AcceptScan(tracker, in plan, lines, rows, now,
            scan.Candidates, changed, scan.Reused, scan.Filtered, scan.Inferred, scan.Rejected, scan.Review, repeated);
    }

    static bool ContainsPreviousTail(in ChatTracker.ScanPlan plan, ChatMatchKey previous)
    {
        for (int i = 0; i < plan.Accepted - 1; i++)
            if (ChatTracker.SameCandidate(previous, plan.Pending[i])) return true;
        return false;
    }

    internal void CaptionRendered(Message message, int slot, bool overlay, bool duplicate = false,
        bool previewVisible = false, bool inHistory = false, bool partial = false)
    {
        if (partial)
        {
            if (Log.Writer == null) return;
            long partialNow = Environment.TickCount64;
            long partialLatency = Math.Max(0, partialNow - (message.SoundEnd ?? message.At));
            string partialExtra = message.ReadyAt > 0 ? $" dispatchMs={Math.Max(0, partialNow - message.ReadyAt)}" : "";
            Log.Info("caption.render", $"msg={message.Id} source={message.Source} slot={slot} latencyMs={partialLatency} overlay={overlay} duplicate=False self={message.FromSelf} previewVisible={previewVisible} partial=True{partialExtra}{message.CaptureTrace}");
            return;
        }
        if (slot < 0) outside++;
        else if (duplicate) duplicates++;
        else rendered++;
        if (Log.Writer == null) return;
        long now = Environment.TickCount64;
        long latency = Math.Max(0, now - (message.SoundEnd ?? message.At));
        string extra = message.Source == Source.Chat ? $" channel={LogScope.Channel(message.Channel)}" +
            $" allLabel={message.Channel != null && ChatLine.NormalizeChannel(message.Channel) == "全体"}" : "";
        var stats = Translator.Diagnostics![message.Source];
        if (slot < 0)
        {
            stats.Outside++;
            extra += $" reason={(message.Source == Source.Dictation ? "history_open" : inHistory ? "history" : "evicted")}";
        }
        else if (!duplicate)
        {
            stats.Rendered++;
            stats.Latency.Add(latency);
        }
        if (message.ReadyAt > 0)
        {
            long dispatch = Math.Max(0, now - message.ReadyAt);
            if (!duplicate) stats.Dispatch.Add(dispatch);
            extra += $" dispatchMs={dispatch}";
        }
        Log.Info("caption.render", $"msg={message.Id} source={message.Source} slot={slot} latencyMs={latency} overlay={overlay} duplicate={duplicate} self={message.FromSelf} previewVisible={previewVisible}{extra}{message.CaptureTrace}");
    }

    internal void LogStop()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0 || Log.Writer == null) return;
        var metrics = Translator.Stats;
        Log.Info("session.stop", $"scans={Scans} chat={ChatRows} voice={VoiceSegments} requests={metrics.Calls} audioMs={metrics.AudioMs} dropped={metrics.Dropped}" +
            $" durationMs={Environment.TickCount64 - started} frames={frames} stale={stale} rendered={rendered} outside={outside} duplicates={duplicates} {Translator.Summary}" +
            $" teamSegments={teamSegments} micSegments={micSegments} noFrame={noFrame} unchanged={unchanged} captureErrors={captureErrors} ocrErrors={ocrErrors}" +
            $" ocrReused={ocrReused} ocrInferred={ocrInferred} ocrColored={ocrColored} ocrRetries={ocrRetries} {Translator.ModelSummary}");
        Translator.Diagnostics!.Finish(Log, () =>
        {
            Log.Info("session.scheduler", Translator.SchedulerSummary);
            Log.Info("session.complete",
                $"durationMs={Environment.TickCount64 - started} {Translator.Summary} {Translator.ModelSummary}");
        });
    }

    internal bool ReadsChat => settings.ReadsChat;
    internal bool ReadsTeam => settings.TeamVoiceEnabled;
    internal bool ReadsMicrophone => settings.NeedsMicrophone;
    internal bool ReadsVoice => ReadsTeam || ReadsMicrophone;
    volatile CancellationTokenSource? voiceOutput;
    volatile ISpeechSynthesizer? activeTts;
    internal bool VoiceOutputSupported => settings.CanVoiceOutput;
    internal CancellationToken VoiceOutputToken => voiceOutput?.Token ?? new(canceled: true);
    internal bool VoiceOutputEnabled
    {
        get => voiceOutput != null;
        set
        {
            if (value && VoiceOutputSupported) voiceOutput ??= new();
            else Interlocked.Exchange(ref voiceOutput, null)?.Cancel();
        }
    }
    internal SarHostClient? SarHost { get; init; }
    internal Func<ISpeechSynthesizer>? CreateTts { get; init; }
    internal ISpeechSynthesizer? ReplySynthesizer { get; init; }
    internal VoiceDelivery? Delivery { get; init; }
    VoicePlaybackParams playbackParams;
    internal VoicePlaybackParams Playback
    {
        get => Volatile.Read(ref playbackParams);
        set
        {
            Volatile.Write(ref playbackParams, value);
            if (Delivery != null) Delivery.Playback = value;
        }
    }
    internal bool? StreamingVoice { get; init; }
    internal VoiceSynthesisCache? VoiceCache { get; init; }
    internal string? VoiceUnavailableReason { get; init; }
    internal Action<string>? VoiceUnavailableNotice { get; init; }
    internal Action<long, VoiceOutputResult>? ReplyVoiceFinished { get; init; }
    internal IReplyClipboard ReplyClipboard { get; init; } = new WindowsReplyClipboard(0);
    internal Func<SideButtonListener?>? ListenForSideButton { get; init; }
    internal Action<DictationRequest, ReplyPhase>? ReplyPhaseChanged { get; init; }
    internal Func<SileroModel, IVoiceDetector> CreateDetector { get; init; } = model => model.CreateDetector();
    internal Func<AudioLane, CancellationToken, Task> RunAudio { get; init; } = (lane, token) => lane.RunAsync(token);
    internal Func<string, CaptureScreen?> FindScreen { get; init; } = CaptureScreen.Find;
    internal Func<CaptureScreen, Region, ICaptureFeed> OpenCapture { get; init; } =
        (screen, box) => new DxgiCapture(screen, box);
    internal Func<ModelLease<LocalOcr>>? RentOcr { get; init; }
    internal Func<ModelLease<SileroModel>>? RentVoice { get; init; }
    internal Func<LocalOcr> CreateOcr { get; init; } = () => new LocalOcr();
    internal Func<SileroModel> CreateVoice { get; init; } = () => new SileroModel();

    internal async Task TranslateReplyAsync(Clip clip, DictationRequest request)
    {
        if (!request.Current) { Translator.CancelSegment(clip, request); return; }
        ReplyPhaseChanged?.Invoke(request, ReplyPhase.Translating);
        try
        {
            // Display and copy the reply before optional speech synthesis.
            (long Id, string Text, bool Command)? output = null;
            var reply = Translator.DictateAsync(clip, request,
                (id, text, command) => output = (id, text, command));
            clip = null!; // Only the recognizer still needs the waveform.
            await reply;
            if (output is { } ready && request.Current && request.VoiceOutput && VoiceOutputEnabled &&
                !request.VoiceOutputToken.IsCancellationRequested && (activeTts ?? ReplySynthesizer) is { } synth &&
                Delivery is { } delivery)
                await SpeakReplyAsync(ready.Id, ready.Text, ready.Command, request, synth, delivery);
            else if (output is { } readyUnsupported && request.Current && !VoiceOutputEnabled &&
                VoiceUnavailableReason != null && settings.EffectiveVoiceOutputKey == settings.DictationKey)
            {
                ReplyVoiceFinished?.Invoke(readyUnsupported.Id, VoiceOutputResult.UnsupportedBackend);
                Translator.TransientWarning?.Invoke(VoiceUnavailableReason);
            }
        }
        finally { ReplyPhaseChanged?.Invoke(request, ReplyPhase.Idle); }
    }

    async Task SpeakReplyAsync(long id, string text, bool command, DictationRequest request, ISpeechSynthesizer synth, VoiceDelivery delivery)
    {
        var playbackParams = Playback;
        string trace = $"msg={id} source=Dictation press={request.Press}";
        string normalized = command ? "" : TtsTextNormalizer.Normalize(text, settings.OutgoingJapanese);
        if (normalized.Length == 0)
        {
            Log.Info("tts.skipped", $"{trace} reason={(command ? "command" : "voice_output_empty")}");
            ReplyVoiceFinished?.Invoke(id, command ? VoiceOutputResult.SkippedCommand : VoiceOutputResult.SkippedEmpty);
            return;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, request.VoiceOutputToken, stop);
        var ct = linked.Token;
        string stage = "tts";string? gameEpoch=delivery.CaptureGameEpoch();
        var stats = Translator.Diagnostics?[Source.Dictation];
        try
        {
            ct.ThrowIfCancellationRequested();
            if(delivery is {CanDeliver:false})
            {
                var unavailable=delivery.Unavailable();
                Log.Info("tts.delivery",$"{trace} {unavailable.Fields}");
                if(request.Current)ReplyVoiceFinished?.Invoke(id,unavailable.Summary);
                return;
            }
            ReplyPhaseChanged?.Invoke(request, ReplyPhase.Speaking);
            long start = Environment.TickCount64;
            var key = VoiceSynthesisCache.KeyFor(settings, normalized, playbackParams);
            string fields = $"{trace} ttsBackend={key.Backend} ttsModel={key.ModelId}";
            SynthesizedAudio audio = default;
            bool cached = VoiceCache?.TryGet(key, out audio) == true;
            if (!cached)
            {
                Log.Info("tts.start", $"{fields} ttsCached=False ttsChars={normalized.Length} ttsChunks={TtsTextNormalizer.SplitChunks(normalized).Length}");
                ct.ThrowIfCancellationRequested();
                if (synth.IsCloud) Interlocked.Increment(ref Translator.CloudRequests);
                if(delivery.CanStream(StreamingVoice,key,synth))
                {
                    var streamResult=await delivery.PlayStreamAsync((IStreamingSpeechSynthesizer)synth,key,VoiceCache,
                        (down,forced)=>Log.Info(down?"tts.ptt_down":"tts.ptt_up",$"{trace} forced={forced}"),ct,gameEpoch,
                        (tx,ex)=>Log.Error(tx?"tts.game_failed":"tts.local_failed",ex,$"{trace} stage=tts_play"),
                        ()=>Log.Debug("tts.render_compat",$"{trace} enabled=True"),m=>{
                            Log.Info("tts.stream",$"{fields} {m.Fields}");
                            if(m.SynthDoneMs>=0)stats?.TtsSynth.Add(m.SynthDoneMs);
                            if(m.FirstOutputMs>=0)stats?.TtsPlay.Add(m.PlayDoneMs-m.FirstOutputMs);
                        }, playbackParams);
                    Log.Info("tts.delivery",$"{trace} {streamResult.Fields}");
                    if(stats!=null)
                    {
                        if(streamResult.AnyCompleted)Interlocked.Increment(ref stats.TtsPlayed);
                        else Interlocked.Increment(ref stats.TtsFailed);
                    }
                    if(request.Current)ReplyVoiceFinished?.Invoke(id,streamResult.Summary);
                    return;
                }
                audio = await synth.SynthesizeAsync(normalized, new(key.VoiceId, key.SpeedPercent, key.Japan), ct);
                ct.ThrowIfCancellationRequested();
                if (audio.IsEmpty)
                {
                    Log.Info("tts.skipped", $"{trace} reason=voice_output_empty");
                    ReplyVoiceFinished?.Invoke(id, VoiceOutputResult.SkippedEmpty);
                    return;
                }
                VoiceCache?.Put(key, audio);
            }
            else if (stats != null) Interlocked.Increment(ref stats.TtsCachedCount);
            long ms = Environment.TickCount64 - start;
            stats?.TtsSynth.Add(ms);
            Log.Info("tts.ok", $"{fields} ms={ms} audioMs={audio.DurationMs} ttsCached={cached}" +
                (!cached && synth is ICloudSpeechSynthesizer cloud ? cloud.LastUsage.Fields+cloud.LastPayload.Fields : ""));
            stage = "tts_play";
            ct.ThrowIfCancellationRequested();
            start=Environment.TickCount64;
            var result=await delivery.PlayAsync(audio,(down,forced)=>Log.Info(down?"tts.ptt_down":"tts.ptt_up",$"{trace} forced={forced}"),ct,gameEpoch,
                (tx,ex)=>Log.Error(tx?"tts.game_failed":"tts.local_failed",ex,
                    $"{trace} stage={(!tx&&ex.Data["renderStage"] is string stage?stage:"tts_play")}"),
                ()=>Log.Debug("tts.render_compat",$"{trace} enabled=True"), playback: playbackParams);
            Log.Info("tts.delivery",$"{trace} {result.Fields}");
            stats?.TtsPlay.Add(Environment.TickCount64-start);
            if(stats!=null)
            {
                if(result.AnyCompleted)Interlocked.Increment(ref stats.TtsPlayed);
                else Interlocked.Increment(ref stats.TtsFailed);
            }
            if(request.Current)ReplyVoiceFinished?.Invoke(id,result.Summary);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            Log.Info("tts.canceled", $"{trace} stage={stage} reason={request.VoiceCancelReason}");
            if (stats != null) Interlocked.Increment(ref stats.TtsCanceled);
            if (request.Current) ReplyVoiceFinished?.Invoke(id, VoiceOutputResult.Canceled);
        }
        catch (Exception ex)
        {
            Log.Error("tts.failed", ex, $"{trace} stage={stage}"+(synth as ICloudSpeechSynthesizer)?.LastPayload.Fields);
            if (stats != null) Interlocked.Increment(ref stats.TtsFailed);
            if (request.Current)
            {
                ReplyVoiceFinished?.Invoke(id, VoiceOutputResult.Failed);
                Translator.TransientWarning?.Invoke(stage == "tts" && synth.IsCloud ? $"{VoiceTtsBackends.Name(settings.VoiceOutputBackend)}语音合成失败，请检查配置和网络。" : $"{settings.TargetLanguageLabel}语音播报失败，请检查输出设备。");
            }
        }
    }

    internal Task SubmitSegment(Clip clip, DictationRequest? request, CancellationToken ct)
    {
        Interlocked.Increment(ref segments);
        if (request == null) Interlocked.Increment(ref teamSegments);
        else Interlocked.Increment(ref micSegments);
        var diagnostics = Translator.Diagnostics;
        var work = diagnostics?.Track();
        // Always let the scheduled worker observe cancellation, even before a
        // message ID exists. No formatting or log writes on the WASAPI thread.
        long queued = diagnostics == null ? 0 : Stopwatch.GetTimestamp();
        return Task.Run(async () =>
        {
            using (work)
            {
                diagnostics?[request == null ? Source.Voice : Source.Dictation]
                    .WorkerQueue.Add((long)Stopwatch.GetElapsedTime(queued).TotalMilliseconds);
                clip.LogSegment(Log);
                if (ct.IsCancellationRequested || request is { Current: false })
                    Translator.CancelSegment(clip, request);
                else
                {
                    var pending = request == null ? Translator.VoiceAsync(clip) : TranslateReplyAsync(clip, request);
                    clip = null!; // Do not retain another reference in the dispatch closure.
                    await pending;
                }
            }
        });
    }

    internal sealed class InputException(InputSection section, string message) : Exception(message)
    {
        internal InputException(bool chat, string message) : this(chat ? InputSection.Chat : InputSection.Audio, message) { }
        internal InputSection Section { get; } = section;
        internal bool Chat => Section == InputSection.Chat;
    }

    // One owner from the first successful allocation until all workers have exited.
    // The chat loop can replace a lost feed without leaving a second owner behind.
    internal sealed class PreparedInputs(LogScope log = default) : IDisposable, IAsyncDisposable
    {
        internal long LoadMs;
        internal ISpeechSynthesizer? Tts;
        internal ModelLease<SileroModel>? Voice;
        internal ModelLease<LocalOcr>? Ocr;
        internal (CaptureScreen Screen, Region Box)? Geometry;
        internal ICaptureFeed? Feed;

        internal void CloseFeed()
        {
            var old = Feed;
            Feed = null;
            try { old?.Dispose(); }
            catch (Exception ex) { log.Error("capture.close_failed", ex); }
        }

        public void Dispose()
        {
            CloseFeed();
            try { Interlocked.Exchange(ref Ocr, null)?.Dispose(); }
            finally
            {
                try { Interlocked.Exchange(ref Voice, null)?.Dispose(); }
                finally { Interlocked.Exchange(ref Tts, null)?.Dispose(); }
            }
        }

        public ValueTask DisposeAsync() => new(Task.Run(Dispose));
    }

    internal PreparedInputs PrepareInputs() => LoadInputs(preflight: true);

    PreparedInputs LoadInputs(bool preflight)
    {
        long loading = Environment.TickCount64;
        var inputs = new PreparedInputs(Log);
        try
        {
            stop.ThrowIfCancellationRequested();
            void LoadOutput()
            {
                try { inputs.Tts = LoadTts(preflight); }
                catch (InputException ex) when (Delivery != null && ex.Section == InputSection.VoiceOutput && !stop.IsCancellationRequested)
                { VoiceOutputEnabled = false; }
            }

            List<Action> loaders = [];
            if (ReadsVoice) loaders.Add(() => inputs.Voice = LoadVoice(preflight));
            if (settings.CanVoiceOutput) loaders.Add(LoadOutput);
            if (ReadsChat) loaders.Add(() => inputs.Ocr = LoadOcr(preflight));
            if (loaders.Count == 1) loaders[0]();
            else if (loaders.Count > 1)
            {
                // Each worker owns one slot. Join all before cleanup, then replay failures in input order.
                var tasks = loaders.Select(action => Task.Run(action)).ToArray();
                try { Task.WhenAll(tasks).GetAwaiter().GetResult(); }
                catch
                {
                    foreach (var task in tasks) task.GetAwaiter().GetResult();
                    throw;
                }
            }
            stop.ThrowIfCancellationRequested();
            if (preflight && ReadsChat)
            {
                PrepareCapture(inputs);
                stop.ThrowIfCancellationRequested();
            }
            inputs.LoadMs = Environment.TickCount64 - loading;
            return inputs;
        }
        catch
        {
            inputs.Dispose();
            throw;
        }
    }

    void PrepareCapture(PreparedInputs inputs)
    {
        try
        {
            var screen = FindScreen(settings.ChatDisplay) ?? throw new CaptureUnavailableException("target_missing");
            if (screen.Resolve(settings) is not { } box)
            {
                var area = Volatile.Read(ref chatGeometry);
                Log.Warn("capture.mismatch", $"screen={screen.Width}x{screen.Height} calibrated={area.ScreenW}x{area.ScreenH}");
                throw new CaptureUnavailableException("size_changed");
            }
            // Opening duplication validates the device. Leave the first frame to the live session.
            inputs.Feed = OpenCapture(screen, box);
            inputs.Geometry = (screen, box);
            // F4 may arrive between preflight and the first iteration of the reader.
            lock (captureGate) readingChat = true;
        }
        catch (Exception ex)
        {
            Log.Error("capture.failed", ex);
            throw new InputException(true, (ex as CaptureUnavailableException)?.DiagnosticReason switch
            {
                "target_missing" => "找不到聊天区域所在的显示器。请连接显示器，或在「文字聊天」中重新框选。",
                "size_changed" => "聊天区域与当前分辨率不符。请在「文字聊天」中重新框选或恢复预设。",
                "unsupported" => "当前显示器不支持文字采集。请换用横向显示器重新框选，或关闭文字聊天。",
                _ => "无法启动屏幕采集。请检查显示器连接后重试，或关闭文字聊天。"
            });
        }
    }

    public async Task RunAsync()
    {
        State("loading", "正在加载本地模块");
        await using var inputs = LoadInputs(preflight: false);
        await RunAsync(inputs);
    }

    internal async Task RunAsync(PreparedInputs prepared)
    {
        stop.ThrowIfCancellationRequested();
        activeTts = prepared.Tts ?? ReplySynthesizer;
        try { await RunWorkersAsync(prepared); }
        finally { VoiceOutputEnabled = false; activeTts = null; }
    }

    async Task RunWorkersAsync(PreparedInputs prepared)
    {
        started = Environment.TickCount64;
        var plan = Translator.Plan;
        var data = plan.Resources.Data;
        string resource = $"pack={plan.State} revision={data.Revision} feishu={data.Feishu} japan={plan.OutgoingJapanese} listenJapanese={plan.IncomingJapanese} terms={data.Rows.Length} phrases={data.Phrases?.Length ?? 0} callouts={plan.Resources.Callouts.RuleCount}";
        if (plan.State is "builtin" or "updated") Log.Info("language.loaded", resource);
        else Log.Warn("language.fallback", resource);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var ct = lifetime.Token;
        var model = prepared.Voice?.Value;
        var ocr = prepared.Ocr?.Value;
        Log.Info("session.loaded", $"ocr={ocr != null} vad={model != null} ms={prepared.LoadMs}");
        var tasks = new List<Task>();
        if (model != null)
        {
            void Submit(Clip clip, DictationRequest? request) => _ = SubmitSegment(clip, request, ct);
            if (ocr == null) State("listening", ReadsTeam ? "语音翻译中" : "等待按键");
            AudioLane Lane(bool microphone)
            {
                var detector = CreateDetector(model);
                try
                {
                    Action? blockedVoice = microphone && VoiceUnavailableReason != null
                        ? () =>
                        {
                            Translator.TransientWarning?.Invoke(VoiceUnavailableReason);
                            VoiceUnavailableNotice?.Invoke(VoiceUnavailableReason);
                        }
                        : null;
                    return new(microphone, settings, detector, Submit, warn, Log, ReplyClipboard,
                        ListenForSideButton, ReplyPhaseChanged, () => VoiceOutputToken, SarHost, blockedVoice);
                }
                catch { detector.Dispose(); throw; }
            }

            async Task Capture(AudioLane lane)
            {
                using (lane) await RunAudio(lane, ct);
            }

            // Build both before starting either worker, so setup failure cannot orphan a capture.
            var team = ReadsTeam ? Lane(false) : null;
            AudioLane? mic;
            try { mic = ReadsMicrophone ? Lane(true) : null; }
            catch { team?.Dispose(); throw; }
            if (team != null) tasks.Add(Capture(team));
            if (mic != null) tasks.Add(Capture(mic));
        }
        if (ocr != null) tasks.Add(ReadChatAsync(ocr, prepared, ct));
        if (tasks.Count == 0) return;
        // Join the capture workers before disposing either inference session.
        await Task.WhenAny(tasks);
        try { await lifetime.CancelAsync(); }
        finally { await Task.WhenAll(tasks); }
    }

    ISpeechSynthesizer LoadTts(bool preflight)
    {
        long start = Environment.TickCount64;
        string pack = settings.UsesCloudVoiceOutput ? $"ttsBackend={settings.VoiceOutputBackend}" : $"ttsPack={VoiceTtsCatalog.LocalPackId}";
        try
        {
            if (settings.OutgoingJapanese && !settings.UsesCloudVoiceOutput)
                throw new HubException("本地轻量模型仅支持英语语音输出，日语输出请切换云端合成。", reason: "tts_backend_unsupported");
            var tts = CreateTts?.Invoke() ?? (!settings.UsesCloudVoiceOutput && TtsModelStore.Default.Inspect(true) is
                { Status: TtsModelStatus.Ready, Directory: { } dir } ? new KittenTtsSynthesizer(dir) : throw new InvalidOperationException());
            if (!tts.IsCloud) Log.Info("tts.loaded", $"{pack} voiceId={settings.VoiceOutputVoice} ms={Environment.TickCount64 - start}");
            return tts;
        }
        catch (Exception ex)
        {
            Log.Error("tts.load_failed", ex, pack);
            if (preflight) throw new InputException(InputSection.VoiceOutput,
                settings.OutgoingJapanese && !settings.UsesCloudVoiceOutput ? "本地轻量模型仅支持英语语音输出，日语输出请在「模型配置 → 日文语音输出」切换云端合成。" :
                settings.UsesCloudVoiceOutput ? "请检查所选语音合成配置。" : "本地英文语音模型加载失败，请在「模型配置 → 英文语音输出」重新下载或检查语音包。");
            throw;
        }
    }

    ModelLease<SileroModel>? LoadVoice(bool preflight)
    {
        if (!ReadsVoice) return null;
        try { return RentVoice?.Invoke() ?? ModelLease<SileroModel>.Owned(CreateVoice()); }
        catch (Exception ex)
        {
            Log.Error("vad.load_failed", ex);
            if (preflight) throw new InputException(false, "本地语音模型加载失败。请重新安装瓦语或完整解压安装包。");
            throw;
        }
    }

    ModelLease<LocalOcr>? LoadOcr(bool preflight)
    {
        if (!ReadsChat) return null;
        try { return RentOcr?.Invoke() ?? ModelLease<LocalOcr>.Owned(CreateOcr()); }
        catch (Exception ex)
        {
            Log.Error("ocr.load_failed", ex);
            if (preflight) throw new InputException(true, "本地文字模型加载失败。请重新安装瓦语或完整解压安装包。");
            if (!ReadsVoice) throw;
            warn("本地文字模型加载失败，语音仍可使用。");
            return null;
        }
    }

    ChatGeometry chatGeometry;
    readonly object captureGate = new();
    bool readingChat;
    TaskCompletionSource? paused, resume;

    internal Task PauseChatCaptureAsync(CancellationToken ct = default)
    {
        lock (captureGate)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
            if (!ReadsChat) return Task.CompletedTask;
            resume ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            paused ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!readingChat) paused.TrySetResult();
            return paused.Task.WaitAsync(ct);
        }
    }

    internal void ResumeChatCapture(ChatGeometry? updated)
    {
        lock (captureGate)
        {
            if (updated != null) Volatile.Write(ref chatGeometry, updated);
            resume?.TrySetResult();
            paused?.TrySetResult();
            paused = resume = null;
        }
    }

    async Task ReadChatAsync(LocalOcr ocr, PreparedInputs inputs, CancellationToken ct)
    {
        lock (captureGate) readingChat = true;
        var current = Volatile.Read(ref chatGeometry);
        var area = settings with { ChatDisplay=current.Display, ScreenW=current.ScreenW, ScreenH=current.ScreenH, Chat=current.Chat };
        var geometry = inputs.Geometry;
        var changes = new FrameChanges();
        var tracker = new ChatTracker();
        long lastRead = 0, reportAt = started + 5000;
        PendingChat? pending = null;

        void DiscardPending(string reason)
        {
            if (pending != null && Log.Detailed)
                Log.Debug("ocr.discard", $"scan={pending.Scan} reason={reason}");
            pending = null;
        }

        void CloseCapture()
        {
            recovery.Reset();
            retryOcr = false;
            DiscardPending(ct.IsCancellationRequested ? "canceled" : "reset");
            if (inputs.Feed != null) ocr.ClearCache();
            inputs.CloseFeed();
        }

        try
        {
            if (geometry is { } initial) LogGeometry(initial.Screen, initial.Box);
            while (!ct.IsCancellationRequested)
            {
                Task? wait;
                lock (captureGate) wait = resume?.Task;
                if (wait != null)
                {
                    CloseCapture();
                    geometry = null;
                    lock (captureGate) if (resume?.Task == wait) paused?.TrySetResult();
                    await wait.WaitAsync(ct);
                    continue;
                }
                var next = Volatile.Read(ref chatGeometry);
                if (next != current)
                {
                    current = next;
                    area = settings with { ChatDisplay=next.Display, ScreenW=next.ScreenW, ScreenH=next.ScreenH, Chat=next.Chat };
                }
                long now = Environment.TickCount64;
                int interval = 100;
                try
                {
                    var screen = FindScreen(area.ChatDisplay);
                    if (screen == null || screen.Resolve(area) is not { } box)
                    {
                        CloseCapture();
                        geometry = null;
                        if (screen != null && state != "resolution_mismatch")
                            Log.Warn("capture.mismatch", $"screen={screen.Width}x{screen.Height} calibrated={area.ScreenW}x{area.ScreenH}");
                        State(screen == null ? "screen_missing" : "resolution_mismatch",
                            (screen == null ? "显示器已断开" : "请重新框选") + (ReadsVoice ? " · 语音运行中" : ""));
                        interval = 500;
                        continue;
                    }

                    if (geometry != (screen, box))
                    {
                        CloseCapture();
                        geometry = (screen, box);
                        LogGeometry(screen, box);
                    }

                    if (inputs.Feed == null)
                    {
                        inputs.Feed = OpenCapture(screen, box);
                        changes = new();
                        lastRead = 0;
                    }

                    State("reading", ReadsVoice ? "文字与语音翻译中" : "文字翻译中");
                    recovery.Expire(now);
                    using var image = inputs.Feed.Read();
                    ct.ThrowIfCancellationRequested();
                    if (image == null)
                    {
                        noFrame++;
                        // Silence after an unreadable frame cannot confirm its predecessor.
                        if (retryOcr) { DiscardPending("unconfirmed"); continue; }
                        // DXGI goes quiet on an unchanged display; confirm a pending tail
                        // after one polling cycle without needing another frame or OCR scan.
                        if (pending != null && now - pending.At >= 180)
                            CommitPending(tracker, ref pending, now);
                        continue;
                    }

                    TrackFrame(image, now);
                    bool changed = changes.Changed(image);
                    if (changed || retryOcr || now - lastRead > 1800)
                    {
                        lastRead = now;
                        string stage = "recognize";
                        try
                        {
                            var timer = Stopwatch.StartNew();
                            if (retryOcr) ocrRetries++;
                            var mode = retryOcr ? OcrCacheMode.BypassAll :
                                pending != null || !changed ? OcrCacheMode.ExactOnly : OcrCacheMode.Normal;
                            var scan = ocr.ReadDetailed(image, ct, cacheMode: mode);
                            stage = "parse";
                            var rows = ChatParser.Parse(scan.Rows);
                            stage = "review";
                            (scan, rows) = ocr.RefineTail(scan, rows, settings.ChatNickname, ct);
                            stage = "align";
                            OcrMs = timer.ElapsedMilliseconds;
                            ct.ThrowIfCancellationRequested();
                            CaptureScreen.InvalidateCache();
                            if (FindScreen(area.ChatDisplay) != screen)
                            {
                                CloseCapture();
                                geometry = null;
                                stale++;
                                Log.Info("ocr.stale", $"scan={++Scans} frame={frames} ms={OcrMs}");
                            }
                            else
                            {
                                ProcessChatScan(tracker, ref pending, scan, rows, now, changed, image);
                                retryOcr = false;
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            ct.ThrowIfCancellationRequested();
                            recovery.Reset();
                            // Changed() already consumed the new outline. Force one scan on
                            // the next actual frame, then use normal change/timer polling if
                            // it also fails. Only that next frame can still prove an append.
                            if (retryOcr || black || stage == "align") DiscardPending("unconfirmed");
                            retryOcr = !retryOcr;
                            ocrErrors++;
                            if (now >= nextOcrError)
                            {
                                Log.Error("ocr.failed", ex, $"stage={stage} frame={frames} ocrErrors={ocrErrors}");
                                nextOcrError = now + 5000;
                                warn("文字识别失败，请检查聊天区域。");
                            }
                        }
                    }
                    else
                    {
                        unchanged++;
                        if (pending != null && now - pending.At >= 180) CommitPending(tracker, ref pending, now);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    CloseCapture();
                    captureErrors++;
                    if (now >= nextCaptureError)
                    {
                        Log.Error("capture.failed", ex, $"frame={frames} captureErrors={captureErrors}");
                        nextCaptureError = now + 5000;
                    }
                    State("retry", ReadsVoice ? "Windows 图形采集不可用，正在重试 · 语音运行中" :
                        "Windows 图形采集不可用，正在重试");
                    interval = 1000;
                }
                finally
                {
                    if (Log.Detailed && now >= reportAt)
                    {
                        Log.Debug("capture.stats", $"frames={frames} noFrame={noFrame} unchanged={unchanged} scans={Scans}" +
                            $" stale={stale} captureErrors={captureErrors} ocrErrors={ocrErrors}");
                        reportAt = now + 5000;
                    }
                    if (!ct.IsCancellationRequested)
                        await Task.Delay((int)Math.Max(20, interval - (Environment.TickCount64 - now)), ct);
                }
            }
        }
        finally
        {
            try { CloseCapture(); }
            finally { lock (captureGate) { readingChat = false; paused?.TrySetResult(); } }
        }
    }

    void LogGeometry(CaptureScreen screen, Region box)
    {
        var area = Volatile.Read(ref chatGeometry);
        Log.Info("capture.geometry", $"screen={screen.Width}x{screen.Height} calibrated={area.ScreenW}x{area.ScreenH} chat={box.X},{box.Y},{box.Width},{box.Height}");
    }
}
