using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Wayu;

internal enum TtsModelStatus { Ready, Missing, Corrupted, UnconfiguredCatalog }
internal sealed record TtsModelInspection(TtsModelStatus Status, string? Directory, string? MissingOrBadFile);

internal sealed class TtsModelStore(string userRoot, string appRoot, IReadOnlyList<TtsModelFileSpec>? files = null)
{
    internal static TtsModelStore Default { get; } = new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Wayu", "models", "tts", VoiceTtsCatalog.LocalPackId),
        Path.Combine(AppContext.BaseDirectory, "models", "tts", VoiceTtsCatalog.LocalPackId));

    internal string UserRoot { get; } = Path.GetFullPath(userRoot);
    internal IReadOnlyList<TtsModelFileSpec> Files { get; } = files ?? VoiceTtsCatalog.LocalFiles;
    sealed record Entry(string RelativePath, long Size, long LastWriteTimeUtcTicks, string Sha256);

    internal static string CheckedPath(string root, string relative)
    {
        string cleanRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(relative, cleanRoot));
        if (!path.Equals(cleanRoot, StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith(cleanRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Path escapes model root.");
        for (string? part = path; part != null; part = Path.GetDirectoryName(part))
        {
            try
            {
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Unexpected model link.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            if (part.Equals(cleanRoot, StringComparison.OrdinalIgnoreCase)) break;
        }
        return path;
    }

    IEnumerable<string> UserFiles() => Files.SelectMany(f => new[] { f.RelativePath,
        f.RelativePath + ".part", f.RelativePath + ".verified" }).Append("verified.stamp")
        .Select(f => CheckedPath(UserRoot, f));

    internal bool HasUserFiles()
    {
        try { return UserFiles().Any(File.Exists); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    internal void ClearUserModels()
    {
        if (!Directory.Exists(CheckedPath(UserRoot, "."))) return;
        using var gate = new FileStream(CheckedPath(UserRoot, ".download.lock"), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        foreach (var path in UserFiles().ToArray())
            if (File.Exists(path)) File.Delete(CheckedPath(UserRoot, path));
    }

    internal TtsModelInspection Inspect(bool verifyHashes = false)
    {
        if (!VoiceTtsCatalog.IsCatalogLocked(Files)) return new(TtsModelStatus.UnconfiguredCatalog, null, null);
        foreach (string root in new[] { UserRoot, Path.GetFullPath(appRoot) })
        {
            string? file = null;
            try
            {
                if (!Directory.Exists(CheckedPath(root, "."))) continue;
                var entries = new List<Entry>();
                foreach (var spec in Files)
                {
                    file = spec.RelativePath;
                    var info = new FileInfo(CheckedPath(root, file));
                    if (!info.Exists) break;
                    if (info.Length != spec.Size) return new(TtsModelStatus.Corrupted, root, file);
                    entries.Add(new(file, info.Length, info.LastWriteTimeUtc.Ticks, spec.Sha256));
                }
                if (entries.Count < Files.Count) continue;
                if (verifyHashes && !MatchesStamp(root, entries))
                {
                    foreach (var spec in Files)
                        if (!VerifySingleFile(CheckedPath(root, spec.RelativePath), spec))
                            return new(TtsModelStatus.Corrupted, root, spec.RelativePath);
                    if (root == UserRoot) WriteVerifiedStamp(root, entries);
                }
                return new(TtsModelStatus.Ready, root, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return new(TtsModelStatus.Corrupted, root, file);
            }
        }
        return new(TtsModelStatus.Missing, null, Files.FirstOrDefault(f =>
            !File.Exists(Path.Combine(UserRoot, f.RelativePath)))?.RelativePath);
    }

    static bool MatchesStamp(string root, List<Entry> entries)
    {
        var stamp = new FileInfo(CheckedPath(root, "verified.stamp"));
        if (!stamp.Exists || stamp.Length > 16384) return false;
        try
        {
            using var input = stamp.OpenRead();
            return JsonSerializer.Deserialize<Entry[]>(input)?.SequenceEqual(entries) == true;
        }
        catch (JsonException) { return false; }
    }

    internal void WriteVerifiedStamp(string root) => WriteVerifiedStamp(root, Files.Select(f =>
        new Entry(f.RelativePath, f.Size, File.GetLastWriteTimeUtc(CheckedPath(root, f.RelativePath)).Ticks, f.Sha256)).ToList());

    static void WriteVerifiedStamp(string root, List<Entry> entries)
    {
        var temp = CheckedPath(root, Path.GetRandomFileName());
        try
        {
            using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, entries);
            File.Move(temp, CheckedPath(root, "verified.stamp"), true);
        }
        finally { File.Delete(temp); }
    }

    internal bool VerifySingleFile(string path, TtsModelFileSpec spec)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != spec.Size) return false;
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input)).Equals(spec.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
