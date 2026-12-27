using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Wayu.Tests;

public class LanguagePackUpdaterTests
{
    internal sealed class Workspace : IDisposable
    {
        readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("WayuLanguageUpdate-");
        readonly ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        internal string FilePath => Path.Combine(dir.FullName, "Wayu.lang");
        internal LanguagePack Baseline { get; } = new(LanguagePack.Default.Data with { Revision = 1, Phrases = null, Callouts = null });
        internal List<string> Requests { get; } = [];
        internal string[] Files => dir.GetFiles().Select(f => f.Name).Order().ToArray();
        internal (LanguagePack Baseline, byte[] PublicKey) Trust => (Baseline, signer.ExportSubjectPublicKeyInfo());

        internal byte[] Pack(int revision, int schema = 1, string[][]? phrases = null, CalloutData? callouts = null)
        {
            var resource = Baseline.Data with { Revision = revision, Schema = schema, Phrases = phrases, Callouts = callouts };
            using var buffer = new MemoryStream();
            using (var zip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true)) JsonSerializer.Serialize(zip, resource);
            var data = buffer.ToArray();
            return [.. signer.ExportSubjectPublicKeyInfo(), .. signer.SignData(data, HashAlgorithmName.SHA256), .. data];
        }

        internal byte[] PackRawJson(byte[] utf8Json)
        {
            using var buffer = new MemoryStream();
            using (var zip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
                zip.Write(utf8Json, 0, utf8Json.Length);
            var data = buffer.ToArray();
            return [.. signer.ExportSubjectPublicKeyInfo(), .. signer.SignData(data, HashAlgorithmName.SHA256), .. data];
        }

        internal HttpClient Client(Func<string, CancellationToken, Task<HttpResponseMessage>> respond) => new(new Stub(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.StartsWith(LanguagePackUpdater.FeedRoot, request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Null(request.Content);
            string asset = request.RequestUri.AbsoluteUri[LanguagePackUpdater.FeedRoot.Length..];
            Requests.Add(asset);
            var response = await respond(asset, token);
            response.RequestMessage = request;
            return response;
        }));

        internal LanguagePackUpdater Service(HttpClient? feed = null, TimeSpan? timeout = null, Func<string, LanguageSnapshot>? verify = null) =>
            new(FilePath, feed, timeout, Trust) { ReadAfterInstall = verify };

        public void Dispose()
        {
            signer.Dispose();
            foreach (var f in dir.GetFiles()) f.Delete();
            dir.Delete();
        }
    }

    sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    internal static LanguageOffer Offer(int revision, byte[] bytes) => new(revision, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
    internal static HttpResponseMessage Manifest(LanguageOffer item) => Reply(JsonSerializer.Serialize(new
    { schema = 1, revision = item.Revision, size = item.Size, sha256 = item.Sha256 }));
    internal static HttpResponseMessage Reply(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    internal static HttpResponseMessage Download(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    [Fact]
    public void OfficialClientHasAnIndependentLanguageFeed()
    {
        Assert.True(LanguagePackUpdater.Production().IsConfigured);
        Assert.Equal("https://raw.githubusercontent.com/wxt328345174/Wayu/language-packs/", LanguagePackUpdater.FeedRoot);
    }

    sealed class ProgressCapture(List<DownloadProgress> values) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => values.Add(value);
    }

    [Fact]
    public async Task DiscoveredRevisionDoesNotDownloadAndInstallReusesTheRealReader()
    {
        using var ws = new Workspace();
        var r2 = ws.Pack(2);
        var r3 = ws.Pack(3, phrases: [["英译中", "alpha", "甲"]]);
        var manifest = Offer(3, r3);
        File.WriteAllBytes(ws.FilePath, r2);
        using var client = ws.Client((asset, _) => Task.FromResult(asset == "manifest.json" ? Manifest(manifest) : Download(r3)));
        var updater = ws.Service(client);
        var session = updater.ReadLocal();
        Assert.Equal(2, session.Revision);
        Assert.Equal(manifest, await updater.CheckAsync(default));
        Assert.Equal(["manifest.json"], ws.Requests);
        Assert.Equal(r2, File.ReadAllBytes(ws.FilePath));

        List<DownloadProgress> progress = [];
        var actual = await updater.InstallAsync(manifest, () => session.Revision, new ProgressCapture(progress), default);
        Assert.Equal(["manifest.json", "Wayu-r3.lang"], ws.Requests);
        Assert.True(actual.External);
        Assert.Equal(3, updater.ReadLocal().Revision);
        Assert.Equal(2, session.Revision); // The already-running session holds its original signed snapshot.
        Assert.Equal(r3.Length, progress[^1].Bytes);
        Assert.Equal(r3, File.ReadAllBytes(ws.FilePath));
        Assert.Equal(r2, File.ReadAllBytes(ws.FilePath + ".previous"));
        Assert.Equal(["Wayu.lang", "Wayu.lang.previous"], ws.Files);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("older")]
    [InlineData("invalid")]
    public async Task OnlyReplacedValidExternalSnapshotsAreBackedUp(string prior)
    {
        using var ws = new Workspace();
        if (prior != "absent")
            File.WriteAllBytes(ws.FilePath, prior == "older" ? ws.Pack(1) : ws.Pack(2, phrases: [["英译中", "alpha", ""]]));
        byte[] packet = ws.Pack(3, phrases: [["英译中", "alpha", "甲"]]);
        using var client = ws.Client((_, _) => Task.FromResult(Download(packet)));
        var service = ws.Service(client);
        var installed = await service.InstallAsync(Offer(3, packet), () => 1, null, default);
        Assert.True(installed.Pack.Phrases.TryGet(false, Source.Chat, "alpha", out var value));
        Assert.Equal("甲", value);
        Assert.Equal(["Wayu.lang"], ws.Files);
        Assert.Equal(packet, File.ReadAllBytes(ws.FilePath));
        Assert.Single(ws.Requests);
    }

    [Theory]
    [InlineData("unavailable", nameof(LanguageUpdateIssue.NotDeployed))]
    [InlineData("404", nameof(LanguageUpdateIssue.Missing))]
    [InlineData("redirect", nameof(LanguageUpdateIssue.Network))]
    [InlineData("url", nameof(LanguageUpdateIssue.Manifest))]
    [InlineData("duplicate", nameof(LanguageUpdateIssue.Manifest))]
    [InlineData("too large", nameof(LanguageUpdateIssue.Manifest))]
    [InlineData("oversize declaration", nameof(LanguageUpdateIssue.Manifest))]
    [InlineData("bad revision", nameof(LanguageUpdateIssue.Manifest))]
    public async Task InvalidManifestIsNotReportedAsLatest(string scenario, string expected)
    {
        using var ws = new Workspace();
        string digest = new('a', 64);
        string Valid(string revision, int size) => $$"""{"schema":1,"revision":{{revision}},"size":{{size}},"sha256":"{{digest}}"}""";
        using var client = ws.Client((_, _) => Task.FromResult(scenario switch
        {
            "404" => new(HttpStatusCode.NotFound),
            "redirect" => new(HttpStatusCode.Found) { Headers = { Location = new("https://example.invalid/next") } },
            "url" => Reply(Valid("3", 345)[..^1] + ",\"url\":\"file:///tmp/payload\"}"),
            "duplicate" => Reply(Valid("3", 345)[..^1] + ",\"sha256\":\"" + digest + "\"}"),
            "too large" => Reply(new string(' ', 4097)),
            "oversize declaration" => Reply(Valid("3", LanguagePack.MaxUpdateBytes + 1)),
            "bad revision" => Reply(Valid("-2", 345)),
            _ => throw new InvalidOperationException()
        }));
        var service = ws.Service(scenario == "unavailable" ? null : client);
        Assert.Equal(expected, (await Assert.ThrowsAsync<LanguageUpdateException>(() => service.CheckAsync(default))).Issue.ToString());
        Assert.Equal(scenario == "unavailable" ? 0 : 1, ws.Requests.Count);
        Assert.Empty(ws.Files);
    }

    [Theory]
    [InlineData("same", nameof(LanguageUpdateIssue.NotNewer))]
    [InlineData("lower", nameof(LanguageUpdateIssue.NotNewer))]
    [InlineData("active", nameof(LanguageUpdateIssue.NotNewer))]
    [InlineData("revision", nameof(LanguageUpdateIssue.Integrity))]
    [InlineData("hash", nameof(LanguageUpdateIssue.Integrity))]
    [InlineData("signature", nameof(LanguageUpdateIssue.Integrity))]
    [InlineData("phrases", nameof(LanguageUpdateIssue.Integrity))]
    [InlineData("schema", nameof(LanguageUpdateIssue.Integrity))]
    [InlineData("length", nameof(LanguageUpdateIssue.Integrity))]
    [InlineData("stream limit", nameof(LanguageUpdateIssue.Integrity))]
    public async Task InvalidOrNonNewCandidateLeavesInstalledFileUntouched(string scenario, string expected)
    {
        using var ws = new Workspace();
        var old = ws.Pack(3);
        File.WriteAllBytes(ws.FilePath, old);
        byte[] packet = ws.Pack(4, scenario == "schema" ? 2 : 1,
            scenario == "phrases" ? [["英译中", "alpha、ALPHA", "甲"]] : null);
        if (scenario == "signature") packet[95] ^= 1;
        if (scenario == "length") packet = packet[..^1];
        var offer = Offer(scenario switch { "lower" => 2, "same" => 3, "revision" => 5, _ => 4 }, packet);
        if (scenario == "hash") offer = offer with { Sha256 = new string('0', 64) };
        if (scenario is "length" or "stream limit") offer = offer with { Size = packet.Length + (scenario == "length" ? 1 : -1) };
        using var client = ws.Client((_, _) => Task.FromResult(scenario == "stream limit" ?
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(packet)) { Headers = { ContentLength = offer.Size } } } :
            Download(packet)));
        var service = ws.Service(client);
        var failure = await Assert.ThrowsAsync<LanguageUpdateException>(() => service.InstallAsync(offer, () => scenario == "active" ? 4 : 1, null, default));
        Assert.Equal(expected, failure.Issue.ToString());
        Assert.Equal(expected == nameof(LanguageUpdateIssue.NotNewer) ? 0 : 1, ws.Requests.Count);
        Assert.Equal(SHA256.HashData(old), SHA256.HashData(File.ReadAllBytes(ws.FilePath)));
        Assert.Equal(old, File.ReadAllBytes(ws.FilePath));
        Assert.Equal(["Wayu.lang"], ws.Files);
    }

