using System.ComponentModel;
using System.Diagnostics;

namespace StalkerLight;

public static class Running
{
    /// <summary>Stops when the game or Mod Organizer is running from this folder.</summary>
    public static void Require(string root)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                string name;
                try { name = process.ProcessName; }
                catch (InvalidOperationException) { continue; } // it just closed
                if (!name.StartsWith("Anomaly", StringComparison.OrdinalIgnoreCase)
                    && !name.Equals("ModOrganizer", StringComparison.OrdinalIgnoreCase)) continue;
                string? path = null;
                try { path = process.MainModule?.FileName; }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
                // An unreadable path means it runs as administrator, so assume it is this one.
                if (path == null || path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    throw new LightException("Close the game and Mod Organizer first, then try again.");
            }
        }
    }
}
