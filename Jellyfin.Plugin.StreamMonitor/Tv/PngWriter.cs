using System.IO.Compression;
using System.Text;

namespace Jellyfin.Plugin.StreamMonitor.Tv;

/// <summary>Writes a canvas as an RGB PNG.</summary>
public static class PngWriter
{
    public static byte[] Encode(Canvas c)
    {
        int w = c.Width, h = c.Height;
        var stride = (w * 3) + 1;
        var raw = new byte[h * stride];
        for (var y = 0; y < h; y++)
        {
            Buffer.BlockCopy(c.Pixels, y * w * 3, raw, (y * stride) + 1, w * 3);
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, true))
            {
                z.Write(raw, 0, raw.Length);
            }

            compressed = ms.ToArray();
        }

        using var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        Be(ihdr, 0, (uint)w);
        Be(ihdr, 4, (uint)h);
        ihdr[8] = 8;
        ihdr[9] = 2; // RGB
        Chunk(png, "IHDR", ihdr);
        Chunk(png, "IDAT", compressed);
        Chunk(png, "IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    private static void Be(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24);
        b[o + 1] = (byte)(v >> 16);
        b[o + 2] = (byte)(v >> 8);
        b[o + 3] = (byte)v;
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        Be(len, 0, (uint)data.Length);
        s.Write(len);
        var t = Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        var crc = 0xFFFFFFFFu;
        foreach (var bb in t.Concat(data))
        {
            crc ^= bb;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        var c = new byte[4];
        Be(c, 0, ~crc);
        s.Write(c);
    }
}
