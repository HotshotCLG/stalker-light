using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StalkerLight;

/// <summary>An expected problem, worded for the person using the program.</summary>
public sealed class LightException(string message) : Exception(message);

/// <param name="Path">Relative to the install folder, with forward slashes.</param>
/// <param name="Pack">The pack holding the content, or null when CopyOf is set.</param>
/// <param name="CopyOf">An identical file that this one is linked to.</param>
/// <param name="Keep">A starter settings file: written once, never overwritten.</param>
public sealed record FileEntry(string Path, long Size, string Hash, string? Pack, string? CopyOf = null, bool Keep = false);

public sealed record PackEntry(string Name, long Size, string Hash);

public sealed partial record Manifest(int Format, string Version, string Profile, List<string> Folders, List<FileEntry> Files, List<PackEntry> Packs)
{
    public const int CurrentFormat = 1;
    public const string FileName = "light.json";
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex SafePack();

    public void Save(string path)
    {
        var temp = path + ".new";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this, Options));
        File.Move(temp, path, true);
    }

    public static Manifest Read(byte[] json)
    {
        Manifest? manifest;
        try { manifest = JsonSerializer.Deserialize<Manifest>(json, Options); }
        catch (JsonException) { manifest = null; }
        if (manifest?.Files == null || manifest.Packs == null || manifest.Folders == null)
            throw new LightException("The game copy's file list is damaged. Get a fresh copy.");
        if (manifest.Format != CurrentFormat)
            throw new LightException("This game copy was made for a different version of the installer. Download the latest installer.");
        manifest.Check();
        return manifest;
    }

    private void Check()
    {
        var packs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in Packs)
            if (!SafePack().IsMatch(pack.Name) || !packs.Add(pack.Name)) throw new LightException("Unsafe pack name: " + pack.Name);
        foreach (var folder in Folders) CheckPath(folder);
        var content = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Files)
        {
            CheckPath(file.Path);
            if (!content.TryAdd(file.Path, file)) throw new LightException("Listed twice: " + file.Path);
        }
        foreach (var file in Files)
        {
            if (file.CopyOf == null)
            {
                if (file.Pack == null || !packs.Contains(file.Pack)) throw new LightException("No pack holds " + file.Path);
            }
            else if (!content.TryGetValue(file.CopyOf, out var original) || original.CopyOf != null || original.Keep || original.Hash != file.Hash)
                throw new LightException("Bad copy entry: " + file.Path);
        }
    }

    // The list may come from a download, so a path must never lead outside the install folder.
    private static void CheckPath(string path)
    {
        var parts = path.Split('/');
        if (parts[0] is not ("Anomaly" or "GAMMA")
            || path.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0
            || path.Any(char.IsControl)
            || parts.Any(part => part.Length == 0 || part.All(c => c is '.' or ' ')))
            throw new LightException("Unsafe path in the file list: " + path);
    }

    public static string Hex(byte[] hash) => Convert.ToHexString(hash);

    public static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using var stream = Open(path);
        return Hex(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
    }

    public static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 17, FileOptions.SequentialScan | FileOptions.Asynchronous);
}