    [Fact]
    public async Task CancellationTimeoutAndConcurrentInstallAreIndependentAndClean()
    {
        using var ws = new Workspace();
        var packet = ws.Pack(2);
        var offer = Offer(2, packet);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = ws.Client(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Download(packet);
        });
        using var canceled = new CancellationTokenSource();
        var installing = ws.Service(client).InstallAsync(offer, () => 1, null, canceled.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var concurrent = await Assert.ThrowsAsync<LanguageUpdateException>(() => ws.Service(client).InstallAsync(offer, () => 1, null, default));
        Assert.Equal(LanguageUpdateIssue.Busy, concurrent.Issue);
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => installing);
        Assert.Empty(ws.Files);
        var timeout = await Assert.ThrowsAsync<LanguageUpdateException>(() => ws.Service(client, TimeSpan.FromMilliseconds(30)).CheckAsync(default));
        Assert.Equal(LanguageUpdateIssue.Timeout, timeout.Issue);
        Assert.Empty(ws.Files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPostInstallReadRestoresTheOriginalOrAbsence(bool replace)
    {
        using var ws = new Workspace();
        var old = ws.Pack(2);
        if (replace) File.WriteAllBytes(ws.FilePath, old);
        var packet = ws.Pack(3, phrases: [["英译中", "alpha", "甲"]]);
        using var client = ws.Client((_, _) => Task.FromResult(Download(packet)));
        var service = ws.Service(client, verify: _ => new(ws.Baseline, "signature"));
        Assert.Equal(LanguageUpdateIssue.Integrity, (await Assert.ThrowsAsync<LanguageUpdateException>(() =>
            service.InstallAsync(Offer(3, packet), () => 1, null, default))).Issue);
        Assert.Equal(replace, File.Exists(ws.FilePath));
        if (replace) Assert.Equal(old, File.ReadAllBytes(ws.FilePath));
        Assert.Equal(replace ? ["Wayu.lang"] : Array.Empty<string>(), ws.Files);
    }

    [Fact]
    public async Task OccupiedReplacementAndANewerManualInstallNeverOverwriteTheLiveFile()
    {
        using var ws = new Workspace();
        var old = ws.Pack(2);
        var newer = ws.Pack(4);
        var packet = ws.Pack(3);
        var offer = Offer(3, packet);
        File.WriteAllBytes(ws.FilePath, old);
        using var client = ws.Client((_, _) => Task.FromResult(Download(packet)));
        using (var busy = new FileStream(ws.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = await Assert.ThrowsAsync<LanguageUpdateException>(() => ws.Service(client).InstallAsync(offer, () => 1, null, default));
            Assert.Equal(LanguageUpdateIssue.Storage, failure.Issue);
        }
        Assert.Equal(old, File.ReadAllBytes(ws.FilePath));
        using var manual = ws.Client((_, _) =>
        {
            File.WriteAllBytes(ws.FilePath, newer);
            return Task.FromResult(Download(packet));
        });
        Assert.Equal(LanguageUpdateIssue.NotNewer, (await Assert.ThrowsAsync<LanguageUpdateException>(() =>
            ws.Service(manual).InstallAsync(offer, () => 1, null, default))).Issue);
        Assert.Equal(newer, File.ReadAllBytes(ws.FilePath));
        Assert.Equal(["Wayu.lang"], ws.Files);
    }

    [Fact]
    public async Task CalloutUpdatesSupportValidMalformedRawJsonAndEmptyDisable()
    {
        using var ws = new Workspace();
        var validCallouts = new CalloutData(
            new()
            {
                ["actor"] = new("glossary", Category: ws.Baseline.Data.Rows[0][0]),
                ["val"] = new("int", Min: 1, Max: 100, NumberMode: "digits")
            },
            [["英译中", "{actor} {val} pt", "{actor}标记{val}"]]);

        // 1. Valid callout pack installs cleanly
        var r2 = ws.Pack(2, callouts: validCallouts);
        using (var client = ws.Client((_, _) => Task.FromResult(Download(r2))))
        {
            var installed = await ws.Service(client).InstallAsync(Offer(2, r2), () => 1, null, default);
            Assert.Equal(1, installed.Pack.Callouts.RuleCount);
        }

        // 2. Malformed raw UTF-8 JSON (float Min: 1.0) is rejected as Integrity without touching Wayu.lang
        string baseJson = JsonSerializer.Serialize(ws.Baseline.Data with { Revision = 3 });
        string badRaw = baseJson[..^1] + ",\"Callouts\":{\"Slots\":{\"n\":{\"Kind\":\"int\",\"Min\":1.0,\"Max\":10,\"NumberMode\":\"digits\"}},\"Rules\":[]}}";
        var badPacket = ws.PackRawJson(System.Text.Encoding.UTF8.GetBytes(badRaw));
        using (var client = ws.Client((_, _) => Task.FromResult(Download(badPacket))))
        {
            var err = await Assert.ThrowsAsync<LanguageUpdateException>(() =>
                ws.Service(client).InstallAsync(Offer(3, badPacket), () => 2, null, default));
            Assert.Equal(LanguageUpdateIssue.Integrity, err.Issue);
        }
        Assert.Equal(r2, File.ReadAllBytes(ws.FilePath));

        // 3. Higher revision with explicit empty Callouts disables built-in/previous rules cleanly and backs up .previous
        var r4 = ws.Pack(4, callouts: new CalloutData(new(), []));
        using (var client = ws.Client((_, _) => Task.FromResult(Download(r4))))
        {
            var installed = await ws.Service(client).InstallAsync(Offer(4, r4), () => 2, null, default);
            Assert.Same(CalloutBook.Empty, installed.Pack.Callouts);
            Assert.Equal(0, installed.Pack.Callouts.RuleCount);
        }
        Assert.Equal(r4, File.ReadAllBytes(ws.FilePath));
        Assert.Equal(r2, File.ReadAllBytes(ws.FilePath + ".previous"));
    }
}
