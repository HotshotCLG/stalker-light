using System.Buffers.Binary;
using System.Text;

namespace StalkerLight;

public enum TextureSize { Mix, TwoK, OneK, Original }

/// <summary>Drops the largest levels of a DDS texture. Nothing is recompressed.</summary>
public static class Textures
{
    private const string Root = "gamedata/textures/";

    // Blurring these would hurt menus, scopes, sky, terrain or effects.
    private static readonly HashSet<string> Never = new(StringComparer.OrdinalIgnoreCase)
        { "ui", "shaders", "sky", "terrain", "fx", "pfx", "internal", "lights", "glow", "intro" };

    // NPC outfits, items and world surfaces: 1K in the mix. Everything else, such as guns and hands: 2K.
    private static readonly HashSet<string> Small = new(StringComparer.OrdinalIgnoreCase)
        { "act", "gscfokya", "nestandart", "hip", "item", "prop", "romeo_backpacks", "briks", "crete", "mtl", "ston", "wall",
          "wood", "floor", "door", "tile", "grnd", "detail", "trees", "corp", "ceil", "roof", "veh", "wind" };

    /// <returns>The largest side to keep, or 0 to leave the file alone.</returns>
    public static int Limit(string insideMod, long length, TextureSize size)
    {
        if (size == TextureSize.Original || length < 1024 * 1024) return 0;
        if (!insideMod.StartsWith(Root, StringComparison.OrdinalIgnoreCase) || !insideMod.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)) return 0;
        var rest = insideMod[Root.Length..];
        var cut = rest.IndexOf('/');
        if (cut < 0 || Never.Contains(rest[..cut])) return 0;
        bool Has(string word) => rest.Contains(word, StringComparison.OrdinalIgnoreCase);
        if (Has("crosshair") || Has("reticle") || Has("reticule")) return 0;
        return size switch
        {
            TextureSize.OneK => 1024,
            TextureSize.TwoK => 2048,
            _ => Small.Contains(rest[..cut]) && !Has("hand") ? 1024 : 2048
        };
    }

    private static uint Read(byte[] data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at));
    private static void Write(byte[] data, int at, long value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), (uint)value);

    private static long LevelSize(int width, int height, int level, int block, int bits)
    {
        long w = Math.Max(1, width >> level), h = Math.Max(1, height >> level);
        return block > 0 ? (w + 3) / 4 * ((h + 3) / 4) * block : (w * bits + 7) / 8 * h;
    }

    /// <returns>The same array when the file is already small or has a layout this doesn't know.</returns>
    public static byte[] Shrink(byte[] data, int max)
    {
        if (data.Length < 148 || Encoding.ASCII.GetString(data, 0, 4) != "DDS ") return data;
        int height = (int)Read(data, 12), width = (int)Read(data, 16), mips = (int)Read(data, 28);
        if (width <= 0 || height <= 0 || Math.Max(width, height) <= max || Read(data, 112) != 0) return data; // small, cube or volume

        int start = 128, block = 0, bits = 0;
        if ((Read(data, 80) & 4) != 0)
        {
            var code = Encoding.ASCII.GetString(data, 84, 4);
            if (code is "DXT1" or "ATI1" or "BC4U") block = 8;
            else if (code is "DXT3" or "DXT5" or "ATI2" or "BC5U") block = 16;
            else if (code == "DX10" && Read(data, 140) == 1)
            {
                start = 148;
                var format = Read(data, 128);
                if (format is (>= 70 and <= 72) or (>= 79 and <= 81)) block = 8;
                else if (format is (>= 73 and <= 78) or (>= 82 and <= 84) or (>= 94 and <= 99)) block = 16;
                else return data;
            }
            else return data;
        }
        else
        {
            bits = (int)Read(data, 88);
            if (bits is not (8 or 16 or 24 or 32)) return data;
        }

        var skip = 0;
        while (Math.Max(width >> skip, height >> skip) > max) skip++;
        if (mips <= skip || mips > 16) return data;

        long offset = start, total = start;
        for (var i = 0; i < mips; i++)
        {
            var level = LevelSize(width, height, i, block, bits);
            if (i < skip) offset += level;
            total += level;
        }
        if (total != data.Length) return data;

        int newWidth = Math.Max(1, width >> skip), newHeight = Math.Max(1, height >> skip);
        var result = new byte[start + data.Length - offset];
        data.AsSpan(0, start).CopyTo(result);
        data.AsSpan((int)offset).CopyTo(result.AsSpan(start));
        Write(result, 12, newHeight);
        Write(result, 16, newWidth);
        Write(result, 28, mips - skip);
        Write(result, 20, block > 0 ? LevelSize(newWidth, newHeight, 0, block, bits) : (newWidth * bits + 7) / 8);
        return result;
    }
}
