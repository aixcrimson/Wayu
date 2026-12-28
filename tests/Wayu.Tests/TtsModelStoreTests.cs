using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace Wayu.Tests;

public sealed class TtsModelStoreTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("Wayu-Tts-").FullName;
    string User => Path.Combine(root, "user");
    string App => Path.Combine(root, "app");
    static readonly byte[] Data = [4, 5, 6];
    static readonly TtsModelFileSpec Spec = new("test", 3, Convert.ToHexString(SHA256.HashData(Data)), ["https://hf.co/test", "https://modelscope.cn/test"]);
    TtsModelStore Store => new(User, App, [Spec]);
    public void Dispose() => Directory.Delete(root, true);

    string Write(string dir)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, Spec.RelativePath);
        File.WriteAllBytes(path, Data);
        return path;
    }

    [Fact]
    public void CatalogAndPrecedence()
    {
        Assert.Equal(4, VoiceTtsCatalog.LocalFiles.Length);
        Assert.True(VoiceTtsCatalog.IsCatalogLocked(VoiceTtsCatalog.LocalFiles));
        Assert.Equal(TtsModelStatus.UnconfiguredCatalog, new TtsModelStore(User, App, [Spec with { Sha256 = "" }]).Inspect().Status);
        Assert.Equal(TtsModelStatus.Missing, Store.Inspect().Status);
        Write(App);
        Assert.Equal(App, Store.Inspect(true).Directory);
        Assert.Single(Directory.GetFiles(App));
        string path = Write(User);
        Assert.Equal(User, Store.Inspect(true).Directory);
        Assert.True(File.Exists(Path.Combine(User, "verified.stamp")));
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(TtsModelStatus.Ready, Store.Inspect(true).Status);
        File.WriteAllBytes(path, [1, 2, 3]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
        Assert.Equal(TtsModelStatus.Corrupted, Store.Inspect(true).Status);
        File.WriteAllBytes(path, []);
        Assert.Equal(TtsModelStatus.Corrupted, Store.Inspect().Status);
    }

    [Fact]
    public void RejectsLinkedModelDirectory()
    {
        Write(App);
        Directory.CreateSymbolicLink(User, App);
        try { Assert.Equal(TtsModelStatus.Corrupted, Store.Inspect(true).Status); }
        finally { Directory.Delete(User); }
    }

    [Fact]
    public void RedirectedParentAndSafeCleanup()
    {
        string path = Write(User);
        Write(App);
        string alias = Path.Combine(root, "redirect");
        string nested = Path.Combine(User, "nested");
        Directory.CreateSymbolicLink(alias, root);
        try
        {
            var redirected = new TtsModelStore(Path.Combine(alias, "user"), App, [Spec]);
            Assert.Equal(TtsModelStatus.Ready, redirected.Inspect(true).Status);
            Directory.CreateSymbolicLink(nested, App);
            try { Assert.Throws<InvalidDataException>(() => TtsModelStore.CheckedPath(User, "nested/test")); }
            finally { Directory.Delete(nested); }
            File.WriteAllText(path + ".verified", "");
            File.WriteAllText(path + ".part", "");
            File.WriteAllText(path + ".keep", "");
            Assert.True(redirected.HasUserFiles());
            redirected.ClearUserModels();
            Assert.False(redirected.HasUserFiles());
            Assert.True(File.Exists(path + ".keep"));
            Assert.Equal(App, redirected.Inspect(true).Directory);
        }
        finally { Directory.Delete(alias); }
    }

    sealed class Stall : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
    }

    [Theory]
    [InlineData(50, 5000)]
    [InlineData(5000, 50)]
    public async Task SingleFileAndIdleLimits(int total, int idle)
    {
        using var client = new HttpClient(new Stall());
        var loader = new TtsModelDownloader(Store, client, fileTimeout: TimeSpan.FromMilliseconds(total),
            idleTimeout: TimeSpan.FromMilliseconds(idle));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loader.DownloadAsync(null, default).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Empty(Directory.GetFiles(User));
    }

    [Fact]
    public async Task EachFileUsesOwnMirrorList()
    {
        var store = new TtsModelStore(User, App, [Spec, Spec with { RelativePath = "dict",
            MirrorUrls = ["https://cdn.jsdelivr.net/dict", "https://raw.githubusercontent.com/dict"] }]);
        List<string> hosts = [];
        using var client = new HttpClient(new BailianTtsSynthesizerTests.Handler(r =>
        {
            hosts.Add(r.RequestUri!.Host);
            return hosts.Count % 2 == 1 ? new(HttpStatusCode.ServiceUnavailable) : new() { Content = new ByteArrayContent(Data) };
        }));
        await new TtsModelDownloader(store, client).DownloadAsync(null, default);
        Assert.Equal(["hf.co", "modelscope.cn", "cdn.jsdelivr.net", "raw.githubusercontent.com"], hosts);
    }

    sealed class Handler(Func<int, HttpResponseMessage> reply) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(reply(++Calls));
    }

    static HttpResponseMessage Redirect(string uri) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(uri, UriKind.RelativeOrAbsolute) } };

    [Fact]
    public async Task MirrorsRedirectAndReuse()
    {
        var handler = new Handler(i => i switch
        {
            1 => new(HttpStatusCode.ServiceUnavailable),
            2 => Redirect("/file"),
            3 => new() { Content = new ByteArrayContent(Data) },
            _ => throw new InvalidOperationException()
        });
        using var client = new HttpClient(handler);
        var downloader = new TtsModelDownloader(Store, client);
        await downloader.DownloadAsync(null, default);
        Assert.Equal(TtsModelStatus.Ready, Store.Inspect(true).Status);
        await downloader.DownloadAsync(null, default);
        Assert.Equal(3, handler.Calls);
    }

    [Theory]
    [InlineData("https://evil-modelscope.cn/file")]
    [InlineData("http://modelscope.cn/file")]
    [InlineData("https://user@hf.co/file")]
    [InlineData("https://hf.co:444/file")]
    public async Task BlocksRedirects(string uri)
    {
        var handler = new Handler(_ => Redirect(uri));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new TtsModelDownloader(Store, client, ["https://hf.co/"]).DownloadAsync(null, default));
        Assert.Equal(1, handler.Calls);
    }

    sealed class CancelProgress(CancellationTokenSource cts) : IProgress<int>
    {
        public void Report(int value) => cts.Cancel();
    }

    [Fact]
    public async Task OverflowBadHashCancellationAndExclusiveLock()
    {
        var handler = new Handler(i => new() { Content = new ByteArrayContent(i switch
        {
            1 => [1, 2, 3, 4],
            2 => [1, 2, 3],
            _ => Data
        }) });
        using var client = new HttpClient(handler);
        var downloader = new TtsModelDownloader(Store, client, ["https://hf.co/"]);
        for (int i = 0; i < 2; i++)
            await Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadAsync(null, default));
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(new CancelProgress(cts), cts.Token));
        Assert.Empty(Directory.GetFiles(User));
        using var gate = File.Open(Path.Combine(User, ".download.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        await Assert.ThrowsAsync<IOException>(() => downloader.DownloadAsync(null, default));
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task InterruptedSetReusesVerifiedFilesWithoutPublishingPartialPack()
    {
        var store = new TtsModelStore(User, App, [Spec, Spec with { RelativePath = "voices/test" }]);
        using var cts = new CancellationTokenSource();
        var handler = new Handler(i =>
        {
            if (i == 2) cts.Cancel();
            return new() { Content = new ByteArrayContent(Data) };
        });
        using var http = new HttpClient(handler);
        var loader = new TtsModelDownloader(store, http);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loader.DownloadAsync(null, cts.Token));
        Assert.Equal(TtsModelStatus.Missing, store.Inspect().Status);
        Assert.False(File.Exists(Path.Combine(User, "test")));
        Assert.Empty(Directory.GetFiles(User, "*.part", SearchOption.AllDirectories));
        await loader.DownloadAsync(null, default);
        Assert.Equal(3, handler.Calls);
        Assert.Equal(TtsModelStatus.Ready, store.Inspect(true).Status);
        Assert.Empty(Directory.GetFiles(User, "*.verified", SearchOption.AllDirectories));
    }
}
