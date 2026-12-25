using System.Globalization;
using System.Text.RegularExpressions;
using Sfm.Common.Models;

namespace Sfm.Tools.Services.Unity.Shaders;

internal sealed partial class UnityShaderHlslAnnotator
{
    private const string CompNames = "xyzw";

    [GeneratedRegex(@"\bcb(\d+)\[(\d+)\]")]
    private static partial Regex CbStaticRegex();

    [GeneratedRegex(@"\bcb(\d+)\[[^\]+]*\+(\d+)\]")]
    private static partial Regex CbDynamicRegex();

    [GeneratedRegex(@"\bt(\d+)\.(?:Sample|Load|Gather|GetDimensions)")]
    private static partial Regex TextureSampleRegex();

    [GeneratedRegex(@"\bt(\d+)\[")]
    private static partial Regex BufferIndexRegex();

    [GeneratedRegex(@"\bu(\d+)(?:\[|\.(?:Load|Store|IncrementCounter|DecrementCounter|Append|Consume|GetDimensions))")]
    private static partial Regex UavAccessRegex();

    [GeneratedRegex(@"\b(?:store|ld)_uav_typed\s+u(\d+)\b")]
    private static partial Regex UavTypedOpRegex();

    [GeneratedRegex(@"\batomic_\w+\s+u(\d+)\b")]
    private static partial Regex UavAtomicRegex();

    [GeneratedRegex(@"\bs(\d+)_s\b")]
    private static partial Regex SamplerRegex();

    public string AnnotateHlsl(string hlsl, ShaderSubProgramParams parameters) =>
        AnnotateHlsl(hlsl, ToStageParams(parameters));

    public string AnnotateHlsl(string hlsl, ShaderStageParams parameters)
    {
        var tables = BuildSymbolTables(parameters);

        var header = new List<string> { "// === Unity Symbol Table (from ShaderSubProgram metadata) ===" };
        foreach (var slot in tables.TexMap.Keys.OrderBy(k => k))
            header.Add($"//   t{slot} / s{slot}_s = {tables.TexMap[slot]}");

        foreach (var slot in tables.BufMap.Keys.OrderBy(k => k))
            header.Add($"//   t{slot} (buffer) = {tables.BufMap[slot]}");

        foreach (var slot in tables.UavMap.Keys.OrderBy(k => k))
            header.Add($"//   u{slot} (uav) = {tables.UavMap[slot]}");

        foreach (var slot in tables.SamplerMap.Keys.OrderBy(k => k))
            header.Add($"//   s{slot}_s (sampler) = {tables.SamplerMap[slot]}");

        AppendCbHeader(header, tables.CbNames, tables.CbMap);
        header.Add("// ==========================================================");

        return AnnotateLines(hlsl, header, tables);
    }

    public string AnnotateComputeHlsl(string hlsl, ComputeKernelParams parameters, uint[] threadGroupSize)
    {
        var stageParams = parameters.ToStageParams();
        var tables = BuildSymbolTables(stageParams);

        foreach (var bs in parameters.BuiltinSamplers)
            tables.SamplerMap[bs.BindPoint] = $"{bs.Name} (builtin)";

        var tx = threadGroupSize.Length > 0 ? threadGroupSize[0] : 1u;
        var ty = threadGroupSize.Length > 1 ? threadGroupSize[1] : 1u;
        var tz = threadGroupSize.Length > 2 ? threadGroupSize[2] : 1u;

        var header = new List<string>
        {
            "// === Unity Compute Symbol Table (from ComputeShader .asset metadata) ===",
            $"//   [numthreads({tx}, {ty}, {tz})]",
            "//   System values: vThreadID=SV_DispatchThreadID, vThreadIDInGroup=SV_GroupThreadID, vThreadGroupID=SV_GroupID, vThreadIDInGroupFlattened=SV_GroupIndex",
        };

        foreach (var tex in parameters.Textures.OrderBy(t => t.BindPoint))
        {
            var dimLabel = UnityComputeAssetParser.DescribeTexDimension(tex.TexDimension, isUav: false);
            header.Add($"//   t{tex.BindPoint} = {tex.Name} ({dimLabel})");
        }

        foreach (var buf in parameters.InBuffers.OrderBy(b => b.BindPoint))
        {
            var dimLabel = UnityComputeAssetParser.DescribeTexDimension(buf.TexDimension, isUav: false);
            header.Add($"//   t{buf.BindPoint} (buffer) = {buf.Name} ({dimLabel})");
        }

        foreach (var uav in parameters.OutBuffers.OrderBy(u => u.BindPoint))
        {
            var dimLabel = UnityComputeAssetParser.DescribeTexDimension(uav.TexDimension, isUav: true);
            header.Add($"//   u{uav.BindPoint} (uav) = {uav.Name} ({dimLabel})");
        }

        foreach (var slot in tables.SamplerMap.Keys.OrderBy(k => k))
            header.Add($"//   s{slot}_s (sampler) = {tables.SamplerMap[slot]}");

        AppendCbHeader(header, tables.CbNames, tables.CbMap);
        header.Add("// ========================================================================");

        return AnnotateLines(hlsl, header, tables);
    }

