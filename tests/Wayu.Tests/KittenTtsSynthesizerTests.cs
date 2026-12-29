using System.IO;
using System.IO.Compression;
using System.Text;

namespace Wayu.Tests;

public class KittenTtsSynthesizerTests
{

    static byte[] CoreTopology(params (ulong mask, byte efficiency)[] cores)
    {
        byte[] buffer = new byte[48 * cores.Length];
        for (int i = 0; i < cores.Length; i++)
        {
            var row = buffer.AsSpan(48 * i, 48);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(row[4..], 48);
            row[9] = cores[i].efficiency;
            row[30] = 1;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(row[32..], cores[i].mask);
        }
        return buffer;
    }

    [Fact]
    public void PhysicalCorePlacementParsesTopologyRatherThanAssumingEvenCpuIds()
    {
        var topology = CoreTopology((0x24, 0), (0x81, 0), (0x18, 0));
        var mask = TtsInferenceCores.Parse(topology, 0xBD);
        Assert.Equal((nuint)0x0D, mask);
        Assert.Equal("1,3,4", new TtsInferenceCores(mask).WorkerAffinities);
    }

    [Fact]
    public void LeavesRestrictedHybridSingleCoreAndInvalidTopologiesToWindows()
    {
        Assert.Equal((nuint)0, TtsInferenceCores.Parse(CoreTopology((3, 0), (12, 1)), 15));
        Assert.Equal((nuint)0, TtsInferenceCores.Parse(CoreTopology((3, 0), (12, 0)), 7));
        Assert.Equal((nuint)0, TtsInferenceCores.Parse(CoreTopology((3, 0), (6, 0)), 7));
        Assert.Equal((nuint)0, TtsInferenceCores.Parse(CoreTopology((3, 0)), 3));
        Assert.Equal((nuint)0, TtsInferenceCores.Parse(CoreTopology((1, 0), (2, 0)), 3));
        var data = CoreTopology((3, 0), (12, 0));
        Assert.Equal((nuint)0, TtsInferenceCores.Parse(data[..^1], 15));
        data[40] = 1;
        Assert.Equal((nuint)0, TtsInferenceCores.Parse(data, 15));
    }

    [Fact]
    public void ScopedPlacementRestoresThreadOnFailureAndDoesNotOverrideAnExistingRestriction()
    {
        var current = TtsInferenceCores.Detect();
        if (current.Mask == 0) return; // This host must leave scheduling to Windows.
        Assert.Throws<InvalidOperationException>((Action)(() =>
        {
            using var scope = current.Enter();
            Assert.NotEqual((nuint)0, scope.Previous);
            Assert.Equal((nuint)0, TtsInferenceCores.Detect().Mask);
            using var nested = current.Enter();
            Assert.Equal((nuint)0, nested.Previous);
            throw new InvalidOperationException();
        }));
        Assert.Equal(current, TtsInferenceCores.Detect());
    }

    sealed class FakeModel : ISpeechSynthesizer
    {
        public bool IsCloud => false;
        internal int Disposals;
        public void Dispose() => Disposals++;
        public ValueTask<SynthesizedAudio> SynthesizeAsync(string text, SpeechSynthesisOptions options, CancellationToken ct)
            => ValueTask.FromResult(new SynthesizedAudio([1f], 24000));
    }

    [Fact]
    public void ReusesModelAcrossPreviewAndSessionButNeverAfterResetOrPathChange()
    {
        List<FakeModel> models = [];
        var pool = new LocalVoiceModel(_ => { var m = new FakeModel(); models.Add(m); return m; });
        var preview = pool.Rent("user");
        preview.Dispose();
        preview.Dispose();
        var session = pool.Rent("user");
        Assert.Single(models);
        pool.Reset();
        Assert.Equal(0, models[0].Disposals);
        session.Dispose();
        Assert.Equal(1, models[0].Disposals);
        pool.Rent("user").Dispose();
        pool.Rent("app").Dispose();
        Assert.Equal(3, models.Count);
        Assert.Equal(1, models[1].Disposals);
        pool.Reset();
        Assert.Equal(1, models[2].Disposals);
    }

    [Fact]
    public void SymbolsAndEnvelope()
    {
        Assert.Equal(178, KittenTextCleaner.SymbolCount);
        Assert.Equal([0L, 16, 17, 43, 69, 83, 177, 10, 0], KittenTextCleaner.Encode(" Aaɑəᵻ"));
        Assert.Equal(383, KittenTextCleaner.Encode(new string('x', 450)).Length);
        var samples = AudioPostProcess.TrimAndPolish(Enumerable.Repeat(2f, 480).ToArray(), 24000);
        Assert.Equal(0, samples[0]);
        Assert.Equal(0, samples[^1]);
        Assert.Equal(.475f, samples[60]);
        Assert.Equal(.95f, samples[120]);
    }

    [Fact]
    public void KeepsQuietFinalConsonantAndTrimsOnlyTrailingSilence()
    {
        var raw = new float[12000];
        raw[100] = .5f;
        raw[9600] = .004f;
        var result = KittenTtsSynthesizer.PolishChunk(raw);
        Assert.Equal(12481, result.Length);
        Assert.Equal(.004f, result[9600]);
        Assert.Equal(0, result[^1]);
        Assert.Equal("kæt .", KittenTtsSynthesizer.WithSentenceEnd("kæt"));
        Assert.Equal("kæt ?", KittenTtsSynthesizer.WithSentenceEnd("kæt ?"));
    }

