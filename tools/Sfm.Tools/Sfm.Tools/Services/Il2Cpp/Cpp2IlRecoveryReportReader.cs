using System.Text.Json;
using JetBrains.Annotations;

namespace Sfm.Tools.Services.Il2Cpp;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record Cpp2IlRecoveryTypeInfo(
    int FlaggedMethods,
    int DecompilerExceptions,
    int StackImbalances,
    int NativeEhHandlers,
    Dictionary<string, int> Issues);

public static class Cpp2IlRecoveryReportReader
{
    public static Dictionary<string, Cpp2IlRecoveryTypeInfo>? ReadByMetadataType(
        string reportPath,
        string assembly)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
        if (!doc.RootElement.TryGetProperty("flaggedMethods", out var flaggedEl) ||
            flaggedEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var result = new Dictionary<string, Cpp2IlRecoveryTypeInfo>(StringComparer.Ordinal);

        var expectedAssembly = assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? assembly
            : $"{assembly}.dll";

        var builders = new Dictionary<string, RecoveryAccumulator>(StringComparer.Ordinal);
        foreach (var item in flaggedEl.EnumerateArray())
        {
            var itemAsm = item.TryGetProperty("assembly", out var asmEl) ? asmEl.GetString() : null;
            if (!string.Equals(itemAsm, expectedAssembly, StringComparison.OrdinalIgnoreCase))
                continue;

            var rawType = item.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(rawType))
                continue;

            var topLevelKey = NormalizeReportTypeKey(rawType);
            if (!builders.TryGetValue(topLevelKey, out var acc))
            {
                acc = new RecoveryAccumulator();
                builders[topLevelKey] = acc;
            }

            acc.FlaggedMethods++;
            var status = item.TryGetProperty("status", out var stEl) ? stEl.GetString() : null;
            if (string.Equals(status, "exception", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "crash", StringComparison.OrdinalIgnoreCase))
            {
                acc.DecompilerExceptions++;
            }

            if (item.TryGetProperty("stackImbalance", out var siEl) && siEl.ValueKind == JsonValueKind.True)
                acc.StackImbalances++;
            if (item.TryGetProperty("hasNativeEhHandler", out var ehEl) && ehEl.ValueKind == JsonValueKind.True)
                acc.NativeEhHandlers++;

            if (item.TryGetProperty("issues", out var issuesEl) && issuesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var iss in issuesEl.EnumerateArray())
                {
                    var code = iss.TryGetProperty("code", out var codeEl) ? codeEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(code))
                        acc.Issues[code] = acc.Issues.TryGetValue(code, out var existing) ? existing + 1 : 1;
                }
            }
        }

        foreach (var (key, acc) in builders)
        {
            result[key] = new Cpp2IlRecoveryTypeInfo(
                acc.FlaggedMethods,
                acc.DecompilerExceptions,
                acc.StackImbalances,
                acc.NativeEhHandlers,
                acc.Issues);
        }

        return result;
    }

    private static string NormalizeReportTypeKey(string rawType)
    {
        var cut = rawType.IndexOfAny(['+', '/',]);
        var topLevel = cut > 0 ? rawType[..cut] : rawType;
        return topLevel.Trim();
    }

    private sealed class RecoveryAccumulator
    {
        public int FlaggedMethods;
        public int DecompilerExceptions;
        public int StackImbalances;
        public int NativeEhHandlers;
        public readonly Dictionary<string, int> Issues = new(StringComparer.Ordinal);
    }
}
