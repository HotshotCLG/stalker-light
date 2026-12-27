using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StalkerLight;

/// <summary>Where packs come from: a folder or a private link.</summary>
public interface IPackSource
{
    Task<byte[]> ReadManifestAsync(CancellationToken token);
    /// <returns>The pack on disk. Temporary is true when the installer should delete it afterwards.</returns>
    Task<(string Path, bool Temporary)> FetchAsync(PackEntry pack, string tempFolder, Action<long> received, CancellationToken token);
}

public sealed class FolderSource(string folder) : IPackSource
{
    public async Task<byte[]> ReadManifestAsync(CancellationToken token)
    {
        var path = Path.Combine(folder, Manifest.FileName);
        if (!File.Exists(path)) throw new LightException("No light copy was found in that folder. Choose the folder that holds " + Manifest.FileName + ".");
        return await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
    }

    public Task<(string Path, bool Temporary)> FetchAsync(PackEntry pack, string tempFolder, Action<long> received, CancellationToken token)
    {
        var path = Path.Combine(folder, pack.Name);
        if (!File.Exists(path)) throw new LightException("The light copy is missing " + pack.Name + ". Copy the whole folder again.");
        return Task.FromResult((path, false));
    }
}

public sealed record InstallSummary(string Version, string Profile, int FilesWritten, int PacksUsed, int FilesRemoved);

public sealed partial class LightInstaller(IPackSource source, string target, Action<Progress> report)
{
    /// <summary>A pack that is still downloading. It is kept when the installer stops, so it can carry on.</summary>
    public const string PartialEnding = ".part";

    /// <summary>What this program has put in the folder, so it never deletes anything else.</summary>
    private sealed record State(Dictionary<string, string> Files, string Version);

    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
    private string Own => Path.Combine(_root, "_light");
    private string StatePath => Path.Combine(Own, "installed.json");
    private string Temp => Path.Combine(Own, "temp");

    // The game engine and Mod Organizer both trip over unusual characters, and mod paths are already very long.
    [GeneratedRegex(@"^[A-Za-z]:\\[A-Za-z0-9 _.\-\\]+$")]
    private static partial Regex PlainPath();