    [Fact]
    public void PhonesAndWords()
    {
        Assert.Equal("əɚˈæˌɛ", CmuDictPhonemizer.ConvertPhones("AH0 ER0 AE1 EH2"));
        Assert.Equal("one hundred twenty point five", CmuDictPhonemizer.ExpandNumber("120.5"));
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "cat K AE1 T\ncat(2) K AH1 T\none W AH1 N\n");
            var g = new CmuDictPhonemizer(path);
            Assert.Equal("ə kˈæt", g.Phonemize("A cat"));
            Assert.Equal("wˈʌn ˈeɪ", g.Phonemize("1 A"));
            Assert.Equal("ʃɪp", g.Phonemize("ship"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MatrixValidation()
    {
        string path = Path.GetTempFileName();
        try
        {
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
            foreach (string key in new[] { "ok", "bad" })
            {
                using var w = new BinaryWriter(archive.CreateEntry(key + ".npy").Open());
                w.Write((byte)0x93); w.Write("NUMPY"u8); w.Write((ushort)1);
                string header = "{'descr': '<f4', 'fortran_order': False, 'shape': (" + (key == "ok" ? 400 : 401) + ", 256), }\n";
                w.Write((ushort)header.Length); w.Write(Encoding.ASCII.GetBytes(header));
                w.Write(1.5f); w.Write(new byte[409596]);
            }
            var table = NpyVoiceLoader.LoadVoiceMatrix(path, "ok");
            Assert.Equal(102400, table.Length);
            Assert.Equal(1.5f, table[0]);
            Assert.Throws<InvalidDataException>(() => NpyVoiceLoader.LoadVoiceMatrix(path, "bad"));
            Assert.Throws<InvalidDataException>(() => NpyVoiceLoader.LoadVoiceMatrix(path, "missing"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SharedDictionaryRetriesFailedConstructionAndRefreshes()
    {
        string path=Path.GetTempFileName();
        try
        {
            File.WriteAllText(path,"cat K AE1 T");
            using(var exclusive=File.Open(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
                Assert.ThrowsAny<IOException>(()=>CmuDictPhonemizer.Shared(path));
            var all=await Task.WhenAll(Enumerable.Range(0,16).Select(_=>Task.Run(()=>CmuDictPhonemizer.Shared(path))));
            Assert.All(all,x=>Assert.Same(all[0],x));
            File.SetLastWriteTimeUtc(path,File.GetLastWriteTimeUtc(path).AddMinutes(-1));
            var changed=CmuDictPhonemizer.Shared(path);
            Assert.NotSame(all[0],changed);
            File.AppendAllText(path,"\ndog D AO1 G");
            Assert.NotSame(changed,CmuDictPhonemizer.Shared(path));
        }
        finally{File.Delete(path);}
    }

    [Fact]
    public async Task KittenStreamUsesPhysicalCoreThresholdAndStopsBetweenChunks()
    {
        Assert.Equal(2,KittenTtsSynthesizer.Threads(0x7f));
        Assert.Equal(4,KittenTtsSynthesizer.Threads(0x5555));
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while(root!=null&&!File.Exists(Path.Combine(root.FullName,"Wayu.slnx")))root=root.Parent;
        if(root==null)return;
        string model=Path.Combine(root.FullName,"models","tts","kitten-en-v1");
        if(!File.Exists(Path.Combine(model,VoiceTtsCatalog.LocalFiles[0].RelativePath)))return;
        using var synth=new KittenTtsSynthesizer(model);
        const string text="Go. Wait.";
        SpeechSynthesisOptions options=new(VoiceTtsCatalog.DefaultLocalVoiceId,100);
        List<byte[]> chunks=[];
        var result=await synth.ProduceAsync(text,options,(pcm,ct)=>{
            chunks.Add(pcm.ToArray());return ValueTask.CompletedTask;
        },default);
        Assert.Equal(2,chunks.Count);
        Assert.Equal(chunks.Sum(x=>x.Length),result.PcmBytes);
        var full=await synth.SynthesizeAsync(text,options,default);
        Assert.Equal(24000,full.SampleRate);
        // The ONNX graph samples noise. Independent runs may trim different
        // endpoints. Verify exact PCM equivalence on identical raw chunks below.
        Assert.InRange(Math.Abs(full.DurationMs-result.PcmBytes/48),0,250);
        var raw=new[]{Enumerable.Repeat(.4f,3000).ToArray(),Enumerable.Repeat(-.6f,4500).ToArray()};
        var polished=raw.Select(KittenTtsSynthesizer.PolishChunk).ToArray();
        Assert.Equal(KittenTtsSynthesizer.EncodePcm(polished.SelectMany(x=>x).ToArray()),
            polished.SelectMany(KittenTtsSynthesizer.EncodePcm).ToArray());
        var clamped=System.Runtime.InteropServices.MemoryMarshal.Cast<byte,short>(
            KittenTtsSynthesizer.EncodePcm([-1.5f,-1f,0f,1f,1.5f])).ToArray();
        Assert.Equal([short.MinValue,short.MinValue,(short)0,short.MaxValue,short.MaxValue],clamped);
        using var cancel=new CancellationTokenSource();
        int calls=0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>synth.ProduceAsync(text,options,(_,ct)=>{
            calls++;cancel.Cancel();return ValueTask.CompletedTask;
        },cancel.Token));
        Assert.Equal(1,calls);
    }
}
