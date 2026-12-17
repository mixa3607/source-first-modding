using AsmResolver.DotNet;

namespace Sfm.Tools.Services.Roslyn;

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
