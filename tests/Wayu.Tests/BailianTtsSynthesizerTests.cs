using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Wayu.Tests;

public class BailianTtsSynthesizerTests
{
    const string Key = "test-only-credential";
    static BailianTtsEndpoint Endpoint(bool legacy) => new(BailianTtsEndpoint.DefaultProfile() with
    {
        Workspace = "llm-test",
        Model = legacy ? VoiceTtsCatalog.BailianQwen3Tts : VoiceTtsCatalog.DefaultCloudModel
    });

    internal sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(respond(request));
        }
    }

    static byte[] Pcm => Enumerable.Repeat((byte)50, 1200).ToArray();
    internal static HttpResponseMessage StreamResponse()
    {
        string chunk = "data: " + JsonSerializer.Serialize(new { output = new { audio = new { data = Convert.ToBase64String(Pcm) } } }) + "\n\n";
        return new() { Content = new StringContent(chunk + chunk +
            "data: {\"output\":{\"finish_reason\":\"stop\"},\"usage\":{\"input_tokens\":11,\"output_tokens\":42}}\n\ndata: [DONE]\n", Encoding.UTF8, "text/event-stream") };
    }

    [Theory]
    [InlineData(false, 110)]
    [InlineData(true, 110)]
    [InlineData(false, 120)]
    [InlineData(true, 120)]
    public async Task ProtocolAndStreaming(bool legacy, int speed)
    {
        Assert.Equal(Endpoint(false).Scope, Endpoint(true).Scope);
        using var client = new HttpClient(new Handler(r =>
        {
            Assert.Equal(legacy ? "/api/v1/services/aigc/multimodal-generation/generation" :
                "/api/v1/services/audio/tts/SpeechSynthesizer", r.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer " + Key, r.Headers.Authorization!.ToString());
            Assert.Equal("enable", r.Headers.GetValues("X-DashScope-SSE").Single());
            using var doc = JsonDocument.Parse(r.Content!.ReadAsStream());
            var input = doc.RootElement.GetProperty("input");
            Assert.Equal(legacy ? "Aiden" : "Andy_v3.1", input.GetProperty("voice").GetString());
            if (legacy)
            {
                Assert.False(input.TryGetProperty("rate", out _));
                Assert.Equal("English", input.GetProperty("language_type").GetString());
            }
            else
            {
                Assert.Equal("pcm", input.GetProperty("format").GetString());
                Assert.Equal(24000, input.GetProperty("sample_rate").GetInt32());
                Assert.Equal(speed / 100f, input.GetProperty("rate").GetSingle());
                Assert.Equal("en", input.GetProperty("language_hints")[0].GetString());
            }
            if(!legacy)return StreamResponse();
            byte[] wave=WaveTtsPayloadTests.Wav(Pcm.Concat(Pcm).ToArray(),qwen:true);
            string waveChunk="data: "+JsonSerializer.Serialize(new{output=new{audio=new{data=Convert.ToBase64String(wave)}}})+"\n\n";
            return new(){Content=new StringContent(waveChunk+"data: {\"output\":{\"finish_reason\":\"stop\"},\"usage\":{\"input_tokens\":11,\"output_tokens\":42}}\n\n",Encoding.UTF8,"text/event-stream")};
        }));
        using var synth = new BailianTtsSynthesizer(Endpoint(legacy), Key, client);
        var audio = await synth.SynthesizeAsync("Two mid, one B", new("", speed), default);
        Assert.Equal(1200, audio.Samples.Length);
        Assert.Equal(11, synth.LastUsage.Input);
        Assert.Equal(42, synth.LastUsage.Output);
    }

    static byte[] Wav()
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write("RIFF"u8); w.Write(36 + Pcm.Length); w.Write("WAVEfmt "u8); w.Write(16);
        w.Write((short)1); w.Write((short)1); w.Write(24000); w.Write(48000); w.Write((short)2);
        w.Write((short)16); w.Write("data"u8); w.Write(Pcm.Length); w.Write(Pcm);
        return stream.ToArray();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task OssFallback(bool wav, bool reject)
    {
        string url = reject ? "https://badaliyuncs.com/file" : "https://bucket.aliyuncs.com/file";
        var handler = new Handler(r =>
        {
            if (r.Method == HttpMethod.Post)
                return new() { Content = new StringContent(JsonSerializer.Serialize(new { output = new { finish_reason="stop",audio = new { url } } })) };
            Assert.Null(r.Headers.Authorization);
            return new() { Content = new ByteArrayContent(wav ? Wav() : Pcm) };
        });
        using var client = new HttpClient(handler);
        using var synth = new BailianTtsSynthesizer(Endpoint(wav), Key, client);
        var work = synth.SynthesizeAsync("Hello", new("", 110), default).AsTask();
        if (reject) await Assert.ThrowsAsync<HubException>(() => work);
        else Assert.Equal(600, (await work).Samples.Length);
        Assert.Equal(reject ? 1 : 2, handler.Calls);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(429)]
    public async Task Redacted(int status)
    {
        using var client = new HttpClient(new Handler(_ => new((HttpStatusCode)status)
            { Content = new StringContent(JsonSerializer.Serialize(new { code = Key, message = Key })) }));
        using var synth = new BailianTtsSynthesizer(Endpoint(false), Key, client);
        var error = await Assert.ThrowsAsync<HubException>(() => synth.SynthesizeAsync("Hello", new("", 110), default).AsTask());
        Assert.DoesNotContain(Key, error.ToString());
    }

    [Fact]
    public void IsolatedImportAndModelSwitch()
    {
        var vault = new MemoryVault();
        var o = new Options { Services = ModelAccounts.Defaults() };
        var store = new ModelStore(o, vault, next => Assert.DoesNotContain(Key, JsonSerializer.Serialize(next)));
        var profile = Providers.Bailian.Preset(true) with { Workspace = "llm-test", Address = Providers.BailianBase("llm-test") };
        Assert.Throws<HubException>(() => store.SaveVoiceSynthesis("sk-test-only", VoiceTtsCatalog.DefaultCloudModel, "", false));
        store.Save(ModelEndpoint.Resolve(profile, true), Key, false);
        Assert.False(store.VoiceSynthesisConfigured());
        var source = store.FindImportableBailianSource()!.Value;
        Assert.Equal("语音识别", source.SourceLabel);
        store.ImportBailianVoiceSynthesis(source.SourceLabel);
        Assert.True(store.VoiceSynthesisConfigured());
        string target = Assert.Single(vault.Values.Keys, x => x.StartsWith("Wayu/Models/VoiceOutput/"));
        store.SaveVoiceSynthesis(source.Workspace, VoiceTtsCatalog.BailianQwen3Tts, "", false);
        Assert.Equal(Key, vault.Values[target]);
        Assert.True(store.VoiceSynthesisConfigured());
        Assert.Throws<HubException>(() => store.SaveVoiceSynthesis("other", VoiceTtsCatalog.DefaultCloudModel, "", false));
        store.SaveVoiceSynthesis(source.Workspace, VoiceTtsCatalog.DefaultCloudModel, "", true);
        Assert.False(store.VoiceSynthesisConfigured());
        Assert.DoesNotContain(target, vault.Values.Keys);
        Assert.True(store.Configured(true));
    }
}
