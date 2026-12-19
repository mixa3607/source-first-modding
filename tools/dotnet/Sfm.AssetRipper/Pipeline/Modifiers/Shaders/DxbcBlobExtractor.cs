using AssetRipper.SourceGenerated.Classes.ClassID_48;
using ShaderRipper.Data;
using ShaderRipper.Game;
using RipperShader = ShaderRipper.Data.Shader;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Shaders;

/// <summary>
/// Populates compressed platform shader payload tables on <see cref="RipperShader"/>
/// and extracts raw non-DXIL DXBC containers for batch pre-disassembly.
/// </summary>
internal static class DxbcBlobExtractor
{
    public static void PopulatePayloads(IShader shader, RipperShader into)
    {
        if (!shader.Has_CompressedBlob() || shader.CompressedBlob.Length == 0 || !shader.Has_Platforms())
            return;

        var count = shader.Platforms.Count;
        if (count == 0)
            return;

        var nested = shader.Has_CompressedLengths_AssetList_AssetList_UInt32();
        var platforms = new List<uint>(count);
        var offsets = new List<uint[]>(count);
        var compressedLengths = new List<uint[]>(count);
        var decompressedLengths = new List<uint[]>(count);

        for (var i = 0; i < count; i++)
        {
            var off = ReadPlatformTable(shader, i, nested, TableKind.Offsets);
            var clen = ReadPlatformTable(shader, i, nested, TableKind.CompressedLengths);
            var dlen = ReadPlatformTable(shader, i, nested, TableKind.DecompressedLengths);
            if (off.Length == 0 || clen.Length == 0 || dlen.Length == 0)
                continue;

            platforms.Add(shader.Platforms[i]);
            offsets.Add(off);
            compressedLengths.Add(clen);
            decompressedLengths.Add(dlen);
        }

        if (platforms.Count == 0)
            return;

        into.Platforms = [.. platforms];
        into.Offsets = [.. offsets];
        into.CompressedLengths = [.. compressedLengths];
        into.DecompressedLengths = [.. decompressedLengths];
        into.CompressedBlob = shader.CompressedBlob;
    }

    public static List<byte[]> ExtractContainers(RipperShader shader)
    {
        var containers = new List<byte[]>();
        if (shader.Platforms.Length == 0 || shader.CompressedBlob.Length == 0)
            return containers;

        var hasGpuProgramTypes = shader.ParsedForm.SubShaders
            .SelectMany(ss => ss.Passes)
            .SelectMany(p => p.SubPrograms)
            .Any(sp => sp.GpuProgramType != 0);
        var sharedBlobIndices = hasGpuProgramTypes
            ? null
            : GameExport.PassMaps(shader).spOf.Keys.ToList();

        for (var pi = 0; pi < shader.Platforms.Length; pi++)
        {
            var info = Platforms.Get((int)shader.Platforms[pi]);
            if (info is not { Format: "dxbc" })
                continue;

            byte[] decoded;
            try
            {
                decoded = BlobTool.DecodeBlob(shader, pi);
            }
            catch
            {
                continue;
            }

            if (decoded.Length == 0)
                continue;

            var usedBlobIndices = hasGpuProgramTypes
                ? GameExport.PassMaps(shader, pi).spOf.Keys.ToList()
                : sharedBlobIndices;

            foreach (var slot in BlobTool.DecodeSlots(decoded, usedBlobIndices))
            {
                if (slot.DxbcSize <= 0 || slot.DxbcOffset + slot.DxbcSize > decoded.Length)
                    continue;

                var container = new byte[slot.DxbcSize];
                Array.Copy(decoded, slot.DxbcOffset, container, 0, slot.DxbcSize);
                if (!BlobTool.HasDxilChunk(container))
                    containers.Add(container);
            }
        }

        return containers;
    }

    private enum TableKind
    {
        Offsets,
        CompressedLengths,
        DecompressedLengths,
    }

    private static uint[] ReadPlatformTable(IShader shader, int platformIndex, bool nested, TableKind kind)
    {
        if (nested)
        {
            var table = kind switch
            {
                TableKind.Offsets => shader.Offsets_AssetList_AssetList_UInt32,
                TableKind.CompressedLengths => shader.CompressedLengths_AssetList_AssetList_UInt32,
                _ => shader.DecompressedLengths_AssetList_AssetList_UInt32,
            };
            return table is not null && platformIndex >= 0 && platformIndex < table.Count
                ? [.. table[platformIndex]]
                : [];
        }

        var flat = kind switch
        {
            TableKind.Offsets => shader.Has_Offsets_AssetList_UInt32() ? shader.Offsets_AssetList_UInt32 : null,
            TableKind.CompressedLengths => shader.Has_CompressedLengths_AssetList_UInt32() ? shader.CompressedLengths_AssetList_UInt32 : null,
            _ => shader.Has_DecompressedLengths_AssetList_UInt32() ? shader.DecompressedLengths_AssetList_UInt32 : null,
        };
        return flat is not null && platformIndex >= 0 && platformIndex < flat.Count
            ? [flat[platformIndex]]
            : [];
    }
}
