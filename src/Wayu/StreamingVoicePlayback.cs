namespace Wayu;

internal readonly record struct StreamPlaybackMetrics(
    long FirstPcmMs,long BufferReadyMs,long FirstOutputMs,long SynthDoneMs,long PlayDoneMs,
    int Underruns,int GapMs,int AudioMs,ModelUsage Usage)
{
    internal string Fields=>$"firstPcmMs={FirstPcmMs} bufferReadyMs={BufferReadyMs} firstOutputMs={FirstOutputMs} synthDoneMs={SynthDoneMs} playDoneMs={PlayDoneMs} underruns={Underruns} gapMs={GapMs} audioMs={AudioMs}"+Usage.Fields;
}

internal static class StreamingVoicePlayback
{
    // Keep the new path opt-in until the specified real A/B gate has passed.
    internal static bool ValidatedByDefault(string modelId) => false;
    internal static bool CanUse(bool? requested,VoiceSynthesisCache.CacheKey key,ISpeechSynthesizer synth,IVoiceOutputPlayer player)
        => (requested??ValidatedByDefault(key.ModelId)) && synth is IStreamingSpeechSynthesizer {SupportsStreaming:true} &&
            player is IStreamingVoiceOutputPlayer;

    internal static VoicePlaybackRequest WithPtt(VoicePlaybackRequest request,IPttKeyHolder? ptt,int key,
        Action watchdog,Action<bool,bool>? pttEvent,CancellationToken lifetime)
    {
        if(ptt==null)return request;
        return request with {
            StartPrimary=async token=>{
                var lease=await ptt.AcquireAsync(key,80,120,token,watchdog).ConfigureAwait(false);
                pttEvent?.Invoke(true,false);return lease;
            },
            EndPrimary=lease=>pttEvent?.Invoke(false,(lease as IAbortPttLease)?.Forced??lifetime.IsCancellationRequested)
        };
    }

    internal static async Task PlayCompleteAsync(IVoiceOutputPlayer player,VoicePlaybackRequest request,
        IPttKeyHolder? ptt,int key,Action<bool,bool>? pttEvent,CancellationToken ct)
    {
        // The production player owns the device gate and starts PTT only once
        // the primary device has been validated. Test seams for older players
        // maintain the old calling contract.
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
        int watchdog=0;
        var wrapped=WithPtt(request,ptt,key,()=>{
            Interlocked.Exchange(ref watchdog,1);
            try{lifetime.Cancel();}catch(ObjectDisposedException){}
        },pttEvent,lifetime.Token);
        try{
            if(request.Stream!=null){
                await ((IStreamingVoiceOutputPlayer)player).PlayStreamAsync(wrapped,lifetime.Token).ConfigureAwait(false);
            }else if(player is IPrimaryLeaseVoiceOutputPlayer){
                await player.PlayAsync(wrapped,lifetime.Token).ConfigureAwait(false);
            }else{
                IAsyncDisposable? lease=null;bool ok=false;
                try{
                    if(wrapped.StartPrimary!=null)lease=await wrapped.StartPrimary(lifetime.Token).ConfigureAwait(false);
                    await player.PlayAsync(request,lifetime.Token).ConfigureAwait(false);ok=true;
                }finally{
                    if(lease!=null){
                        if(!ok)(lease as IAbortPttLease)?.ReleaseNow();
                        try{await lease.DisposeAsync().ConfigureAwait(false);}finally{wrapped.EndPrimary?.Invoke(lease);}
                    }
                }
            }
            lifetime.Token.ThrowIfCancellationRequested();
        }catch(Exception)when(Volatile.Read(ref watchdog)!=0&&!ct.IsCancellationRequested){
            throw new HubException("语音输出达到安全时限。",reason:"timeout");
        }
    }


    internal static async Task<StreamPlaybackMetrics> PlayAsync(IStreamingSpeechSynthesizer synth,
        IStreamingVoiceOutputPlayer player,VoicePlaybackRequest request,VoiceSynthesisCache.CacheKey key,
        VoiceSynthesisCache? cache, IPttKeyHolder? ptt, int pttKey,
        Action<bool,bool>? pttEvent,CancellationToken ct,
        Action<StreamPlaybackMetrics>? report=null)
    {
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var buffer=new StreamingVoiceBuffer(lifetime.Token);
        long start=Environment.TickCount64,synthDone=-1,playDone=-1;
        int audioMs=0,watchdog=0;ModelUsage usage=default;
        Task? playing=null;
        async Task Produce()
        {
            try{
                var done=await synth.ProduceAsync(key.NormalizedText,new(key.VoiceId,key.SpeedPercent,key.Japan),(pcm,token)=>{
                    token.ThrowIfCancellationRequested();buffer.Append(pcm);return ValueTask.CompletedTask;
                },lifetime.Token).ConfigureAwait(false);
                lifetime.Token.ThrowIfCancellationRequested();
                buffer.Complete();
                usage=done.Usage; synthDone=Environment.TickCount64-start;
                audioMs=buffer.AudioMs;
                if(cache!=null&&buffer.Cacheable){lifetime.Token.ThrowIfCancellationRequested();cache.Put(key,buffer.ToAudio());}
            }catch(Exception ex){buffer.Fail(ex);throw;}
        }
        Task producing=Produce();
        StreamPlaybackMetrics Metrics()=>new(buffer.FirstPcmMs,buffer.BufferReadyMs,buffer.FirstOutputMs,synthDone,playDone,buffer.Underruns,buffer.GapMs,audioMs,usage);
        try{
            await buffer.Ready.WaitAsync(lifetime.Token).ConfigureAwait(false);
            request=WithPtt(request with{Stream=buffer},ptt,pttKey,()=>{
                Interlocked.Exchange(ref watchdog,1);
                try{lifetime.Cancel();}catch(ObjectDisposedException){}
            },pttEvent,lifetime.Token);
            playing=player.PlayStreamAsync(request,lifetime.Token);
            Task first=await Task.WhenAny(producing,playing,buffer.Fault).WaitAsync(lifetime.Token).ConfigureAwait(false);
            if(first==buffer.Fault)throw await buffer.Fault.ConfigureAwait(false);
            if(first==playing){
                await playing.ConfigureAwait(false);
                if(!buffer.CompleteSuccessfully)throw new HubException("播放在音频结束前停止。",reason:"invalid_response");
            }
            await producing.ConfigureAwait(false);
            if(await Task.WhenAny(playing,buffer.Fault).WaitAsync(lifetime.Token).ConfigureAwait(false)==buffer.Fault)throw await buffer.Fault.ConfigureAwait(false);
            await playing.ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
            playDone=Environment.TickCount64-start;
            return Metrics();
        }catch(Exception)when(Volatile.Read(ref watchdog)!=0&&!ct.IsCancellationRequested){
            throw new HubException("语音输出达到安全时限。",reason:"timeout");
        }finally{
            lifetime.Cancel();
            // Await cancellation/cleanup, but no hung provider may hold the UI
            // hostage. The token and buffer state reject all late writes.
            var pending=Task.WhenAll(producing,playing??Task.CompletedTask);
            try{await pending.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);}
            catch{_=pending.ContinueWith(t=>_=t.Exception,CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);}
            report?.Invoke(Metrics());
        }
    }
}