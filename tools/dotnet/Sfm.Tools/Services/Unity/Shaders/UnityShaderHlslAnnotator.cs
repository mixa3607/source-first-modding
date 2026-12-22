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

    [GeneratedRegex(@"\bt(\d+)\.(?:Sample|Load|Gather)")]
    private static partial Regex TextureSampleRegex();

    public string AnnotateHlsl(string hlsl, ShaderSubProgramParams parameters) =>
        AnnotateHlsl(hlsl, ToStageParams(parameters));

    public string AnnotateHlsl(string hlsl, ShaderStageParams parameters)
    {
        var (cbMap, texMap, cbNames) = BuildSymbolTables(parameters);

        var lines = new List<string> { "// === Unity Symbol Table (from ShaderSubProgram metadata) ===" };
        foreach (var slot in texMap.Keys.OrderBy(k => k))
            lines.Add($"//   t{slot} / s{slot}_s = {texMap[slot]}");

        foreach (var slot in cbNames.Keys.OrderBy(k => k))
        {
            lines.Add($"//   cb{slot} = {cbNames[slot]}");
            foreach (var reg in cbMap.Keys.Where(k => k.Slot == slot).Select(k => k.Reg).OrderBy(r => r))
                lines.Add($"//     cb{slot}[{reg}] = {string.Join(", ", cbMap[(slot, reg)])}");
        }

        lines.Add("// ==========================================================");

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
                if (texMap.TryGetValue(ts, out var texName))
                    AddNote($"t{ts}={texName}");
            }

            foreach (Match m in CbStaticRegex().Matches(line))
            {
                var slot = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                var reg = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                if (cbMap.TryGetValue((slot, reg), out var entries))
                    AddNote($"cb{slot}[{reg}]={string.Join(',', entries)}");
            }

            foreach (Match m in CbDynamicRegex().Matches(line))
            {
                var slot = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                var baseReg = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                if (cbMap.TryGetValue((slot, baseReg), out var entries))
                    AddNote($"cb{slot}[+{baseReg}]={string.Join(',', entries)}");
            }

            lines.Add(notes.Count > 0 ? $"{line}  // {string.Join("; ", notes)}" : line);
        }

        return string.Join('\n', lines) + "\n";
    }

    private static ShaderStageParams ToStageParams(ShaderSubProgramParams p) =>
        new(
            CbBindings: p.CbBindings.Select(b => new Sfm.Common.Models.ShaderCbBinding(b.Name, b.CbSlot)).ToList(),
            ConstantBuffers: p.ConstantBuffers.Select(cb => new Sfm.Common.Models.ShaderConstantBuffer(
                cb.Name,
                cb.Size,
                cb.Fields.Select(f => new Sfm.Common.Models.ShaderBufferField(f.Name, f.Offset, f.Rows, f.Cols, f.ArraySize, f.Reg)).ToList(),
                cb.Matrices.Select(m => new Sfm.Common.Models.ShaderBufferField(m.Name, m.Offset, m.Rows, m.Cols, m.ArraySize, m.Reg)).ToList())).ToList(),
            Textures: p.Textures.Select(t => new Sfm.Common.Models.ShaderTextureBinding(t.Name, t.TSlot, t.SSlot)).ToList());

    private static (Dictionary<(int Slot, int Reg), List<string>> CbMap, Dictionary<int, string> TexMap,
        Dictionary<int, string> CbNames) BuildSymbolTables(ShaderStageParams parameters)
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
        foreach (var tex in parameters.Textures ?? [])
            texMap[tex.TSlot] = tex.Name;

        return (cbMap, texMap, cbNames);
    }
}
