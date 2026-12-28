using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using static Wayu.TtsModelStore;

namespace Wayu;

internal sealed class TtsModelDownloader(TtsModelStore store, HttpClient? client = null,
    IReadOnlyList<string>? mirrors = null, TimeSpan? fileTimeout = null, TimeSpan? idleTimeout = null)
{
    static readonly HttpClient Production = LanguagePackUpdater.CreateIsolatedClient();

    internal async Task DownloadAsync(IProgress<int>? progress, CancellationToken ct)
    {
        if (!VoiceTtsCatalog.IsCatalogLocked(store.Files)) throw new InvalidDataException();
        ct.ThrowIfCancellationRequested();
        string root = store.UserRoot;
        Directory.CreateDirectory(CheckedPath(root, "."));
        using var gate = new FileStream(CheckedPath(root, ".download.lock"), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        long total = store.Files.Sum(f => f.Size), done = 0;
        // Keep completed downloads outside the live catalog until the entire set
        // verifies. A canceled transfer may resume at the next file, never mid-file.
        var pending = new List<(string Ready, string Target)>();
        foreach (var spec in store.Files)
        {
            ct.ThrowIfCancellationRequested();
            string dest = CheckedPath(root, spec.RelativePath);
            string ready = CheckedPath(root, spec.RelativePath + ".verified");
            if (!store.VerifySingleFile(dest, spec))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (!store.VerifySingleFile(ready, spec))
                    await DownloadFileAsync(spec, ready, bytes => progress?.Report((int)((done + bytes) * 100 / total)), ct)
                        .ConfigureAwait(false);
                pending.Add((ready, spec.RelativePath));
            }
            else if (File.Exists(ready)) File.Delete(ready);
            done += spec.Size;
            progress?.Report((int)(done * 100 / total));
        }
        ct.ThrowIfCancellationRequested();
        foreach (var (ready, target) in pending)
            File.Move(CheckedPath(root, ready), CheckedPath(root, target), true);
        store.WriteVerifiedStamp(root);
    }

    async Task DownloadFileAsync(TtsModelFileSpec spec, string ready, Action<long> report, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(fileTimeout ?? TimeSpan.FromMinutes(10));
        ct = limit.Token;
        var sources = mirrors ?? spec.MirrorUrls;
        if (sources.Count == 0) throw new InvalidOperationException();
        string part = CheckedPath(store.UserRoot, spec.RelativePath + ".part");
        for (int i = 0; i < sources.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            File.Delete(part);
            try
            {
                await FetchAsync(new Uri(sources[i]), spec, part, report, ct)
                    .ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                File.Move(CheckedPath(store.UserRoot, part), CheckedPath(store.UserRoot, ready), true);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && i + 1 < sources.Count &&
                ex is IOException or InvalidDataException or HttpRequestException or OperationCanceledException or InvalidOperationException) { }
            finally { File.Delete(CheckedPath(store.UserRoot, part)); }
        }
    }

    async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(Uri uri, CancellationToken ct)
    {
        for (int hop = 0; hop <= 3; hop++)
        {
            if (!VoiceTtsCatalog.IsAllowedDownloadUri(uri)) throw new InvalidOperationException();
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("Wayu/1.0");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(idleTimeout ?? TimeSpan.FromSeconds(20));
            var response = await (client ?? Production).SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            using (response)
                uri = new Uri(uri, response.Headers.Location ?? throw new InvalidOperationException());
        }
        throw new InvalidOperationException();
    }

    async Task FetchAsync(Uri uri, TtsModelFileSpec spec, string part, Action<long> report, CancellationToken ct)
    {
        using var response = await SendWithValidatedRedirectsAsync(uri, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != spec.Size) throw new InvalidDataException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(idleTimeout ?? TimeSpan.FromSeconds(20));
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long read = 0;
        while (true)
        {
            timeout.CancelAfter(idleTimeout ?? TimeSpan.FromSeconds(20));
            int n = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            if (n == 0) break;
            if ((read += n) > spec.Size) throw new InvalidDataException();
            hash.AppendData(buffer, 0, n);
            await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            report(read);
        }
        if (read != spec.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(spec.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }
}
