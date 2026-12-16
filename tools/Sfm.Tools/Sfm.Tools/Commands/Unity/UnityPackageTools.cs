using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Commands.Unity;

internal static partial class UnityPackageTools
{
    [GeneratedRegex(@"^[0-9a-f]{32}$")]
    private static partial Regex HexGuidRegex();

    [GeneratedRegex(@"error\s+(CS\d+):\s*(.*)$")]
    private static partial Regex CompilerErrorRegex();

    [GeneratedRegex(@"warning\s+CS\d+:")]
    private static partial Regex CompilerWarningRegex();

    public static string? TryReadMetaGuid(string metaPath)
    {
        if (!File.Exists(metaPath))
            return null;

        try
        {
            if (!UnityYamlFile.TryLoad(metaPath, out var yaml) || yaml is null || yaml.Documents.Count == 0)
                return null;

            var guid = yaml.Documents[0].Root.GetString("guid");
            return guid is not null && HexGuidRegex().IsMatch(guid) ? guid : null;
        }
        catch
        {
            return null;
        }
    }

    public static UnityLogParseResult ParseUnityCompileLog(string logPath)
    {
        if (!File.Exists(logPath))
            throw new FileNotFoundException($"Unity log file not found: '{logPath}'.", logPath);

        var totalErrors = 0;
        var totalWarnings = 0;
        var byCode = new Dictionary<string, (int Count, List<string> Samples)>(StringComparer.Ordinal);

        foreach (var rawLine in File.ReadLines(logPath))
        {
            var line = rawLine.TrimEnd('\r');
            var errMatch = CompilerErrorRegex().Match(line);
            if (errMatch.Success)
            {
                totalErrors++;
                var code = errMatch.Groups[1].Value;
                if (!byCode.TryGetValue(code, out var bucket))
                    bucket = (0, new List<string>());

                if (bucket.Samples.Count < 5)
                    bucket.Samples.Add(line);
                byCode[code] = (bucket.Count + 1, bucket.Samples);
                continue;
            }

            if (CompilerWarningRegex().IsMatch(line))
                totalWarnings++;
        }

        var errors = byCode
            .OrderByDescending(kv => kv.Value.Count)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new UnityLogError(kv.Key, kv.Value.Count, kv.Value.Samples))
            .ToList();

        return new UnityLogParseResult(logPath, totalErrors, totalWarnings, errors);
    }

    // RFC 1320 MD4 for Unity DLL MonoScript fileID = int32_le(MD4(uint32_le(115) + utf8(ns) + utf8(name))[0..4])
    internal static int ComputeUnityDllFileId(string ns, string className)
    {
        var nsBytes = Encoding.UTF8.GetBytes(ns);
        var nameBytes = Encoding.UTF8.GetBytes(className);
        var input = new byte[4 + nsBytes.Length + nameBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), 115u);
        nsBytes.CopyTo(input, 4);
        nameBytes.CopyTo(input, 4 + nsBytes.Length);
        var digest = ComputeMd4(input);
        return BinaryPrimitives.ReadInt32LittleEndian(digest.AsSpan(0, 4));
    }

    private static byte[] ComputeMd4(byte[] input)
    {
        var bitLen = (ulong)input.Length * 8UL;
        var padLen = ((56 - ((input.Length + 1) % 64)) + 64) % 64;
        var buf = new byte[input.Length + 1 + padLen + 8];
        Buffer.BlockCopy(input, 0, buf, 0, input.Length);
        buf[input.Length] = 0x80;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(buf.Length - 8, 8), bitLen);

        var a = 0x67452301u;
        var b = 0xefcdab89u;
        var c = 0x98badcfeu;
        var d = 0x10325476u;

        var x = new uint[16];
        ReadOnlySpan<int> o2 = [0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15];
        ReadOnlySpan<int> o3 = [0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15];
        ReadOnlySpan<int> s1 = [3, 7, 11, 19];
        ReadOnlySpan<int> s2 = [3, 5, 9, 13];
        ReadOnlySpan<int> s3 = [3, 9, 11, 15];

        static uint RotL(uint value, int shift) => (value << shift) | (value >> (32 - shift));

        for (var off = 0; off < buf.Length; off += 64)
        {
            for (var i = 0; i < 16; i++)
                x[i] = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + i * 4, 4));

            var aa = a;
            var bb = b;
            var cc = c;
            var dd = d;

            for (var k = 0; k < 16; k++)
            {
                var s = s1[k & 3];
                switch (k & 3)
                {
                    case 0: a = RotL(a + ((b & c) | (~b & d)) + x[k], s); break;
                    case 1: d = RotL(d + ((a & b) | (~a & c)) + x[k], s); break;
                    case 2: c = RotL(c + ((d & a) | (~d & b)) + x[k], s); break;
                    case 3: b = RotL(b + ((c & d) | (~c & a)) + x[k], s); break;
                }
            }

            for (var i = 0; i < 16; i++)
            {
                var k = o2[i];
                var s = s2[i & 3];
                switch (i & 3)
                {
                    case 0: a = RotL(a + ((b & c) | (b & d) | (c & d)) + x[k] + 0x5a827999u, s); break;
                    case 1: d = RotL(d + ((a & b) | (a & c) | (b & c)) + x[k] + 0x5a827999u, s); break;
                    case 2: c = RotL(c + ((d & a) | (d & b) | (a & b)) + x[k] + 0x5a827999u, s); break;
                    case 3: b = RotL(b + ((c & d) | (c & a) | (d & a)) + x[k] + 0x5a827999u, s); break;
                }
            }

            for (var i = 0; i < 16; i++)
            {
                var k = o3[i];
                var s = s3[i & 3];
                switch (i & 3)
                {
                    case 0: a = RotL(a + (b ^ c ^ d) + x[k] + 0x6ed9eba1u, s); break;
                    case 1: d = RotL(d + (a ^ b ^ c) + x[k] + 0x6ed9eba1u, s); break;
                    case 2: c = RotL(c + (d ^ a ^ b) + x[k] + 0x6ed9eba1u, s); break;
                    case 3: b = RotL(b + (c ^ d ^ a) + x[k] + 0x6ed9eba1u, s); break;
                }
            }

            a += aa;
            b += bb;
            c += cc;
            d += dd;
        }

        var digest = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(digest.AsSpan(0, 4), a);
        BinaryPrimitives.WriteUInt32LittleEndian(digest.AsSpan(4, 4), b);
        BinaryPrimitives.WriteUInt32LittleEndian(digest.AsSpan(8, 4), c);
        BinaryPrimitives.WriteUInt32LittleEndian(digest.AsSpan(12, 4), d);
        return digest;
    }
}
