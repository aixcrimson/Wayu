using System.IO;
using System.Net.Http;
using System.Diagnostics;
using Choice = Wayu.TranslationJobs.Choice;
using Entry = Wayu.TranslationMemory.Entry;

namespace Wayu;

internal readonly record struct IncomingWork(string Body, Source Source, VoiceTerms? Terms = null)
{
    internal TranslationKey Key => new(Body, Terms?.Block);
}

public sealed partial class Translator
{
    readonly ModelTraffic traffic = new();
    ModelRequest NextRequest(string trace) => traffic.Next(Log, trace);
    internal string ModelSummary => traffic.Summary;

    readonly TranslationJobs jobs;
    int inPeak, outPeak, inEvicted, outEvicted;
    internal string SchedulerSummary => $"{jobs.SchedulerSummary} replyDropped={Volatile.Read(ref replyDropped)}";

    string IncomingSummary
    {
        get
        {
            string summary;
            lock (Memory.Incoming)
                summary = $"{jobs.Summary} inPeak={inPeak} inEvicted={inEvicted}";
            lock (Memory.Outgoing) return $"{summary} outPeak={outPeak} outEvicted={outEvicted}";
        }
    }

    string Cached(Entry hit, Source source, string trace, long wait)
    {
        bool previous = hit.Session != Log.Session;
        if (Diagnostics?[source] is { } stats)
        {
            Interlocked.Increment(ref stats.Cached);
            if (previous) Interlocked.Increment(ref stats.CrossSession);
            if (hit.Source != source) Interlocked.Increment(ref stats.CrossSource);
            stats.CacheQueue.Add(wait);
        }
        if (Log.Detailed) Log.Debug("translation.cache", $"{trace} request={hit.Request}" +
            (previous ? $" requestSession={hit.Session}" : ""));
        return hit.Text;
    }

