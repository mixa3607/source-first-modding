using System.Collections.Concurrent;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;

namespace Sfm.Tools.Services.Roslyn;

public sealed class ReferenceModuleLoader
{
    private readonly ConcurrentDictionary<(string Path, long LastWriteTicks), ModuleDefinition> _cache = new();

    public ModuleDefinition Load(string dllPath)
    {
        var fullPath = Path.GetFullPath(dllPath);
        var ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;
        return _cache.GetOrAdd((fullPath, ticks), static key => ModuleDefinition.FromFile(key.Path));
    }

    private static TypeDefinition? FindType(ModuleDefinition module, string metadataName)
    {
        var parts = metadataName.Split('+');
        TypeDefinition? current = null;
        foreach (var top in module.TopLevelTypes)
        {
            var full = string.IsNullOrEmpty(top.Namespace) ? top.Name?.Value : $"{top.Namespace}.{top.Name}";
            if (string.Equals(full, parts[0], StringComparison.Ordinal))
            {
                current = top;
                break;
            }
        }

        if (current is null)
            return null;

        for (var i = 1; i < parts.Length; i++)
        {
            current = current.NestedTypes.FirstOrDefault(nt =>
                string.Equals(nt.Name?.Value, parts[i], StringComparison.Ordinal));
            if (current is null)
                return null;
        }

        return current;
    }

    public TypeDefinition? TryLoadType(string dir, string assembly, string fullType)
    {
        var dllPath = Path.Combine(dir, $"{assembly}.dll");
        if (!File.Exists(dllPath))
            return null;

        var module = Load(dllPath);
        return FindType(module, TypeNameHelper.ToMetadataName(fullType));
    }

    public TypeDefinition LoadRequiredType(string dir, string assembly, string fullType)
    {
        var dllPath = Path.Combine(dir, $"{assembly}.dll");
        if (!File.Exists(dllPath))
            throw new FileNotFoundException($"Missing assembly '{assembly}.dll' under '{dir}'.", dllPath);

        var module = Load(dllPath);
        return FindType(module, TypeNameHelper.ToMetadataName(fullType))
               ?? throw new InvalidDataException($"Type '{fullType}' not found in '{dllPath}'.");
    }

    public static string FormatDotFullName(ITypeDescriptor? type)
    {
        if (type is null)
            return "";

        if (type is TypeSpecification spec)
        {
            return spec.Signature switch
            {
                GenericInstanceTypeSignature git => FormatDotFullName(git.GenericType),
                SzArrayTypeSignature arr => FormatDotFullName(arr.BaseType) + "[]",
                ArrayTypeSignature arr => FormatDotFullName(arr.BaseType) + "[]",
                ByReferenceTypeSignature byRef => FormatDotFullName(byRef.BaseType),
                PointerTypeSignature ptr => FormatDotFullName(ptr.BaseType) + "*",
                PinnedTypeSignature pin => FormatDotFullName(pin.BaseType),
                CustomModifierTypeSignature mod => FormatDotFullName(mod.BaseType),
                _ => TypeNameHelper.StripGenericArity(type.FullName),
            };
        }

        if (type.DeclaringType is not null)
            return $"{FormatDotFullName(type.DeclaringType)}.{TypeNameHelper.StripGenericArity(type.Name ?? "")}";

        var ns = type.Namespace;
        var name = TypeNameHelper.StripGenericArity(type.Name ?? "");
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    public static bool TypeTreeUsesUnsafe(TypeDefinition type)
    {
        if (TypeUsesUnsafe(type))
            return true;

        foreach (var nested in type.NestedTypes)
        {
            if (TypeTreeUsesUnsafe(nested))
                return true;
        }

        return false;
    }

    public static bool TypeUsesUnsafe(TypeDefinition type)
    {
        foreach (var f in type.Fields)
        {
            if (SignatureUsesPointer(f.Signature?.FieldType))
                return true;
            if (f.HasCustomAttribute("System.Runtime.CompilerServices.FixedBufferAttribute"))
                return true;
        }

        foreach (var m in type.Methods)
        {
            if (MethodUsesUnsafe(m))
                return true;
        }

        return false;
    }

    public static bool MethodUsesUnsafe(MethodDefinition method)
    {
        if (SignatureUsesPointer(method.Signature?.ReturnType))
            return true;
        if (method.Signature is not null)
        {
            foreach (var p in method.Signature.ParameterTypes)
            {
                if (SignatureUsesPointer(p))
                    return true;
            }
        }

        if (method.CilMethodBody is { } body)
        {
            foreach (var local in body.LocalVariables)
            {
                if (SignatureUsesPointer(local.VariableType))
                    return true;
            }

            foreach (var ins in body.Instructions)
            {
                if (ins.OpCode.Code is CilCode.Localloc or CilCode.Cpblk or CilCode.Initblk or CilCode.Sizeof)
                    return true;
            }
        }

        return false;
    }

    private static bool SignatureUsesPointer(TypeSignature? sig)
    {
        while (sig is not null)
        {
            switch (sig)
            {
                case PointerTypeSignature:
                case FunctionPointerTypeSignature:
                    return true;
                case TypeSpecificationSignature spec:
                    sig = spec.BaseType;
                    continue;
                case GenericInstanceTypeSignature git:
                    return git.TypeArguments.Any(SignatureUsesPointer);
                default:
                    return false;
            }
        }

        return false;
    }
}

internal static class AsmResolverExtensions
{
    extension(IHasCustomAttribute target)
    {
        public bool HasCustomAttribute(string fullName) =>
            target.CustomAttributes.Any(ca =>
                string.Equals(ca.Constructor?.DeclaringType?.FullName, fullName, StringComparison.Ordinal));
    }

    extension(ModuleDefinition module)
    {
        public TypeDefinition? FindTopLevelType(string ns, string name) =>
            module.TopLevelTypes.FirstOrDefault(t =>
                string.Equals(t.Namespace, ns, StringComparison.Ordinal) &&
                string.Equals(t.Name, name, StringComparison.Ordinal));
    }
}
