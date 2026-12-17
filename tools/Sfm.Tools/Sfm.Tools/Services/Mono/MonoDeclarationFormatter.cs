using System.Globalization;
using System.Text;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Metadata.Tables;

namespace Sfm.Tools.Services.Mono;

public static class MonoDeclarationFormatter
{
    public static string ClassifyTypeKind(TypeDefinition type)
    {
        if (type.IsEnum) return "enum";
        if (type.IsInterface) return "interface";
        if (type.IsDelegate) return "delegate";
        if (type.IsValueType) return "struct";
        return "class";
    }

    public static string FormatTypeName(string rawName, IList<GenericParameter> genericParams)
    {
        var tick = rawName.IndexOf('`');
        var baseName = tick >= 0 ? rawName[..tick] : rawName;
        if (genericParams.Count == 0 || tick < 0)
            return baseName;
        var arityStr = rawName[(tick + 1)..];
        if (!int.TryParse(arityStr, out var arity) || arity <= 0 || arity > genericParams.Count)
            return baseName;
        var ownParams = genericParams.Skip(genericParams.Count - arity).Select(gp => gp.Name?.Value ?? "T");
        return $"{baseName}<{string.Join(", ", ownParams)}>";
    }

    public static string FormatTypeDeclaration(TypeDefinition type, string name, string kind)
    {
        var sb = new StringBuilder();
        sb.Append(FormatTypeVisibility(type));
        if (kind == "class")
        {
            if (type.IsAbstract && type.IsSealed) sb.Append(" static");
            else if (type.IsAbstract) sb.Append(" abstract");
            else if (type.IsSealed) sb.Append(" sealed");
        }

        sb.Append(' ').Append(kind).Append(' ').Append(name);

        var bases = new List<string>();
        if (type.BaseType is not null && kind == "class" &&
            !string.Equals(type.BaseType.FullName, "System.Object", StringComparison.Ordinal))
        {
            bases.Add(FormatShortType(type.BaseType.FullName));
        }

        foreach (var iface in type.Interfaces)
        {
            if (iface.Interface is not null)
                bases.Add(FormatShortType(iface.Interface.FullName));
        }

        if (bases.Count > 0)
            sb.Append(" : ").Append(string.Join(", ", bases));
        return sb.ToString();
    }

    public static string FormatFieldDeclaration(FieldDefinition field, bool isEnum)
    {
        var name = field.Name?.Value ?? "";
        if (isEnum && field.IsLiteral && field.Constant is not null)
        {
            var val = DecodeConstant(field.Constant);
            return $"{name} = {val}";
        }

        var vis = (field.Attributes & FieldAttributes.FieldAccessMask) switch
        {
            FieldAttributes.Public => "public",
            FieldAttributes.Private => "private",
            FieldAttributes.Family => "protected",
            FieldAttributes.FamilyOrAssembly => "protected internal",
            _ => "internal",
        };
        var mods = new List<string> { vis };
        if (field.IsLiteral) mods.Add("const");
        else
        {
            if (field.IsStatic) mods.Add("static");
            if (field.IsInitOnly) mods.Add("readonly");
        }

        var typeStr = FormatTypeSignature(field.Signature?.FieldType);
        var suffix = field.IsLiteral && field.Constant is not null ? $" = {DecodeConstant(field.Constant)}" : "";
        return $"{string.Join(' ', mods)} {typeStr} {name}{suffix};";
    }

    public static string FormatMethodDeclaration(MethodDefinition method)
    {
        var vis = (method.Attributes & MethodAttributes.MemberAccessMask) switch
        {
            MethodAttributes.Public => "public",
            MethodAttributes.Private => "private",
            MethodAttributes.Family => "protected",
            MethodAttributes.FamilyOrAssembly => "protected internal",
            MethodAttributes.CompilerControlled => "privatescope",
            _ => "internal",
        };
        var mods = new List<string> { vis };
        if (method.IsStatic) mods.Add("static");
        else if (method.IsAbstract) mods.Add("abstract");
        else if (method.IsVirtual && !method.IsFinal) mods.Add("virtual");

        var ret = FormatTypeSignature(method.Signature?.ReturnType);
        var name = method.Name?.Value ?? "";
        if (method.GenericParameters.Count > 0)
            name += $"<{string.Join(", ", method.GenericParameters.Select(gp => gp.Name?.Value ?? "T"))}>";

        var parms = method.Parameters.Select(p =>
        {
            var isOutOnly = p.Definition is { IsOut: true, IsIn: false, };
            var pType = isOutOnly && p.ParameterType is ByReferenceTypeSignature byRef
                ? $"out {FormatTypeSignature(byRef.BaseType)}"
                : FormatTypeSignature(p.ParameterType);
            var pName = string.IsNullOrEmpty(p.Name) ? $"arg{p.MethodSignatureIndex}" : p.Name;
            return $"{pType} {pName}";
        });
        return $"{string.Join(' ', mods)} {ret} {name}({string.Join(", ", parms)})";
    }

