using System.Text.Json;
using AsmResolver.DotNet;
using AsmResolver.PE.DotNet.Metadata.Tables;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Reconstruction;
using Sfm.Tools.Services.Reconstruction.Analysis;
using Sfm.Tools.Services.Reconstruction.Triage;
using Sfm.Tools.Services.Reconstruction.Verification;
using Sfm.Tools.Services.Roslyn;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class SyntheticReconstructFixture : IDisposable
{
    public const long TalkPointCtorVa = 0x180010000L;
    public const long MaybeIntOpImplicitVa = 0x180010700L;
    public const long MaybeIntUnsupportedVa = 0x180010740L;
    public const long MaybeIntCtorVa = 0x180010780L;
    public const long OptBoxOrVa = 0x180010800L;
    public const long DoorOpenVa = 0x180010200L;
    public const long HighImageBaseVa = 0x195010000L;

    public const long ShimsFindOneVa = 0x180020100L;
    public const long ShimsFindAllVa = 0x180020170L;
    public const long DecalReceiveVa = 0x180030100L;
    public const long DecalCtorVa = 0x180030180L;
    public const long StarterInitVa = 0x180040100L;
    public const long StarterCtorVa = 0x180040180L;

    public string RepoRoot { get; }

    public SyntheticReconstructFixture()
    {
        RepoRoot = Directory.CreateTempSubdirectory("sfm-reconstruct-repo-").FullName;

        var originalDir = Path.Combine(RepoRoot, "original", "files");
        var configDir = Path.Combine(RepoRoot, "config");
        var cpp2ilDir = Path.Combine(RepoRoot, "extracted", "cpp2il", "output");
        var il2cppDir = Path.Combine(RepoRoot, "extracted", "il2cpp-metadata", "output");
        var decompiledDir = Path.Combine(RepoRoot, "extracted", "decompiled-cs", "output", "cs-code", "Assembly-CSharp", "Game", "Save");

        Directory.CreateDirectory(originalDir);
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(cpp2ilDir);
        Directory.CreateDirectory(il2cppDir);
        Directory.CreateDirectory(decompiledDir);

        File.WriteAllText(Path.Combine(RepoRoot, "game.yaml"), """
            game:
              name: DemoGame
              version: "1.0.0"
              exeName: DemoGame
              dataDir: DemoGame_Data
              unityVersion: "2022.3.62f2"
            datasets:
              gameAssembly: original/files/GameAssembly.dll
              il2cppDatabase: extracted/il2cpp-metadata/output/il2cpp.sqlite
            """);

        File.WriteAllText(Path.Combine(configDir, "reconstruct.yaml"), """
            reconstruct:
              userAssemblies:
                - Assembly-CSharp
                - Demo.Plugin
                - Demo.Decal
                - Demo.Boot
              icfAliases: []
            """);

        var bclRefs = CopyCoreBclReferences(cpp2ilDir);

        var unityDll = Path.Combine(cpp2ilDir, "UnityEngine.CoreModule.dll");
        CompileAssembly("UnityEngine.CoreModule", UnityStubSource, bclRefs, unityDll, allowUnsafe: true);

        var baseRefs = bclRefs.Append(MetadataReference.CreateFromFile(unityDll)).ToList();

        var assemblyCSharpDll = Path.Combine(cpp2ilDir, "Assembly-CSharp.dll");
        CompileAssembly("Assembly-CSharp", AssemblyCSharpSource, baseRefs, assemblyCSharpDll);
        CompileAssembly("Demo.Plugin", DemoPluginSource, baseRefs, Path.Combine(cpp2ilDir, "Demo.Plugin.dll"));
        CompileAssembly("Demo.Decal", DemoDecalSource, baseRefs, Path.Combine(cpp2ilDir, "Demo.Decal.dll"));
        CompileAssembly("Demo.Boot", DemoBootSource, baseRefs, Path.Combine(cpp2ilDir, "Demo.Boot.dll"));

        // Any valid PE image satisfies PEReader in ContractVerifier (test RVAs lie outside its sections -> non-noop).
        File.Copy(unityDll, Path.Combine(originalDir, "GameAssembly.dll"));

        // Baseline file for reconstruct export path resolution.
        File.WriteAllText(Path.Combine(decompiledDir, "SerializableMap.cs"), "// baseline placeholder\n");

        BuildIl2CppMetadata(il2cppDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(RepoRoot))
            Directory.Delete(RepoRoot, recursive: true);
    }

    private static List<MetadataReference> CopyCoreBclReferences(string destDir)
    {
        var refDir = FindNet10RefPackDir();
        string[] coreNames =
        [
            "mscorlib.dll",
            "netstandard.dll",
            "System.dll",
            "System.Core.dll",
            "System.Runtime.dll",
            "System.Collections.dll",
            "System.Linq.dll",
            "System.Threading.dll",
            "System.Threading.Tasks.dll",
        ];

        var refs = new List<MetadataReference>(coreNames.Length);
        foreach (var name in coreNames)
        {
            var src = Path.Combine(refDir, name);
            if (!File.Exists(src))
                continue;
            var dst = Path.Combine(destDir, name);
            File.Copy(src, dst, overwrite: true);
            refs.Add(MetadataReference.CreateFromFile(dst));
        }

        return refs;
    }

    private static string FindNet10RefPackDir()
    {
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)
                         ?? throw new InvalidOperationException("Unable to locate runtime directory.");
        var dir = new DirectoryInfo(runtimeDir);
        while (dir is not null)
        {
            var packRoot = Path.Combine(dir.FullName, "packs", "Microsoft.NETCore.App.Ref");
            if (Directory.Exists(packRoot))
            {
                var found = Directory.EnumerateDirectories(packRoot)
                    .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                    .Select(d => Path.Combine(d, "ref", "net10.0"))
                    .FirstOrDefault(Directory.Exists);
                if (found is not null)
                    return found;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Microsoft.NETCore.App.Ref/ref/net10.0.");
    }

    private static void CompileAssembly(
        string assemblyName,
        string source,
        IEnumerable<MetadataReference> references,
        string outputPath,
        bool allowUnsafe = false)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp14));
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [tree,],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: allowUnsafe));

        var result = compilation.Emit(outputPath);
        if (!result.Success)
        {
            var errors = string.Join("\n", result.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.ToString()));
            throw new InvalidOperationException($"Failed to compile synthetic assembly '{assemblyName}':\n{errors}");
        }
    }

    private static void BuildIl2CppMetadata(string il2cppDir)
    {
        var dbPath = Path.Combine(il2cppDir, "il2cpp.sqlite");
        using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
        con.Open();

        using var cmd = con.CreateCommand();
        cmd.CommandText = Il2CppSchema.CreateTablesSql + """

            INSERT INTO meta VALUES ('image_base', '6442450944'), ('image_base_hex', '0x180000000');

            INSERT INTO types (id, image, namespace, name, kind, enclosing_type_id, enum_underlying_nbytes, declaration) VALUES
              (1, 'Assembly-CSharp.dll', 'Game.World', 'TalkPoint', 'class', NULL, NULL, 'public class TalkPoint : MonoBehaviour'),
              (2, 'Assembly-CSharp.dll', 'Game.World', 'DoorController', 'class', NULL, NULL, 'public class DoorController : MonoBehaviour'),
              (3, 'Assembly-CSharp.dll', 'Game.Spline', 'CubicBezierCurve', 'class', NULL, NULL, 'public class CubicBezierCurve'),
              (5, 'Assembly-CSharp.dll', 'Game.Rig', 'HandPoseModifier', 'class', NULL, NULL, 'public class HandPoseModifier'),
              (4, 'Assembly-CSharp.dll', 'Game.Rig', 'HandPoseModifier.HandPose', 'class', 5, NULL, 'public class HandPoseModifier.HandPose'),
              (6, 'Assembly-CSharp.dll', 'Game.Spline', 'SplineNode', 'class', NULL, NULL, 'public class SplineNode'),
              (7, 'Assembly-CSharp.dll', 'Game.Save', 'SaveSettings', 'class', NULL, NULL, 'public class SaveSettings'),
              (8, 'Assembly-CSharp.dll', 'Game.Save', 'SerializableMap<TKey, TVal>', 'class', NULL, NULL, 'public abstract class SerializableMap<TKey, TVal>'),
              (9, 'Assembly-CSharp.dll', 'Game.Master', 'MissionArea', 'class', NULL, NULL, 'public class MissionArea : ScriptableObject'),
              (10, 'Demo.Plugin.dll', 'Demo.Plugin', 'Shims', 'class', NULL, NULL, 'public static class Shims'),
              (11, 'Demo.Decal.dll', 'Demo.Decal', 'DecalReceiver', 'class', NULL, NULL, 'public class DecalReceiver : MonoBehaviour'),
              (12, 'Demo.Boot.dll', 'Demo.Boot', 'Starter', 'class', NULL, NULL, 'public class Starter : MonoBehaviour'),
              (13, 'UnityEngine.CoreModule.dll', 'UnityEngine', 'Object', 'class', NULL, NULL, 'public class Object'),
              (14, 'UnityEngine.CoreModule.dll', 'UnityEngine', 'MonoBehaviour', 'class', NULL, NULL, 'public class MonoBehaviour'),
              (15, 'UnityEngine.CoreModule.dll', 'UnityEngine', 'Texture', 'class', NULL, NULL, 'public class Texture'),
              (16, 'UnityEngine.CoreModule.dll', 'UnityEngine.Events', 'InvokableCallList', 'class', NULL, NULL, 'internal class InvokableCallList'),
              (17, 'UnityEngine.CoreModule.dll', 'UnityEngine.Networking', 'DownloadHandler', 'class', NULL, NULL, 'public class DownloadHandler'),
              (18, 'mscorlib.dll', '', 'Interop', 'class', NULL, NULL, 'internal static class Interop'),
              (19, 'Assembly-CSharp.dll', 'Game.Audio', 'AudioCallback', 'delegate', NULL, NULL, 'public sealed class AudioCallback : MulticastDelegate'),
              (20, 'Assembly-CSharp.dll', 'Game.Utility', 'MaybeInt', 'struct', NULL, NULL, 'public struct MaybeInt'),
              (21, 'UnityEngine.CoreModule.dll', 'UnityEngine', 'ExternalBox<T>', 'class', NULL, NULL, 'public sealed class ExternalBox<T>'),
              (22, 'UnityEngine.CoreModule.dll', 'UnityEngine', 'InternalArray<T>', 'struct', NULL, NULL, 'internal struct InternalArray<T>'),
              (23, 'Assembly-CSharp.dll', 'Game.Utility', 'OptBox<T>', 'struct', NULL, NULL, 'public readonly struct OptBox<T>'),
              (24, 'mscorlib.dll', 'System', 'IntPtr', 'struct', NULL, NULL, 'public readonly struct IntPtr'),
              (25, 'UnityEngine.ParticleSystemModule.dll', 'UnityEngine', 'ParticleSystem', 'class', NULL, NULL, 'public class ParticleSystem');

            -- Fields
            INSERT INTO fields (type_id, name, type_name, offset, offset_hex, is_static, is_const, is_private, is_internal, const_value, declaration) VALUES
              (1, 'Talk1Point', 'UnityEngine.Transform', 32, '0x20', 0, 0, 0, 0, NULL, 'public UnityEngine.Transform Talk1Point;'),
              (1, 'Talk2Point', 'UnityEngine.Transform', 40, '0x28', 0, 0, 0, 0, NULL, 'public UnityEngine.Transform Talk2Point;'),
              (6, 'position', 'UnityEngine.Vector3', 16, '0x10', 0, 0, 1, 0, NULL, 'private UnityEngine.Vector3 position;'),
              (6, 'direction', 'UnityEngine.Vector3', 28, '0x1C', 0, 0, 1, 0, NULL, 'private UnityEngine.Vector3 direction;'),
              (6, 'up', 'UnityEngine.Vector3', 40, '0x28', 0, 0, 1, 0, NULL, 'private UnityEngine.Vector3 up;'),
              (6, 'scale', 'UnityEngine.Vector2', 52, '0x34', 0, 0, 1, 0, NULL, 'private UnityEngine.Vector2 scale;'),
              (6, 'roll', 'float', 60, '0x3C', 0, 0, 1, 0, NULL, 'private float roll;'),
              (6, 'Changed', 'System.EventHandler', 64, '0x40', 0, 0, 1, 0, NULL, 'private System.EventHandler Changed;'),
              (7, 'encryptionType', 'int', 32, '0x20', 0, 0, 0, 0, NULL, 'public int encryptionType;'),
              (7, 'compressionType', 'int', 36, '0x24', 0, 0, 0, 0, NULL, 'public int compressionType;'),
              (8, '_Keys', 'System.Collections.Generic.List<TKey>', 80, '0x50', 0, 0, 1, 0, NULL, 'private System.Collections.Generic.List<TKey> _Keys;'),
              (8, '_Values', 'System.Collections.Generic.List<TVal>', 88, '0x58', 0, 0, 1, 0, NULL, 'private System.Collections.Generic.List<TVal> _Values;'),
              (9, 'records', 'Game.Master.MissionRecord[]', 24, '0x18', 0, 0, 1, 0, NULL, 'private Game.Master.MissionRecord[] records;'),
              (9, 'dict', 'System.Collections.Generic.Dictionary<int, Game.Master.MissionRecord>', 32, '0x20', 0, 0, 1, 0, NULL, 'private System.Collections.Generic.Dictionary<int, Game.Master.MissionRecord> dict;'),
              (9, '<StageType>k__BackingField', 'Game.Master.StageType', 40, '0x28', 0, 0, 1, 0, NULL, 'private Game.Master.StageType <StageType>k__BackingField;'),
              (11, 'MaxDecals', 'int', 24, '0x18', 0, 0, 0, 0, NULL, 'public int MaxDecals;'),
              (11, 'DepthStep', 'float', 28, '0x1C', 0, 0, 0, 0, NULL, 'public float DepthStep;'),
              (11, 'receivedAmount', 'int', 32, '0x20', 0, 0, 0, 1, NULL, 'internal int receivedAmount;'),
              (11, 'sum', 'float', 36, '0x24', 0, 0, 0, 1, NULL, 'internal float sum;'),
              (11, 'fractionsum', 'float', 40, '0x28', 0, 0, 0, 1, NULL, 'internal float fractionsum;'),
              (11, 'step', 'float', 44, '0x2C', 0, 0, 0, 1, NULL, 'internal float step;'),
              (11, 'LastDecal', 'Demo.Decal.EasyDecal', 48, '0x30', 0, 0, 0, 1, NULL, 'internal Demo.Decal.EasyDecal LastDecal;'),
              (20, 'Value', 'int', 0, '0x0', 0, 0, 0, 0, NULL, 'public int Value;'),
              (23, 'HasValue', 'bool', 0, '0x0', 0, 0, 0, 0, NULL, 'public readonly bool HasValue;'),
              (23, 'Value', 'T', 8, '0x8', 0, 0, 0, 0, NULL, 'public readonly T Value;');

            -- Methods
            INSERT INTO methods (type_id, name, is_static, is_private, param_count, rva, rva_hex, file_offset, va, va_hex, slot, declaration) VALUES
              (1, '.ctor', 0, 0, 0, 65536, '0x10000', 0, 6442516480, '0x180010000', NULL, 'public void .ctor()'),
              (2, 'Open', 0, 0, 0, 66048, '0x10200', 0, 6442516992, '0x180010200', NULL, 'public void Open()'),
              (3, 'get_Length', 0, 0, 0, 66304, '0x10300', 0, 6442517248, '0x180010300', NULL, 'public float get_Length()'),
              (4, 'get_RingStretch', 0, 0, 0, 66304, '0x10300', 0, 6442517248, '0x180010300', NULL, 'public float get_RingStretch()'),
              (6, 'get_Position', 0, 0, 0, 66560, '0x10400', 0, 6442517504, '0x180010400', NULL, 'public UnityEngine.Vector3 get_Position()'),
              (6, 'set_Position', 0, 0, 1, 66600, '0x10428', 0, 6442517544, '0x180010428', NULL, 'public void set_Position(UnityEngine.Vector3 value)'),
              (6, 'add_Changed', 0, 0, 1, 66640, '0x10450', 0, 6442517584, '0x180010450', NULL, 'public void add_Changed(System.EventHandler value)'),
              (6, 'remove_Changed', 0, 0, 1, 66680, '0x10478', 0, 6442517624, '0x180010478', NULL, 'public void remove_Changed(System.EventHandler value)'),
              (6, '.ctor', 0, 0, 2, 66720, '0x104A0', 0, 6442517664, '0x1800104A0', NULL, 'public void .ctor(UnityEngine.Vector3 position, UnityEngine.Vector3 direction)'),
              (9, 'get_StageType', 0, 0, 0, 67000, '0x105B8', 0, 6442517944, '0x1800105B8', NULL, 'public Game.Master.StageType get_StageType()'),
              (9, 'set_StageType', 0, 1, 1, 67024, '0x105D0', 0, 6442517968, '0x1800105D0', NULL, 'private void set_StageType(Game.Master.StageType value)'),
              (9, 'Initialize', 0, 0, 0, 67048, '0x105E8', 0, 6442517992, '0x1800105E8', NULL, 'public void Initialize()'),
              (9, 'Get', 0, 0, 1, 67112, '0x10628', 0, 6442518056, '0x180010628', NULL, 'public Game.Master.MissionRecord Get(int id)'),
              (9, 'GetAll', 0, 0, 0, 67144, '0x10648', 0, 6442518088, '0x180010648', NULL, 'public System.Collections.Generic.Dictionary<int, Game.Master.MissionRecord> GetAll()'),
              (9, '.ctor', 0, 0, 0, 67176, '0x10668', 0, 6442518120, '0x180010668', NULL, 'public void .ctor()'),
              (11, 'Receive', 0, 0, 1, 196864, '0x30100', 0, 6442647808, '0x180030100', NULL, 'public void Receive(Demo.Decal.EasyDecal decal)'),
              (11, '.ctor', 0, 0, 0, 196992, '0x30180', 0, 6442647936, '0x180030180', NULL, 'public void .ctor()'),
              (12, 'Init', 1, 1, 0, 262400, '0x40100', 0, 6442713344, '0x180040100', NULL, 'private static void Init()'),
              (12, '.ctor', 0, 0, 0, 262528, '0x40180', 0, 6442713472, '0x180040180', NULL, 'public void .ctor()'),
              (18, 'GetRandomBytes', 1, 0, 2, 270000, '0x41EB0', 0, 6442720944, '0x180041EB0', NULL, 'internal static void GetRandomBytes(byte* buffer, int length)'),
              (19, '.ctor', 0, 0, 2, 67200, '0x10680', 0, 6442518144, '0x180010680', NULL, 'public void .ctor(object object, System.IntPtr method)'),
              (19, 'Invoke', 0, 0, 1, 67232, '0x106A0', 0, 6442518176, '0x1800106A0', NULL, 'public virtual bool Invoke(int id)'),
              (19, 'BeginInvoke', 0, 0, 3, 67264, '0x106C0', 0, 6442518208, '0x1800106C0', NULL, 'public virtual System.IAsyncResult BeginInvoke(int id, System.AsyncCallback callback, object object)'),
              (19, 'EndInvoke', 0, 0, 1, 67296, '0x106E0', 0, 6442518240, '0x1800106E0', NULL, 'public virtual bool EndInvoke(System.IAsyncResult result)'),
              (20, 'op_Implicit', 1, 0, 1, 67328, '0x10700', 0, 6442518272, '0x180010700', NULL, 'public static Game.Utility.MaybeInt op_Implicit(int value)'),
              (20, 'Unsupported', 0, 0, 0, 67392, '0x10740', 0, 6442518336, '0x180010740', NULL, 'public int Unsupported()'),
              (20, '.ctor', 0, 0, 1, 67456, '0x10780', 0, 6442518400, '0x180010780', NULL, 'public void .ctor(int value)'),
              (24, 'op_Explicit', 1, 0, 1, 67584, '0x10800', 0, 6442518528, '0x180010800', NULL, 'public static long op_Explicit(nint value)'),
              (25, 'get_trails', 0, 0, 0, 67584, '0x10800', 0, 6442518528, '0x180010800', NULL, 'public object get_trails()'),
              (25, 'get_foldedImplicit', 0, 0, 0, 67328, '0x10700', 0, 6442518272, '0x180010700', NULL, 'public int get_foldedImplicit()'),
              (25, 'get_foldedGenericAlias', 0, 0, 0, 131328, '0x20100', 0, 6442582272, '0x180020100', NULL, 'public object get_foldedGenericAlias()');

            INSERT INTO function_ranges (start_rva, end_rva, start_va, end_va, name) VALUES
              (67392, 67456, 6442518336, 6442518400, 'Game.Utility.MaybeInt$$Unsupported');

            -- Generic instantiations (SerializableMap<TKey, TVal> and Demo.Plugin.Shims)
            INSERT INTO script_methods (rva, rva_hex, va, va_hex, name, signature, type_signature) VALUES
              (327680, '0x50000', 6794838016, '0x195010000', 'Game.Save.SerializableMap<long, object>$$OnBeforeSerialize', '', ''),
              (327744, '0x50040', 6794838080, '0x195010040', 'Game.Save.SerializableMap<long, object>$$OnAfterDeserialize', '', ''),
              (131328, '0x20100', 6442582272, '0x180020100', 'Demo.Plugin.Shims$$FindObjectOfType<object>', '', ''),
              (131440, '0x20170', 6442582384, '0x180020170', 'Demo.Plugin.Shims$$FindObjectsOfType<object>', '', ''),
              (67584, '0x10800', 6442518528, '0x180010800', 'Game.Utility.OptBox<UnityEngine.Vector3>$$Or', '', '');
            """;
        cmd.ExecuteNonQuery();
    }

    private const string UnityStubSource = """
        using System;
        using System.Collections;

        namespace UnityEngine
        {
            public class Object
            {
                public string name { get; set; } = "";
                public static T Instantiate<T>(T original) where T : Object => original;
                public static T FindObjectOfType<T>(bool includeInactive = false) where T : Object => default!;
                public static T[] FindObjectsOfType<T>(bool includeInactive = false) where T : Object => Array.Empty<T>();
            }

            public class Component : Object
            {
                public Transform transform => null!;
            }

            public class Behaviour : Component { }
            public class MonoBehaviour : Behaviour { }
            public class ScriptableObject : Object { }
            public class GameObject : Object { }

            public class Transform : Component, IEnumerable
            {
                public Vector3 position { get; set; }
                public IEnumerator GetEnumerator() => Array.Empty<Transform>().GetEnumerator();
            }

            public struct Vector2
            {
                public float x, y;
                public static Vector2 one => new Vector2 { x = 1f, y = 1f };
            }

            public struct Vector3
            {
                public float x, y, z;
                public static Vector3 up => new Vector3 { y = 1f };
            }

            public struct Rect
            {
                public float x, y, width, height;
                public float xMin { get => x; set { width -= value - x; x = value; } }
                public float yMin { get => y; set { height -= value - y; y = value; } }
                public Rect(float x, float y, float width, float height) { this.x = x; this.y = y; this.width = width; this.height = height; }
            }

            public struct Matrix4x4
            {
                public static Matrix4x4 identity => default;
                public float this[int index] { get => 0f; set { } }
            }

            public static class Resources
            {
                public static T Load<T>(string path) where T : Object => default!;
                private static T[] ConvertObjects<T>(Object[] raw) where T : Object => Array.Empty<T>();
            }

            public class Texture : Object
            {
                private Exception CreateNonReadableException() => new InvalidOperationException();
            }

            [AttributeUsage(AttributeTargets.Field)]
            public sealed class SerializeField : Attribute { }

            [AttributeUsage(AttributeTargets.Field | AttributeTargets.Event)]
            public sealed class HideInInspector : Attribute { }

            [AttributeUsage(AttributeTargets.Class)]
            public sealed class CreateAssetMenuAttribute : Attribute
            {
                public string fileName { get; set; } = "";
                public string menuName { get; set; } = "";
            }

            public enum RuntimeInitializeLoadType
            {
                AfterSceneLoad = 0,
                BeforeSceneLoad = 1,
            }

            [AttributeUsage(AttributeTargets.Method)]
            public sealed class RuntimeInitializeOnLoadMethodAttribute : Attribute
            {
                public RuntimeInitializeLoadType loadType { get; }
                public RuntimeInitializeOnLoadMethodAttribute(RuntimeInitializeLoadType loadType = RuntimeInitializeLoadType.AfterSceneLoad)
                    => this.loadType = loadType;
            }

            public interface ISerializationCallbackReceiver
            {
                void OnBeforeSerialize();
                void OnAfterDeserialize();
            }

            public sealed class ExternalBox<T>
            {
                public void Upsert(T value) { }
                internal void InternalHelper() { }
            }

            internal struct InternalArray<T>
            {
                public void Append(T value) { }
            }
        }

        namespace UnityEngine.Events
        {
            internal sealed class InvokableCallList
            {
                public void RemoveListener(object targetObj, object method) { }
            }
        }

        namespace UnityEngine.Networking
        {
            public class DownloadHandler
            {
                internal static T GetCheckedDownloader<T>(object www) => default!;
            }
        }

        namespace Unity.Collections.LowLevel.Unsafe
        {
            public static unsafe class UnsafeUtility
            {
                public static void MemCpy(void* destination, void* source, long size) { }
            }
        }
        """;

    private const string AssemblyCSharpSource = """
        using System;
        using System.Collections.Generic;
        using UnityEngine;

        namespace Game.World
        {
            public class TalkPoint : MonoBehaviour
            {
                public Transform Talk1Point;
                public Transform Talk2Point;
            }

            public class DoorController : MonoBehaviour
            {
                public void Open() { }
            }
        }

        namespace Game.Audio
        {
            public delegate bool AudioCallback(int id);

            public class SoundManager : MonoBehaviour
            {
                public void PlayOneShotAudioData(string id) { }
            }
        }

        namespace Game.Utility
        {
            public struct MaybeInt
            {
                public int Value;
                public MaybeInt(int value) { Value = value; }
                public static implicit operator MaybeInt(int value) => new MaybeInt(value);
                public int Unsupported() => throw new NotImplementedException();
            }

            public readonly struct OptBox<T>
            {
                public readonly bool HasValue;
                public readonly T Value;
                public OptBox(T value) { HasValue = true; Value = value; }
                public T Or(T fallback) => HasValue ? Value : fallback;
            }
        }

        namespace Game.Spline
        {
            public class CubicBezierCurve
            {
                public float Length => 0f;
            }

            [Serializable]
            public class SplineNode
            {
                [SerializeField] private Vector3 position;
                [SerializeField] private Vector3 direction;
                [SerializeField] private Vector3 up = Vector3.up;
                [SerializeField] private Vector2 scale = Vector2.one;
                [SerializeField] private float roll;

                public Vector3 Position { get => position; set { position = value; Changed?.Invoke(this, EventArgs.Empty); } }
                [HideInInspector] public event EventHandler Changed;

                public SplineNode(Vector3 position, Vector3 direction)
                {
                    this.position = position;
                    this.direction = direction;
                }
            }
        }

        namespace Game.Rig
        {
            public class HandPoseModifier
            {
                public class HandPose
                {
                    public float RingStretch => 0f;
                }
            }
        }

        namespace Game.Save
        {
            public enum EncryptionType { None = 0, Aes = 1 }
            public enum CompressionType { None = 0, Gzip = 1 }

            public class SaveSettings
            {
                public EncryptionType encryptionType;
                public CompressionType compressionType;
            }

            public abstract class SaveWriter
            {
                protected SaveWriter(SaveSettings settings, bool writeHeaderAndFooter, bool mergeKeys) { }
                internal virtual void WriteNull() { }
            }

            [Serializable]
            public abstract class SerializableMap<TKey, TVal> : Dictionary<TKey, TVal>, ISerializationCallbackReceiver
            {
                [SerializeField] private List<TKey> _Keys;
                [SerializeField] private List<TVal> _Values;

                protected abstract bool KeysAreEqual(TKey a, TKey b);
                protected abstract bool ValuesAreEqual(TVal a, TVal b);
                public void OnBeforeSerialize() { }
                public void OnAfterDeserialize() { }
                protected SerializableMap() { }
            }
        }

        namespace Game.Master
        {
            public enum StageType { None = 0, Plaza = 1 }

            public class MissionRecord
            {
                public StageType StageType;
                public int Id;
            }

            [CreateAssetMenu(fileName = "MissionArea", menuName = "ScriptableObjects/MissionArea")]
            public class MissionArea : ScriptableObject
            {
                [SerializeField] private MissionRecord[] records;
                private Dictionary<int, MissionRecord> dict = new();
                [field: SerializeField] public StageType StageType { get; private set; }
                public void Initialize() { }
                public MissionRecord Get(int id) => null!;
                public Dictionary<int, MissionRecord> GetAll() => dict;
            }
        }
        """;

    private const string DemoPluginSource = """
        using UnityEngine;

        namespace Demo.Plugin
        {
            public static class Shims
            {
                public static T FindObjectOfType<T>(bool includeInactive = false, bool sorted = true) where T : Object
                    => Object.FindObjectOfType<T>(includeInactive);

                public static T[] FindObjectsOfType<T>(bool includeInactive = false) where T : Object
                    => Object.FindObjectsOfType<T>(includeInactive);
            }
        }
        """;

    private const string DemoDecalSource = """
        using UnityEngine;
        using Projector = Demo.Decal.Projectors.Projector;

        namespace Demo.Decal.Projectors
        {
            public class Projector { }
        }

        namespace Demo.Decal
        {
            public class EasyDecal { }

            public class DecalReceiver : MonoBehaviour
            {
                public int MaxDecals = 25;
                public float DepthStep = 0.0001f;
                internal int receivedAmount;
                internal float sum;
                internal float fractionsum = 0.01f;
                internal float step = 1f;
                internal EasyDecal LastDecal;

                public void Receive(EasyDecal decal)
                {
                    Projector p = null;
                    _ = p;
                }
            }
        }
        """;

    private const string DemoBootSource = """
        using UnityEngine;

        namespace Demo.Boot
        {
            public class Starter : MonoBehaviour
            {
                [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
                private static void Init() { }
            }
        }
        """;
}