    public static string? Problem(string folder)
    {
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim())); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return "That folder name isn't valid."; }
        if (!PlainPath().IsMatch(full)) return @"Use a folder on a drive with only plain letters, numbers and spaces, such as C:\StalkerLight.";
        if (full.Length > 40) return @"That folder path is too long for some mods. Use a short one, such as C:\StalkerLight.";
        if (full.Contains(@"\Program Files", StringComparison.OrdinalIgnoreCase) || full.Contains("OneDrive", StringComparison.OrdinalIgnoreCase))
            return @"Don't use Program Files or OneDrive. Use a folder such as C:\StalkerLight.";
        return null;
    }

    private string Full(string relative) => Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

    public async Task<InstallSummary> RunAsync(bool repair, CancellationToken token)
    {
        report(new("Checking what's needed...", 0));
        var manifest = Manifest.Read(await source.ReadManifestAsync(token).ConfigureAwait(false));
        Running.Require(_root);
        var state = Load();
        if (state == null && Directory.Exists(_root) && Directory.EnumerateFileSystemEntries(_root).Any())
            throw new LightException("That folder already has other files in it. Choose an empty or new folder.");
        Directory.CreateDirectory(Own);
        state ??= new State(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "");
        Save(state);
        ClearTemp(keepPartial: true);

        var needed = new List<FileEntry>();
        for (var i = 0; i < manifest.Files.Count; i++)
        {
            var file = manifest.Files[i];
            if (repair && i % 50 == 0) report(new($"Checking files: {i} of {manifest.Files.Count}", 0.3 * i / manifest.Files.Count));
            if (!await CurrentAsync(file, state, repair, token).ConfigureAwait(false)) needed.Add(file);
        }

        var packs = manifest.Packs.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var work = needed.Where(f => f.CopyOf == null).GroupBy(f => f.Pack!, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Pack: packs[g.Key], Files: g.ToList())).ToList();
        RequireSpace(needed, work.Select(w => w.Pack.Size).DefaultIfEmpty(0).Max());

        long total = Math.Max(1, work.Sum(w => w.Pack.Size)), done = 0;
        var start = repair ? 0.3 : 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < work.Count; i++)
        {
            var (pack, files) = work[i];
            var label = $"Installing part {i + 1} of {work.Count}";
            void Step(double part) => report(new(label, start + (0.98 - start) * (done + part * pack.Size) / total));
            Step(0);
            void Received(long got)
            {
                var part = 0.5 * got / Math.Max(1, pack.Size);
                var share = (done + part * pack.Size) / total;
                var left = clock.Elapsed.TotalSeconds < 30 || share < 0.005 ? "" : ", about " + Minutes(clock.Elapsed * ((1 - share) / share)) + " left";
                report(new($"Downloading: {Packer.Gb(done + got)} of {Packer.Gb(total)}{left}", start + (0.98 - start) * share));
            }
            var (path, temporary) = await source.FetchAsync(pack, Temp, Received, token).ConfigureAwait(false);
            try
            {
                if (new FileInfo(path).Length != pack.Size || await Manifest.HashFileAsync(path, token).ConfigureAwait(false) != pack.Hash)
                    throw new LightException("One part of the game copy is damaged: " + pack.Name + ". Get that file again, then try again.");
                Step(0.5);
                await ExtractAsync(path, files, state, token).ConfigureAwait(false);
            }
            finally { if (temporary) File.Delete(path); }
            Save(state);
            done += pack.Size;
        }

        report(new("Finishing...", 0.98));
        foreach (var file in needed.Where(f => f.CopyOf != null))
        {
            token.ThrowIfCancellationRequested();
            LinkOrCopy(Full(file.CopyOf!), Full(file.Path));
            state.Files[file.Path] = file.Hash;
        }

        var listed = manifest.Files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removed = state.Files.Keys.Where(path => !listed.Contains(path)).ToList();
        foreach (var path in removed)
        {
            Delete(Full(path));
            state.Files.Remove(path);
        }
        foreach (var folder in manifest.Folders) Directory.CreateDirectory(Full(folder));
        if (needed.Count > 0)
        {
            // Shaders built from older files can break the picture. The game rebuilds them.
            var shaders = Full("Anomaly/appdata/shaders_cache");
            if (Directory.Exists(shaders)) Directory.Delete(shaders, true);
        }
        Save(state with { Version = manifest.Version });
        ClearTemp(keepPartial: false);
        report(new("Done.", 1));
        return new InstallSummary(manifest.Version, manifest.Profile, needed.Count, work.Count, removed.Count);
    }

    private async Task<bool> CurrentAsync(FileEntry file, State state, bool repair, CancellationToken token)
    {
        var info = new FileInfo(Full(file.Path));
        if (!info.Exists) return false;
        if (file.Keep) return true;
        if (!state.Files.TryGetValue(file.Path, out var hash) || hash != file.Hash) return false;
        return !repair || (info.Length == file.Size && await Manifest.HashFileAsync(info.FullName, token).ConfigureAwait(false) == file.Hash);
    }

    private void RequireSpace(List<FileEntry> needed, long largestPack)
    {
        var bytes = needed.Where(f => f.CopyOf == null).Sum(f => f.Size) + largestPack + (2L << 30);
        var free = new DriveInfo(Path.GetPathRoot(_root)!).AvailableFreeSpace;
        if (needed.Count > 0 && free < bytes)
            throw new LightException($"This needs about {Packer.Gb(bytes)} free on {Path.GetPathRoot(_root)}. You have {Packer.Gb(free)}.");
    }

    private async Task ExtractAsync(string path, List<FileEntry> files, State state, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(path);
        var buffer = new byte[1 << 17];
        foreach (var file in files)
        {
            var entry = zip.GetEntry(file.Path) ?? throw new LightException("The game copy is missing " + file.Path + ".");
            var temp = Path.Combine(Temp, "file");
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using (var input = entry.Open())
                await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 17))
                {
                    int got;
                    long size = 0;
                    while ((got = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        if ((size += got) > file.Size) break;
                        hash.AppendData(buffer, 0, got);
                        await output.WriteAsync(buffer.AsMemory(0, got), token).ConfigureAwait(false);
                    }
                }
                if (Manifest.Hex(hash.GetHashAndReset()) != file.Hash) throw new LightException("A file didn't unpack correctly: " + file.Path + ".");
            }
            Replace(temp, Full(file.Path));
            if (!file.Keep) state.Files[file.Path] = file.Hash;
        }
    }

    // Moving a finished file into place also breaks any old link, so a linked twin is never changed by accident.
    private static void Replace(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        ClearReadOnly(to);
        File.Move(from, to, true);
    }

    private static void ClearReadOnly(string path)
    {
        if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, FileAttributes.Normal);
    }

    private static void Delete(string path)
    {
        if (!File.Exists(path)) return;
        ClearReadOnly(path);
        File.Delete(path);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);

    private static void LinkOrCopy(string existing, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Delete(path);
        // Drives that aren't NTFS, and files with too many links, get a normal copy.
        if (!CreateHardLink(@"\\?\" + path, @"\\?\" + existing, IntPtr.Zero)) File.Copy(existing, path);
    }

    private static string Minutes(TimeSpan time)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling(time.TotalMinutes));
        return minutes < 60 ? minutes + " min" : $"{minutes / 60} h {minutes % 60} min";
    }

    private void ClearTemp(bool keepPartial)
    {
        Directory.CreateDirectory(Temp);
        foreach (var file in Directory.EnumerateFiles(Temp).ToList())
            if (!keepPartial || !file.EndsWith(PartialEnding, StringComparison.OrdinalIgnoreCase)) File.Delete(file);
    }

    private State? Load()
    {
        if (!File.Exists(StatePath)) return null;
        try
        {
            var saved = JsonSerializer.Deserialize<State>(File.ReadAllBytes(StatePath));
            if (saved?.Files != null) return saved with { Files = new Dictionary<string, string>(saved.Files, StringComparer.OrdinalIgnoreCase) };
        }
        catch (JsonException) { }
        // Unreadable: treat every file as unknown, so it is all written again.
        return new State(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "");
    }

    private void Save(State state)
    {
        var temp = StatePath + ".new";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(state));
        File.Move(temp, StatePath, true);
    }
}
