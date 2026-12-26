#if SFM_MONO
using System.Collections.Concurrent;
using System.Reflection;
using UnityEngine;

namespace Sfm.Mods.RuntimeControl;

internal static class MonoAssemblyResolver
{
    private static int _registered;
    private static readonly ConcurrentDictionary<string, Assembly> ResolvedPluginAssemblies =
        new(StringComparer.OrdinalIgnoreCase);

    [ThreadStatic]
    private static HashSet<string>? _resolvingAssemblies;

    public static void Register()
    {
        if (Interlocked.Exchange(ref _registered, 1) != 0)
            return;

        var pluginDir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
        if (string.IsNullOrEmpty(pluginDir))
            return;

        var fullPluginDir = Path.GetFullPath(pluginDir);
        var pluginDirWithSep = fullPluginDir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ||
                               fullPluginDir.EndsWith(Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal)
            ? fullPluginDir
            : fullPluginDir + Path.DirectorySeparatorChar;

        AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
            ResolvePluginDependency(fullPluginDir, pluginDirWithSep, args);
    }

    private static Assembly? ResolvePluginDependency(
        string pluginDir,
        string pluginDirWithSep,
        ResolveEventArgs args)
    {
        if (args.RequestingAssembly is { } requestingAssembly &&
            !IsAllowedRequestingAssembly(requestingAssembly, pluginDirWithSep))
        {
            return null;
        }

        var requestedName = args.Name;
        if (string.IsNullOrWhiteSpace(requestedName))
            return null;

        string? simpleName;
        try
        {
            simpleName = new AssemblyName(requestedName).Name;
        }
        catch (Exception ex) when (ex is ArgumentException or FileLoadException)
        {
            LogResolverError($"Invalid assembly name '{requestedName}' in AssemblyResolve: {ex.Message}");
            return null;
        }

        if (string.IsNullOrEmpty(simpleName) ||
            simpleName.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (ResolvedPluginAssemblies.TryGetValue(simpleName, out var cached))
            return cached;

        var resolving = _resolvingAssemblies ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!resolving.Add(simpleName))
            return null;

        try
        {
            var candidate = Path.Combine(pluginDir, simpleName + ".dll");
            if (File.Exists(candidate))
            {
                var alreadyLoaded = FindLoadedAssembly(simpleName);
                if (alreadyLoaded is not null)
                {
                    ResolvedPluginAssemblies[simpleName] = alreadyLoaded;
                    return alreadyLoaded;
                }

                try
                {
                    var loaded = Assembly.LoadFrom(candidate);
                    ResolvedPluginAssemblies[simpleName] = loaded;
                    return loaded;
                }
                catch (Exception ex)
                {
                    LogResolverError($"Failed to load plugin dependency '{candidate}' for '{requestedName}': {ex}");
                    return null;
                }
            }

            // System.Text.Json (netstandard2.0) references inbox facades omitted on netstandard2.1:
            // - System.Memory, System.Buffers, and System.Threading.Tasks.Extensions live in mscorlib.dll.
            // - System.Numerics.Vectors types (Vector<T> and Vector2/3/4/Matrix4x4) are forwarded by netstandard.dll.
            return simpleName switch
            {
                "System.Memory" or "System.Buffers" or "System.Threading.Tasks.Extensions"
                    => Type.GetType("System.ReadOnlySpan`1", throwOnError: false)?.Assembly,
                "System.Numerics.Vectors"
                    => ResolveNetstandardAssembly(resolving, simpleName, requestedName),
                _ => null,
            };
        }
        finally
        {
            resolving.Remove(simpleName);
        }
    }

    private static bool IsAllowedRequestingAssembly(Assembly requestingAssembly, string pluginDirWithSep)
    {
        if (requestingAssembly == typeof(Plugin).Assembly)
            return true;

        if (requestingAssembly.IsDynamic)
            return false;

        string location;
        try
        {
            location = requestingAssembly.Location;
        }
        catch (NotSupportedException)
        {
            return false;
        }

        if (string.IsNullOrEmpty(location))
            return true;

        try
        {
            var fullPath = Path.GetFullPath(location);
            return fullPath.StartsWith(pluginDirWithSep, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static Assembly? FindLoadedAssembly(string simpleName)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var name = assembly.GetName().Name;
            if (string.IsNullOrEmpty(name) ||
                name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(name, simpleName, StringComparison.OrdinalIgnoreCase))
                return assembly;
        }

        return null;
    }

    private static Assembly? ResolveNetstandardAssembly(
        HashSet<string> resolving,
        string simpleName,
        string requestedName)
    {
        var netstandard = FindLoadedAssembly("netstandard");
        if (netstandard is null && resolving.Add("netstandard"))
        {
            try
            {
                netstandard = Assembly.Load("netstandard");
            }
            catch (Exception ex)
            {
                LogResolverError($"Failed to load 'netstandard' for '{requestedName}': {ex.Message}");
            }
            finally
            {
                resolving.Remove("netstandard");
            }
        }

        if (netstandard is not null)
            ResolvedPluginAssemblies[simpleName] = netstandard;

        return netstandard;
    }

    private static void LogResolverError(string message)
    {
        if (RuntimeStash.LoggerSource is not null)
            RuntimeStash.LoggerSource.LogError(message);
        else
            Debug.LogError($"[{PluginInfo.Name}] {message}");
    }
}
#endif
