using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Collections;
using AsmResolver.PE.DotNet.Cil;

namespace Sfm.Tools.Services.Polish.Verification;

internal static class CilMetadataFormatter
{
    public static Dictionary<int, int> BuildOffsetToIndexMap(CilInstructionCollection instructions)
    {
        var map = new Dictionary<int, int>(instructions.Count + 1);
        for (var i = 0; i < instructions.Count; i++)
            map[instructions[i].Offset] = i;

        if (instructions.Count > 0)
        {
            var last = instructions[^1];
            map[last.Offset + last.Size] = instructions.Count;
        }
        else
        {
            map[0] = 0;
        }

        return map;
    }

    public static string FormatExceptionHandler(CilExceptionHandler h, Dictionary<int, int> offsets) =>
        $"{h.HandlerType}|try=[{ResolveLabel(h.TryStart, offsets)},{ResolveLabel(h.TryEnd, offsets)})" +
        $"|handler=[{ResolveLabel(h.HandlerStart, offsets)},{ResolveLabel(h.HandlerEnd, offsets)})" +
        $"|filter={ResolveLabel(h.FilterStart, offsets)}|catch={h.ExceptionType?.FullName ?? ""}";

    public static string FormatInstruction(
        CilInstruction instr,
        Dictionary<int, int> offsets,
        IlRenameMapping? mapping)
    {
        var opCode = instr.OpCode.Code.ToString();
        var operand = FormatOperand(instr.Operand, offsets, mapping);
        return string.IsNullOrEmpty(operand) ? opCode : $"{opCode} {operand}";
    }

    public static string FormatMethodKey(MethodDefinition m) =>
        $"{m.Name}`{m.GenericParameters.Count}{m.Signature}";

    public static string FormatProperty(PropertyDefinition p) =>
        $"{p.Name}:{p.Attributes}:{p.Signature}:get={p.GetMethod?.Name}:set={p.SetMethod?.Name}:ca={FormatCustomAttributes(p.CustomAttributes)}";

    public static string FormatEvent(EventDefinition e) =>
        $"{e.Name}:{e.Attributes}:{e.EventType?.FullName}:add={e.AddMethod?.Name}:rem={e.RemoveMethod?.Name}:ca={FormatCustomAttributes(e.CustomAttributes)}";

    public static string FormatCustomAttributes(IList<CustomAttribute> attrs)
    {
        if (attrs.Count == 0)
            return "";
        return string.Join("|", attrs.Select(FormatCustomAttribute).OrderBy(x => x, StringComparer.Ordinal));
    }

    private static string ResolveLabel(ICilLabel? label, Dictionary<int, int> offsets)
    {
        if (label is null)
            return "none";
        return offsets.TryGetValue(label.Offset, out var idx) ? $"#{idx}" : $"off:0x{label.Offset:X}";
    }

    private static string FormatOperand(
        object? operand,
        Dictionary<int, int> offsets,
        IlRenameMapping? mapping) =>
        operand switch
        {
            null => "",
            sbyte v => $"i8:{v}",
            byte v => $"u8:{v}",
            short v => $"i16:{v}",
            ushort v => $"u16:{v}",
            int v => $"i32:{v}",
            uint v => $"u32:{v}",
            long v => $"i64:{v}",
            ulong v => $"u64:{v}",
            float v => $"f32:0x{BitConverter.SingleToInt32Bits(v):X8}",
            double v => $"f64:0x{BitConverter.DoubleToInt64Bits(v):X16}",
            string s => $"str:{s}",
            CilLocalVariable lv => $"loc:{lv.Index}",
            Parameter p => $"arg:{p.MethodSignatureIndex}",
            ICilLabel label => $"br:{ResolveLabel(label, offsets)}",
            IList<ICilLabel> labels => $"switch:[{string.Join(",", labels.Select(l => ResolveLabel(l, offsets)))}]",
            IFieldDescriptor field => FormatFieldOperand(field, mapping),
            MethodSpecification mspec => FormatMethodSpecOperand(mspec, mapping),
            IMethodDescriptor method => FormatMethodOperand(method, mapping),
            ITypeDescriptor type => $"type:{Normalize(type.FullName, mapping)}",
            StandAloneSignature sas => $"sig:{Normalize(sas.Signature?.ToString() ?? "", mapping)}",
            _ => operand.ToString() ?? "",
        };

    private static string FormatFieldOperand(IFieldDescriptor field, IlRenameMapping? mapping)
    {
        var declType = Normalize(field.DeclaringType?.FullName ?? "", mapping);
        var name = field.Name?.Value ?? "";
        var sig = Normalize(field.Signature?.ToString() ?? "", mapping);
        var key = mapping is not null
            ? mapping.ResolveMappedFieldKey(field, declType, name)
            : $"{declType}::{name}";
        return $"field:{key}:{sig}";
    }

    private static string FormatMethodOperand(IMethodDescriptor method, IlRenameMapping? mapping)
    {
        var declType = Normalize(method.DeclaringType?.FullName ?? "", mapping);
        var name = method.Name?.Value ?? "";
        var sig = Normalize(method.Signature?.ToString() ?? "", mapping);
        var genericArity = method is MethodDefinition md
            ? md.GenericParameters.Count
            : method.Signature?.GenericParameterCount ?? 0;
        if (mapping is not null)
            name = mapping.ResolveMappedMethodName(method.DeclaringType, declType, name, genericArity, sig);
        return $"method:{declType}::{name}{sig}";
    }

    private static string FormatMethodSpecOperand(MethodSpecification mspec, IlRenameMapping? mapping)
    {
        var m = mspec.Method;
        var declType = Normalize(m?.DeclaringType?.FullName ?? "", mapping);
        var name = m?.Name?.Value ?? "";
        var sig = Normalize(m?.Signature?.ToString() ?? "", mapping);
        var genericArity = mspec.Signature?.TypeArguments.Count ?? 0;
        if (m is not null && mapping is not null)
            name = mapping.ResolveMappedMethodName(m.DeclaringType, declType, name, genericArity, sig);

        var args = mspec.Signature is not null
            ? $"<{string.Join(",", mspec.Signature.TypeArguments.Select(t => Normalize(t.FullName, mapping)))}>"
            : "";
        return $"mspec:{declType}::{name}{args}{sig}";
    }

    private static string Normalize(string text, IlRenameMapping? mapping) =>
        mapping is not null ? mapping.NormalizeTypeText(text) : text;

    private static string FormatCustomAttribute(CustomAttribute ca)
    {
        var ctor = $"{ca.Constructor?.DeclaringType?.FullName}::{ca.Constructor?.Name}{ca.Constructor?.Signature}";
        if (ca.Signature is null)
            return ctor;
        var fixedArgs = string.Join(",", ca.Signature.FixedArguments.Select(a => a.ToString()));
        var namedArgs = string.Join(",", ca.Signature.NamedArguments.Select(a => $"{a.MemberName}={a.Argument}"));
        return $"{ctor}({fixedArgs};{namedArgs})";
    }
}
