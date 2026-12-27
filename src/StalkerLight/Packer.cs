using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace StalkerLight;

public readonly record struct Progress(string Text, double Fraction);

public sealed record PackSummary(int Mods, int Files, long Installed, long Download, long Unused, long SavedByTextures, long SavedByLinks, int NewPacks);

/// <summary>Turns a finished full install into packs for the light version. The full install is only read.</summary>
public sealed class Packer(string source, string output, TextureSize size, Action<Progress> report, long packTarget = 250L << 20)
{
    private const string LowRes = "zz-LowRes Textures";
    private const int Buckets = 96;

    // Everything personal is left out by listing what goes in, not what stays out.
    private static readonly string[] AppData = ["clikrad_lean_presets.ltx", "dhf_weapon_presets.ltx", "dvm_weapon_presets.ltx"];
    private static readonly string[] Overwrite = ["axr_options.ltx", "laser_settings_user.ltx", "medik_reposition_gui.ltx",
        "mod_system_pdar_fonts_step.ltx", "pdar_settings.ltx"];
    private static readonly string[] ProfileFiles = ["archives.txt", "initweaks.ini", "lockedorder.txt", "settings.ini"];
    private static readonly HashSet<string> SkippedInGamma = new(StringComparer.OrdinalIgnoreCase)
    {
        "mods", "downloads", "overwrite", "profiles", ".Grok's Modpack Installer", "webcache", "crashDumps", "logs",
        "ModOrganizer.ini", "nxmhandler.ini", "nxmhandler.log", "resume.txt", "dump_running_process.bat", "unins000.exe", "unins000.dat"
    };

    // Art and sound only. The game may write to its text files, and a write would reach every linked copy.
    private static readonly HashSet<string> Linkable = new(StringComparer.OrdinalIgnoreCase) { ".dds", ".ogf", ".omf", ".ogg", ".ogm" };

    private sealed class Planned
    {
        public required string Target;
        public required string Group;
        public string? From;
        public byte[]? Text;
        public int Limit;
        public bool Keep;
        public bool CanLink;
        public long Before;
        public long Size;
        public string Hash = "";
        public string? CopyOf;
        public string? Pack;
    }

    private readonly List<Planned> _files = [];
    private readonly List<string> _folders = [];
    private long _unused;

