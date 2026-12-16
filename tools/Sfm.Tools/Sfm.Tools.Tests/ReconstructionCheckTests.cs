using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.Sqlite;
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
    public const long SplineLengthVa = 0x180010300L;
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
        var decompiledDir = Path.Combine(RepoRoot, "extracted", "decompiled-cs", "output", "cpp2il", "Assembly-CSharp", "Game", "Save");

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
        var dumpPath = Path.Combine(il2cppDir, "dump.cs");
        File.WriteAllText(dumpPath, """
            // Synthetic dump.cs
            public class MissionArea : ScriptableObject
            {
            	// Fields
            	[SerializeField]
            	private StageType <StageType>k__BackingField; // 0x28
            }
            """);

        var dbPath = Path.Combine(il2cppDir, "il2cpp.sqlite");
        using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
        con.Open();

        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE types (
                id INTEGER PRIMARY KEY,
                typedef_index INTEGER UNIQUE NOT NULL,
                image TEXT NOT NULL,
                namespace TEXT NOT NULL,
                kind TEXT NOT NULL,
                name TEXT NOT NULL,
                declaration TEXT NOT NULL,
                dump_line INTEGER NOT NULL
            );
            CREATE TABLE fields (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                type_id INTEGER NOT NULL,
                name TEXT NOT NULL,
                type_name TEXT NOT NULL,
                offset INTEGER,
                offset_hex TEXT,
                is_static INTEGER NOT NULL,
                is_const INTEGER NOT NULL,
                declaration TEXT NOT NULL,
                dump_line INTEGER NOT NULL
            );
            CREATE TABLE dump_methods (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                type_id INTEGER NOT NULL,
                rva INTEGER,
                rva_hex TEXT,
                file_offset INTEGER,
                va INTEGER,
                va_hex TEXT,
                slot INTEGER,
                declaration TEXT NOT NULL,
                dump_line INTEGER NOT NULL
            );
            CREATE TABLE script_methods (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                rva INTEGER NOT NULL,
                rva_hex TEXT NOT NULL,
                va INTEGER NOT NULL,
                va_hex TEXT NOT NULL,
                name TEXT NOT NULL,
                signature TEXT NOT NULL,
                type_signature TEXT NOT NULL
            );
            CREATE TABLE function_ranges (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                start_rva INTEGER NOT NULL,
                end_rva INTEGER NOT NULL,
                start_va INTEGER NOT NULL,
                end_va INTEGER NOT NULL,
                name TEXT
            );

            INSERT INTO meta VALUES ('image_base', '6442450944'), ('image_base_hex', '0x180000000');

            INSERT INTO types VALUES
              (1, 100, 'Assembly-CSharp.dll', 'Game.World', 'class', 'TalkPoint', 'public class TalkPoint : MonoBehaviour', 1),
              (2, 101, 'Assembly-CSharp.dll', 'Game.World', 'class', 'DoorController', 'public class DoorController : MonoBehaviour', 1),
              (3, 102, 'Assembly-CSharp.dll', 'Game.Spline', 'class', 'CubicBezierCurve', 'public class CubicBezierCurve', 1),
              (4, 103, 'Assembly-CSharp.dll', '', 'class', 'HandPoseModifier.HandPose', 'public class HandPoseModifier.HandPose', 1),
              (5, 104, 'Assembly-CSharp.dll', 'Game.Rig', 'class', 'HandPoseModifier', 'public class HandPoseModifier', 1),
              (6, 105, 'Assembly-CSharp.dll', 'Game.Spline', 'class', 'SplineNode', 'public class SplineNode', 1),
              (7, 106, 'Assembly-CSharp.dll', 'Game.Save', 'class', 'SaveSettings', 'public class SaveSettings', 1),
              (8, 107, 'Assembly-CSharp.dll', 'Game.Save', 'class', 'SerializableMap<TKey, TVal>', 'public abstract class SerializableMap<TKey, TVal>', 1),
              (9, 108, 'Assembly-CSharp.dll', 'Game.Master', 'class', 'MissionArea', 'public class MissionArea : ScriptableObject', 1),
              (10, 200, 'Demo.Plugin.dll', 'Demo.Plugin', 'class', 'Shims', 'public static class Shims', 1),
              (11, 300, 'Demo.Decal.dll', 'Demo.Decal', 'class', 'DecalReceiver', 'public class DecalReceiver : MonoBehaviour', 1),
              (12, 400, 'Demo.Boot.dll', 'Demo.Boot', 'class', 'Starter', 'public class Starter : MonoBehaviour', 1),
              (13, 500, 'UnityEngine.CoreModule.dll', 'UnityEngine', 'class', 'Object', 'public class Object', 1),
              (14, 501, 'UnityEngine.CoreModule.dll', 'UnityEngine', 'class', 'MonoBehaviour', 'public class MonoBehaviour', 1),
              (15, 502, 'UnityEngine.CoreModule.dll', 'UnityEngine', 'class', 'Texture', 'public class Texture', 1),
              (16, 503, 'UnityEngine.CoreModule.dll', 'UnityEngine.Events', 'class', 'InvokableCallList', 'internal class InvokableCallList', 1),
              (17, 504, 'UnityEngine.CoreModule.dll', 'UnityEngine.Networking', 'class', 'DownloadHandler', 'public class DownloadHandler', 1),
              (18, 505, 'mscorlib.dll', '', 'class', 'Interop', 'internal static class Interop', 1),
              (19, 109, 'Assembly-CSharp.dll', 'Game.Audio', 'class', 'AudioCallback', 'public sealed class AudioCallback : MulticastDelegate', 1),
              (20, 110, 'Assembly-CSharp.dll', 'Game.Utility', 'struct', 'MaybeInt', 'public struct MaybeInt', 1),
              (21, 506, 'UnityEngine.CoreModule.dll', 'UnityEngine', 'class', 'ExternalBox<T>', 'public sealed class ExternalBox<T>', 1),
              (22, 507, 'UnityEngine.CoreModule.dll', 'UnityEngine', 'struct', 'InternalArray<T>', 'internal struct InternalArray<T>', 1),
              (23, 111, 'Assembly-CSharp.dll', 'Game.Utility', 'struct', 'OptBox<T>', 'public readonly struct OptBox<T>', 1);

            -- Fields
            INSERT INTO fields (type_id, name, type_name, offset, offset_hex, is_static, is_const, declaration, dump_line) VALUES
              (1, 'Talk1Point', 'public Transform', 32, '0x20', 0, 0, 'public Transform Talk1Point', 1),
              (1, 'Talk2Point', 'public Transform', 40, '0x28', 0, 0, 'public Transform Talk2Point', 1),
              (6, 'position', 'private Vector3', 16, '0x10', 0, 0, 'private Vector3 position', 1),
              (6, 'direction', 'private Vector3', 28, '0x1C', 0, 0, 'private Vector3 direction', 1),
              (6, 'up', 'private Vector3', 40, '0x28', 0, 0, 'private Vector3 up', 1),
              (6, 'scale', 'private Vector2', 52, '0x34', 0, 0, 'private Vector2 scale', 1),
              (6, 'roll', 'private float', 60, '0x3C', 0, 0, 'private float roll', 1),
              (6, 'Changed', 'private EventHandler', 64, '0x40', 0, 0, 'private EventHandler Changed', 1),
              (7, 'encryptionType', 'public int', 32, '0x20', 0, 0, 'public int encryptionType', 1),
              (7, 'compressionType', 'public int', 36, '0x24', 0, 0, 'public int compressionType', 1),
              (8, '_Keys', 'private List<TKey>', 80, '0x50', 0, 0, 'private List<TKey> _Keys', 1),
              (8, '_Values', 'private List<TVal>', 88, '0x58', 0, 0, 'private List<TVal> _Values', 1),
              (9, 'records', 'private MissionRecord[]', 24, '0x18', 0, 0, 'private MissionRecord[] records', 1),
              (9, 'dict', 'private Dictionary<int, MissionRecord>', 32, '0x20', 0, 0, 'private Dictionary<int, MissionRecord> dict', 1),
              (9, '<StageType>k__BackingField', 'private StageType', 40, '0x28', 0, 0, 'private StageType <StageType>k__BackingField', 6),
              (11, 'MaxDecals', 'public int', 24, '0x18', 0, 0, 'public int MaxDecals', 1),
              (11, 'DepthStep', 'public float', 28, '0x1C', 0, 0, 'public float DepthStep', 1),
              (11, 'receivedAmount', 'internal int', 32, '0x20', 0, 0, 'internal int receivedAmount', 1),
              (11, 'sum', 'internal float', 36, '0x24', 0, 0, 'internal float sum', 1),
              (11, 'fractionsum', 'internal float', 40, '0x28', 0, 0, 'internal float fractionsum', 1),
              (11, 'step', 'internal float', 44, '0x2C', 0, 0, 'internal float step', 1),
              (11, 'LastDecal', 'internal EasyDecal', 48, '0x30', 0, 0, 'internal EasyDecal LastDecal', 1),
              (20, 'Value', 'public int', 0, '0x0', 0, 0, 'public int Value', 1),
              (23, 'HasValue', 'public readonly bool', 0, '0x0', 0, 0, 'public readonly bool HasValue', 1),
              (23, 'Value', 'public readonly T', 8, '0x8', 0, 0, 'public readonly T Value', 1);

            -- Methods
            INSERT INTO dump_methods (type_id, rva, rva_hex, file_offset, va, va_hex, slot, declaration, dump_line) VALUES
              (1, 65536, '0x10000', 0, 6442516480, '0x180010000', NULL, 'public void .ctor()', 1),
              (2, 66048, '0x10200', 0, 6442516992, '0x180010200', NULL, 'public void Open()', 1),
              (3, 66304, '0x10300', 0, 6442517248, '0x180010300', NULL, 'public float get_Length()', 1),
              (4, 66304, '0x10300', 0, 6442517248, '0x180010300', NULL, 'public float get_RingStretch()', 1),
              (6, 66560, '0x10400', 0, 6442517504, '0x180010400', NULL, 'public Vector3 get_Position()', 1),
              (6, 66600, '0x10428', 0, 6442517544, '0x180010428', NULL, 'public void set_Position(Vector3 value)', 1),
              (6, 66640, '0x10450', 0, 6442517584, '0x180010450', NULL, 'public void add_Changed(EventHandler value)', 1),
              (6, 66680, '0x10478', 0, 6442517624, '0x180010478', NULL, 'public void remove_Changed(EventHandler value)', 1),
              (6, 66720, '0x104A0', 0, 6442517664, '0x1800104A0', NULL, 'public void .ctor(Vector3 position, Vector3 direction)', 1),
              (9, 67000, '0x105B8', 0, 6442517944, '0x1800105B8', NULL, 'public StageType get_StageType()', 1),
              (9, 67024, '0x105D0', 0, 6442517968, '0x1800105D0', NULL, 'private void set_StageType(StageType value)', 1),
              (9, 67048, '0x105E8', 0, 6442517992, '0x1800105E8', NULL, 'public void Initialize()', 1),
              (9, 67112, '0x10628', 0, 6442518056, '0x180010628', NULL, 'public MissionRecord Get(int id)', 1),
              (9, 67144, '0x10648', 0, 6442518088, '0x180010648', NULL, 'public Dictionary<int, MissionRecord> GetAll()', 1),
              (9, 67176, '0x10668', 0, 6442518120, '0x180010668', NULL, 'public void .ctor()', 1),
              (11, 196864, '0x30100', 0, 6442647808, '0x180030100', NULL, 'public void Receive(EasyDecal decal)', 1),
              (11, 196992, '0x30180', 0, 6442647936, '0x180030180', NULL, 'public void .ctor()', 1),
              (12, 262400, '0x40100', 0, 6442713344, '0x180040100', NULL, 'private static void Init()', 1),
              (12, 262528, '0x40180', 0, 6442713472, '0x180040180', NULL, 'public void .ctor()', 1),
              (18, 270000, '0x41EB0', 0, 6442720944, '0x180041EB0', NULL, 'internal static void GetRandomBytes(byte* buffer, int length)', 1),
              (19, 67200, '0x10680', 0, 6442518144, '0x180010680', NULL, 'public void .ctor(object object, IntPtr method)', 1),
              (19, 67232, '0x106A0', 0, 6442518176, '0x1800106A0', NULL, 'public virtual bool Invoke(int id)', 1),
              (19, 67264, '0x106C0', 0, 6442518208, '0x1800106C0', NULL, 'public virtual IAsyncResult BeginInvoke(int id, AsyncCallback callback, object object)', 1),
              (19, 67296, '0x106E0', 0, 6442518240, '0x1800106E0', NULL, 'public virtual bool EndInvoke(IAsyncResult result)', 1),
              (20, 67328, '0x10700', 0, 6442518272, '0x180010700', NULL, 'public static MaybeInt op_Implicit(int value)', 1),
              (20, 67392, '0x10740', 0, 6442518336, '0x180010740', NULL, 'public int Unsupported()', 1),
              (20, 67456, '0x10780', 0, 6442518400, '0x180010780', NULL, 'public void .ctor(int value)', 1);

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
    public async Task CompilerGeneratedLocalAndClosureCalleesAreIgnored()
    {
        var fullType = "Game.World.TalkPoint";
        var candidatePath = Path.Combine(_temp, "Candidate.cs");
        var factsPath = Path.Combine(_temp, "native-facts.json");

        await File.WriteAllTextAsync(candidatePath, """
            using UnityEngine;

            namespace Game.World;

            public class TalkPoint : MonoBehaviour
            {
                public Transform Talk1Point;
                public Transform Talk2Point;

                public TalkPoint()
                {
                    var m = Matrix4x4.identity;
                    m[0] = m[0];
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
                    "Game.World.TalkPoint$$<Init>g__Helper|1_0",
                    "Game.World.TalkPoint.<>c__DisplayClass1_0$$<Init>b__0",
                    "Game.World.TalkPoint.<>c$$<Init>b__1_1",
                    "UnityEngine.Matrix4x4$$get_Item",
                    "UnityEngine.Matrix4x4$$set_Item",
                    "System.ArgumentNullException$$.ctor",
                    "System.Linq.Error$$ArgumentNull"
                  ],
                  "strings": ["enumType", "source"],
                  "exclusion": null
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        var result = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.True(result.ExitCode == 0, $"STDOUT:\n{result.StandardOutput}\nSTDERR:\n{result.StandardError}");
        using var document = JsonDocument.Parse(result.StandardOutput);
        Assert.True(document.RootElement.GetProperty("passed").GetBoolean());
        Assert.Empty(document.RootElement.GetProperty("semanticMismatches").EnumerateArray());
    }

    [Fact]
    public async Task ArtifactContractCompilerAndNativeFalsePositivesPass()
    {
        var fullType = "Game.World.TalkPoint";
        var candidatePath = Path.Combine(_temp, "Candidate.cs");
        var factsPath = Path.Combine(_temp, "native-facts.json");
        var extraFactsPath = Path.Combine(_temp, "extra-facts.json");

        // Exercises: LINQ extension syntax, foreach GetEnumerator, typeof(UnityEngine.Object),
        // observed DeadNullThrow, comment mentioning NotImplementedException, nested COMDAT alias,
        // non-callable external internal type/method, BCL inlined strings, and 2-pass 1-level inlining.
        await File.WriteAllTextAsync(candidatePath, """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using Game.Spline;
            using UnityEngine;

            namespace Game.World;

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

                    _ = typeof(UnityEngine.Object);
                    CubicBezierCurve curve = null;
                    _ = curve.Length;
                    DoorController door = null;
                    door.Open();
                    if (items == null)
                        throw new NullReferenceException("observed in native");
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
                  "strings": ["Name cannot be null", "obj", "inlined_door_open"],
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

            namespace Game.Spline;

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

            namespace Game.World;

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

            namespace Game.Save;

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

        var runsDir = Path.Combine(_temp, "runs");
        var runDir = Path.Combine(runsDir, "2026-12-02T00-00-00-000Z-generic");
        var taskDir = Path.Combine(runDir, "01-Game.Save.SerializableMap_TKey_TVal");
        var exportOutDir = Path.Combine(_temp, "exported");
        Directory.CreateDirectory(taskDir);
        await File.WriteAllTextAsync(Path.Combine(taskDir, "Candidate.cs"), source, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(runDir, "summary.json"), $$"""
            {
              "batchId": "2026-12-02T00-00-00-000Z-generic",
              "finishedAt": "2026-12-02T00:00:00.000Z",
              "model": "test-model",
              "tasks": [
                {
                  "index": 0,
                  "fullType": "{{fullType}}",
                  "directory": "01-Game.Save.SerializableMap_TKey_TVal",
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

        var exportedFile = Path.Combine(exportOutDir, "overrides", "Assembly-CSharp", "Game", "Save",
            "SerializableMap.cs");
        Assert.True(File.Exists(exportedFile));
        var stamped = await File.ReadAllTextAsync(exportedFile, TestContext.Current.CancellationToken);
        Assert.Contains("[Sfm.Reconstruction(Model = \"test-model\", Run = \"2026-12-02T00-00-00-000Z-generic\", Notes = 0)]",
            stamped, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(exportOutDir, "manifests", "Assembly-CSharp.json")));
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

            namespace Game.World;

            public class TalkPoint : MonoBehaviour
            {
                public Transform Talk1Point;
                public Transform Talk2Point;

                public TalkPoint()
                {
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

            namespace Game.World;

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

            namespace Demo.Plugin;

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

            namespace Demo.Decal;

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
    public async Task AwaitTaskRunCompilesCleanly()
    {
        var fullType = "Game.World.TalkPoint";
        var candidatePath = Path.Combine(_temp, "Candidate.cs");
        var factsPath = Path.Combine(_temp, "native-facts.json");

        await File.WriteAllTextAsync(candidatePath, """
            using System.Threading.Tasks;
            using UnityEngine;

            namespace Game.World;

            public class TalkPoint : MonoBehaviour
            {
                public Transform Talk1Point;
                public Transform Talk2Point;

                private async void Helper()
                {
                    await Task.Run(() => { });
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
                  "size": 16,
                  "callees": [],
                  "strings": [],
                  "exclusion": null
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        var result = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        using var doc = JsonDocument.Parse(result.StandardOutput);
        Assert.Empty(doc.RootElement.GetProperty("compileErrors").EnumerateArray());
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
            namespace Demo.Boot;
            public class Starter : MonoBehaviour
            {
                private static void Init()
                {
                    GameObject original = Resources.Load<GameObject>("Demo/Boot/Starter");
                    GameObject go = Object.Instantiate(original);
                    go.name = "Starter";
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
            namespace Demo.Boot;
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
            namespace Demo.Boot;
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

        // Missing [CreateAssetMenu] and [field: SerializeField] must both be reported
        await File.WriteAllTextAsync(candidatePath, """
            using System.Collections.Generic;
            using UnityEngine;

            namespace Game.Master;

            public class MissionArea : ScriptableObject
            {
                [SerializeField] private MissionRecord[] records;
                private Dictionary<int, MissionRecord> dict = new();
                public StageType StageType { get; private set; }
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
            """, TestContext.Current.CancellationToken);

        var missing = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.NotEqual(0, missing.ExitCode);
        using (var doc = JsonDocument.Parse(missing.StandardOutput))
        {
            var mismatches = doc.RootElement.GetProperty("contractMismatches").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Contains(mismatches, m => m.Contains("CreateAssetMenu", StringComparison.Ordinal));
            Assert.Contains(mismatches, m => m.Contains("[field: SerializeField]", StringComparison.Ordinal));
        }

        // Restoring both passes contract check
        await File.WriteAllTextAsync(candidatePath, """
            using System.Collections.Generic;
            using UnityEngine;

            namespace Game.Master;

            [CreateAssetMenu(fileName = "MissionArea", menuName = "ScriptableObjects/MissionArea")]
            public class MissionArea : ScriptableObject
            {
                [SerializeField] private MissionRecord[] records;
                private Dictionary<int, MissionRecord> dict = new();
                [field: SerializeField] public StageType StageType { get; private set; }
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
            """, TestContext.Current.CancellationToken);

        var ok = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.True(ok.ExitCode == 0, $"STDOUT:\n{ok.StandardOutput}\nSTDERR:\n{ok.StandardError}");
        using (var doc = JsonDocument.Parse(ok.StandardOutput))
        {
            Assert.Empty(doc.RootElement.GetProperty("contractMismatches").EnumerateArray());
        }
    }

    [Fact]
    public async Task WaveASemanticPitfallsAndNativeParityAreEnforced()
    {
        var fullType = "Game.World.TalkPoint";
        var candidatePath = Path.Combine(_temp, "TalkPointPitfalls.cs");
        var factsPath = Path.Combine(_temp, "talkpoint-pitfalls-facts.json");

        // ArtifactScanner catches SpuriousVector3ZeroZ, RectMinMutation, and UnusedForwardingParameter;
        // SemanticFactVerifier catches missing try/catch when native catchCount > 0 AND packed field write on another type.
        await File.WriteAllTextAsync(candidatePath, """
            using Game.Save;
            using UnityEngine;

            namespace Game.World;

            public class TalkPoint : MonoBehaviour
            {
                public Transform Talk1Point;
                public Transform Talk2Point;

                public TalkPoint()
                {
                    Vector3 pos = Talk1Point.position;
                    pos.z = 0f;

                    Rect r = new Rect(0f, 0f, 10f, 10f);
                    r.xMin /= 2f;
                    r.width /= 2f;

                    SaveSettings s = new SaveSettings();
                    s.encryptionType = EncryptionType.None;
                }

                private void Helper(string a, uint speed) => Helper(a);
                private void Helper(string a, uint speed = 0u, int extra = 0) { }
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
        Assert.Contains(semMismatches, m => m.Contains("compressionType", StringComparison.Ordinal));
        Assert.Contains(semMismatches, m => m.Contains("try/catch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CheckAndStamp_AcceptsDelegateDeclaration()
    {
        var work = Directory.CreateTempSubdirectory("sfm-reconstruct-delegate-").FullName;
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
            "cpp2il",
            "Assembly-CSharp",
            "Game",
            "Audio",
            "AudioCallback.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(baselineFile)!);
        await File.WriteAllTextAsync(baselineFile, source, TestContext.Current.CancellationToken);

        var runsDir = Path.Combine(work, "runs");
        var taskDir = Path.Combine(runsDir, "run-1", "01-Game.Audio.AudioCallback");
        Directory.CreateDirectory(taskDir);
        await File.WriteAllTextAsync(Path.Combine(taskDir, "Candidate.cs"), source, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(runsDir, "run-1", "summary.json"), """
            {
              "batchId": "run-1",
              "assembly": "Assembly-CSharp",
              "finishedAt": "2026-12-10T00:00:00Z",
              "model": "test-model",
              "tasks": [
                { "index": 1, "fullType": "Game.Audio.AudioCallback", "directory": "01-Game.Audio.AudioCallback", "status": "passed", "notes": [] }
              ]
            }
            """, TestContext.Current.CancellationToken);

        var exportDir = Path.Combine(work, "exported");
        var exportResult = await Cli.Wrap("dotnet")
            .WithArguments([
                typeof(Program).Assembly.Location,
                "reconstruct",
                "export",
                "--runs",
                runsDir,
                "--output",
                exportDir,
                "--repo-root",
                _fixture.RepoRoot,
            ])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, exportResult.ExitCode);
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
    public async Task ConstantFalsePreprocessorAndDecompilerTriviaEvasionFailCheck()
    {
        var fullType = "Game.World.TalkPoint";
        var candidatePath = Path.Combine(_temp, "Candidate.cs");
        var factsPath = Path.Combine(_temp, "native-facts.json");

        await File.WriteAllTextAsync(candidatePath, """
            using UnityEngine;

            namespace Game.World;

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
                    // DisabledLoad: fallback
            #endif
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
        Assert.NotEqual(0, result.ExitCode);
        using var doc = JsonDocument.Parse(result.StandardOutput);
        Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
        var rules = doc.RootElement.GetProperty("artifacts")
            .EnumerateArray()
            .Select(e => e.GetProperty("rule").GetString()!)
            .ToList();

        Assert.Contains("DisabledPreprocessorBlock", rules);
        Assert.Contains("DecompilerEvasionTrivia", rules);
        Assert.Equal(2, rules.Count(r => r == "DisabledPreprocessorBlock"));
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

            namespace Game.Utility;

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

            namespace Game.Utility;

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

                namespace Game.World;

                public class DoorController : MonoBehaviour
                {
                    public void Open()
                    {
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
    public async Task CandidateVerifier_DefersNativeFactsChecksWhenCompileErrorsExist()
    {
        var fullType = "Game.World.DoorController";
        var candidatePath = Path.Combine(_temp, "DoorControllerCompileErr.cs");
        var factsPath = Path.Combine(_temp, "door-compile-err-facts.json");

        await File.WriteAllTextAsync(candidatePath, """
            using UnityEngine;

            namespace Game.World;

            public class DoorController : MonoBehaviour
            {
                public void Open()
                {
                    UnknownSymbolThatFailsCompile();
                }
            }
            """, TestContext.Current.CancellationToken);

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
                  "floatConstants": [
                    { "value": 0.02, "bits": "0x3ca3d70a", "nbytes": 4, "source": "fnum" }
                  ]
                }
              ]
            }
            """, TestContext.Current.CancellationToken);

        var res = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.NotEqual(0, res.ExitCode);
        using var doc = JsonDocument.Parse(res.StandardOutput);
        Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.NotEmpty(doc.RootElement.GetProperty("compileErrors").EnumerateArray());
        Assert.Empty(doc.RootElement.GetProperty("semanticMismatches").EnumerateArray());
        Assert.Empty(doc.RootElement.GetProperty("semanticWarnings").EnumerateArray());
    }

    [Fact]
    public async Task SemanticPitfallScanner_CatchesConstantFalseBranchesAndUnreachableStatements()
    {
        var fullType = "Game.World.DoorController";
        var candidatePath = Path.Combine(_temp, "DoorControllerDeadCode.cs");
        var factsPath = Path.Combine(_temp, "door-dead-code-facts.json");

        await File.WriteAllTextAsync(candidatePath, """
            using UnityEngine;

            namespace Game.World;

            public class DoorController : MonoBehaviour
            {
                public void Open()
                {
                    if (false)
                    {
                        Debug.Log("reward-hack");
                    }
                    while (!true)
                    {
                        Debug.Log("dead-loop");
                    }
                    return;
                    Debug.Log("unreachable-after-return");
                }
            }
            """, TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(factsPath, $$"""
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

        var res = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
        Assert.NotEqual(0, res.ExitCode);
        using var doc = JsonDocument.Parse(res.StandardOutput);
        Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
        var rules = doc.RootElement.GetProperty("artifacts")
            .EnumerateArray()
            .Select(e => e.GetProperty("rule").GetString()!)
            .ToList();
        Assert.Equal(2, rules.Count(r => r == "ConstantFalseBranch"));
        Assert.Contains("UnreachableStatement", rules);
    }

    [Fact]
    public async Task Check_RejectsDecompilationFailedExceptionStub()
    {
        var tempDir = Directory.CreateTempSubdirectory("sfm-decompilation-failed-");
        try
        {
            var candidatePath = Path.Combine(tempDir.FullName, "DoorController.cs");
            var factsPath = Path.Combine(tempDir.FullName, "facts.json");
            const string fullType = "Game.World.DoorController";

            await File.WriteAllTextAsync(candidatePath, """
                using System;

                namespace Game.World
                {
                    public class DoorController : UnityEngine.MonoBehaviour
                    {
                        public void Open()
                        {
                            throw new Exception("Decompilation failed: Stack state not settling!");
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

            var res = await RunCheckAsync(candidatePath, fullType, factsPath, null, _fixture.RepoRoot);
            Assert.NotEqual(0, res.ExitCode);
            using var doc = JsonDocument.Parse(res.StandardOutput);
            Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
            var rules = doc.RootElement.GetProperty("artifacts")
                .EnumerateArray()
                .Select(e => e.GetProperty("rule").GetString()!)
                .ToList();
            Assert.Contains("DecompilationFailed", rules);
        }
        finally
        {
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
    public async Task Check_RestoresStrippedMethodImplAttributeInMscorlib()
    {
        var tempRepo = Directory.CreateTempSubdirectory("sfm-stripped-methodimpl-");
        try
        {
            var originalDir = Path.Combine(tempRepo.FullName, "original", "files");
            var configDir = Path.Combine(tempRepo.FullName, "config");
            var cpp2ilDir = Path.Combine(tempRepo.FullName, "extracted", "cpp2il", "output");
            var il2cppDir = Path.Combine(tempRepo.FullName, "extracted", "il2cpp-metadata", "output");
            Directory.CreateDirectory(originalDir);
            Directory.CreateDirectory(configDir);
            Directory.CreateDirectory(cpp2ilDir);
            Directory.CreateDirectory(il2cppDir);

            await File.WriteAllTextAsync(Path.Combine(tempRepo.FullName, "game.yaml"), """
                game:
                  name: StrippedDemo
                  version: "1.0.0"
                  exeName: StrippedDemo
                  dataDir: StrippedDemo_Data
                  unityVersion: "2022.3.62f2"
                datasets:
                  gameAssembly: original/files/GameAssembly.dll
                  il2cppDatabase: extracted/il2cpp-metadata/output/il2cpp.sqlite
                """, TestContext.Current.CancellationToken);

            await File.WriteAllTextAsync(Path.Combine(configDir, "reconstruct.yaml"), """
                reconstruct:
                  userAssemblies:
                    - Assembly-CSharp
                  icfAliases: []
                """, TestContext.Current.CancellationToken);

            // Compile a minimal mscorlib.dll with System.Enum & System.Attribute, intentionally omitting MethodImplAttribute/MethodImplOptions.
            const string strippedMscorlibSource = """
                namespace System
                {
                    public class Object { }
                    public abstract class ValueType { }
                    public abstract class Enum : ValueType { }
                    public abstract class Attribute { }
                    public struct Void { }
                    public struct Boolean { }
                    public struct Byte { }
                    public struct Char { }
                    public struct Int16 { }
                    public struct Int32 { }
                    public struct Int64 { }
                    public struct UInt32 { }
                    public struct UInt64 { }
                    public struct Single { }
                    public struct Double { }
                    public struct IntPtr { }
                    public struct UIntPtr { }
                    public sealed class String { }
                    public abstract class Array { }
                    public abstract class Delegate { }
                    public abstract class MulticastDelegate : Delegate { }
                    public struct RuntimeFieldHandle { }
                    public struct RuntimeTypeHandle { }
                    public abstract class Type { }
                    public class Exception { }
                    public sealed class ParamArrayAttribute : Attribute { }
                    public enum AttributeTargets { All = 32767 }
                    public sealed class AttributeUsageAttribute : Attribute
                    {
                        public AttributeUsageAttribute(AttributeTargets validOn) { }
                        public bool AllowMultiple { get; set; }
                        public bool Inherited { get; set; }
                    }
                }
                """;

            var ct = TestContext.Current.CancellationToken;
            var mscorlibPath = Path.Combine(cpp2ilDir, "mscorlib.dll");
            var mscorlibEmit = CSharpCompilation.Create(
                "mscorlib",
                [CSharpSyntaxTree.ParseText(strippedMscorlibSource, new CSharpParseOptions(LanguageVersion.CSharp14), cancellationToken: ct)],
                [],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .Emit(mscorlibPath, cancellationToken: ct);
            Assert.True(mscorlibEmit.Success, string.Join("\n", mscorlibEmit.Diagnostics));

            var asmCSharpPath = Path.Combine(cpp2ilDir, "Assembly-CSharp.dll");
            var asmEmit = CSharpCompilation.Create(
                "Assembly-CSharp",
                [CSharpSyntaxTree.ParseText("namespace Game { public static class FastMath { public static int Add(int a, int b) => a + b; } }",
                    new CSharpParseOptions(LanguageVersion.CSharp14), cancellationToken: ct)],
                [MetadataReference.CreateFromFile(mscorlibPath)],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .Emit(asmCSharpPath, cancellationToken: ct);
            Assert.True(asmEmit.Success, string.Join("\n", asmEmit.Diagnostics));

            File.Copy(asmCSharpPath, Path.Combine(originalDir, "GameAssembly.dll"));

            var dbPath = Path.Combine(il2cppDir, "il2cpp.sqlite");
            using (var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString()))
            {
                con.Open();
                using var cmd = con.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    CREATE TABLE types (id INTEGER PRIMARY KEY, typedef_index INTEGER UNIQUE NOT NULL, image TEXT NOT NULL, namespace TEXT NOT NULL, kind TEXT NOT NULL, name TEXT NOT NULL, declaration TEXT NOT NULL, dump_line INTEGER NOT NULL);
                    CREATE TABLE fields (id INTEGER PRIMARY KEY AUTOINCREMENT, type_id INTEGER NOT NULL, name TEXT NOT NULL, type_name TEXT NOT NULL, offset INTEGER, offset_hex TEXT, is_static INTEGER NOT NULL, is_const INTEGER NOT NULL, declaration TEXT NOT NULL, dump_line INTEGER NOT NULL);
                    CREATE TABLE dump_methods (id INTEGER PRIMARY KEY AUTOINCREMENT, type_id INTEGER NOT NULL, rva INTEGER, rva_hex TEXT, file_offset INTEGER, va INTEGER, va_hex TEXT, slot INTEGER, declaration TEXT NOT NULL, dump_line INTEGER NOT NULL);
                    CREATE TABLE script_methods (id INTEGER PRIMARY KEY AUTOINCREMENT, rva INTEGER NOT NULL, rva_hex TEXT NOT NULL, va INTEGER NOT NULL, va_hex TEXT NOT NULL, name TEXT NOT NULL, signature TEXT NOT NULL, type_signature TEXT NOT NULL);
                    CREATE TABLE function_ranges (id INTEGER PRIMARY KEY AUTOINCREMENT, start_rva INTEGER NOT NULL, end_rva INTEGER NOT NULL, start_va INTEGER NOT NULL, end_va INTEGER NOT NULL, name TEXT);
                    INSERT INTO meta VALUES ('image_base', '6442450944'), ('image_base_hex', '0x180000000');
                    INSERT INTO types VALUES (1, 1, 'Assembly-CSharp.dll', 'Game', 'class', 'FastMath', 'public static class FastMath', 1);
                    INSERT INTO dump_methods (type_id, rva, rva_hex, file_offset, va, va_hex, slot, declaration, dump_line) VALUES
                      (1, 65536, '0x10000', 0, 6442516480, '0x180010000', NULL, 'public static int Add(int a, int b)', 1);
                    """;
                cmd.ExecuteNonQuery();
            }

            var candidatePath = Path.Combine(tempRepo.FullName, "FastMath.cs");
            var factsPath = Path.Combine(tempRepo.FullName, "facts.json");
            await File.WriteAllTextAsync(candidatePath, """
                using System.Runtime.CompilerServices;

                namespace Game
                {
                    public static class FastMath
                    {
                        [MethodImpl(MethodImplOptions.AggressiveInlining)]
                        public static int Add(int a, int b) => a + b;
                    }
                }
                """, TestContext.Current.CancellationToken);

            await File.WriteAllTextAsync(factsPath, """
                {
                  "schemaVersion": 2,
                  "fullType": "Game.FastMath",
                  "methods": [
                    {
                      "address": 6442516480,
                      "name": "Game.FastMath$$Add",
                      "size": 16,
                      "callees": [],
                      "strings": [],
                      "exclusion": null,
                      "fieldAccesses": [],
                      "floatConstants": []
                    }
                  ]
                }
                """, TestContext.Current.CancellationToken);

            var res = await RunCheckAsync(candidatePath, "Game.FastMath", factsPath, null, tempRepo.FullName);
            Assert.Equal(0, res.ExitCode);
            using var doc = JsonDocument.Parse(res.StandardOutput);
            Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        }
        finally
        {
            tempRepo.Delete(recursive: true);
        }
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
}