    public static string FormatTypeSignature(TypeSignature? sig)
    {
        if (sig is null) return "void";
        return sig switch
        {
            CorLibTypeSignature cor => cor.ElementType switch
            {
                ElementType.Void => "void",
                ElementType.Boolean => "bool",
                ElementType.Char => "char",
                ElementType.I1 => "sbyte",
                ElementType.U1 => "byte",
                ElementType.I2 => "short",
                ElementType.U2 => "ushort",
                ElementType.I4 => "int",
                ElementType.U4 => "uint",
                ElementType.I8 => "long",
                ElementType.U8 => "ulong",
                ElementType.R4 => "float",
                ElementType.R8 => "double",
                ElementType.String => "string",
                ElementType.Object => "object",
                ElementType.I => "nint",
                ElementType.U => "nuint",
                _ => string.IsNullOrEmpty(cor.Name) ? "object" : cor.Name,
            },
            SzArrayTypeSignature arr => $"{FormatTypeSignature(arr.BaseType)}[]",
            ArrayTypeSignature arr => $"{FormatTypeSignature(arr.BaseType)}[{new string(',', Math.Max(0, arr.Rank - 1))}]",
            ByReferenceTypeSignature byRef => $"ref {FormatTypeSignature(byRef.BaseType)}",
            PointerTypeSignature ptr => $"{FormatTypeSignature(ptr.BaseType)}*",
            GenericInstanceTypeSignature git =>
                $"{FormatShortType(StripArity(git.GenericType.FullName))}<{string.Join(", ", git.TypeArguments.Select(FormatTypeSignature))}>",
            GenericParameterSignature gp => string.IsNullOrEmpty(gp.Name)
                ? (gp.ParameterType == GenericParameterType.Method ? $"!!{gp.Index}" : $"!{gp.Index}")
                : gp.Name,
            TypeDefOrRefSignature tdor => FormatShortType(StripArity(tdor.FullName)),
            _ => FormatShortType(sig.FullName),
        };
    }

    private static string FormatTypeVisibility(TypeDefinition type) =>
        (type.Attributes & TypeAttributes.VisibilityMask) switch
        {
            TypeAttributes.Public or TypeAttributes.NestedPublic => "public",
            TypeAttributes.NestedPrivate => "private",
            TypeAttributes.NestedFamily => "protected",
            TypeAttributes.NestedFamilyOrAssembly => "protected internal",
            _ => "internal",
        };

    private static string FormatShortType(string fullName) =>
        fullName.Replace('/', '.').Replace('+', '.');

    private static string StripArity(string name)
    {
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    private static string DecodeConstant(Constant constant)
    {
        if (constant.Value is null)
            return "null";
        var bytes = constant.Value.Data;
        return constant.Type switch
        {
            ElementType.Boolean => bytes.Length >= 1 && bytes[0] != 0 ? "true" : "false",
            ElementType.Char => bytes.Length >= 2 ? FormatCharConstant(BitConverter.ToChar(bytes, 0)) : "'\\0'",
            ElementType.I1 => bytes.Length >= 1 ? ((sbyte)bytes[0]).ToString() : "0",
            ElementType.U1 => bytes.Length >= 1 ? bytes[0].ToString() : "0",
            ElementType.I2 => bytes.Length >= 2 ? BitConverter.ToInt16(bytes, 0).ToString() : "0",
            ElementType.U2 => bytes.Length >= 2 ? BitConverter.ToUInt16(bytes, 0).ToString() : "0",
            ElementType.I4 => bytes.Length >= 4 ? BitConverter.ToInt32(bytes, 0).ToString() : "0",
            ElementType.U4 => bytes.Length >= 4 ? BitConverter.ToUInt32(bytes, 0).ToString() : "0",
            ElementType.I8 => bytes.Length >= 8 ? BitConverter.ToInt64(bytes, 0).ToString() : "0",
            ElementType.U8 => bytes.Length >= 8 ? BitConverter.ToUInt64(bytes, 0).ToString() : "0",
            ElementType.R4 => bytes.Length >= 4 ? BitConverter.ToSingle(bytes, 0).ToString("G9", CultureInfo.InvariantCulture) : "0",
            ElementType.R8 => bytes.Length >= 8 ? BitConverter.ToDouble(bytes, 0).ToString("G17", CultureInfo.InvariantCulture) : "0",
            ElementType.String => $"\"{Encoding.Unicode.GetString(bytes)}\"",
            _ => "0",
        };
    }

    private static string FormatCharConstant(char ch) => ch switch
    {
        '\0' => "'\\0'",
        '\'' => "'\\''",
        '\\' => "'\\\\'",
        '\n' => "'\\n'",
        '\r' => "'\\r'",
        '\t' => "'\\t'",
        _ when char.IsControl(ch) => $"'\\u{(int)ch:x4}'",
        _ => $"'{ch}'",
    };
}