    public static string? FindProfile(string root)
    {
        var profiles = Path.Combine(root, "GAMMA", "profiles");
        if (!Directory.Exists(profiles)) return null;
        return Directory.GetDirectories(profiles, "ROMEO - *").Where(p => File.Exists(Path.Combine(p, "modlist.txt")))
            .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase).Select(Path.GetFileName).FirstOrDefault();
    }

    public async Task<PackSummary> RunAsync(CancellationToken token)
    {
        var profile = FindProfile(source) ?? throw new LightException("No Romeo profile was found. Choose the folder that holds Anomaly and GAMMA.");
        if (!File.Exists(Path.Combine(source, "Anomaly", "AnomalyLauncher.exe")) || !File.Exists(Path.Combine(source, "GAMMA", "ModOrganizer.exe")))
            throw new LightException("That folder isn't a finished install. Choose the folder that holds Anomaly and GAMMA.");
        if (Inside(source, output) || Inside(output, source))
            throw new LightException("Save the light copy outside the game folder.");
        Running.Require(source);

        report(new("Looking through your install...", 0));
        var mods = PlanMods(profile);
        PlanGame();
        PlanOrganizer(profile);
        _files.Sort((a, b) => string.CompareOrdinal(a.Target, b.Target));

        await HashAsync(token).ConfigureAwait(false);
        LinkCopies();
        var packs = AssignPacks();
        return await WriteAsync(profile, mods, packs, token).ConfigureAwait(false);
    }

    private static bool Inside(string parent, string child)
    {
        static string Full(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) + Path.DirectorySeparatorChar;
        return Full(child).StartsWith(Full(parent), StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<FileInfo> Walk(string folder) =>
        new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        });

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private int PlanMods(string profile)
    {
        var folder = Path.Combine(source, "GAMMA", "mods");
        var modlist = Path.Combine(source, "GAMMA", "profiles", profile, "modlist.txt");
        var kept = new List<string>();
        var enabled = new List<string>();
        foreach (var line in File.ReadAllLines(modlist, new UTF8Encoding(false)))
        {
            if (line.Length < 2 || line[0] is not ('+' or '-')) { kept.Add(line); continue; }
            var name = line[1..];
            var separator = name.EndsWith("_separator", StringComparison.OrdinalIgnoreCase);
            if (name == LowRes || (line[0] == '-' && !separator)) continue;
            if (!Directory.Exists(Path.Combine(folder, name)))
                throw new LightException("A switched-on mod is missing its folder: " + name + ". Fix that in Mod Organizer first.");
            kept.Add(line);
            if (separator) _folders.Add("GAMMA/mods/" + name);
            else enabled.Add(name);
        }
        if (enabled.Count == 0) throw new LightException("No mods are switched on in the Romeo profile.");
        // The light copy has no add-on choices, so it must leave with everything Romeo Ops Launcher sets up.
        bool Has(string file) => enabled.Any(name => File.Exists(Path.Combine(folder, name, file.Replace('/', Path.DirectorySeparatorChar))));
        if (Has("gamedata/scripts/mp_settings.script") && !Has("gamedata/configs/text/eng/ui_st_mp_settings_redone.xml"))
            throw new LightException("Your install is missing the Multiplayer Settings update. Open Romeo Ops Launcher, go to Add-ons and press Update next to Multiplayer Settings. Then try again.");

        // The first line has the highest priority, so the first copy of a file is the one the game loads.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in enabled)
        {
            var root = Path.Combine(folder, name);
            var coop = name is "xrRazom Co-op" or "xrr_patches" || name.StartsWith("MeeMaster", StringComparison.Ordinal);
            var group = coop ? "coop" : "mods" + (Stable(name) % Buckets).ToString("00");
            foreach (var file in Walk(root))
            {
                var inside = Relative(root, file.FullName);
                if (!inside.Equals("meta.ini", StringComparison.OrdinalIgnoreCase))
                {
                    var hidden = inside.EndsWith(".mohidden", StringComparison.OrdinalIgnoreCase)
                        || inside.Contains(".mohidden/", StringComparison.OrdinalIgnoreCase);
                    if (hidden || !seen.Add(inside)) { _unused += file.Length; continue; }
                }
                Add(file, "GAMMA/mods/" + name + "/" + inside, group, coop ? 0 : Textures.Limit(inside, file.Length, size),
                    canLink: Linkable.Contains(Path.GetExtension(inside)));
            }
            // A mod whose files are all replaced must still have its folder.
            _folders.Add("GAMMA/mods/" + name);
        }
        foreach (var separator in _folders.Where(f => f.EndsWith("_separator", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var meta = new FileInfo(Path.Combine(source, separator.Replace('/', Path.DirectorySeparatorChar), "meta.ini"));
            if (meta.Exists) Add(meta, separator + "/meta.ini", "setup");
        }
        AddText("GAMMA/profiles/" + profile + "/modlist.txt", string.Join("\r\n", kept) + "\r\n");
        return enabled.Count;
    }

    private void PlanGame()
    {
        var root = Path.Combine(source, "Anomaly");
        foreach (var file in Walk(root))
        {
            var inside = Relative(root, file.FullName);
            if (inside.StartsWith("appdata/", StringComparison.OrdinalIgnoreCase)) continue;
            // The co-op engine and its loose files change together with the xrRazom mod.
            var engine = inside.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) || inside.StartsWith("gamedata/", StringComparison.OrdinalIgnoreCase);
            Add(file, "Anomaly/" + inside, engine ? "coop" : "game");
        }
        foreach (var name in AppData)
        {
            var file = new FileInfo(Path.Combine(root, "appdata", name));
            if (file.Exists) Add(file, "Anomaly/appdata/" + name, "setup", keep: true);
        }
    }

    private void PlanOrganizer(string profile)
    {
        var root = Path.Combine(source, "GAMMA");
        foreach (var file in new DirectoryInfo(root).EnumerateFiles())
            if (!SkippedInGamma.Contains(file.Name)) Add(file, "GAMMA/" + file.Name, "organizer");
        foreach (var folder in new DirectoryInfo(root).EnumerateDirectories())
        {
            if (SkippedInGamma.Contains(folder.Name) || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            foreach (var file in Walk(folder.FullName)) Add(file, "GAMMA/" + Relative(root, file.FullName), "organizer");
        }
        foreach (var name in ProfileFiles)
        {
            var file = new FileInfo(Path.Combine(root, "profiles", profile, name));
            if (file.Exists) Add(file, "GAMMA/profiles/" + profile + "/" + name, "setup", keep: true);
        }
        foreach (var name in Overwrite)
        {
            var file = new FileInfo(Path.Combine(root, "overwrite", "gamedata", "configs", name));
            if (file.Exists) Add(file, "GAMMA/overwrite/gamedata/configs/" + name, "setup", keep: true);
        }
        _folders.Add("GAMMA/downloads");
        _folders.Add("GAMMA/overwrite");
    }

    private void Add(FileInfo file, string target, string group, int limit = 0, bool keep = false, bool canLink = false) =>
        _files.Add(new Planned { Target = target, Group = group, From = file.FullName, Before = file.Length, Limit = limit, Keep = keep, CanLink = canLink && file.Length >= 65536 });

    private void AddText(string target, string text)
    {
        var bytes = new UTF8Encoding(false).GetBytes(text);
        _files.Add(new Planned { Target = target, Group = "setup", Text = bytes, Before = bytes.Length });
    }

    private static uint Stable(string text) => BitConverter.ToUInt32(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToLowerInvariant())), 0);

    /// <returns>Changed content held in memory, or null when the file is used exactly as it is.</returns>
    private static async Task<byte[]?> ChangedAsync(Planned file, CancellationToken token)
    {
        if (file.Text != null) return file.Text;
        if (file.Limit == 0) return null;
        return Textures.Shrink(await File.ReadAllBytesAsync(file.From!, token).ConfigureAwait(false), file.Limit);
    }

    private async Task HashAsync(CancellationToken token)
    {
        long total = Math.Max(1, _files.Sum(f => f.Before)), done = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var gate = new object();
        await Parallel.ForEachAsync(_files, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, async (file, ct) =>
        {
            var changed = await ChangedAsync(file, ct).ConfigureAwait(false);
            if (changed != null)
            {
                file.Size = changed.Length;
                file.Hash = Manifest.Hex(SHA256.HashData(changed));
            }
            else
            {
                file.Size = file.Before;
                file.Hash = await Manifest.HashFileAsync(file.From!, ct).ConfigureAwait(false);
            }
            lock (gate)
            {
                done += file.Before;
                if (clock.ElapsedMilliseconds < 200) return;
                clock.Restart();
                report(new($"Reading files and shrinking textures: {done >> 30} of {total >> 30} GB", 0.4 * done / total));
            }
        }).ConfigureAwait(false);
    }

    private void LinkCopies()
    {
        var first = new Dictionary<string, Planned>();
        foreach (var file in _files)
        {
            if (!file.CanLink) continue;
            if (first.TryGetValue(file.Hash, out var original)) file.CopyOf = original.Target;
            else first.Add(file.Hash, file);
        }
    }

    // Names come from the content, so a pack that didn't change keeps its name and nobody downloads it again.
    private List<(string Name, List<Planned> Files)> AssignPacks()
    {
        var packs = new List<(string, List<Planned>)>();
        foreach (var group in _files.Where(f => f.CopyOf == null).GroupBy(f => f.Group).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var current = new List<Planned>();
            long size = 0;
            foreach (var file in group)
            {
                if (current.Count > 0 && size + file.Size > packTarget) Flush();
                current.Add(file);
                size += file.Size;
            }
            if (current.Count > 0) Flush();

            void Flush()
            {
                var list = string.Join("\n", current.Select(f => f.Target + "|" + f.Hash));
                var name = group.Key + "-" + Manifest.Hex(SHA256.HashData(Encoding.UTF8.GetBytes(list)))[..16].ToLowerInvariant() + ".zip";
                foreach (var file in current) file.Pack = name;
                packs.Add((name, current));
                current = [];
                size = 0;
            }
        }
        return packs;
    }

    private async Task<PackSummary> WriteAsync(string profile, int mods, List<(string Name, List<Planned> Files)> packs, CancellationToken token)
    {
        Directory.CreateDirectory(output);
        var manifestPath = Path.Combine(output, Manifest.FileName);
        var known = new Dictionary<string, PackEntry>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(manifestPath))
        {
            try { foreach (var pack in Manifest.Read(await File.ReadAllBytesAsync(manifestPath, token).ConfigureAwait(false)).Packs) known[pack.Name] = pack; }
            catch (LightException) { }
        }
        bool Reusable(string name) => known.TryGetValue(name, out var pack)
            && new FileInfo(Path.Combine(output, name)) is { Exists: true } file && file.Length == pack.Size;

        var todo = packs.Where(p => !Reusable(p.Name)).ToList();
        var raw = todo.Sum(p => p.Files.Sum(f => f.Size));
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(output))!).AvailableFreeSpace;
        if (free < raw + (1L << 30))
            throw new LightException($"The drive for the light copy needs up to {Gb(raw)} free. It has {Gb(free)}.");

        long done = 0;
        var gate = new object();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var made = new System.Collections.Concurrent.ConcurrentDictionary<string, PackEntry>(StringComparer.OrdinalIgnoreCase);
        var workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token }, async (pack, ct) =>
        {
            var final = Path.Combine(output, pack.Name);
            var partial = final + ".part";
            try
            {
                await using (var stream = new FileStream(partial, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 17))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    foreach (var file in pack.Files)
                    {
                        await WriteFileAsync(zip, file, ct).ConfigureAwait(false);
                        lock (gate)
                        {
                            done += file.Size;
                            if (clock.ElapsedMilliseconds < 200) continue;
                            clock.Restart();
                            report(new($"Packing: {done >> 30} of {raw >> 30} GB", 0.4 + 0.6 * done / Math.Max(1, raw)));
                        }
                    }
                }
                var hash = await Manifest.HashFileAsync(partial, ct).ConfigureAwait(false);
                File.Move(partial, final, true);
                made[pack.Name] = new PackEntry(pack.Name, new FileInfo(final).Length, hash);
            }
            finally { File.Delete(partial); }
        }).ConfigureAwait(false);

        var entries = packs.Select(p => made.TryGetValue(p.Name, out var entry) ? entry : known[p.Name]).ToList();
        var files = _files.Select(f => new FileEntry(f.Target, f.Size, f.Hash, f.CopyOf == null ? f.Pack : null, f.CopyOf, f.Keep)).ToList();
        var folders = _folders.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
        var manifest = new Manifest(Manifest.CurrentFormat, DateTime.Now.ToString("yyyy.MM.dd.HHmm"), profile, folders, files, entries);
        Manifest.Read(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest)); // catch a bad list here, not on a friend's PC
        manifest.Save(manifestPath);

        // Only packs this program listed before are cleaned up.
        var current = entries.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var old in known.Keys.Where(name => !current.Contains(name))) File.Delete(Path.Combine(output, old));

        report(new("Done.", 1));
        return new PackSummary(mods, files.Count, _files.Where(f => f.CopyOf == null).Sum(f => f.Size), entries.Sum(p => p.Size), _unused,
            _files.Sum(f => f.Before - f.Size), _files.Where(f => f.CopyOf != null).Sum(f => f.Size), todo.Count);
    }

    private static async Task WriteFileAsync(ZipArchive zip, Planned file, CancellationToken token)
    {
        var level = Path.GetExtension(file.Target).ToLowerInvariant() is ".ogg" or ".ogm" or ".png" or ".jpg" ? CompressionLevel.NoCompression : CompressionLevel.Optimal;
        await using var entry = zip.CreateEntry(file.Target, level).Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (await ChangedAsync(file, token).ConfigureAwait(false) is { } changed)
        {
            hash.AppendData(changed);
            await entry.WriteAsync(changed, token).ConfigureAwait(false);
        }
        else
        {
            await using var input = Manifest.Open(file.From!);
            var buffer = new byte[1 << 17];
            int got;
            while ((got = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, got);
                await entry.WriteAsync(buffer.AsMemory(0, got), token).ConfigureAwait(false);
            }
        }
        if (Manifest.Hex(hash.GetHashAndReset()) != file.Hash)
            throw new LightException("A file changed while packing: " + file.Target + ". Close the game and Mod Organizer, then try again.");
    }

    public static string Gb(long bytes) => (bytes / (double)(1L << 30)).ToString("0.0") + " GB";
}
