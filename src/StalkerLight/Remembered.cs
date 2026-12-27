using System.Text.Json;

namespace StalkerLight;

/// <summary>What was typed last time, so updating is one click. Kept on this PC only.</summary>
public sealed record Remembered(string Link, string Target, string Name)
{
    private static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StalkerLight", "settings.json");

    public static Remembered Load()
    {
        try
        {
            if (JsonSerializer.Deserialize<Remembered>(File.ReadAllBytes(FilePath)) is { Link: not null, Target: not null, Name: not null } saved) return saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new Remembered("", @"C:\StalkerLight", "");
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllBytes(FilePath, JsonSerializer.SerializeToUtf8Bytes(this));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // only a convenience
    }
}
