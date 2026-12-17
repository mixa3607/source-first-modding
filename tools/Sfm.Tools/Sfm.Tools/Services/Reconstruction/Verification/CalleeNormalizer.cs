using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal readonly record struct NormalizedCallee(
    string FullKey,
    string ShortKey,
    string TypePart,
    string MethodPart);

internal static class CalleeNormalizer
{
    public static NormalizedCallee? TryNormalizeNative(string raw)
    {
        if (raw.StartsWith('?'))
            return null;
        var sep = raw.IndexOf("$$", StringComparison.Ordinal);
        if (sep <= 0)
            return null;

        // Skip compiler-generated local functions, lambdas, closures, and iterator/async state machines
        // before StripGenerics truncates names starting with '<' to empty strings.
        var rawType = raw[..sep];
        var rawMethod = raw[(sep + 2)..];
        if (rawMethod.StartsWith('<') ||
            rawType.StartsWith('<') ||
            rawType.Contains(".<", StringComparison.Ordinal))
        {
            return null;
        }

        return Il2CppNameHelper.TryParseNativeMethodName(raw, out var typePart, out var methodPart)
            ? TryNormalize(typePart, methodPart, requireValidCSharpNames: false)
            : null;
    }

    public static NormalizedCallee? TryNormalize(
        string typePart,
        string methodPart,
        bool requireValidCSharpNames = false)
    {
        if (string.IsNullOrEmpty(typePart) ||
            string.IsNullOrEmpty(methodPart) ||
            typePart.StartsWith('<') ||
            typePart.Contains(".<", StringComparison.Ordinal) ||
            methodPart.StartsWith('<') ||
            typePart.EndsWith('.') ||
            methodPart is ".ctor" or ".cctor" ||
            methodPart.StartsWith("op_", StringComparison.Ordinal) ||
            methodPart.StartsWith("Internal_", StringComparison.Ordinal) ||
            typePart.StartsWith("System.", StringComparison.Ordinal) ||
            typePart.StartsWith("Mono.", StringComparison.Ordinal) ||
            typePart.StartsWith("UnityEngine.Bindings.", StringComparison.Ordinal) ||
            typePart.StartsWith("UnityEngine.Scripting.", StringComparison.Ordinal) ||
            typePart.StartsWith("__", StringComparison.Ordinal))
        {
            return null;
        }

        // Skip UnityEngine property/transform getters and *_Injected icall wrappers
        if (typePart.StartsWith("UnityEngine.", StringComparison.Ordinal))
        {
            if (methodPart.EndsWith("_Injected", StringComparison.Ordinal))
                return null;
            if (methodPart is "get_transform" or "get_gameObject" or "get_enabled" or "get_Instance")
                return null;
        }

        var shortType = TypeNameHelper.GetShortName(typePart);
        if (requireValidCSharpNames &&
            (!TypeNameHelper.IsValidCSharpIdentifier(shortType) ||
             !TypeNameHelper.IsValidCSharpMethodName(methodPart)))
        {
            return null;
        }

        return new NormalizedCallee($"{typePart}.{methodPart}", $"{shortType}.{methodPart}", typePart, methodPart);
    }
}
