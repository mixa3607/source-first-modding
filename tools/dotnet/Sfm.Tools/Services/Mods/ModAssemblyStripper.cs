using AsmResolver;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Builder;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.Builder;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Mods;

internal readonly record struct StrippedAssembly(byte[] Bytes, int FieldsRemoved, int AttributesRemoved);

internal static class ModAssemblyStripper
{
    private const string ReferenceAssemblyAttributeFullName = "System.Runtime.CompilerServices.ReferenceAssemblyAttribute";
    private const string IgnoresAccessChecksNamespace = "System.Runtime.CompilerServices";
    private const string IgnoresAccessChecksName = "IgnoresAccessChecksToAttribute";
    private const string IgnoresAccessChecksFullName = $"{IgnoresAccessChecksNamespace}.{IgnoresAccessChecksName}";

    private static readonly HashSet<string> Il2CppNoiseAttributes = new(StringComparer.Ordinal)
    {
        "CallerCountAttribute",
        "CachedScanResultsAttribute",
        "ObfuscatedNameAttribute",
    };

    public static void RemoveIgnoresAccessChecksToAttribute(ModuleDefinition module)
    {
        // Strip matching assembly custom attributes before removing the type definition so no dangling
        // MethodDef/MemberRef tokens remain in the rebuilt PE.
        if (module.Assembly is not null)
        {
            var assemblyAttrs = module.Assembly.CustomAttributes;
            for (var i = assemblyAttrs.Count - 1; i >= 0; i--)
            {
                if (string.Equals(
                        assemblyAttrs[i].Constructor?.DeclaringType?.FullName,
                        IgnoresAccessChecksFullName,
                        StringComparison.Ordinal))
                {
                    assemblyAttrs.RemoveAt(i);
                }
            }
        }

        for (var i = module.TopLevelTypes.Count - 1; i >= 0; i--)
        {
            var type = module.TopLevelTypes[i];
            if (type.Namespace?.Value == IgnoresAccessChecksNamespace
                && type.Name?.Value == IgnoresAccessChecksName)
            {
                module.TopLevelTypes.RemoveAt(i);
            }
        }
    }

    public static StrippedAssembly StripModule(ModuleDefinition module, string dllPath, bool stripIl2Cpp)
    {
        module.Resources.Clear();
        module.DebugData.Clear();

        var fieldsRemoved = 0;
        var attrsRemoved = 0;

        foreach (var type in module.GetAllTypes())
        {
            if (stripIl2Cpp)
                attrsRemoved += RemoveNoiseAttributes(type.CustomAttributes);

            foreach (var method in type.Methods)
            {
                method.CilMethodBody = null;
                method.NativeMethodBody = null;

                if (stripIl2Cpp)
                    attrsRemoved += RemoveNoiseAttributes(method.CustomAttributes);
            }

            for (var i = type.Fields.Count - 1; i >= 0; i--)
            {
                var field = type.Fields[i];
                if (stripIl2Cpp
                    && field.IsPrivate
                    && field.IsStatic
                    && field.Name is { } fname
                    && (fname.Value.StartsWith("NativeMethodInfoPtr_", StringComparison.Ordinal)
                        || fname.Value.StartsWith("NativeFieldInfoPtr_", StringComparison.Ordinal)))
                {
                    type.Fields.RemoveAt(i);
                    fieldsRemoved++;
                    continue;
                }

                if (stripIl2Cpp)
                    attrsRemoved += RemoveNoiseAttributes(field.CustomAttributes);
            }

            if (stripIl2Cpp)
            {
                foreach (var prop in type.Properties)
                    attrsRemoved += RemoveNoiseAttributes(prop.CustomAttributes);
                foreach (var ev in type.Events)
                    attrsRemoved += RemoveNoiseAttributes(ev.CustomAttributes);
            }
        }

        EnsureReferenceAssemblyAttribute(module);

        var bag = new DiagnosticBag();
        var imageBuilder = new ManagedPEImageBuilder(bag);
        var peImage = imageBuilder.CreateImage(module);
        if (peImage.HasFailed)
        {
            var errors = string.Join("; ", bag.Exceptions.Select(e => e.Message));
            throw new InvalidOperationException($"Failed to build stripped PE for '{dllPath}': {errors}");
        }

        using var ms = new MemoryStream();
        var fileBuilder = new ManagedPEFileBuilder();
        fileBuilder.CreateFile(peImage.ConstructedImage!).Write(ms);
        return new StrippedAssembly(ms.ToArray(), fieldsRemoved, attrsRemoved);
    }

    private static int RemoveNoiseAttributes(IList<CustomAttribute> attributes)
    {
        var removed = 0;
        for (var i = attributes.Count - 1; i >= 0; i--)
        {
            var attrTypeName = attributes[i].Constructor?.DeclaringType?.Name?.Value;
            if (attrTypeName is not null && Il2CppNoiseAttributes.Contains(attrTypeName))
            {
                attributes.RemoveAt(i);
                removed++;
            }
        }

        return removed;
    }

    private static void EnsureReferenceAssemblyAttribute(ModuleDefinition module)
    {
        if (module.Assembly is null || module.Assembly.HasCustomAttribute(ReferenceAssemblyAttributeFullName))
            return;

        var attrTypeRef = module.CorLibTypeFactory.CorLibScope
            .CreateTypeReference("System.Runtime.CompilerServices", "ReferenceAssemblyAttribute");
        var ctorSig = MethodSignature.CreateInstance(module.CorLibTypeFactory.Void);
        var ctorRef = attrTypeRef.CreateMemberReference(".ctor", ctorSig);
        module.Assembly.CustomAttributes.Add(new CustomAttribute(ctorRef, new CustomAttributeSignature()));
    }
}
