using System.Diagnostics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.RegularExpressions;

namespace StalkerLight;

/// <summary>The parts that differ on every PC: folder paths, player name and shortcuts.</summary>
public static class GameSetup
{
    private static readonly string[] Renderers = ["DX11AVX", "DX11", "DX10AVX", "DX10", "DX9AVX", "DX9", "DX8AVX", "DX8"];
    private static string Title(string renderer) => "Anomaly (" + renderer.Replace("AVX", "-AVX") + ")";
    public static string PlayTitle => Title(Avx.IsSupported ? "DX11AVX" : "DX11");
    public static string Organizer(string root) => Path.Combine(root, "GAMMA", "ModOrganizer.exe");
    public static bool Installed(string root) => File.Exists(Organizer(root)) && File.Exists(Path.Combine(root, "GAMMA", "ModOrganizer.ini"));

    /// <summary>Mod Organizer and the game don't start without Microsoft's Visual C++ files.</summary>
    public static bool HasRuntime()
    {
        using var machine = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
        using var key = machine.OpenSubKey(@"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64");
        return key?.GetValue("Installed") is 1;
    }

    public static void OpenRuntimeDownload() =>
        Process.Start(new ProcessStartInfo("https://aka.ms/vs/17/release/vc_redist.x64.exe") { UseShellExecute = true });

    public static string CleanName(string typed)
    {
        var name = new string(typed.Where(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '_' or '-').ToArray()).Trim();
        if (name.Length > 24) name = name[..24].Trim();
        return name.Length == 0 ? "Stalker" : name;
    }

    public static void Apply(string root, string profile, string player)
    {
        WriteOrganizer(root, profile);
        WriteUser(root, player);
        FixPopulation(root);
    }

    // The first light copies had enemy numbers at half of what ROMEO uses. Settings are kept on update,
    // so they are put right here, but only when all eight are still exactly as they came.
    public static void FixPopulation(string root)
    {
        var path = Path.Combine(root, "GAMMA", "overwrite", "gamedata", "configs", "axr_options.ltx");
        if (!File.Exists(path)) return;
        var text = File.ReadAllText(path, Encoding.Latin1);
        string[] old = ["0.5", "1", "1.5", "2"];
        var pages = new Regex(@"(?m)^(\s*mp_settings/mps_p([1-4])/(?:stalker|mutant)_pop\s*= )([0-9.]+)");
        var found = pages.Matches(text);
        if (found.Count != 8 || found.Any(m => m.Groups[3].Value != old[m.Groups[2].Value[0] - '1'])) return;
        text = pages.Replace(text, m => m.Groups[1].Value + "1");
        text = Regex.Replace(text, @"(?m)^(\s*alife/general/alife_(?:stalker|mutant)_pop\s*= )[0-9.]+", m => m.Groups[1].Value + "1");
        File.WriteAllText(path, text, Encoding.Latin1);
    }

    internal static void WriteOrganizer(string root, string profile)
    {
        var ini = Path.Combine(root, "GAMMA", "ModOrganizer.ini");
        var game = Path.Combine(root, "Anomaly");
        var gamePath = "gamePath=@ByteArray(" + game.Replace("\\", "\\\\") + ")";
        // Keep the player's window layout and settings unless the game was moved.
        if (File.Exists(ini) && File.ReadLines(ini).Contains(gamePath)) return;

        static string Slashes(string path) => path.Replace('\\', '/');
        var entries = new List<(string Title, string Binary, string Folder)> { ("Anomaly Launcher", Path.Combine(game, "AnomalyLauncher.exe"), game) };
        entries.AddRange(Renderers.Select(r => (Title(r), Path.Combine(game, "bin", "Anomaly" + r + ".exe"), Path.Combine(game, "bin"))));
        var text = new StringBuilder()
            .AppendLine("[General]")
            .AppendLine("gameName=STALKER Anomaly")
            .AppendLine("selected_profile=@ByteArray(" + profile + ")")
            .AppendLine(gamePath)
            .AppendLine("first_start=false")
            .AppendLine()
            .AppendLine("[customExecutables]")
            .AppendLine("size=" + entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var (title, binary, folder) = entries[i];
            var key = (i + 1) + "\\";
            text.AppendLine(key + "arguments=")
                .AppendLine(key + "binary=" + Slashes(binary))
                .AppendLine(key + "hide=false")
                .AppendLine(key + "ownicon=true")
                .AppendLine(key + "steamAppID=480")
                .AppendLine(key + "title=" + title)
                .AppendLine(key + "toolbar=false")
                .AppendLine(key + "workingDirectory=" + Slashes(folder));
        }
        File.WriteAllText(ini, text.ToString(), new UTF8Encoding(false));
    }

    internal static void WriteUser(string root, string player)
    {
        var path = Path.Combine(root, "Anomaly", "appdata", "user.ltx");
        if (File.Exists(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        static string Key(string line) => line.Split(' ')[0];
        var coop = Default("coop.ltx").Where(l => l.StartsWith("xrr_", StringComparison.Ordinal) && Key(l) != "xrr_player_name")
            .Append("xrr_player_name " + CleanName(player)).ToList();
        var replaced = coop.Select(Key).ToHashSet(StringComparer.Ordinal);
        File.WriteAllLines(path, Default("user.ltx").Where(l => !replaced.Contains(Key(l))).Concat(coop), Encoding.Latin1);
    }

    private static List<string> Default(string name)
    {
        using var stream = typeof(GameSetup).Assembly.GetManifestResourceStream(name) ?? throw new LightException("This build is missing " + name + ".");
        using var reader = new StreamReader(stream, Encoding.Latin1);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    private static string PlayArgument => "\"moshortcut://:" + PlayTitle + "\"";

    public static void Play(string root) => Process.Start(new ProcessStartInfo(Organizer(root), PlayArgument)
        { UseShellExecute = true, WorkingDirectory = Path.Combine(root, "GAMMA") });

    public static void CreateShortcut(string root)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new LightException("Windows couldn't create the desktop shortcut. Use Play here instead.");
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic link = shell.CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Stalker Light.lnk"));
        link.TargetPath = Organizer(root);
        link.Arguments = PlayArgument;
        link.WorkingDirectory = Path.Combine(root, "GAMMA");
        link.IconLocation = Path.Combine(root, "Anomaly", "AnomalyLauncher.exe") + ",0";
        link.Save();
    }
}