public sealed class ReconstructionCheckTests(SyntheticReconstructFixture fixture)
    : IClassFixture<SyntheticReconstructFixture>, IDisposable
{
    private readonly SyntheticReconstructFixture _fixture = fixture;
    private readonly string _temp = Directory.CreateTempSubdirectory("sfm-reconstruct-").FullName;

    public void Dispose() => Directory.Delete(_temp, true);

    [Fact]
    public async Task ArtifactContractCompilerAndNativeFalsePositivesPass()
    {
        var fullType = "Game.World.TalkPoint";
        var candidatePath = Path.Combine(_temp, "Candidate.cs");
        var factsPath = Path.Combine(_temp, "native-facts.json");
        var extraFactsPath = Path.Combine(_temp, "extra-facts.json");

        // Exercises: LINQ extension syntax, foreach GetEnumerator, Matrix4x4 indexer, typeof(UnityEngine.Object),
        // observed DeadNullThrow, comment mentioning NotImplementedException, compiler-generated local/closure callees,
        // nested COMDAT alias, non-callable external internal type/method, BCL inlined strings, and 2-pass 1-level inlining.
        await File.WriteAllTextAsync(candidatePath, """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using Game.Spline;
            using UnityEngine;

            namespace Game.World
            {

                public class TalkPoint : MonoBehaviour
                {
                    public Transform Talk1Point;
                    public Transform Talk2Point;

                    // Mentioning NotImplementedException in a comment must not trigger StubException.
                    public TalkPoint()
                    {
                        var items = new[] { 1, 2 }.Select(x => x + 1).ToList();
                        foreach (Transform child in transform)
                        {
                            _ = child;
                        }

                        var m = Matrix4x4.identity;
                        m[0] = m[0];
                        _ = typeof(UnityEngine.Object);
                        CubicBezierCurve curve = null;
                        _ = curve.Length;
                        DoorController door = null;
                        door.Open();
                        if (items == null)
                            throw new NullReferenceException("observed in native");
                    }
                }
            }
            """, TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(factsPath, $$"""
            {
              "schemaVersion": 1,
              "fullType": "{{fullType}}",
              "methods": [
                {
                  "address": {{SyntheticReconstructFixture.TalkPointCtorVa}},
                  "name": "Game.World.TalkPoint$$.ctor",
                  "size": 128,
                  "callees": [
                    "Game.World.TalkPoint$$<Init>g__Helper|1_0",
                    "Game.World.TalkPoint.<>c__DisplayClass1_0$$<Init>b__0",
                    "Game.World.TalkPoint.<>c$$<Init>b__1_1",
                    "UnityEngine.Matrix4x4$$get_Item",
                    "UnityEngine.Matrix4x4$$set_Item",
                    "System.Linq.Error$$ArgumentNull",
                    "UnityEngine.Transform$$GetEnumerator",
                    "Game.Rig.HandPoseModifier.HandPose$$get_RingStretch",
                    "UnityEngine.Texture$$CreateNonReadableException",
                    "UnityEngine.Events.InvokableCallList$$RemoveListener",
                    "UnityEngine.Networking.DownloadHandler$$GetCheckedDownloader",
                    "Interop$$GetRandomBytes",
                    "System.NullReferenceException$$.ctor",
                    "System.ArgumentNullException$$.ctor",
                    "Game.Audio.SoundManager$$PlayOneShotAudioData"
                  ],
                  "strings": ["Name cannot be null", "obj", "enumType", "source", "inlined_door_open"],
                  "exclusion": null
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        // Pass 1: all direct fixes pass except the 1-level inlined call/string from DoorController.Open.
        var pass1 = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.Equal(1, pass1.ExitCode);
        using (var doc1 = JsonDocument.Parse(pass1.StandardOutput))
        {
            Assert.False(doc1.RootElement.GetProperty("passed").GetBoolean());
            Assert.Empty(doc1.RootElement.GetProperty("artifacts").EnumerateArray());
            Assert.Empty(doc1.RootElement.GetProperty("compileErrors").EnumerateArray());
            Assert.Empty(doc1.RootElement.GetProperty("contractMismatches").EnumerateArray());
            var requested = doc1.RootElement.GetProperty("requestedExtraFacts")
                .EnumerateArray().Select(e => e.GetInt64()).ToList();
            Assert.Contains(SyntheticReconstructFixture.DoorOpenVa, requested);
        }

        await File.WriteAllTextAsync(extraFactsPath, $$"""
            {
              "schemaVersion": 1,
              "methods": [
                {
                  "address": {{SyntheticReconstructFixture.DoorOpenVa}},
                  "name": "Game.World.DoorController$$Open",
                  "size": 64,
                  "callees": [
                    "Game.Audio.SoundManager$$PlayOneShotAudioData"
                  ],
                  "strings": ["inlined_door_open"]
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        // Pass 2: with extra facts for DoorController.Open, the inlined call and string pass.
        var pass2 = await RunCheckAsync(candidatePath, fullType, factsPath, extraFactsPath, _fixture.RepoRoot);
        Assert.True(pass2.ExitCode == 0, $"ExitCode={pass2.ExitCode}\nSTDOUT:\n{pass2.StandardOutput}\nSTDERR:\n{pass2.StandardError}");
        using var doc2 = JsonDocument.Parse(pass2.StandardOutput);
        Assert.True(doc2.RootElement.GetProperty("passed").GetBoolean());
        Assert.Empty(doc2.RootElement.GetProperty("semanticMismatches").EnumerateArray());
    }

    [Fact]
    public async Task FieldLikeEventSatisfiesContractBackingField()
    {
        var fullType = "Game.Spline.SplineNode";
        var candidatePath = Path.Combine(_temp, "SplineNode.cs");
        var factsPath = Path.Combine(_temp, "spline-node-facts.json");

        await File.WriteAllTextAsync(candidatePath, """
            using System;
            using UnityEngine;

            namespace Game.Spline
            {

                [Serializable]
                public class SplineNode
                {
                    [SerializeField] private Vector3 position;
                    [SerializeField] private Vector3 direction;
                    [SerializeField] private Vector3 up = Vector3.up;
                    [SerializeField] private Vector2 scale = Vector2.one;
                    [SerializeField] private float roll;

                    public Vector3 Position { get => position; set { position = value; Changed?.Invoke(this, EventArgs.Empty); } }
                    [HideInInspector] public event EventHandler Changed;

                    public SplineNode(Vector3 position, Vector3 direction)
                    {
                        this.position = position;
                        this.direction = direction;
                    }
                }
            }
            """, TestContext.Current.CancellationToken);

        long[] vas = [0x180010400, 0x180010428, 0x180010450, 0x180010478, 0x1800104A0];
        var methodsJson = string.Join(",\n", vas.Select((va, i) =>
            $$"""{ "address": {{va}}, "name": "Game.Spline.SplineNode$$M{{i}}", "size": 32, "callees": [], "strings": [], "exclusion": null }"""));
        await File.WriteAllTextAsync(factsPath,
            $$"""{ "schemaVersion": 1, "fullType": "{{fullType}}", "methods": [{{methodsJson}}] }""",
            TestContext.Current.CancellationToken);

        var result = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.True(result.ExitCode == 0, $"STDOUT:\n{result.StandardOutput}\nSTDERR:\n{result.StandardError}");
        using var document = JsonDocument.Parse(result.StandardOutput);
        Assert.True(document.RootElement.GetProperty("passed").GetBoolean());
        Assert.Empty(document.RootElement.GetProperty("contractMismatches").EnumerateArray());
    }

    [Fact]
    public async Task InternalBaseOverridesPreserveInternalVisibility()
    {
        var fullType = "Game.World.TalkPoint";
        var candidatePath = Path.Combine(_temp, "Candidate.cs");
        var factsPath = Path.Combine(_temp, "facts.json");

        await File.WriteAllTextAsync(factsPath, $$"""
            {
              "schemaVersion": 1,
              "fullType": "{{fullType}}",
              "methods": [
                {
                  "address": {{SyntheticReconstructFixture.TalkPointCtorVa}},
                  "name": "Game.World.TalkPoint$$.ctor",
                  "size": 32,
                  "callees": [],
                  "strings": [],
                  "exclusion": null
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        static string SourceWithVisibility(string visibility) => $$"""
            using Game.Save;
            using UnityEngine;

            namespace Game.World
            {

                public class TalkPoint : MonoBehaviour
                {
                    public Transform Talk1Point;
                    public Transform Talk2Point;
                }

                internal abstract class InternalOverrideProbe : SaveWriter
                {
                    protected InternalOverrideProbe(SaveSettings settings, bool writeHeaderAndFooter, bool mergeKeys)
                        : base(settings, writeHeaderAndFooter, mergeKeys) { }

                    {{visibility}} override void WriteNull() { }
                }
            }
            """;

        await File.WriteAllTextAsync(candidatePath, SourceWithVisibility("internal"), TestContext.Current.CancellationToken);
        var internalResult = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.Equal(0, internalResult.ExitCode);
        using (var doc = JsonDocument.Parse(internalResult.StandardOutput))
        {
            Assert.Empty(doc.RootElement.GetProperty("compileErrors").EnumerateArray());
        }

        await File.WriteAllTextAsync(candidatePath, SourceWithVisibility("public"), TestContext.Current.CancellationToken);
        var publicResult = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.Equal(1, publicResult.ExitCode);
        using (var doc = JsonDocument.Parse(publicResult.StandardOutput))
        {
            var errors = doc.RootElement.GetProperty("compileErrors").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Contains(errors, e => e.Contains("CS0507", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task OpenGenericTypePassesCheckWithHighVaAndAttributeStamping()
    {
        var fullType = "Game.Save.SerializableMap<TKey, TVal>";
        var candidatePath = Path.Combine(_temp, "SerializableMap.cs");
        var factsPath = Path.Combine(_temp, "serializable-map-facts.json");

        var source = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using UnityEngine;

            namespace Game.Save
            {

                [Serializable]
                public abstract class SerializableMap<TKey, TVal> : Dictionary<TKey, TVal>, ISerializationCallbackReceiver
                {
                    [SerializeField] private List<TKey> _Keys;
                    [SerializeField] private List<TVal> _Values;

                    protected abstract bool KeysAreEqual(TKey a, TKey b);
                    protected abstract bool ValuesAreEqual(TVal a, TVal b);

                    public void OnBeforeSerialize()
                    {
                        _Keys = new List<TKey>();
                        _Values = new List<TVal>();
                        foreach (var kv in this)
                        {
                            _Keys.Add(kv.Key);
                            _Values.Add(kv.Value);
                        }
                    }

                    public void OnAfterDeserialize()
                    {
                        if (_Keys == null || _Values == null)
                            return;
                        Clear();
                        for (int i = 0; i < _Keys.Count; i++)
                            Add(_Keys[i], _Values[i]);
                    }

                    public bool ChangeKey(TKey oldKey, TKey newKey)
                    {
                        if (KeysAreEqual(oldKey, newKey))
                            return false;
                        var val = this[oldKey];
                        Remove(oldKey);
                        this[newKey] = val;
                        return true;
                    }

                    protected SerializableMap() { }
                }
            }
            """;

        await File.WriteAllTextAsync(candidatePath, source, TestContext.Current.CancellationToken);

        // Uses VAs above 0x190000000 to verify NativeFacts does not enforce a 256 MiB ceiling.
        long[] vas = [SyntheticReconstructFixture.HighImageBaseVa, SyntheticReconstructFixture.HighImageBaseVa + 0x40];
        var methodsJson = string.Join(",\n", vas.Select((va, i) =>
            $$"""{ "address": {{va}}, "name": "Game.Save.SerializableMap<long, object>$$M{{i}}", "size": 64, "callees": ["Game.Save.SerializableMap<long, object>$$KeysAreEqual"], "strings": [], "exclusion": null }"""));
        await File.WriteAllTextAsync(factsPath,
            $$"""{ "schemaVersion": 1, "fullType": "{{fullType}}", "methods": [{{methodsJson}}] }""",
            TestContext.Current.CancellationToken);

        var result = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.True(result.ExitCode == 0, $"ExitCode={result.ExitCode}\nSTDOUT:\n{result.StandardOutput}\nSTDERR:\n{result.StandardError}");
        using var document = JsonDocument.Parse(result.StandardOutput);
        Assert.True(document.RootElement.GetProperty("passed").GetBoolean());

        var exportOutDir = await RunExportAsync(
            _temp,
            "2026-12-02T00-00-00-000Z-generic",
            fullType,
            "01-Game.Save.SerializableMap_TKey_TVal",
            source);

        var exportedFile = Path.Combine(exportOutDir, "overrides", "Assembly-CSharp", "Game", "Save",
            "SerializableMap.cs");
        Assert.True(File.Exists(exportedFile));
        var stamped = await File.ReadAllTextAsync(exportedFile, TestContext.Current.CancellationToken);
        Assert.Contains("[Sfm.Reconstruction(Model = \"test-model\", Run = \"2026-12-02T00-00-00-000Z-generic\", Notes = 0)]",
            stamped, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SchemaV2EnforcesOwnFieldWritesAndFloatConstantsAndWarnsOnOwnFieldReads()
    {
        var fullType = "Game.World.TalkPoint";
        var candidatePath = Path.Combine(_temp, "Candidate.cs");
        var factsPath = Path.Combine(_temp, "native-facts-v2.json");

        // Missing write to Talk1Point (non-zero), missing float 0.25f, and unread Talk2Point.
        await File.WriteAllTextAsync(candidatePath, """
            using UnityEngine;

            namespace Game.World
            {

                public class TalkPoint : MonoBehaviour
                {
                    public Transform Talk1Point;
                    public Transform Talk2Point;

                    public TalkPoint()
                    {
                    }
                }
            }
            """, TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(factsPath, $$"""
            {
              "schemaVersion": 2,
              "fullType": "{{fullType}}",
              "methods": [
                {
                  "address": {{SyntheticReconstructFixture.TalkPointCtorVa}},
                  "name": "Game.World.TalkPoint$$.ctor",
                  "size": 64,
                  "callees": [],
                  "strings": [],
                  "exclusion": null,
                  "arg0Type": "Game_World_TalkPoint_o",
                  "fieldAccesses": [
                    { "ownerType": "Game_World_TalkPoint_o", "isArg0": true, "isStatic": false, "offset": 32, "size": 8, "kind": "write", "raw": false, "tainted": false, "isZeroWrite": false },
                    { "ownerType": "Game_World_TalkPoint_o", "isArg0": true, "isStatic": false, "offset": 40, "size": 8, "kind": "write", "raw": false, "tainted": false, "isZeroWrite": true },
                    { "ownerType": "Game_World_TalkPoint_o", "isArg0": true, "isStatic": false, "offset": 40, "size": 8, "kind": "read", "raw": false, "tainted": false, "isZeroWrite": false }
                  ],
                  "floatConstants": [
                    { "value": 0.25, "bits": "0x3e800000", "nbytes": 4, "source": "fnum" }
                  ]
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        var extraFactsPath = Path.Combine(_temp, "extra-facts.json");
        await File.WriteAllTextAsync(extraFactsPath, """
            {
              "schemaVersion": 2,
              "methods": [
                {
                  "address": 6449999999,
                  "name": "SomeUnrelatedClass$$Helper",
                  "size": 32,
                  "callees": [],
                  "strings": [],
                  "arg0Type": "SomeUnrelatedClass_o",
                  "fieldAccesses": [
                    { "ownerType": "SomeUnrelatedClass_o", "isArg0": true, "isStatic": false, "offset": 32, "size": 8, "kind": "write", "raw": false, "tainted": false, "isZeroWrite": false }
                  ],
                  "floatConstants": []
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        var failRun = await RunCheckAsync(candidatePath, fullType, factsPath, extraFactsPath, _fixture.RepoRoot);
        Assert.Equal(1, failRun.ExitCode);
        using (var doc = JsonDocument.Parse(failRun.StandardOutput))
        {
            Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
            var mismatches = doc.RootElement.GetProperty("semanticMismatches")
                .EnumerateArray().Select(e => e.GetString() ?? "").ToList();
            var warnings = doc.RootElement.GetProperty("semanticWarnings")
                .EnumerateArray().Select(e => e.GetString() ?? "").ToList();

            Assert.Contains(mismatches, m => m.Contains("Talk1Point", StringComparison.Ordinal));
            Assert.DoesNotContain(mismatches, m => m.Contains("Talk2Point", StringComparison.Ordinal)); // .ctor zero-write ignored
            Assert.Contains(mismatches, m => m.Contains("0.25", StringComparison.Ordinal));
            Assert.Contains(warnings, w => w.Contains("Talk2Point", StringComparison.Ordinal));
        }

        // Fix Talk1Point write and 0.25f constant, keep Talk2Point unread -> PASS with non-blocking warning.
        await File.WriteAllTextAsync(candidatePath, """
            using UnityEngine;

            namespace Game.World
            {

                public class TalkPoint : MonoBehaviour
                {
                    public Transform Talk1Point;
                    public Transform Talk2Point;

                    public TalkPoint()
                    {
                        Talk1Point = null;
                        _ = 0.25f;
                    }
                }
            }
            """, TestContext.Current.CancellationToken);

        var passRun = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.True(passRun.ExitCode == 0, $"STDOUT:\n{passRun.StandardOutput}\nSTDERR:\n{passRun.StandardError}");
        using (var doc = JsonDocument.Parse(passRun.StandardOutput))
        {
            Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
            Assert.Empty(doc.RootElement.GetProperty("semanticMismatches").EnumerateArray());
            var warnings = doc.RootElement.GetProperty("semanticWarnings")
                .EnumerateArray().Select(e => e.GetString() ?? "").ToList();
            Assert.Contains(warnings, w => w.Contains("Talk2Point", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task NonGenericTypeWithOnlyGenericMethodsPassesCheck()
    {
        var fullType = "Demo.Plugin.Shims";
        var candidatePath = Path.Combine(_temp, "Shims.cs");
        var factsPath = Path.Combine(_temp, "shims-facts.json");

        await File.WriteAllTextAsync(candidatePath, """
            using UnityEngine;

            namespace Demo.Plugin
            {

                public static class Shims
                {
                    public static T FindObjectOfType<T>(bool includeInactive = false, bool sorted = true)
                        where T : UnityEngine.Object
                    {
                        return UnityEngine.Object.FindObjectOfType<T>(includeInactive);
                    }

                    public static T[] FindObjectsOfType<T>(bool includeInactive = false)
                        where T : UnityEngine.Object
                    {
                        return UnityEngine.Object.FindObjectsOfType<T>(includeInactive);
                    }
                }
            }
            """, TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(factsPath, $$"""
            {
              "schemaVersion": 2,
              "fullType": "{{fullType}}",
              "methods": [
                {
                  "address": {{SyntheticReconstructFixture.ShimsFindOneVa}},
                  "name": "Demo.Plugin.Shims$$FindObjectOfType<object>",
                  "size": 112,
                  "callees": [
                    "UnityEngine.Object$$FindObjectOfType<object>"
                  ],
                  "strings": [],
                  "exclusion": null
                },
                {
                  "address": {{SyntheticReconstructFixture.ShimsFindAllVa}},
                  "name": "Demo.Plugin.Shims$$FindObjectsOfType<object>",
                  "size": 128,
                  "callees": [
                    "UnityEngine.Object$$FindObjectsOfType",
                    "UnityEngine.Resources$$ConvertObjects<object>"
                  ],
                  "strings": [],
                  "exclusion": null
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        var result = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot, "Demo.Plugin");
        Assert.True(result.ExitCode == 0,
            $"ExitCode={result.ExitCode}\nSTDOUT:\n{result.StandardOutput}\nSTDERR:\n{result.StandardError}");
        using var document = JsonDocument.Parse(result.StandardOutput);
        Assert.True(document.RootElement.GetProperty("passed").GetBoolean());
        Assert.Empty(document.RootElement.GetProperty("artifacts").EnumerateArray());
        Assert.Empty(document.RootElement.GetProperty("compileErrors").EnumerateArray());
        Assert.Empty(document.RootElement.GetProperty("contractMismatches").EnumerateArray());
        Assert.Empty(document.RootElement.GetProperty("semanticMismatches").EnumerateArray());
    }

    [Fact]
    public async Task StrippedUnityProjectorCausesAmbiguityWithoutUsingAlias()
    {
        var fullType = "Demo.Decal.DecalReceiver";
        var candidatePath = Path.Combine(_temp, "DecalReceiver.cs");
        var factsPath = Path.Combine(_temp, "decal-receiver-facts.json");

        await File.WriteAllTextAsync(factsPath, $$"""
            {
              "schemaVersion": 1,
              "fullType": "{{fullType}}",
              "methods": [
                {
                  "address": {{SyntheticReconstructFixture.DecalReceiveVa}},
                  "name": "Demo.Decal.DecalReceiver$$Receive",
                  "size": 64,
                  "callees": [],
                  "strings": [],
                  "exclusion": null
                },
                {
                  "address": {{SyntheticReconstructFixture.DecalCtorVa}},
                  "name": "Demo.Decal.DecalReceiver$$.ctor",
                  "size": 32,
                  "callees": [],
                  "strings": [],
                  "exclusion": null
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        static string SourceWithAlias(string aliasLine) => $$"""
            using UnityEngine;
            using Demo.Decal.Projectors;
            {{aliasLine}}

            namespace Demo.Decal
            {

                public class DecalReceiver : MonoBehaviour
                {
                    public int MaxDecals = 25;
                    public float DepthStep = 0.0001f;
                    internal int receivedAmount;
                    internal float sum;
                    internal float fractionsum = 0.01f;
                    internal float step = 1f;
                    internal EasyDecal LastDecal;

                    public void Receive(EasyDecal decal)
                    {
                        Projector projector = null;
                        _ = projector;
                        if (receivedAmount <= MaxDecals)
                        {
                            LastDecal = decal;
                            receivedAmount++;
                            sum += step;
                            fractionsum += DepthStep;
                        }
                    }
                }
            }
            """;

        await File.WriteAllTextAsync(candidatePath, SourceWithAlias(""), TestContext.Current.CancellationToken);
        var ambiguous = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot, "Demo.Decal");
        Assert.Equal(1, ambiguous.ExitCode);
        using (var doc = JsonDocument.Parse(ambiguous.StandardOutput))
        {
            var errors = doc.RootElement.GetProperty("compileErrors").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Contains(errors, e => e.Contains("CS0104", StringComparison.Ordinal));
        }

        await File.WriteAllTextAsync(
            candidatePath,
            SourceWithAlias("using Projector = Demo.Decal.Projectors.Projector;"),
            TestContext.Current.CancellationToken);
        var resolved = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot, "Demo.Decal");
        Assert.True(resolved.ExitCode == 0,
            $"ExitCode={resolved.ExitCode}\nSTDOUT:\n{resolved.StandardOutput}\nSTDERR:\n{resolved.StandardError}");
        using (var doc = JsonDocument.Parse(resolved.StandardOutput))
        {
            Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
            Assert.Empty(doc.RootElement.GetProperty("compileErrors").EnumerateArray());
        }
    }

    [Fact]
    public async Task CustomAttributesEnforcedOnMethodsAndArguments()
    {
        var fullType = "Demo.Boot.Starter";
        var candidatePath = Path.Combine(_temp, "Starter.cs");
        var factsPath = Path.Combine(_temp, "starter-facts.json");

        await File.WriteAllTextAsync(factsPath, $$"""
            {
              "schemaVersion": 1,
              "fullType": "{{fullType}}",
              "methods": [
                { "address": {{SyntheticReconstructFixture.StarterInitVa}}, "name": "Demo.Boot.Starter$$Init", "size": 64, "callees": [], "strings": [], "exclusion": null },
                { "address": {{SyntheticReconstructFixture.StarterCtorVa}}, "name": "Demo.Boot.Starter$$.ctor", "size": 16, "callees": [], "strings": [], "exclusion": null }
              ]
            }
            """, TestContext.Current.CancellationToken);

        // 1. Missing [RuntimeInitializeOnLoadMethod] must fail contract check
        await File.WriteAllTextAsync(candidatePath, """
            using UnityEngine;
            namespace Demo.Boot
            {
                public class Starter : MonoBehaviour
                {
                    private static void Init()
                    {
                        GameObject original = Resources.Load<GameObject>("Demo/Boot/Starter");
                        GameObject go = Object.Instantiate(original);
                        go.name = "Starter";
                    }
                }
            }
            """, TestContext.Current.CancellationToken);

        var missingResult = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot, "Demo.Boot");
        Assert.NotEqual(0, missingResult.ExitCode);
        using (var doc = JsonDocument.Parse(missingResult.StandardOutput))
        {
            var mismatches = doc.RootElement.GetProperty("contractMismatches").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Contains(mismatches, m => m.Contains("RuntimeInitializeOnLoadMethod", StringComparison.Ordinal));
        }

        // 2. Wrong enum argument must fail contract check
        await File.WriteAllTextAsync(candidatePath, """
            using UnityEngine;
            namespace Demo.Boot
            {
                public class Starter : MonoBehaviour
                {
                    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
                    private static void Init()
                    {
                        GameObject original = Resources.Load<GameObject>("Demo/Boot/Starter");
                        GameObject go = Object.Instantiate(original);
                        go.name = "Starter";
                    }
                }
            }
            """, TestContext.Current.CancellationToken);

        var wrongArgResult = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot, "Demo.Boot");
        Assert.NotEqual(0, wrongArgResult.ExitCode);
        using (var doc = JsonDocument.Parse(wrongArgResult.StandardOutput))
        {
            var mismatches = doc.RootElement.GetProperty("contractMismatches").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Contains(mismatches, m => m.Contains("mismatched arguments", StringComparison.Ordinal));
        }

        // 3. Exact [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)] passes contract check
        await File.WriteAllTextAsync(candidatePath, """
            using UnityEngine;
            namespace Demo.Boot
            {
                public class Starter : MonoBehaviour
                {
                    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
                    private static void Init()
                    {
                        GameObject original = Resources.Load<GameObject>("Demo/Boot/Starter");
                        GameObject go = Object.Instantiate(original);
                        go.name = "Starter";
                    }
                }
            }
            """, TestContext.Current.CancellationToken);

        var okResult = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot, "Demo.Boot");
        Assert.Equal(0, okResult.ExitCode);
        using (var doc = JsonDocument.Parse(okResult.StandardOutput))
        {
            Assert.Empty(doc.RootElement.GetProperty("contractMismatches").EnumerateArray());
        }
    }

    [Fact]
    public async Task BackingFieldAndTypeCustomAttributesEnforced()
    {
        var fullType = "Game.Master.MissionArea";
        var candidatePath = Path.Combine(_temp, "MissionArea.cs");
        var factsPath = Path.Combine(_temp, "mission-area-facts.json");

        await File.WriteAllTextAsync(factsPath, $$"""
            {
              "schemaVersion": 1,
              "fullType": "{{fullType}}",
              "methods": [
                { "address": 6442517944, "name": "MissionArea$$get_StageType", "size": 16, "callees": [], "strings": [], "exclusion": null },
                { "address": 6442517968, "name": "MissionArea$$set_StageType", "size": 16, "callees": [], "strings": [], "exclusion": null },
                { "address": 6442517992, "name": "MissionArea$$Initialize", "size": 64, "callees": [], "strings": [], "exclusion": null },
                { "address": 6442518056, "name": "MissionArea$$Get", "size": 32, "callees": [], "strings": [], "exclusion": null },
                { "address": 6442518088, "name": "MissionArea$$GetAll", "size": 16, "callees": [], "strings": [], "exclusion": null },
                { "address": 6442518120, "name": "MissionArea$$.ctor", "size": 32, "callees": [], "strings": [], "exclusion": null }
              ]
            }
            """, TestContext.Current.CancellationToken);

        static string MissionAreaSource(string typeAttr, string propAttr, string dictAttr = "") => $$"""
            using System.Collections.Generic;
            using UnityEngine;

            namespace Game.Master
            {

                {{typeAttr}}
                public class MissionArea : ScriptableObject
                {
                    [SerializeField] private MissionRecord[] records;
                    {{dictAttr}} private Dictionary<int, MissionRecord> dict = new();
                    {{propAttr}} public StageType StageType { get; private set; }
                    public void Initialize()
                    {
                        for (var i = 0; i < records.Length; i++)
                        {
                            var r = records[i];
                            r.StageType = StageType;
                            r.Id = (int)StageType * 10000 + i;
                            dict[r.Id] = r;
                        }
                    }
                    public MissionRecord Get(int id) => dict.TryGetValue(id, out var v) ? v : null;
                    public Dictionary<int, MissionRecord> GetAll() => dict;
                }
            }
            """;

        // Missing [CreateAssetMenu] and [field: SerializeField] must both be reported
        await File.WriteAllTextAsync(candidatePath, MissionAreaSource("", ""), TestContext.Current.CancellationToken);

        var missing = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.NotEqual(0, missing.ExitCode);
        using (var doc = JsonDocument.Parse(missing.StandardOutput))
        {
            var mismatches = doc.RootElement.GetProperty("contractMismatches").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Contains(mismatches, m => m.Contains("CreateAssetMenu", StringComparison.Ordinal));
            Assert.Contains(mismatches, m => m.Contains("[field: SerializeField]", StringComparison.Ordinal));
        }

        // Spurious [SerializeField] on a non-serialized private field must be reported
        await File.WriteAllTextAsync(
            candidatePath,
            MissionAreaSource(
                "[CreateAssetMenu(fileName = \"MissionArea\", menuName = \"ScriptableObjects/MissionArea\")]",
                "[field: SerializeField]",
                "[SerializeField]"),
            TestContext.Current.CancellationToken);

        var spurious = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.NotEqual(0, spurious.ExitCode);
        using (var doc = JsonDocument.Parse(spurious.StandardOutput))
        {
            var mismatches = doc.RootElement.GetProperty("contractMismatches").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Contains(mismatches, m => m.Contains("dict", StringComparison.Ordinal) && m.Contains("[SerializeField]", StringComparison.Ordinal));
        }

        // Restoring exact attributes passes contract check
        await File.WriteAllTextAsync(
            candidatePath,
            MissionAreaSource(
                "[CreateAssetMenu(fileName = \"MissionArea\", menuName = \"ScriptableObjects/MissionArea\")]",
                "[field: SerializeField]"),
            TestContext.Current.CancellationToken);

        var ok = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.True(ok.ExitCode == 0, $"STDOUT:\n{ok.StandardOutput}\nSTDERR:\n{ok.StandardError}");
        using (var doc = JsonDocument.Parse(ok.StandardOutput))
        {
            Assert.Empty(doc.RootElement.GetProperty("contractMismatches").EnumerateArray());
        }
    }

    [Fact]
    public async Task SemanticPitfallsArtifactsAndNativeParityAreEnforced()
    {
        var fullType = "Game.World.TalkPoint";
        var candidatePath = Path.Combine(_temp, "TalkPointPitfalls.cs");
        var factsPath = Path.Combine(_temp, "talkpoint-pitfalls-facts.json");

        // ArtifactScanner / SemanticPitfallScanner catch SpuriousVector3ZeroZ, RectMinMutation, UnusedForwardingParameter,
        // DisabledPreprocessorBlock, NoteDecompilerIssue, ConstantFalseBranch, UnreachableStatement, and DecompilationFailed;
        // NativeFactsVerifier catches missing try/catch when native catchCount > 0 AND packed field write on another type.
        await File.WriteAllTextAsync(candidatePath, """
            using System;
            using Game.Save;
            using UnityEngine;

            namespace Game.World
            {

                public class TalkPoint : MonoBehaviour
                {
                    public Transform Talk1Point;
                    public Transform Talk2Point;

                    public TalkPoint()
                    {
                #if false
                        Cpp2ILHelpers_Disabled.NoteDecompilerIssue_Disabled("failed to decompile");
                #endif
                #if FALSE
                        // disabled branch
                #endif
                        Vector3 pos = Talk1Point.position;
                        pos.z = 0f;

                        Rect r = new Rect(0f, 0f, 10f, 10f);
                        r.xMin /= 2f;
                        r.width /= 2f;

                        SaveSettings s = new SaveSettings();
                        s.encryptionType = EncryptionType.None;

                        if (false)
                        {
                            _ = Talk1Point;
                        }
                        while (!true)
                        {
                            _ = Talk2Point;
                        }
                        return;
                        _ = Talk1Point;
                        throw new Exception("Decompilation failed: Stack state not settling!");
                    }

                    private void Helper(string a, uint speed) => Helper(a);
                    private void Helper(string a, uint speed = 0u, int extra = 0) { }
                }
            }
            """, TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(factsPath, $$"""
            {
              "schemaVersion": 2,
              "fullType": "{{fullType}}",
              "methods": [
                {
                  "address": {{SyntheticReconstructFixture.TalkPointCtorVa}},
                  "name": "Game.World.TalkPoint$$.ctor",
                  "size": 64,
                  "callees": [],
                  "strings": [],
                  "exclusion": null,
                  "catchCount": 1,
                  "fieldAccesses": [
                    {
                      "ownerType": "Game_Save_SaveSettings_o",
                      "isArg0": false,
                      "isStatic": false,
                      "offset": 32,
                      "size": 8,
                      "kind": "write",
                      "raw": true,
                      "tainted": false,
                      "isZeroWrite": true
                    }
                  ],
                  "floatConstants": []
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        var bad = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.NotEqual(0, bad.ExitCode);
        using var badDoc = JsonDocument.Parse(bad.StandardOutput);
        Assert.False(badDoc.RootElement.GetProperty("passed").GetBoolean());
        Assert.Empty(badDoc.RootElement.GetProperty("compileErrors").EnumerateArray());
        var artifactRules = badDoc.RootElement.GetProperty("artifacts")
            .EnumerateArray()
            .Select(e => e.GetProperty("rule").GetString()!)
            .ToList();
        var semMismatches = badDoc.RootElement.GetProperty("semanticMismatches")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .ToList();

        Assert.Contains("SpuriousVector3ZeroZ", artifactRules);
        Assert.Contains("RectMinMutation", artifactRules);
        Assert.Contains("UnusedForwardingParameter", artifactRules);
        Assert.Equal(2, artifactRules.Count(r => r == "DisabledPreprocessorBlock"));
        Assert.Contains("NoteDecompilerIssue", artifactRules);
        Assert.Equal(2, artifactRules.Count(r => r == "ConstantFalseBranch"));
        Assert.Contains("UnreachableStatement", artifactRules);
        Assert.Contains("DecompilationFailed", artifactRules);
        Assert.Contains(semMismatches, m => m.Contains("compressionType", StringComparison.Ordinal));
        Assert.Contains(semMismatches, m => m.Contains("try/catch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CheckAndStamp_AcceptsDelegateDeclaration()
    {
        var work = Path.Combine(_temp, "delegate");
        Directory.CreateDirectory(work);
        var candidatePath = Path.Combine(work, "AudioCallback.cs");
        var factsPath = Path.Combine(work, "native-facts.json");
        const string fullType = "Game.Audio.AudioCallback";
        const string source = """
            namespace Game.Audio
            {
                public delegate bool AudioCallback(int id);
            }
            """;

        await File.WriteAllTextAsync(candidatePath, source, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(factsPath, $$"""
            {
              "schemaVersion": 2,
              "fullType": "{{fullType}}",
              "methods": [
                {
                  "address": 6442518144,
                  "name": "Game.Audio.AudioCallback$$.ctor",
                  "size": 32,
                  "callees": [],
                  "strings": [],
                  "exclusion": null,
                  "fieldAccesses": [],
                  "floatConstants": []
                },
                {
                  "address": 6442518176,
                  "name": "Game.Audio.AudioCallback$$Invoke",
                  "size": 32,
                  "callees": [],
                  "strings": [],
                  "exclusion": null,
                  "fieldAccesses": [],
                  "floatConstants": []
                },
                {
                  "address": 6442518208,
                  "name": "Game.Audio.AudioCallback$$BeginInvoke",
                  "size": 32,
                  "callees": [],
                  "strings": [],
                  "exclusion": null,
                  "fieldAccesses": [],
                  "floatConstants": []
                },
                {
                  "address": 6442518240,
                  "name": "Game.Audio.AudioCallback$$EndInvoke",
                  "size": 32,
                  "callees": [],
                  "strings": [],
                  "exclusion": null,
                  "fieldAccesses": [],
                  "floatConstants": []
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        var result = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.True(result.ExitCode == 0, $"Exit {result.ExitCode}\nSTDOUT:\n{result.StandardOutput}\nSTDERR:\n{result.StandardError}");

        var baselineFile = Path.Combine(
            _fixture.RepoRoot,
            "extracted",
            "decompiled-cs",
            "output",
            "cs-code",
            "Assembly-CSharp",
            "Game",
            "Audio",
            "AudioCallback.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(baselineFile)!);
        await File.WriteAllTextAsync(baselineFile, source, TestContext.Current.CancellationToken);

        var exportDir = await RunExportAsync(work, "run-1", fullType, "01-Game.Audio.AudioCallback", source);
        var stamped = await File.ReadAllTextAsync(
            Path.Combine(exportDir, "overrides", "Assembly-CSharp", "Game", "Audio", "AudioCallback.cs"),
            TestContext.Current.CancellationToken);
        Assert.Contains("[Sfm.Reconstruction(Model = \"test-model\", Run = \"run-1\", Notes = 0)]", stamped);
        Assert.Contains("public delegate bool AudioCallback(int id);", stamped);
        var attrSource = await File.ReadAllTextAsync(
            Path.Combine(exportDir, "overrides", "Assembly-CSharp", "SfmReconstructionAttribute.cs"),
            TestContext.Current.CancellationToken);
        Assert.Contains("AttributeTargets.Delegate", attrSource);
    }

    [Fact]
    public async Task ConversionOperatorsUnbackedExternAndObservedExceptionThrowAreVerified()
    {
        var fullType = "Game.Utility.MaybeInt";
        var candidatePath = Path.Combine(_temp, "MaybeInt.cs");
        var factsPath = Path.Combine(_temp, "maybeint-facts.json");

        await File.WriteAllTextAsync(factsPath, $$"""
            {
              "schemaVersion": 2,
              "fullType": "{{fullType}}",
              "methods": [
                {
                  "address": {{SyntheticReconstructFixture.MaybeIntOpImplicitVa}},
                  "name": "Game.Utility.MaybeInt$$op_Implicit",
                  "size": 32,
                  "callees": [],
                  "strings": [],
                  "exclusion": null,
                  "fieldAccesses": [],
                  "floatConstants": []
                },
                {
                  "address": {{SyntheticReconstructFixture.MaybeIntUnsupportedVa}},
                  "name": "Game.Utility.MaybeInt$$Unsupported",
                  "size": 64,
                  "callees": ["System.NotImplementedException$$.ctor"],
                  "strings": [],
                  "exclusion": null,
                  "fieldAccesses": [],
                  "floatConstants": []
                },
                {
                  "address": {{SyntheticReconstructFixture.MaybeIntCtorVa}},
                  "name": "Game.Utility.MaybeInt$$.ctor",
                  "size": 24,
                  "callees": [],
                  "strings": [],
                  "exclusion": null,
                  "fieldAccesses": [],
                  "floatConstants": []
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        // 1. Valid implicit operator + genuine 64-byte native throw new NotImplementedException() must PASS.
        await File.WriteAllTextAsync(candidatePath, """
            using System;

            namespace Game.Utility
            {

                public struct MaybeInt
                {
                    public int Value;

                    public MaybeInt(int value)
                    {
                        Value = value;
                    }

                    public static implicit operator MaybeInt(int value) => new MaybeInt(value);

                    public int Unsupported()
                    {
                        throw new NotImplementedException();
                    }
                }
            }
            """, TestContext.Current.CancellationToken);

        var passRes = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.Equal(0, passRes.ExitCode);
        using (var doc = JsonDocument.Parse(passRes.StandardOutput))
        {
            Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        }

        // 2. Unbacked 'extern' without [DllImport] or [MethodImpl(InternalCall)] must FAIL.
        await File.WriteAllTextAsync(candidatePath, """
            using System;

            namespace Game.Utility
            {

                public struct MaybeInt
                {
                    public int Value;

                    public MaybeInt(int value)
                    {
                        Value = value;
                    }

                    public static implicit operator MaybeInt(int value) => new MaybeInt(value);

                    public extern int Unsupported();
                }
            }
            """, TestContext.Current.CancellationToken);

        var externRes = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.NotEqual(0, externRes.ExitCode);
        using var externDoc = JsonDocument.Parse(externRes.StandardOutput);
        Assert.False(externDoc.RootElement.GetProperty("passed").GetBoolean());
        var rules = externDoc.RootElement.GetProperty("artifacts")
            .EnumerateArray()
            .Select(e => e.GetProperty("rule").GetString()!)
            .ToList();
        Assert.Contains("UnbackedExternMethod", rules);
    }

    [Fact]
    public async Task NativeFactsVerifier_DistinguishesPublicAndInternalExternalGenericTypes()
    {
        var tempDir = Directory.CreateTempSubdirectory("sfm-reconstruct-ext-generic-");
        try
        {
            const string fullType = "Game.World.DoorController";
            var candidatePath = Path.Combine(tempDir.FullName, "DoorController.cs");
            var factsPath = Path.Combine(tempDir.FullName, "native-facts.json");

            await File.WriteAllTextAsync(candidatePath, """
                using UnityEngine;

                namespace Game.World
                {

                    public class DoorController : MonoBehaviour
                    {
                        public void Open()
                        {
                        }
                    }
                }
                """, TestContext.Current.CancellationToken);

            // 1. Missing call to a PUBLIC method on a PUBLIC external generic type MUST be flagged.
            await File.WriteAllTextAsync(factsPath, $$"""
                {
                  "schemaVersion": 2,
                  "fullType": "{{fullType}}",
                  "methods": [
                    {
                      "address": {{SyntheticReconstructFixture.DoorOpenVa}},
                      "name": "Game.World.DoorController$$Open",
                      "size": 64,
                      "callees": [
                        "UnityEngine.ExternalBox<object>$$Upsert"
                      ],
                      "strings": [],
                      "exclusion": null,
                      "fieldAccesses": [],
                      "floatConstants": []
                    }
                  ]
                }
                """, TestContext.Current.CancellationToken);

            var missingPublicRes = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
            Assert.NotEqual(0, missingPublicRes.ExitCode);
            using (var doc = JsonDocument.Parse(missingPublicRes.StandardOutput))
            {
                Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
                var mismatches = doc.RootElement.GetProperty("semanticMismatches")
                    .EnumerateArray()
                    .Select(e => e.GetString()!)
                    .ToList();
                Assert.Contains(mismatches, m => m.Contains("UnityEngine.ExternalBox.Upsert", StringComparison.Ordinal));
            }

            // 2. Calls to an INTERNAL external generic type or INTERNAL method on a public external generic type
            // cannot be written in valid C# and must be ignored as inlined helpers.
            await File.WriteAllTextAsync(factsPath, $$"""
                {
                  "schemaVersion": 2,
                  "fullType": "{{fullType}}",
                  "methods": [
                    {
                      "address": {{SyntheticReconstructFixture.DoorOpenVa}},
                      "name": "Game.World.DoorController$$Open",
                      "size": 64,
                      "callees": [
                        "UnityEngine.InternalArray<object>$$Append",
                        "UnityEngine.ExternalBox<object>$$InternalHelper"
                      ],
                      "strings": [],
                      "exclusion": null,
                      "fieldAccesses": [],
                      "floatConstants": []
                    }
                  ]
                }
                """, TestContext.Current.CancellationToken);

            var inlinedRes = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
            Assert.Equal(0, inlinedRes.ExitCode);
            using (var doc = JsonDocument.Parse(inlinedRes.StandardOutput))
            {
                Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
            }
        }
        finally
        {
            if (tempDir.Exists)
                tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Check_AllowsUnsafeWhenNativeFactsCallUnsafeUtility()
    {
        var tempDir = Directory.CreateTempSubdirectory("sfm-native-unsafe-");
        try
        {
            var candidatePath = Path.Combine(tempDir.FullName, "DoorController.cs");
            var unsafeFactsPath = Path.Combine(tempDir.FullName, "facts-unsafe.json");
            var plainFactsPath = Path.Combine(tempDir.FullName, "facts-plain.json");
            const string fullType = "Game.World.DoorController";

            await File.WriteAllTextAsync(candidatePath, """
                using Unity.Collections.LowLevel.Unsafe;

                namespace Game.World
                {
                    public class DoorController : UnityEngine.MonoBehaviour
                    {
                        public unsafe void Open()
                        {
                            int src = 1;
                            int dst = 0;
                            UnsafeUtility.MemCpy(&dst, &src, sizeof(int));
                        }
                    }
                }
                """, TestContext.Current.CancellationToken);

            await File.WriteAllTextAsync(unsafeFactsPath, $$"""
                {
                  "schemaVersion": 2,
                  "fullType": "{{fullType}}",
                  "methods": [
                    {
                      "address": {{SyntheticReconstructFixture.DoorOpenVa}},
                      "name": "Game.World.DoorController$$Open",
                      "size": 64,
                      "callees": ["Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$MemCpy"],
                      "strings": [],
                      "exclusion": null,
                      "fieldAccesses": [],
                      "floatConstants": []
                    }
                  ]
                }
                """, TestContext.Current.CancellationToken);

            await File.WriteAllTextAsync(plainFactsPath, $$"""
                {
                  "schemaVersion": 2,
                  "fullType": "{{fullType}}",
                  "methods": [
                    {
                      "address": {{SyntheticReconstructFixture.DoorOpenVa}},
                      "name": "Game.World.DoorController$$Open",
                      "size": 64,
                      "callees": [],
                      "strings": [],
                      "exclusion": null,
                      "fieldAccesses": [],
                      "floatConstants": []
                    }
                  ]
                }
                """, TestContext.Current.CancellationToken);

            // Without UnsafeUtility in native facts (and with safe dummy DLL), /unsafe stays disabled (CS0227).
            var rejected = await RunCheckAsync(candidatePath, fullType, plainFactsPath, null, _fixture.RepoRoot);
            Assert.NotEqual(0, rejected.ExitCode);
            using (var rejectedDoc = JsonDocument.Parse(rejected.StandardOutput))
            {
                Assert.False(rejectedDoc.RootElement.GetProperty("passed").GetBoolean());
                var errors = rejectedDoc.RootElement.GetProperty("compileErrors")
                    .EnumerateArray()
                    .Select(e => e.GetString()!)
                    .ToList();
                Assert.Contains(errors, e => e.Contains("CS0227", StringComparison.Ordinal));
            }

            // With UnsafeUtility$$MemCpy in native facts, /unsafe is enabled and check passes.
            var accepted = await RunCheckAsync(candidatePath, fullType, unsafeFactsPath, null, _fixture.RepoRoot);
            Assert.Equal(0, accepted.ExitCode);
            using var acceptedDoc = JsonDocument.Parse(accepted.StandardOutput);
            Assert.True(acceptedDoc.RootElement.GetProperty("passed").GetBoolean());
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Check_SkipsForeignArg0FieldWriteForGenericReturnBuffer()
    {
        var tempDir = Directory.CreateTempSubdirectory("sfm-generic-retbuf-");
        try
        {
            var candidatePath = Path.Combine(tempDir.FullName, "OptBox.cs");
            var factsPath = Path.Combine(tempDir.FullName, "facts.json");
            const string fullType = "Game.Utility.OptBox<T>";

            await File.WriteAllTextAsync(candidatePath, """
                namespace Game.Utility
                {
                    public readonly struct OptBox<T>
                    {
                        public readonly bool HasValue;
                        public readonly T Value;

                        public OptBox(T value)
                        {
                            HasValue = true;
                            Value = value;
                        }

                        public T Or(T fallback) => HasValue ? Value : fallback;
                    }
                }
                """, TestContext.Current.CancellationToken);

            await File.WriteAllTextAsync(factsPath, $$"""
                {
                  "schemaVersion": 2,
                  "fullType": "{{fullType}}",
                  "methods": [
                    {
                      "address": {{SyntheticReconstructFixture.OptBoxOrVa}},
                      "name": "Game.Utility.OptBox<UnityEngine.Vector3>$$Or",
                      "size": 64,
                      "arg0Type": "UnityEngine_Vector3_o *",
                      "callees": [],
                      "strings": [],
                      "exclusion": null,
                      "fieldAccesses": [
                        {
                          "isArg0": true,
                          "offset": 0,
                          "kind": "write",
                          "ownerType": "UnityEngine_Vector3_o"
                        }
                      ],
                      "floatConstants": []
                    }
                  ]
                }
                """, TestContext.Current.CancellationToken);

            var res = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
            Assert.Equal(0, res.ExitCode);
            using var doc = JsonDocument.Parse(res.StandardOutput);
            Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void CandidateCompiler_UsesRealBclAndNetModuleWithoutShadowing()
    {
        var tempDir = Directory.CreateTempSubdirectory("sfm-cand-netmod-");
        try
        {
            var refDir = Path.Combine(tempDir.FullName, "refs");
            var cacheDir = Path.Combine(tempDir.FullName, "cache");
            Directory.CreateDirectory(refDir);
            Directory.CreateDirectory(cacheDir);

            // Create a stripped mscorlib.dll (no MethodImplAttribute, no LINQ, no TaskAwaiter) to prove
            // CandidateCompiler resolves BCL types from real .NET reference assemblies instead of shimming mscorlib.
            var strippedMscorlib = new AssemblyDefinition("mscorlib", new Version(4, 0, 0, 0));
            var strippedMscorlibMod = new ModuleDefinition("mscorlib.dll");
            strippedMscorlib.Modules.Add(strippedMscorlibMod);
            strippedMscorlibMod.TopLevelTypes.Add(new TypeDefinition("System", "Object", TypeAttributes.Public | TypeAttributes.Class));
            strippedMscorlibMod.Write(Path.Combine(refDir, "mscorlib.dll"));

            // Compile a real Assembly-CSharp.dll containing Target, SubTarget : Target, and internal Other referencing Target.
            var bclRefs = RoslynReferenceLoader.ResolveBclReferenceAssemblies()
                .Select(p => MetadataReference.CreateFromFile(p))
                .ToList();
            var baselineComp = CSharpCompilation.Create(
                "Assembly-CSharp",
                [CSharpSyntaxTree.ParseText("""
                    namespace Demo
                    {
                        public class Target
                        {
                            private int _secret = 7;
                            public int ReadSecret(Target other) => other._secret;
                        }

                        public class SubTarget : Target { }

                        internal static class Other
                        {
                            public static Target Instance = new Target();
                            public static SubTarget Sub = new SubTarget();
                            internal static Target Echo(Target t) => t;
                        }
                    }
                    """, cancellationToken: TestContext.Current.CancellationToken)],
                bclRefs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var emitRes = baselineComp.Emit(
                Path.Combine(refDir, "Assembly-CSharp.dll"),
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(emitRes.Success, string.Join("\n", emitRes.Diagnostics));

            var compiler = new CandidateCompiler(NullLogger<CandidateCompiler>.Instance);

            var validCandidate = """
                using System.Linq;
                using System.Runtime.CompilerServices;
                using System.Threading.Tasks;

                namespace Demo
                {
                    public class Target
                    {
                        private int _secret = 7;

                        [MethodImpl(MethodImplOptions.AggressiveInlining)]
                        public async Task<int> RunAsync()
                        {
                            await Task.Yield();
                            Target t = Other.Echo(Other.Instance);
                            Target sub = Other.Sub;
                            int sum = new[] { t._secret, sub._secret }.Sum();
                            return sum;
                        }
                    }
                }
                """;

            var (_, _, okErrors) = compiler.Compile(refDir, cacheDir, validCandidate, "Demo.Target");
            Assert.Empty(okErrors);

            // Real type mismatch involving Target must NOT be suppressed.
            var badCandidate = """
                namespace Demo
                {
                    public class Target
                    {
                        public int Broken()
                        {
                            int x = Other.Instance;
                            return x;
                        }
                    }
                }
                """;

            var (_, _, badErrors) = compiler.Compile(refDir, cacheDir, badCandidate, "Demo.Target");
            Assert.Contains(badErrors, e => e.Contains("CS0029", StringComparison.Ordinal));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private async Task<string> RunExportAsync(
        string workDir,
        string batchId,
        string fullType,
        string taskDirName,
        string source)
    {
        var runsDir = Path.Combine(workDir, "runs");
        var runDir = Path.Combine(runsDir, batchId);
        var taskDir = Path.Combine(runDir, taskDirName);
        var exportOutDir = Path.Combine(workDir, "exported");
        Directory.CreateDirectory(taskDir);

        await File.WriteAllTextAsync(Path.Combine(taskDir, "Candidate.cs"), source, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(runDir, "summary.json"), $$"""
            {
              "batchId": "{{batchId}}",
              "assembly": "Assembly-CSharp",
              "finishedAt": "2026-12-10T00:00:00Z",
              "model": "test-model",
              "tasks": [
                {
                  "index": 0,
                  "fullType": "{{fullType}}",
                  "directory": "{{taskDirName}}",
                  "status": "passed",
                  "notes": []
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        var exportResult = await Cli.Wrap("dotnet")
            .WithArguments([
                typeof(Program).Assembly.Location,
                "reconstruct",
                "export",
                "--runs",
                runsDir,
                "--output",
                exportOutDir,
                "--repo-root",
                _fixture.RepoRoot,
            ])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

        Assert.True(exportResult.ExitCode == 0,
            $"Export ExitCode={exportResult.ExitCode}\nSTDOUT:\n{exportResult.StandardOutput}\nSTDERR:\n{exportResult.StandardError}");
        return exportOutDir;
    }

    private static Task<BufferedCommandResult> RunCheckAsync(
        string candidatePath,
        string fullType,
        string factsPath,
        string? extraFactsPath,
        string repoRoot,
        string? assembly = null)
    {
        var args = new List<string>
        {
            typeof(Program).Assembly.Location,
            "reconstruct",
            "check",
            "--file",
            candidatePath,
            "--type",
            fullType,
            "--native-facts",
            factsPath,
            "--repo-root",
            repoRoot,
        };
        if (extraFactsPath is not null)
        {
            args.Add("--extra-facts");
            args.Add(extraFactsPath);
        }

        if (assembly is not null)
        {
            args.Add("--assembly");
            args.Add(assembly);
        }

        return Cli.Wrap("dotnet")
            .WithArguments(args)
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Il2CppIndexBuilderReadsDummyDllMetadataDirectlyWithoutDumpCs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sfm-il2cpp-dummy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var dummyDir = Path.Combine(tempDir, "DummyDll");
            Directory.CreateDirectory(dummyDir);

            var coreRefs = new[]
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll")),
            };

            static void EmitDll(string path, string asmName, string src, IEnumerable<MetadataReference> refs)
            {
                var tree = CSharpSyntaxTree.ParseText(src);
                var comp = CSharpCompilation.Create(
                    asmName, [tree], refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
                var res = comp.Emit(path);
                Assert.True(res.Success, string.Join("\n", res.Diagnostics));
            }

            var dummyAttrDll = Path.Combine(dummyDir, "Il2CppDummyDll.dll");
            EmitDll(dummyAttrDll, "Il2CppDummyDll", """
                using System;
                namespace Il2CppDummyDll
                {
                    [AttributeUsage(AttributeTargets.All)]
                    public class AddressAttribute : Attribute
                    {
                        public string RVA;
                        public string Offset;
                        public string VA;
                        public string Slot;
                    }
                    [AttributeUsage(AttributeTargets.Field)]
                    public class FieldOffsetAttribute : Attribute
                    {
                        public string Offset;
                    }
                }
                """, coreRefs);

            var asmDll = Path.Combine(dummyDir, "Assembly-CSharp.dll");
            EmitDll(asmDll, "Assembly-CSharp", """
                using Il2CppDummyDll;
                namespace Game.Core
                {
                    public enum Mode : byte
                    {
                        Idle = 0,
                        Active = 5
                    }

                    public class Controller
                    {
                        public enum InnerState : short
                        {
                            Off = -1,
                            On = 1
                        }

                        [FieldOffset(Offset = "0x18")]
                        private int _health;

                        [Address(RVA = "0x1000", Offset = "0x400", VA = "0x180001000", Slot = "4")]
                        public void Tick(float dt) { }
                    }
                }
                """, coreRefs.Append(MetadataReference.CreateFromFile(dummyAttrDll)));

            File.WriteAllText(Path.Combine(tempDir, "script.json"), """
                {
                  "ScriptMethod": [{ "Address": 4096, "Name": "Game.Core.Controller$$Tick", "Signature": "void Tick(float)", "TypeSignature": "vii" }],
                  "ScriptString": [{ "Address": 8192, "Value": "hello" }],
                  "ScriptMetadata": [],
                  "ScriptMetadataMethod": [],
                  "Addresses": [4096, 4160]
                }
                """);

            var outputDb = Path.Combine(tempDir, "il2cpp.sqlite");
            var buildResult = await Cli.Wrap("dotnet")
                .WithArguments([
                    typeof(Program).Assembly.Location,
                    "reconstruct",
                    "il2cpp-index",
                    "--input-dir",
                    tempDir,
                    "--output",
                    outputDb,
                ])
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

            Assert.True(buildResult.ExitCode == 0, $"STDOUT:\n{buildResult.StandardOutput}\nSTDERR:\n{buildResult.StandardError}");

            using var idx = new Il2CppIndex(outputDb);
            var controller = idx.FindRequiredAssemblyType("Game.Core.Controller");
            var nested = idx.GetNestedTypes(controller.Id);
            Assert.Contains(nested, n => n.QualifiedName == "Game.Core.Controller.InnerState");

            var fields = idx.GetFields(controller.Id);
            var health = Assert.Single(fields, f => f.Name == "_health");
            Assert.Equal(0x18, health.Offset);
            Assert.True(health.IsPrivate);
            Assert.Equal("int", health.TypeName);

            var tick = Assert.Single(idx.GetMethodsByName(controller.Id, "Tick"));
            Assert.Equal(0x1000L, tick.Rva);
            Assert.Equal(0x180001000L, tick.Va);
            Assert.Equal(1, tick.ParamCount);
            Assert.False(tick.IsPrivate);

            using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = outputDb, Mode = SqliteOpenMode.ReadOnly }.ToString());
            con.Open();
            using var enumCmd = con.CreateCommand();
            enumCmd.CommandText = """
                SELECT t.namespace, t.name, t.enum_underlying_nbytes, f.name, f.const_value
                FROM types t JOIN fields f ON f.type_id = t.id
                WHERE t.kind = 'enum' AND f.is_const = 1
                ORDER BY t.name, f.name
                """;
            var enumRows = new List<(string Ns, string Name, int Bytes, string Member, long Val)>();
            using var r = enumCmd.ExecuteReader();
            while (r.Read())
                enumRows.Add((r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetInt64(4)));

            Assert.Contains(("Game.Core", "Mode", 1, "Active", 5L), enumRows);
            Assert.Contains(("Game.Core", "Controller.InnerState", 2, "Off", -1L), enumRows);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ReconstructCheckRejectsCSharpNewerThanTargetLangVersion()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sfm-langver-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // File-scoped namespace (C# 10) must be rejected under default C# 9.0 (game.langVersion).
            var candidatePath = Path.Combine(tempDir, "TalkPoint.cs");
            File.WriteAllText(candidatePath, """
                using UnityEngine;
                namespace Game.World;

                public class TalkPoint : MonoBehaviour
                {
                    public Transform Talk1Point;
                    public Transform Talk2Point;
                }
                """);

            var factsPath = Path.Combine(tempDir, "facts.json");
            File.WriteAllText(factsPath, """
                {
                  "schemaVersion": 1,
                  "fullType": "Game.World.TalkPoint",
                  "methods": [
                    { "address": 6442516480, "name": "Game.World.TalkPoint$$.ctor", "size": 16, "callees": [], "strings": [] }
                  ]
                }
                """);

            var failRes = await RunCheckAsync(candidatePath, "Game.World.TalkPoint", factsPath, null, _fixture.RepoRoot);
            Assert.True(failRes.ExitCode == 1, $"ExitCode={failRes.ExitCode}\nSTDOUT:\n{failRes.StandardOutput}\nSTDERR:\n{failRes.StandardError}");
            using var failDoc = JsonDocument.Parse(failRes.StandardOutput);
            var compileErrors = failDoc.RootElement.GetProperty("compileErrors").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Contains(compileErrors, e => e.Contains("CS8400", StringComparison.Ordinal) || e.Contains("CS8773", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DecompileCommandEmitsTargetLanguageVersionAndCleanCsproj()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sfm-decompile-{Guid.NewGuid():N}");
        var inDir = Path.Combine(tempDir, "in");
        var outDir = Path.Combine(tempDir, "out");
        Directory.CreateDirectory(inDir);
        try
        {
            var coreRefs = new[]
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll")),
            };

            var ct = TestContext.Current.CancellationToken;
            var dllPath = Path.Combine(inDir, "SampleGame.dll");
            var tree = CSharpSyntaxTree.ParseText("""
                namespace Sample.Logic
                {
                    public class Counter
                    {
                        public int Value { get; private set; }
                        public void Add(int delta) => Value += delta;
                    }
                }
                """, cancellationToken: ct);
            var comp = CSharpCompilation.Create(
                "SampleGame", [tree], coreRefs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var emitRes = comp.Emit(dllPath, cancellationToken: ct);
            Assert.True(emitRes.Success, string.Join("\n", emitRes.Diagnostics));

            var res = await Cli.Wrap("dotnet")
                .WithArguments([
                    typeof(Program).Assembly.Location,
                    "reconstruct",
                    "decompile",
                    "--input-dir",
                    inDir,
                    "--output-dir",
                    outDir,
                    "--reference-dir",
                    inDir,
                    "--lang-version",
                    "8.0",
                    "--target-framework",
                    "net472",
                ])
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(ct);

            Assert.True(res.ExitCode == 0, $"STDOUT:\n{res.StandardOutput}\nSTDERR:\n{res.StandardError}");

            var csprojPath = Path.Combine(outDir, "SampleGame", "SampleGame.csproj");
            Assert.True(File.Exists(csprojPath));
            var csprojText = File.ReadAllText(csprojPath);
            Assert.Contains("<OutputType>Library</OutputType>", csprojText);
            Assert.Contains("<TargetFramework>net472</TargetFramework>", csprojText);
            Assert.Contains("<LangVersion>8.0</LangVersion>", csprojText);

            var counterCs = Path.Combine(outDir, "SampleGame", "Sample", "Logic", "Counter.cs");
            Assert.True(File.Exists(counterCs));
            var parsed = CSharpSyntaxTree.ParseText(File.ReadAllText(counterCs), new CSharpParseOptions(LanguageVersion.CSharp8), cancellationToken: ct);
            Assert.DoesNotContain(parsed.GetDiagnostics(ct), d => d.Severity == DiagnosticSeverity.Error);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void AwaitExpressionRecordsGetAwaiterIsCompletedGetResultAndCompletionMethods()
    {
        var ct = TestContext.Current.CancellationToken;
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        MetadataReference[] coreRefs =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Threading.Tasks.dll")),
        ];

        var extTree = CSharpSyntaxTree.ParseText("""
            using System;
            using System.Runtime.CompilerServices;
            namespace Fake.Async
            {
                public sealed class FakeRequest { }
                public struct FakeAwaiter : ICriticalNotifyCompletion
                {
                    public bool IsCompleted => true;
                    public int GetResult() => 42;
                    public void OnCompleted(Action continuation) { }
                    public void UnsafeOnCompleted(Action continuation) { }
                }
                public static class FakeRequestExtensions
                {
                    public static FakeAwaiter GetAwaiter(this FakeRequest req) => default;
                }
            }
            """, cancellationToken: ct);
        using var extStream = new MemoryStream();
        var extEmit = CSharpCompilation.Create(
                "FakeAsync", [extTree], coreRefs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .Emit(extStream, cancellationToken: ct);
        Assert.True(extEmit.Success, string.Join("\n", extEmit.Diagnostics));

        var candidateTree = CSharpSyntaxTree.ParseText("""
            using System.Threading.Tasks;
            using Fake.Async;
            namespace Sample
            {
                public class Loader
                {
                    public async Task<int> FetchAsync(FakeRequest req) => await req;
                }
            }
            """, cancellationToken: ct);
        var compilation = CSharpCompilation.Create(
            "Candidate",
            [candidateTree],
            [.. coreRefs, MetadataReference.CreateFromImage(extStream.ToArray())],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.DoesNotContain(compilation.GetDiagnostics(ct), d => d.Severity == DiagnosticSeverity.Error);

        var model = compilation.GetSemanticModel(candidateTree);
        var root = candidateTree.GetRoot(ct);

        var callees = new HashSet<string>(StringComparer.Ordinal);
        var strings = new HashSet<string>(StringComparer.Ordinal);
        var externalMethods = new HashSet<(string FullType, string MethodName, int ParamCount)>();
        CandidateCalleeCollector.Collect(root, model, "Sample.Loader", callees, strings, walkAllOverridesAndInterfaces: false, externalMethods);

        Assert.Contains("Fake.Async.FakeRequestExtensions.GetAwaiter", callees);
        Assert.Contains("Fake.Async.FakeAwaiter.get_IsCompleted", callees);
        Assert.Contains("Fake.Async.FakeAwaiter.GetResult", callees);
        Assert.Contains("Fake.Async.FakeAwaiter.UnsafeOnCompleted", callees);
        Assert.Contains("Fake.Async.FakeAwaiter.OnCompleted", callees);
        Assert.Contains(("Fake.Async.FakeRequestExtensions", "GetAwaiter", 1), externalMethods);
        Assert.Contains(("Fake.Async.FakeAwaiter", "get_IsCompleted", 0), externalMethods);
        Assert.Contains(("Fake.Async.FakeAwaiter", "GetResult", 0), externalMethods);
        Assert.Contains(("Fake.Async.FakeAwaiter", "UnsafeOnCompleted", 1), externalMethods);

        var factsBag = new CSharpFactsBag();
        var bagExternals = new HashSet<(string FullType, string MethodName, int ParamCount)>();
        CSharpFactExtractor.CollectFromNode(root, model, compilation, factsBag, bagExternals);
        Assert.Contains(("Fake.Async.FakeRequestExtensions", "GetAwaiter", 1), factsBag.CalledExternalMethods);
        Assert.Contains(("Fake.Async.FakeAwaiter", "get_IsCompleted", 0), factsBag.CalledExternalMethods);
        Assert.Contains(("Fake.Async.FakeAwaiter", "GetResult", 0), factsBag.CalledExternalMethods);
        Assert.Contains(("Fake.Async.FakeAwaiter", "UnsafeOnCompleted", 1), factsBag.CalledExternalMethods);
    }

    [Fact]
    public void StamperReplacesUnqualifiedReconstructionAttributeWhenUsingSfmPresent()
    {
        const string source = """
            using Sfm;

            namespace Sample
            {
                [Reconstruction(Model = "old-model", Run = "old-run", Notes = 1)]
                public class Player
                {
                    public void Tick() { }
                }
            }
            """;

        var stamped = ReconstructionAttributeStamper.StampAttribute(source, "Sample.Player", "new-model", "new-run", 0);
        Assert.Contains("[Sfm.Reconstruction(Model = \"new-model\", Run = \"new-run\", Notes = 0)]", stamped);
        Assert.DoesNotContain("old-model", stamped);
        Assert.DoesNotContain("old-run", stamped);
    }

    [Fact]
    public void TriageSkipsStaleCpp2IlRecoveryFlagsForStampedReconstructedTypes()
    {
        var ct = TestContext.Current.CancellationToken;
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        MetadataReference[] coreRefs =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
        ];

        var projectDir = Path.Combine(Path.GetTempPath(), $"sfm-triage-test-{Guid.NewGuid():N}");
        var attrPath = Path.Combine(projectDir, ReconstructionAttributeStamper.AttributeFileName);
        var cpp2ilPath = Path.Combine(projectDir, "Cpp2ILInjected", "Cpp2ILHelpers.cs");
        var reconstructedPath = Path.Combine(projectDir, "Sample", "Done.cs");
        var pendingPath = Path.Combine(projectDir, "Sample", "Todo.cs");

        var attrTree = CSharpSyntaxTree.ParseText(ReconstructionAttributeStamper.AttributeSource, path: attrPath, cancellationToken: ct);
        var cpp2ilTree = CSharpSyntaxTree.ParseText("""
            namespace Cpp2ILInjected
            {
                internal static class Cpp2ILHelpers
                {
                    public static void NoteDecompilerIssue(string message) { }
                }
            }
            """, path: cpp2ilPath, cancellationToken: ct);
        var doneTree = CSharpSyntaxTree.ParseText("""
            namespace Sample
            {
                [Sfm.Reconstruction(Model = "m", Run = "r", Notes = 0)]
                public class Done
                {
                    public bool TryGet(out int value) { value = 1; return true; }
                    public int Value() => TryGet(out int _) ? 1 : 0;
                }
            }
            """, path: reconstructedPath, cancellationToken: ct);
        var todoTree = CSharpSyntaxTree.ParseText("""
            namespace Sample
            {
                public class Todo
                {
                    public int Value() => 2;
                }
            }
            """, path: pendingPath, cancellationToken: ct);

        var compilation = CSharpCompilation.Create(
            "Sample",
            [attrTree, cpp2ilTree, doneTree, todoTree],
            coreRefs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var loaded = new LoadedProject(
            ProjectPath: Path.Combine(projectDir, "Sample.csproj"),
            ProjectDir: projectDir,
            ParseOptions: CSharpParseOptions.Default,
            Compilation: compilation,
            TreesByFullPath: new Dictionary<string, SyntaxTree>(StringComparer.Ordinal)
            {
                [attrPath] = attrTree,
                [cpp2ilPath] = cpp2ilTree,
                [reconstructedPath] = doneTree,
                [pendingPath] = todoTree,
            });

        var recovery = new Dictionary<string, Cpp2IlRecoveryTypeInfo>(StringComparer.Ordinal)
        {
            ["Sample.Done"] = new(FlaggedMethods: 3, DecompilerExceptions: 0, StackImbalances: 0, NativeEhHandlers: 2, Issues: new() { ["NativeExceptionHandler"] = 2 }),
            ["Sample.Todo"] = new(FlaggedMethods: 2, DecompilerExceptions: 0, StackImbalances: 0, NativeEhHandlers: 1, Issues: new() { ["NativeExceptionHandler"] = 1 }),
        };

        var analyzer = new ReconstructionTriageAnalyzer(new ArtifactScanner());
        var report = analyzer.Analyze(new TriageAnalysisOptions(
            Assembly: "Sample",
            Backend: "il2cpp",
            LoadedProject: loaded,
            RecoveryByMetadataType: recovery,
            IncludeClean: true));

        Assert.Equal(1, report.Summary.ReconstructedTypes);
        Assert.Equal(1, report.Summary.Tier1Critical);
        Assert.Equal(1, report.Summary.Tier3Clean);
        Assert.Equal(["Sample.Todo"], report.RecommendedTypes.Tier1);

        var doneEntry = Assert.Single(report.Types, t => t.FullType == "Sample.Done");
        Assert.True(doneEntry.Reconstructed);
        Assert.Equal(3, doneEntry.Tier);
        Assert.Null(doneEntry.RecoveryReport);
    }

    [Fact]
    public void DeadNullThrowOnlyFlagsParameterlessNullReferenceException()
    {
        var ct = TestContext.Current.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText("""
            using System;
            namespace Sample
            {
                public class ThrowChecks
                {
                    public void ExplicitMessage(object x)
                    {
                        if (x == null)
                            throw new NullReferenceException("Vertices cannot be null.");
                    }

                    public void Cpp2IlArtifact()
                    {
                        throw new NullReferenceException();
                    }
                }
            }
            """, cancellationToken: ct);

        var scanner = new ArtifactScanner();
        var counts = scanner.ScanTriagePatterns(tree);
        Assert.Equal(1, counts["DeadNullThrow"]);
    }

    [Fact]
    public async Task ComdatFoldedRootSystemAndUserOperatorAliasesAreRecognized()
    {
        var fullType = "Game.World.TalkPoint";
        var candidatePath = Path.Combine(_temp, "Candidate.cs");
        var factsPath = Path.Combine(_temp, "native-facts.json");

        await File.WriteAllTextAsync(candidatePath, """
            using System;
            using Game.Utility;
            using UnityEngine;

            namespace Game.World
            {
                public class TalkPoint : MonoBehaviour
                {
                    public Transform Talk1Point;
                    public Transform Talk2Point;

                    public TalkPoint()
                    {
                        IntPtr ptr = IntPtr.Zero;
                        _ = (long)ptr;
                        MaybeInt boxed = 42;
                        _ = boxed;
                    }
                }
            }
            """, TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(factsPath, $$"""
            {
              "schemaVersion": 1,
              "fullType": "{{fullType}}",
              "methods": [
                {
                  "address": {{SyntheticReconstructFixture.TalkPointCtorVa}},
                  "name": "Game.World.TalkPoint$$.ctor",
                  "size": 64,
                  "callees": [
                    "UnityEngine.ParticleSystem$$get_trails",
                    "UnityEngine.ParticleSystem$$get_foldedImplicit"
                  ],
                  "strings": [],
                  "exclusion": null
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        var run = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.Equal(0, run.ExitCode);
        using var doc = JsonDocument.Parse(run.StandardOutput);
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.Empty(doc.RootElement.GetProperty("semanticMismatches").EnumerateArray());
    }

    [Fact]
    public async Task ComdatFoldedScriptMethodGenericAliasesAreRecognized()
    {
        var fullType = "Game.World.TalkPoint";
        var candidatePath = Path.Combine(_temp, "Candidate.cs");
        var factsPath = Path.Combine(_temp, "native-facts.json");

        await File.WriteAllTextAsync(candidatePath, """
            using UnityEngine;

            namespace Game.World
            {
                public class TalkPoint : MonoBehaviour
                {
                    public Transform Talk1Point;
                    public Transform Talk2Point;

                    public TalkPoint()
                    {
                        _ = Demo.Plugin.Shims.FindObjectOfType<TalkPoint>();
                    }
                }
            }
            """, TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(factsPath, $$"""
            {
              "schemaVersion": 1,
              "fullType": "{{fullType}}",
              "methods": [
                {
                  "address": {{SyntheticReconstructFixture.TalkPointCtorVa}},
                  "name": "Game.World.TalkPoint$$.ctor",
                  "size": 64,
                  "callees": [
                    "UnityEngine.ParticleSystem$$get_foldedGenericAlias"
                  ],
                  "strings": [],
                  "exclusion": null
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        var run = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.Equal(0, run.ExitCode);
        using var doc = JsonDocument.Parse(run.StandardOutput);
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.Empty(doc.RootElement.GetProperty("semanticMismatches").EnumerateArray());
    }

    [Fact]
    public async Task UsingStatementAndDeclarationCollectConcreteDisposeCallee()
    {
        var fullType = "Game.World.TalkPoint";
        var candidatePath = Path.Combine(_temp, "Candidate.cs");
        var factsPath = Path.Combine(_temp, "native-facts.json");

        await File.WriteAllTextAsync(candidatePath, """
            using System;
            using UnityEngine;

            namespace Game.World
            {
                public class TalkPoint : MonoBehaviour
                {
                    public Transform Talk1Point;
                    public Transform Talk2Point;

                    private struct LocalHandle : IDisposable
                    {
                        public void Dispose() { }
                    }

                    public TalkPoint()
                    {
                        using (var first = new LocalHandle())
                        {
                            _ = first;
                        }

                        using var second = new LocalHandle();
                        _ = second;
                    }
                }
            }
            """, TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(factsPath, $$"""
            {
              "schemaVersion": 1,
              "fullType": "{{fullType}}",
              "methods": [
                {
                  "address": {{SyntheticReconstructFixture.TalkPointCtorVa}},
                  "name": "Game.World.TalkPoint$$.ctor",
                  "size": 64,
                  "callees": [
                    "Game.World.TalkPoint.LocalHandle$$Dispose"
                  ],
                  "strings": [],
                  "exclusion": null
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        var run = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.Equal(0, run.ExitCode);
        using var doc = JsonDocument.Parse(run.StandardOutput);
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.Empty(doc.RootElement.GetProperty("semanticMismatches").EnumerateArray());
    }
}
