using AsmResolver.DotNet;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Mods;

internal readonly record struct PublicizeStats(int Types, int Fields, int Methods);

internal static class ModAssemblyPublicizer
{
    private const string CompilerGeneratedAttributeFullName = "System.Runtime.CompilerServices.CompilerGeneratedAttribute";

    private static readonly HashSet<string> ReservedPolyfillNamespaces = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices",
        "System.Diagnostics.CodeAnalysis",
    };

    public static PublicizeStats PublicizeModule(ModuleDefinition module)
    {
        var typesChanged = 0;
        var fieldsChanged = 0;
        var methodsChanged = 0;

        foreach (var type in module.GetAllTypes())
        {
            if (type.IsModuleType || IsCompilerGenerated(type) || HasCompilerGeneratedAncestor(type))
                continue;

            // Never publicize hand-written internal compiler polyfills (e.g. IsExternalInit) shipped inside game DLLs,
            // as they collide (CS0436) with Build/Polyfills.cs.
            if (!type.IsNested && !type.IsPublic && IsReservedPolyfillNamespace(type.Namespace?.Value))
                continue;

            if (!type.IsNested)
            {
                if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public)
                {
                    type.Attributes = (type.Attributes & ~TypeAttributes.VisibilityMask) | TypeAttributes.Public;
                    typesChanged++;
                }
            }
            else if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.NestedPublic)
            {
                type.Attributes = (type.Attributes & ~TypeAttributes.VisibilityMask) | TypeAttributes.NestedPublic;
                typesChanged++;
            }

            // Never publicize a field whose name collides with an event, property, method, or nested type
            // (e.g. C# `public event Action Foo;` generates a `private Action Foo;` backing field).
            var reservedMemberNames = new HashSet<string>(StringComparer.Ordinal);
            var propertyOrEventAccessors = new HashSet<MethodDefinition>();

            foreach (var ev in type.Events)
            {
                if (ev.Name is { } n)
                    reservedMemberNames.Add(n.Value);
                if (ev.AddMethod is not null)
                    propertyOrEventAccessors.Add(ev.AddMethod);
                if (ev.RemoveMethod is not null)
                    propertyOrEventAccessors.Add(ev.RemoveMethod);
                if (ev.FireMethod is not null)
                    propertyOrEventAccessors.Add(ev.FireMethod);
            }

            foreach (var prop in type.Properties)
            {
                if (prop.Name is { } n)
                    reservedMemberNames.Add(n.Value);
                if (prop.GetMethod is not null)
                    propertyOrEventAccessors.Add(prop.GetMethod);
                if (prop.SetMethod is not null)
                    propertyOrEventAccessors.Add(prop.SetMethod);
            }

            foreach (var m in type.Methods)
            {
                if (m.Name is { } n)
                    reservedMemberNames.Add(n.Value);
            }

            foreach (var nested in type.NestedTypes)
            {
                if (nested.Name is { } n)
                    reservedMemberNames.Add(n.Value);
            }

            var explicitImplMethods = new HashSet<MethodDefinition>();
            foreach (var impl in type.MethodImplementations)
            {
                if (impl.Body is MethodDefinition bodyDef)
                    explicitImplMethods.Add(bodyDef);
            }

            foreach (var field in type.Fields)
            {
                if (field.IsPublic)
                    continue;
                if (IsCompilerGeneratedName(field.Name?.Value) || field.HasCustomAttribute(CompilerGeneratedAttributeFullName))
                    continue;
                if (field.Name is { } fname && reservedMemberNames.Contains(fname.Value))
                    continue;

                field.Attributes = (field.Attributes & ~FieldAttributes.FieldAccessMask) | FieldAttributes.Public;
                fieldsChanged++;
            }

            foreach (var method in type.Methods)
            {
                if (method.IsPublic)
                    continue;

                var mname = method.Name?.Value;
                if (mname is null)
                    continue;
                if (explicitImplMethods.Contains(method))
                    continue;
                // Skips `.cctor`, explicit interface methods (`I.M`), and compiler-generated names (`<Foo>b__0`).
                if (mname != ".ctor" && (mname.Contains('.') || IsCompilerGeneratedName(mname)))
                    continue;

                // Roslyn marks synthesized auto-property/event accessors (`{ get; private set; }`) with
                // [CompilerGenerated]; allow those through while skipping other compiler-generated helpers.
                if (!propertyOrEventAccessors.Contains(method) && method.HasCustomAttribute(CompilerGeneratedAttributeFullName))
                    continue;

                // Preserve `override` methods (IsVirtual && !IsNewSlot, including `Finalize`) so subclasses
                // overriding protected BCL members do not trigger CS0507.
                if (method.IsVirtual && !method.IsNewSlot)
                    continue;

                method.Attributes = (method.Attributes & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Public;
                methodsChanged++;
            }
        }

        return new PublicizeStats(typesChanged, fieldsChanged, methodsChanged);
    }

    private static bool IsReservedPolyfillNamespace(string? ns) =>
        ns is not null && ReservedPolyfillNamespaces.Contains(ns);

    private static bool HasCompilerGeneratedAncestor(TypeDefinition type)
    {
        var cur = type.DeclaringType;
        while (cur is not null)
        {
            if (IsCompilerGenerated(cur))
                return true;
            cur = cur.DeclaringType;
        }

        return false;
    }

    private static bool IsCompilerGenerated(TypeDefinition type) =>
        IsCompilerGeneratedName(type.Name?.Value) || type.HasCustomAttribute(CompilerGeneratedAttributeFullName);

    private static bool IsCompilerGeneratedName(string? name) =>
        name is not null && (TypeNameHelper.IsCompilerGeneratedName(name) || name.Contains('$'));
}
