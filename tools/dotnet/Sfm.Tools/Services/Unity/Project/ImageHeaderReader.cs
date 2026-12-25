using System.Buffers.Binary;

namespace Sfm.Tools.Services.Unity.Project;

/// <summary>
/// Reads pixel dimensions from common raster image headers (PNG, BMP, TGA, JPEG)
/// without decoding pixel data or requiring external imaging libraries.
/// </summary>
internal static class ImageHeaderReader
{
    public static readonly IReadOnlySet<string> SupportedExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".tga", ".bmp" };

    public static bool TryReadDimensions(string imagePath, out int width, out int height)
    {
        width = 0;
        height = 0;

        var ext = Path.GetExtension(imagePath).ToLowerInvariant();
        if (!SupportedExtensions.Contains(ext))
            return false;

        using var fs = File.OpenRead(imagePath);

        return ext switch
        {
            ".png" => TryReadPngDimensions(fs, out width, out height),
            ".tga" => TryReadTgaDimensions(fs, out width, out height),
            ".bmp" => TryReadBmpDimensions(fs, out width, out height),
            ".jpg" or ".jpeg" => TryReadJpegDimensions(fs, out width, out height),
            _ => false,
        };
    }

    private static bool TryReadPngDimensions(Stream stream, out int width, out int height)
    {
        width = height = 0;
        Span<byte> buf = stackalloc byte[24];
        if (stream.ReadAtLeast(buf, 24, throwOnEndOfStream: false) < 24)
            return false;
        if (buf[0] != 0x89 || buf[1] != 0x50 || buf[2] != 0x4E || buf[3] != 0x47 ||
            buf[4] != 0x0D || buf[5] != 0x0A || buf[6] != 0x1A || buf[7] != 0x0A)
        {
            return false;
        }

        // First chunk must be IHDR (bytes 12..15)
        if (buf[12] != (byte)'I' || buf[13] != (byte)'H' || buf[14] != (byte)'D' || buf[15] != (byte)'R')
            return false;

        width = BinaryPrimitives.ReadInt32BigEndian(buf[16..20]);
        height = BinaryPrimitives.ReadInt32BigEndian(buf[20..24]);
        return width > 0 && height > 0;
    }

    private static bool TryReadBmpDimensions(Stream stream, out int width, out int height)
    {
        width = height = 0;
        Span<byte> buf = stackalloc byte[26];
        var read = stream.ReadAtLeast(buf, 26, throwOnEndOfStream: false);
        if (read < 22 || buf[0] != (byte)'B' || buf[1] != (byte)'M')
            return false;

        var dibSize = BinaryPrimitives.ReadUInt32LittleEndian(buf[14..18]);
        if (dibSize == 12)
        {
            // OS/2 BITMAPCOREHEADER uses 16-bit unsigned width/height at offsets 18..22
            width = BinaryPrimitives.ReadUInt16LittleEndian(buf[18..20]);
            height = BinaryPrimitives.ReadUInt16LittleEndian(buf[20..22]);
            return width > 0 && height > 0;
        }

        if (dibSize < 40 || read < 26)
            return false;

        width = BinaryPrimitives.ReadInt32LittleEndian(buf[18..22]);
        var rawH = BinaryPrimitives.ReadInt32LittleEndian(buf[22..26]);
        if (rawH == int.MinValue)
            return false;

        height = Math.Abs(rawH);
        return width > 0 && height > 0;
    }

    private static bool TryReadTgaDimensions(Stream stream, out int width, out int height)
    {
        width = height = 0;
        Span<byte> buf = stackalloc byte[18];
        if (stream.ReadAtLeast(buf, 18, throwOnEndOfStream: false) < 18)
            return false;

        var imageType = buf[2];
        if (imageType is not (1 or 2 or 3 or 9 or 10 or 11))
            return false;

        width = BinaryPrimitives.ReadUInt16LittleEndian(buf[12..14]);
        height = BinaryPrimitives.ReadUInt16LittleEndian(buf[14..16]);
        return width > 0 && height > 0;
    }

    private static bool TryReadJpegDimensions(Stream stream, out int width, out int height)
    {
        width = height = 0;
        Span<byte> header = stackalloc byte[2];
        if (stream.ReadAtLeast(header, 2, throwOnEndOfStream: false) < 2 ||
            header[0] != 0xFF || header[1] != 0xD8)
        {
            return false;
        }

        Span<byte> segLenBuf = stackalloc byte[2];
        Span<byte> sofBuf = stackalloc byte[5];
        while (true)
        {
            var b = stream.ReadByte();
            if (b < 0) return false;
            if (b != 0xFF) continue;

            int marker;
            do
            {
                marker = stream.ReadByte();
                if (marker < 0) return false;
            } while (marker == 0xFF);

            if (marker is 0xD9 or 0xDA)
                return false;

            // Standalone markers with no 2-byte length field (stuffed 0x00, TEM, RST0..RST7, SOI)
            if (marker is 0x00 or 0x01 or 0xD8 or (>= 0xD0 and <= 0xD7))
                continue;

            if (stream.ReadAtLeast(segLenBuf, 2, throwOnEndOfStream: false) < 2)
                return false;

            var segLen = BinaryPrimitives.ReadUInt16BigEndian(segLenBuf);
            if (segLen < 2)
                return false;

            if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
            {
                if (segLen < 7 || stream.ReadAtLeast(sofBuf, 5, throwOnEndOfStream: false) < 5)
                    return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(sofBuf[1..3]);
                width = BinaryPrimitives.ReadUInt16BigEndian(sofBuf[3..5]);
                return width > 0 && height > 0;
            }

            if (stream.CanSeek)
                stream.Seek(segLen - 2, SeekOrigin.Current);
            else
                return false;
        }
    }
}
