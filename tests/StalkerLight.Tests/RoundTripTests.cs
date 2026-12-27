using System.Text;

namespace StalkerLight.Tests;

/// <summary>Makes a tiny fake install, packs it, installs it, then updates and repairs it.</summary>
public sealed class RoundTripTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "light-" + Guid.NewGuid().ToString("N"));
    private string Source => Path.Combine(_work, "full");
    private string Copy => Path.Combine(_work, "copy");
    private string Target => Path.Combine(_work, "game");
    private const string Profile = "ROMEO - test";

    public RoundTripTests()
    {
        Put("Anomaly/AnomalyLauncher.exe", "launcher");
        Put("Anomaly/bin/AnomalyDX11AVX.exe", "engine");
        Put("Anomaly/db/levels/map.db0", "map");
        Put("Anomaly/appdata/user.ltx", "xrr_player_name George");
        Put("Anomaly/appdata/xrrazom_lan_id.bin", "my id");
        Put("Anomaly/appdata/savedgames/one.scop", "my save");
        Put("Anomaly/appdata/dhf_weapon_presets.ltx", "presets");
        Put("GAMMA/ModOrganizer.exe", "mo2");
        Put("GAMMA/ModOrganizer.ini", "my paths");
        Put("GAMMA/dlls/a.dll", "dll");
        Put("GAMMA/downloads/big.7z", "archive");
        Put("GAMMA/webcache/nexus_cookies.dat", "cookies");
        Put("GAMMA/.Grok's Modpack Installer/x.bin", "leftover");
        Put("GAMMA/overwrite/gamedata/configs/axr_options.ltx", "options");
        Put("GAMMA/overwrite/bin/appdata/private.txt", "private");
        Put("GAMMA/profiles/" + Profile + "/settings.ini", "[General]");
        Modlist("# header", "+xrRazom Co-op", "+Top Δ", "-Off", "-Section_separator", "+Base");
        Put("GAMMA/mods/xrRazom Co-op/gamedata/scripts/coop.script", "coop 1");
        Put("GAMMA/mods/Top Δ/meta.ini", "top meta");
        Put("GAMMA/mods/Top Δ/gamedata/scripts/shared.script", "top wins");
        Put("GAMMA/mods/Off/gamedata/scripts/off.script", "off");
        Put("GAMMA/mods/Section_separator/meta.ini", "section");
        Put("GAMMA/mods/Base/meta.ini", "base meta");
        Put("GAMMA/mods/Base/gamedata/scripts/shared.script", "base loses");
        Put("GAMMA/mods/Base/gamedata/scripts/only.script", "base only");
        Put("GAMMA/mods/Base/gamedata/textures/wpn/gun.dds", Dds(4096));
        Put("GAMMA/mods/Base/gamedata/textures/act/outfit.dds", Dds(4096));
        Put("GAMMA/mods/Base/gamedata/textures/ui/menu.dds", Dds(4096));
        var sound = new byte[100_000];
        new Random(1).NextBytes(sound);
        Put("GAMMA/mods/Base/gamedata/sounds/a.ogg", sound);
        Put("GAMMA/mods/Top Δ/gamedata/sounds/b.ogg", sound);
    }

    public void Dispose() { if (Directory.Exists(_work)) Directory.Delete(_work, true); }

    private static string At(string root, string path) => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
    private void Put(string path, string text) => Put(path, Encoding.UTF8.GetBytes(text));
    private void Put(string path, byte[] data)
    {
        var full = At(Source, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);
    }
    private void Modlist(params string[] lines) => Put("GAMMA/profiles/" + Profile + "/modlist.txt", string.Join("\r\n", lines) + "\r\n");
    private string Got(string path) => File.ReadAllText(At(Target, path));
    private bool Has(string path) => File.Exists(At(Target, path));

    // DXT5 with a full set of levels, like the real files.
    private static byte[] Dds(int side)
    {
        var levels = new List<int>();
        for (var s = side; ; s /= 2) { levels.Add(Math.Max(1, (s + 3) / 4) * Math.Max(1, (s + 3) / 4) * 16); if (s == 1) break; }
        var data = new byte[128 + levels.Sum()];
        Encoding.ASCII.GetBytes("DDS ").CopyTo(data, 0);
        BitConverter.GetBytes(side).CopyTo(data, 12);
        BitConverter.GetBytes(side).CopyTo(data, 16);
        BitConverter.GetBytes(levels.Count).CopyTo(data, 28);
        BitConverter.GetBytes(4).CopyTo(data, 80);
        Encoding.ASCII.GetBytes("DXT5").CopyTo(data, 84);
        return data;
    }
    private static int Side(string path) => BitConverter.ToInt32(File.ReadAllBytes(path), 16);

    private Task<PackSummary> Pack(TextureSize size = TextureSize.Mix) => new Packer(Source, Copy, size, _ => { }, 1 << 20).RunAsync(default);
    private Task<InstallSummary> Install(bool repair = false) => new LightInstaller(new FolderSource(Copy), Target, _ => { }).RunAsync(repair, default);

    [Fact]
    public async Task InstallsOnlyWhatTheGameUses()
    {
        var before = Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.GetLastWriteTimeUtc);
        await Pack();
        await Install();

        Assert.Equal("top wins", Got("GAMMA/mods/Top Δ/gamedata/scripts/shared.script"));
        Assert.False(Has("GAMMA/mods/Base/gamedata/scripts/shared.script"));
        Assert.Equal("base only", Got("GAMMA/mods/Base/gamedata/scripts/only.script"));
        Assert.Equal("base meta", Got("GAMMA/mods/Base/meta.ini"));
        Assert.Equal("section", Got("GAMMA/mods/Section_separator/meta.ini"));
        Assert.False(Directory.Exists(At(Target, "GAMMA/mods/Off")));
        Assert.Equal("# header\r\n+xrRazom Co-op\r\n+Top Δ\r\n-Section_separator\r\n+Base\r\n", Got("GAMMA/profiles/" + Profile + "/modlist.txt"));

        Assert.Equal(2048, Side(At(Target, "GAMMA/mods/Base/gamedata/textures/wpn/gun.dds")));
        Assert.Equal(1024, Side(At(Target, "GAMMA/mods/Base/gamedata/textures/act/outfit.dds")));
        Assert.Equal(4096, Side(At(Target, "GAMMA/mods/Base/gamedata/textures/ui/menu.dds")));
        Assert.Equal(File.ReadAllBytes(At(Target, "GAMMA/mods/Top Δ/gamedata/sounds/b.ogg")), File.ReadAllBytes(At(Target, "GAMMA/mods/Base/gamedata/sounds/a.ogg")));

        Assert.Equal(before, Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.GetLastWriteTimeUtc));
    }

    [Fact]
    public async Task PersonalFilesStayOut()
    {
        await Pack();
        var listed = Manifest.Read(File.ReadAllBytes(Path.Combine(Copy, Manifest.FileName))).Files.Select(f => f.Path).ToList();
        foreach (var word in new[] { "user.ltx", "lan_id", "savedgames", "cookies", "private.txt", "downloads", "Grok", "ModOrganizer.ini" })
            Assert.DoesNotContain(listed, path => path.Contains(word));
        Assert.Contains("GAMMA/overwrite/gamedata/configs/axr_options.ltx", listed);
        Assert.Contains("Anomaly/appdata/dhf_weapon_presets.ltx", listed);
    }

    [Fact]
    public async Task UpdatesOnlyWhatChangedAndKeepsPlayerFiles()
    {
        await Pack();
        await Install();
        var options = At(Target, "GAMMA/overwrite/gamedata/configs/axr_options.ltx");
        File.WriteAllText(options, "my own options");
        var save = At(Target, "Anomaly/appdata/savedgames/mine.scop");
        Directory.CreateDirectory(Path.GetDirectoryName(save)!);
        File.WriteAllText(save, "mine");

        Assert.Equal(0, (await Pack()).NewPacks);
        var same = await Install();
        Assert.Equal((0, 0), (same.FilesWritten, same.FilesRemoved));

        Put("GAMMA/mods/xrRazom Co-op/gamedata/scripts/coop.script", "coop 2");
        File.Delete(At(Source, "GAMMA/mods/Base/gamedata/scripts/only.script"));
        await Pack();
        var update = await Install();
        Assert.Equal("coop 2", Got("GAMMA/mods/xrRazom Co-op/gamedata/scripts/coop.script"));
        Assert.Equal((1, 1), (update.FilesWritten, update.FilesRemoved));
        Assert.False(Has("GAMMA/mods/Base/gamedata/scripts/only.script"));
        Assert.Equal("my own options", File.ReadAllText(options));
        Assert.Equal("mine", File.ReadAllText(save));
    }

    [Fact]
    public async Task RepairFixesDamageAndLinkedCopiesDontSpreadIt()
    {
        await Pack();
        await Install();
        File.WriteAllText(At(Target, "Anomaly/db/levels/map.db0"), "bad");
        File.Delete(At(Target, "GAMMA/dlls/a.dll"));
        await Install(repair: true);
        Assert.Equal("map", Got("Anomaly/db/levels/map.db0"));
        Assert.Equal("dll", Got("GAMMA/dlls/a.dll"));

        // Change one of two identical files: the other must keep the old sound.
        var changed = new byte[100_000];
        new Random(2).NextBytes(changed);
        var old = File.ReadAllBytes(At(Target, "GAMMA/mods/Top Δ/gamedata/sounds/b.ogg"));
        Put("GAMMA/mods/Base/gamedata/sounds/a.ogg", changed);
        await Pack();
        await Install();
        Assert.Equal(changed, File.ReadAllBytes(At(Target, "GAMMA/mods/Base/gamedata/sounds/a.ogg")));
        Assert.Equal(old, File.ReadAllBytes(At(Target, "GAMMA/mods/Top Δ/gamedata/sounds/b.ogg")));
    }

    [Fact]
    public async Task RefusesDamagedPacksAndForeignFolders()
    {
        await Pack();
        var pack = Directory.GetFiles(Copy, "coop-*.zip").First();
        var good = File.ReadAllBytes(pack);
        var bad = (byte[])good.Clone();
        bad[bad.Length / 2] ^= 0xFF;
        File.WriteAllBytes(pack, bad);
        await Assert.ThrowsAsync<LightException>(() => Install());
        File.WriteAllBytes(pack, good);
        await Install(); // carries on where it stopped
        Assert.Equal("engine", Got("Anomaly/bin/AnomalyDX11AVX.exe"));

        var other = Path.Combine(_work, "other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "mine.txt"), "mine");
        await Assert.ThrowsAsync<LightException>(() => new LightInstaller(new FolderSource(Copy), other, _ => { }).RunAsync(false, default));
        Assert.Single(Directory.GetFileSystemEntries(other));
    }

    [Fact]
    public async Task SetsUpEachPc()
    {
        await Pack();
        await Install();
        GameSetup.Apply(Target, Profile, "Bob\r\nxrr_host_session off");
        var ini = Got("GAMMA/ModOrganizer.ini");
        Assert.Contains("selected_profile=@ByteArray(" + Profile + ")", ini);
        Assert.Contains("gamePath=@ByteArray(" + Path.Combine(Target, "Anomaly").Replace("\\", "\\\\") + ")", ini);
        Assert.Contains("title=Anomaly (DX11-AVX)", ini);
        var user = File.ReadAllLines(At(Target, "Anomaly/appdata/user.ltx"));
        Assert.Equal("xrr_player_name Bobxrr_host_session off", Assert.Single(user, l => l.StartsWith("xrr_player_name")));
        Assert.Single(user, l => l.StartsWith("xrr_max_players "));

        File.WriteAllText(At(Target, "Anomaly/appdata/user.ltx"), "mine");
        GameSetup.Apply(Target, Profile, "Other");
        Assert.Equal("mine", Got("Anomaly/appdata/user.ltx"));
    }

    [Fact]
    public async Task NeedsTheMultiplayerSettingsUpdate()
    {
        Modlist("+MeeMaster - Multiplayer Settings", "+Base");
        Put("GAMMA/mods/MeeMaster - Multiplayer Settings/gamedata/scripts/mp_settings.script", "plain");
        await Assert.ThrowsAsync<LightException>(() => Pack());

        Modlist("+ROMEO - Multiplayer Settings REDone", "+MeeMaster - Multiplayer Settings", "+Base");
        Put("GAMMA/mods/ROMEO - Multiplayer Settings REDone/gamedata/scripts/mp_settings.script", "updated");
        Put("GAMMA/mods/ROMEO - Multiplayer Settings REDone/gamedata/configs/text/eng/ui_st_mp_settings_redone.xml", "text");
        await Pack();
        await Install();
        Assert.Equal("updated", Got("GAMMA/mods/ROMEO - Multiplayer Settings REDone/gamedata/scripts/mp_settings.script"));
        Assert.StartsWith("+ROMEO - Multiplayer Settings REDone", Got("GAMMA/profiles/" + Profile + "/modlist.txt"));
    }

    [Fact]
    public void FixesOnlyTheOldEnemyNumbers()
    {
        var path = At(Target, "GAMMA/overwrite/gamedata/configs/axr_options.ltx");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        static string Options(string[] pages, string game) => string.Concat(pages.Select((value, i) =>
                $"        mp_settings/mps_p{i + 1}/mutant_pop    = {value}\r\n        mp_settings/mps_p{i + 1}/stalker_pop   = {value}\r\n"))
            + $"        alife/general/alife_mutant_pop   = {game}\r\n        alife/general/alife_stalker_pop  = {game}\r\n";

        File.WriteAllText(path, Options(["0.5", "1", "1.5", "2"], "0.5"));
        GameSetup.FixPopulation(Target);
        Assert.Equal(Options(["1", "1", "1", "1"], "1"), File.ReadAllText(path));

        var mine = Options(["0.5", "1", "1.5", "3"], "0.5");
        File.WriteAllText(path, mine);
        GameSetup.FixPopulation(Target);
        Assert.Equal(mine, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("GAMMA/../../evil.exe")]
    [InlineData("C:/Windows/evil.exe")]
    [InlineData("GAMMA\\..\\evil.exe")]
    [InlineData("_light/installed.json")]
    [InlineData("GAMMA/a.txt:stream")]
    public void RefusesUnsafePaths(string path)
    {
        var manifest = new Manifest(1, "1", Profile, [], [new FileEntry(path, 1, "AA", "a.zip")], [new PackEntry("a.zip", 1, "AA")]);
        Assert.Throws<LightException>(() => Manifest.Read(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest)));
    }

    [Theory]
    [InlineData(@"C:\StalkerLight", true)]
    [InlineData(@"D:\Games\Stalker Light", true)]
    [InlineData(@"C:\", false)]
    [InlineData(@"C:\Program Files\Stalker", false)]
    [InlineData(@"C:\Spiele\Stälker", false)]
    public void ChecksTheInstallFolder(string folder, bool fine) => Assert.Equal(fine, LightInstaller.Problem(folder) == null);
}