    private static string AnnotateLines(string hlsl, List<string> lines, SymbolTables tables)
    {
        var normalized = hlsl.Replace("\r\n", "\n");
        var sourceLines = normalized.Split('\n');
        var lineCount = sourceLines.Length;
        if (lineCount > 0 && sourceLines[lineCount - 1].Length == 0)
            lineCount--;

        for (var i = 0; i < lineCount; i++)
        {
            var line = sourceLines[i];
            var notes = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void AddNote(string note)
            {
                if (seen.Add(note))
                    notes.Add(note);
            }

            foreach (Match m in TextureSampleRegex().Matches(line))
            {
                var ts = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                if (tables.TexMap.TryGetValue(ts, out var texName))
                    AddNote($"t{ts}={texName}");
                else if (tables.BufMap.TryGetValue(ts, out var bufName))
                    AddNote($"t{ts}={bufName}");
            }

            foreach (Match m in BufferIndexRegex().Matches(line))
            {
                var ts = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                if (tables.BufMap.TryGetValue(ts, out var bufName))
                    AddNote($"t{ts}={bufName}");
                else if (tables.TexMap.TryGetValue(ts, out var texName))
                    AddNote($"t{ts}={texName}");
            }

            foreach (Match m in UavAccessRegex().Matches(line))
            {
                var us = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                if (tables.UavMap.TryGetValue(us, out var uavName))
                    AddNote($"u{us}={uavName}");
            }

            foreach (Match m in UavTypedOpRegex().Matches(line))
            {
                var us = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                if (tables.UavMap.TryGetValue(us, out var uavName))
                    AddNote($"u{us}={uavName}");
            }

            foreach (Match m in UavAtomicRegex().Matches(line))
            {
                var us = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                if (tables.UavMap.TryGetValue(us, out var uavName))
                    AddNote($"u{us}={uavName}");
            }

            foreach (Match m in SamplerRegex().Matches(line))
            {
                var ss = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                if (tables.SamplerMap.TryGetValue(ss, out var samplerName))
                    AddNote($"s{ss}_s={samplerName}");
            }

            foreach (Match m in CbStaticRegex().Matches(line))
            {
                var slot = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                var reg = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                if (tables.CbMap.TryGetValue((slot, reg), out var entries))
                    AddNote($"cb{slot}[{reg}]={string.Join(',', entries)}");
            }

            foreach (Match m in CbDynamicRegex().Matches(line))
            {
                var slot = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                var baseReg = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                if (tables.CbMap.TryGetValue((slot, baseReg), out var entries))
                    AddNote($"cb{slot}[+{baseReg}]={string.Join(',', entries)}");
            }

            lines.Add(notes.Count > 0 ? $"{line}  // {string.Join("; ", notes)}" : line);
        }

        return string.Join('\n', lines) + "\n";
    }

    private static void AppendCbHeader(
        List<string> header,
        Dictionary<int, string> cbNames,
        Dictionary<(int Slot, int Reg), List<string>> cbMap)
    {
        foreach (var slot in cbNames.Keys.OrderBy(k => k))
        {
            header.Add($"//   cb{slot} = {cbNames[slot]}");
            foreach (var reg in cbMap.Keys.Where(k => k.Slot == slot).Select(k => k.Reg).OrderBy(r => r))
                header.Add($"//     cb{slot}[{reg}] = {string.Join(", ", cbMap[(slot, reg)])}");
        }
    }

