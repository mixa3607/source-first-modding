using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
#if !SFM_MONO
using System.Runtime.Loader;
#endif

namespace Sfm.Mods.RuntimeMcp;

internal static class RuntimeEvalExecutor
{
    public static JsonObject ExecutePrecompiled(
        string assemblyBase64,
        string? pdbBase64,
        string entryType,
        string entryMethod,
        string? sourceFile,
        RuntimeLogBuffer logBuffer)
    {
        var peBytes = Convert.FromBase64String(assemblyBase64);
        var pdbBytes = !string.IsNullOrEmpty(pdbBase64) ? Convert.FromBase64String(pdbBase64) : null;

        var assembly = LoadEvalAssembly(peBytes, pdbBytes);
        var type = assembly.GetType(entryType, throwOnError: false)
                   ?? throw new InvalidOperationException($"Entry type '{entryType}' was not found in compiled eval assembly.");
        var method = type.GetMethod(entryMethod, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                     ?? throw new InvalidOperationException($"Static entry method '{entryType}.{entryMethod}' was not found.");

        object? rawResult;
        List<RuntimeLogEntry> capturedLogs;
        var sw = Stopwatch.StartNew();
        using (logBuffer.BeginEvalCapture(out capturedLogs))
        {
            try
            {
                rawResult = method.Invoke(null, null);
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                throw new InvalidOperationException(
                    $"Runtime exception in execute_csharp ({tie.InnerException.GetType().FullName}): {tie.InnerException.Message}\n{tie.InnerException.StackTrace}",
                    tie.InnerException);
            }
        }

        sw.Stop();

        var logsArray = new JsonArray();
        foreach (var entry in capturedLogs)
        {
            logsArray.Add(new JsonObject
            {
                ["level"] = entry.Level,
                ["source"] = entry.Source,
                ["message"] = entry.Message,
            });
        }

        var response = new JsonObject
        {
            ["returnValue"] = UnityObjectInspector.SerializeValue(rawResult, depth: 2),
            ["returnType"] = rawResult is not null ? UnityObjectInspector.GetRuntimeTypeName(rawResult) : "null",
            ["durationMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            ["logs"] = logsArray,
        };

        if (!string.IsNullOrEmpty(sourceFile))
            response["sourceFile"] = sourceFile;

        return response;
    }

    private static Assembly LoadEvalAssembly(byte[] peBytes, byte[]? pdbBytes)
    {
#if SFM_MONO
        return pdbBytes is { Length: > 0 }
            ? Assembly.Load(peBytes, pdbBytes)
            : Assembly.Load(peBytes);
#else
        var context = new CollectibleEvalLoadContext($"SfmEval_{Guid.NewGuid():N}");
        using var peStream = new MemoryStream(peBytes, writable: false);
        if (pdbBytes is { Length: > 0 })
        {
            using var pdbStream = new MemoryStream(pdbBytes, writable: false);
            return context.LoadFromStream(peStream, pdbStream);
        }

        return context.LoadFromStream(peStream);
#endif
    }

#if !SFM_MONO
    private sealed class CollectibleEvalLoadContext(string name) : AssemblyLoadContext(name, isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName) =>
            AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase));
    }
#endif
}
