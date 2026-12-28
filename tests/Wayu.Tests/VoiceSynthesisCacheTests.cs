using static Wayu.VoiceSynthesisCache;

namespace Wayu.Tests;

public class VoiceSynthesisCacheTests
{
    readonly VoiceSynthesisCache cache = new();
    static CacheKey Key(int i) => new("bailian", VoiceTtsCatalog.DefaultCloudModel, i.ToString(), "a", 110);
    static SynthesizedAudio Audio(int size = 1) => new(new float[size], 24000);

    [Fact]
    public void LeastRecentlyUsedAndZeroCopy()
    {
        var first = Audio();
        cache.Put(Key(0), first);
        for (int i = 1; i < 128; ++i) cache.Put(Key(i), Audio());
        Assert.True(cache.TryGet(Key(0), out var hit));
        Assert.Same(first.Samples, hit.Samples);
        Assert.False(cache.TryGet(Key(0) with { VoiceId = "b" }, out _));
        Assert.False(cache.TryGet(Key(0) with { SpeedPercent = 111 }, out _));
        Assert.False(cache.TryGet(Key(0) with { Backend = "local" }, out _));
        Assert.False(cache.TryGet(Key(0) with { ModelId = VoiceTtsCatalog.BailianQwen3Tts }, out _));
        cache.Put(Key(128), Audio());
        Assert.False(cache.TryGet(Key(1), out _));
        Assert.True(cache.TryGet(Key(0), out _));
    }

    [Fact]
    public void EnforcesByteLimitsAndParallelAccess()
    {
        var big = Audio(1024 * 1024);
        for (int i = 0; i < 10; ++i) cache.Put(Key(i), big);
        Assert.False(cache.TryGet(Key(1), out _));
        Assert.True(cache.TryGet(Key(2), out _));
        cache.Put(Key(10), Audio(big.Samples.Length + 1));
        Assert.False(cache.TryGet(Key(10), out _));
        Parallel.For(0, 4000, i => { cache.Put(Key(i % 200), Audio()); cache.TryGet(Key(i % 200), out _); });
    }

    [Fact]
    public void SoundLimitsAndFallback()
    {
        Assert.Equal("ʃɪp", AsciiGraphemeFallback.ToIpa("ship"));
        Assert.Empty(AudioPostProcess.TrimAndPolish([float.NaN, float.PositiveInfinity], 24000));
        var samples = new float[5000];
        samples[2000] = -2;
        var result = AudioPostProcess.TrimAndPolish(samples, 24000);
        Assert.Equal(1441, result.Length);
        Assert.Equal(-.95f, result[480]);
    }

    [Fact]
    public void LocalSpeedChangeDoesNotReuseOtherRateAudioOrAlterCloudKey()
    {
        var o=new Options{VoiceOutputBackend="local",LocalVoiceSpeedPercent=120};
        var old=KeyFor(o,"Two mid");var oldAudio=Audio();
        cache.Put(old,oldAudio);
        o.LocalVoiceSpeedPercent=null;
        var next=KeyFor(o,"Two mid");
        Assert.Equal(110,next.SpeedPercent);Assert.False(cache.TryGet(next,out _));
        cache.Put(next,Audio());
        o.LocalVoiceSpeedPercent=150;
        var max=KeyFor(o,"Two mid");
        Assert.Equal(150,max.SpeedPercent);Assert.False(cache.TryGet(max,out _));
        o.VoiceOutputBackend="bailian";Assert.Equal(110,KeyFor(o,"Two mid").SpeedPercent);
        Assert.True(cache.TryGet(old,out var hit));Assert.Same(oldAudio.Samples,hit.Samples);
    }
}