    private static ShaderStageParams ToStageParams(ShaderSubProgramParams p) =>
        new(
            CbBindings: p.CbBindings.Select(b => new Sfm.Common.Models.ShaderCbBinding(b.Name, b.CbSlot)).ToList(),
            ConstantBuffers: p.ConstantBuffers.Select(cb => new Sfm.Common.Models.ShaderConstantBuffer(
                cb.Name,
                cb.Size,
                cb.Fields.Select(f => new Sfm.Common.Models.ShaderBufferField(f.Name, f.Offset, f.Rows, f.Cols, f.ArraySize, f.Reg, f.Type)).ToList(),
                cb.Matrices.Select(m => new Sfm.Common.Models.ShaderBufferField(m.Name, m.Offset, m.Rows, m.Cols, m.ArraySize, m.Reg, m.Type)).ToList())).ToList(),
            Textures: p.Textures.Select(t => new Sfm.Common.Models.ShaderTextureBinding(t.Name, t.TSlot, t.SSlot)).ToList(),
            Buffers: p.Buffers.Select(b => new Sfm.Common.Models.ShaderSlotBinding(b.Name, b.Slot)).ToList(),
            Uavs: p.Uavs.Select(u => new Sfm.Common.Models.ShaderSlotBinding(u.Name, u.Slot)).ToList());

    private static SymbolTables BuildSymbolTables(ShaderStageParams parameters)
    {
        var cbByName = new Dictionary<string, Sfm.Common.Models.ShaderConstantBuffer>(StringComparer.Ordinal);
        foreach (var cb in parameters.ConstantBuffers ?? [])
            cbByName[cb.Name] = cb;

        var cbMap = new Dictionary<(int Slot, int Reg), List<string>>();
        var cbNames = new Dictionary<int, string>();

        void AddReg(int slot, int reg, string label)
        {
            if (!cbMap.TryGetValue((slot, reg), out var list))
            {
                list = [];
                cbMap[(slot, reg)] = list;
            }

            list.Add(label);
        }

        foreach (var binding in parameters.CbBindings ?? [])
        {
            cbNames[binding.CbSlot] = binding.Name;
            if (!cbByName.TryGetValue(binding.Name, out var cb))
                continue;

            foreach (var f in cb.Fields ?? [])
            {
                var baseReg = f.Offset / 16;
                var compOff = (f.Offset % 16) / 4;
                var cols = Math.Max(1, f.Cols);
                var rows = Math.Max(1, f.Rows);
                var arr = Math.Max(1, f.ArraySize);

                if (arr > 1)
                {
                    AddReg(binding.CbSlot, baseReg, $"{f.Name}[0..{arr - 1}]");
                }
                else if (cols == 4 && compOff == 0 && rows == 1)
                {
                    AddReg(binding.CbSlot, baseReg, f.Name);
                }
                else if (rows == 1)
                {
                    var swizLen = Math.Min(cols, Math.Max(0, CompNames.Length - compOff));
                    var swiz = CompNames.Substring(compOff, swizLen);
                    AddReg(binding.CbSlot, baseReg, $"{f.Name}(.{swiz})");
                }
                else
                {
                    AddReg(binding.CbSlot, baseReg, $"{f.Name}({rows}x{cols})");
                }
            }

            foreach (var m in cb.Matrices ?? [])
            {
                var baseReg = m.Offset / 16;
                var rows = Math.Max(1, m.Rows);
                for (var r = 0; r < rows; r++)
                    AddReg(binding.CbSlot, baseReg + r, $"{m.Name}[row{r}]");
            }
        }

        var texMap = new Dictionary<int, string>();
        var samplerMap = new Dictionary<int, string>();
        foreach (var tex in parameters.Textures ?? [])
        {
            texMap[tex.TSlot] = tex.Name;
            if (tex.SSlot >= 0)
                samplerMap[tex.SSlot] = $"sampler{tex.Name}";
        }

        var bufMap = new Dictionary<int, string>();
        foreach (var buf in parameters.Buffers ?? [])
            bufMap[buf.Slot] = buf.Name;

        var uavMap = new Dictionary<int, string>();
        foreach (var uav in parameters.Uavs ?? [])
            uavMap[uav.Slot] = uav.Name;

        return new SymbolTables(cbMap, texMap, bufMap, uavMap, samplerMap, cbNames);
    }

    private sealed record SymbolTables(
        Dictionary<(int Slot, int Reg), List<string>> CbMap,
        Dictionary<int, string> TexMap,
        Dictionary<int, string> BufMap,
        Dictionary<int, string> UavMap,
        Dictionary<int, string> SamplerMap,
        Dictionary<int, string> CbNames);
}