    async ValueTask<string?> ResolveIncomingAsync(Choice choice, Source source, string trace)
    {
        if (choice.Hit != null) return Cached(choice.Hit, source, trace, choice.Wait);
        if (choice.Job is not { } job) return null;
        if (choice.Owner) return await job.Response.Value;
        var stats = Diagnostics?[source];
        if (stats != null)
        {
            Interlocked.Increment(ref stats.Joined);
            stats.JoinQueue.Add(choice.Wait);
        }
        Log.Info("translation.join", $"{trace} request={job.Request}");
        long start = Stopwatch.GetTimestamp();
        try
        {
            // A canceled follower must not keep its place while a transport
            // that ignores cancellation is still holding the owner's slot.
            string text = await job.Response.Value.WaitAsync(session).ConfigureAwait(false);
            if (stats != null) Interlocked.Increment(ref stats.JoinOk);
            return text;
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested)
        {
            if (stats != null) Interlocked.Increment(ref stats.JoinCanceled);
            throw;
        }
        catch
        {
            if (stats != null) Interlocked.Increment(ref stats.JoinFailed);
            throw;
        }
        finally
        {
            jobs.ReleaseWaiter();
            stats?.JoinTime.Add((long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }

    internal Action? BeforeVoiceTerms { get; set; }

    IncomingWork PrepareIncoming(string body, Source source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (source != Source.Voice || services.Translation.IncomingHintFormat is not { } format)
            return new(body, source);
        BeforeVoiceTerms?.Invoke();
        ct.ThrowIfCancellationRequested();
        return new(body, source, Plan.PrepareVoiceTerms(body, format, ct));
    }

    internal async Task<(string? Text, string Route)> IncomingAsync(string body, Source source,
        string trace, long wait, bool correction)
    {
        if (!services.Translation.Configured)
            throw new HubException("请在「模型配置」中设置翻译服务。", reason: "missing_key");
        var workItem = PrepareIncoming(body, source, session);
        var choice = await jobs.SelectAsync(workItem, trace, wait, correction, null, false, Log);
        return (await ResolveIncomingAsync(choice, source, trace), choice.Route);
    }

    async Task<string> FetchIncomingAsync(IncomingWork workItem, ModelRequest request, long wait, string budget)
    {
        var lane = Memory.Incoming;
        using var exit = TrackCancellation(workItem.Source, session);
        try
        {
            session.ThrowIfCancellationRequested();
            string text = await TranslateCloudAsync(workItem.Body, workItem.Source, request, wait, session, budget, workItem.Terms);
            lock (lane)
            {
                session.ThrowIfCancellationRequested();
                if (lane.Put(workItem.Key, new(text, request.Id, Log.Session, workItem.Source))) inEvicted++;
                inPeak = Math.Max(inPeak, lane.Count);
            }
            return text;
        }
        finally
        {
            jobs.Complete(workItem.Key);
        }
    }

    const int DictationRetryBudgetMs = 5000;
    internal int RetryBudgetMs { get; set; } = DictationRetryBudgetMs;
    internal int RetryDelayMs { get; set; } = 150;

    static bool CanRetryDictation(Exception error) => error switch
    {
        HubException { Reason: "sensitive_echo" or "missing_key" or "invalid_credential" or "provider_error"
            or "response_too_large" or "invalid_json" or "invalid_response" } => false,
        HubException { Status: null, Reason: "invalid_translation" or "empty" or "missing_text"
            or "incomplete" or "instruction_echo" or "too_long" } => true,
        HubException { Status: >= 500 and < 600 } or HttpRequestException or IOException => true,
        _ => false
    };

    // A new press can supersede the old one. Never join an outgoing task.
    async Task<string> TranslateReplyAsync(string body, long wait, DictationRequest dictation,
        Func<ModelRequest> nextRequest, bool spoken)
    {
        dictation.CheckCurrent();
        var request = nextRequest();
        var ct = dictation.Token;
        var timer = Stopwatch.StartNew();
        string text;
        try
        {
            text = await TranslateCloudAsync(body, Source.Dictation, request, wait, ct, spoken: spoken);
        }
        catch (Exception error) when (dictation.Current && CanRetryDictation(error))
        {
            long attemptMs = timer.ElapsedMilliseconds;
            if (attemptMs > RetryBudgetMs) throw;
            Log.Warn("translation.retry", $"{request.Fields} attempts=2 ms={attemptMs}{LogScope.ErrorFields(error)}");
            if (error is not HubException { Status: null }) await Task.Delay(RetryDelayMs, ct);
            dictation.CheckCurrent();
            request = nextRequest();
            text = await TranslateCloudAsync(body, Source.Dictation, request, wait: 0, ct, spoken: spoken);
        }
        var lane = Memory.Outgoing;
        lock (lane)
        {
            dictation.CheckCurrent();
            if (lane.Put(new TranslationKey(body, spoken ? "tts" : ""), new(text, request.Id, Log.Session, Source.Dictation))) outEvicted++;
            outPeak = Math.Max(outPeak, lane.Count);
        }
        return text;
    }

    async Task<string> TranslateCloudAsync(string body, Source source, ModelRequest request, long wait, CancellationToken ct,
        string budget = "", VoiceTerms? voiceTerms = null, bool spoken = false)
    {
        string trace = request.Fields;
        Log.Info("translation.start", $"{trace} queueMs={wait}{budget}");
        var timer = Stopwatch.StartNew();
        Interlocked.Increment(ref mtCalls);
        Diagnostics?.TranslationStarted(source);
        Diagnostics?[source].CloudQueue.Add(wait);
        string translation = await services.Translation.TranslateAsync(body, ct, plan: Plan, source: source,
            prepared: (hits, size, structured) =>
            {
                int phoneticHits = voiceTerms?.Count ?? 0;
                if (phoneticHits > 0 && Diagnostics != null)
                    Interlocked.Increment(ref Diagnostics[source].Phonetic);
                Log.Info("translation.request",
                $"{trace} model={services.Translation.DiagnosticModel} hits={hits} promptChars={size} structured={structured} ms={timer.ElapsedMilliseconds} phoneticHits={phoneticHits}");
            },
            diagnostics: request, voiceTerms: voiceTerms, spoken: spoken);
        long elapsed = timer.ElapsedMilliseconds;
        Interlocked.Exchange(ref mtMs, elapsed);
        Diagnostics?.TranslationFinished(source, elapsed);
        Log.Info("translation.ok", $"{trace} ms={elapsed}", LogEntry.FormatContent(translation: translation));
        return translation;
    }
}
