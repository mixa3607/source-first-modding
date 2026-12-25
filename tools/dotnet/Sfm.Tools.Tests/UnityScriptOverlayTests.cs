using Sfm.Common.Services;
using Sfm.Tools.Services.Unity.Bootstrap;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class UnityScriptOverlayTests : IDisposable
{
    private readonly string _temp = Path.Combine(
        Path.GetTempPath(),
        $"sfm-script-overlay-{Guid.NewGuid():N}");

    public UnityScriptOverlayTests()
    {
        Directory.CreateDirectory(_temp);
    }

    public void Dispose()
    {
        if (Directory.Exists(_temp))
            Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public void OverlayScripts_SplitsMergedCaseCollidingFileIntoGuidSubdirsAndPreservesMetas()
    {
        var srcDir = Path.Combine(_temp, "polished");
        var projectDir = Path.Combine(_temp, "unity");
        var destRoot = Path.Combine(projectDir, "Assets", "Scripts", "Assembly-CSharp");

        var lowerGuid = "2f85c5c45a6e2fb75d7a9221c3ff09c6";
        var upperGuid = "7a3176fcfa63ecb1e358afe742551fb1";
        var lowerDest = Path.Combine(destRoot, "2f85c5c4", "rig.cs");
        var upperDest = Path.Combine(destRoot, "7a3176fc", "Rig.cs");
        var staleLowerRoot = Path.Combine(destRoot, "rig.cs");
        var staleUpperRoot = Path.Combine(destRoot, "Rig.cs");

        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.GetDirectoryName(lowerDest)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upperDest)!);

        File.WriteAllText(lowerDest, "public class rig {}\n");
        File.WriteAllText($"{lowerDest}.meta", $"fileFormatVersion: 2\nguid: {lowerGuid}\n");
        File.WriteAllText(upperDest, "public class Rig {}\n");
        File.WriteAllText($"{upperDest}.meta", $"fileFormatVersion: 2\nguid: {upperGuid}\n");
        File.WriteAllText(staleLowerRoot, "// stale duplicate\n");
        File.WriteAllText($"{staleLowerRoot}.meta", "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\n");
        if (IsCaseSensitiveFileSystem(_temp))
        {
            File.WriteAllText(staleUpperRoot, "// stale upper duplicate\n");
            File.WriteAllText($"{staleUpperRoot}.meta", "fileFormatVersion: 2\nguid: 22222222222222222222222222222222\n");
        }

        File.WriteAllText(Path.Combine(srcDir, "rig.cs"), """
            #nullable enable
            using UnityEngine;

            public class rig : MonoBehaviour
            {
                private void Start() {}
            }

            public class Rig : MonoBehaviour
            {
                public int Marker = 42;
            }
            """ + "\n");

        var fixes = new UnityProjectFixesService();

        // Dry-run must leave files untouched
        var dryResult = fixes.OverlayScripts(srcDir, destRoot, projectDir, [], dryRun: true);
        Assert.Equal(2, dryResult.Copied);
        Assert.True(File.Exists(staleLowerRoot));

        // Apply splits into disambiguated guid8 paths and removes stale root duplicates
        var applyResult = fixes.OverlayScripts(srcDir, destRoot, projectDir, [], dryRun: false);
        Assert.Equal(2, applyResult.Copied);
        Assert.False(File.Exists(staleLowerRoot));
        Assert.False(File.Exists($"{staleLowerRoot}.meta"));
        Assert.False(File.Exists(staleUpperRoot));
        Assert.False(File.Exists($"{staleUpperRoot}.meta"));

        var lowerText = File.ReadAllText(lowerDest);
        var upperText = File.ReadAllText(upperDest);
        Assert.Contains("#nullable enable", lowerText);
        Assert.Contains("class rig : MonoBehaviour", lowerText);
        Assert.DoesNotContain("class Rig", lowerText);
        Assert.Contains("using UnityEngine;", lowerText);

        Assert.Contains("#nullable enable", upperText);
        Assert.Contains("class Rig : MonoBehaviour", upperText);
        Assert.Contains("Marker = 42", upperText);
        Assert.DoesNotContain("class rig", upperText);
        Assert.Contains("using UnityEngine;", upperText);

        Assert.Contains(lowerGuid, File.ReadAllText($"{lowerDest}.meta"));
        Assert.Contains(upperGuid, File.ReadAllText($"{upperDest}.meta"));

        // Second run must be idempotent
        var secondResult = fixes.OverlayScripts(srcDir, destRoot, projectDir, [], dryRun: false);
        Assert.Equal(2, secondResult.Copied);
        Assert.Equal(lowerText, File.ReadAllText(lowerDest));
        Assert.Equal(upperText, File.ReadAllText(upperDest));
    }

    [Fact]
    public void OverlayScripts_HandlesNamespacedMergedTypesAndGuardsBoundaries()
    {
        var srcDir = Path.Combine(_temp, "polished-ns");
        var projectDir = Path.Combine(_temp, "unity-ns");
        var destRoot = Path.Combine(projectDir, "Assets", "Scripts", "Assembly-CSharp");

        // Block-scoped namespace merged file
        var nsSub = Path.Combine(destRoot, "Game");
        var fooLower = Path.Combine(nsSub, "aaaaaaaa", "foo.cs");
        var fooUpper = Path.Combine(nsSub, "bbbbbbbb", "Foo.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(fooLower)!);
        Directory.CreateDirectory(Path.GetDirectoryName(fooUpper)!);
        File.WriteAllText(fooLower, "namespace Game { public class foo {} }\n");
        File.WriteAllText($"{fooLower}.meta", "fileFormatVersion: 2\nguid: aaaaaaaa111111111111111111111111\n");
        File.WriteAllText(fooUpper, "namespace Game { public class Foo {} }\n");
        File.WriteAllText($"{fooUpper}.meta", "fileFormatVersion: 2\nguid: bbbbbbbb222222222222222222222222\n");

        Directory.CreateDirectory(Path.Combine(srcDir, "Game"));
        File.WriteAllText(Path.Combine(srcDir, "Game", "foo.cs"), """
            using System;

            namespace Game
            {
                public class foo { public int A = 1; }
                public class Foo { public int B = 2; }
                internal struct Helper { public int C; }
            }
            """ + "\n");

        var expectedCopied = 2;
        var barLower = Path.Combine(destRoot, "cccccccc", "bar.cs");
        var barUpper = Path.Combine(destRoot, "dddddddd", "Bar.cs");
        if (IsCaseSensitiveFileSystem(_temp))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(barLower)!);
            Directory.CreateDirectory(Path.GetDirectoryName(barUpper)!);
            File.WriteAllText(barLower, "public class bar {}\n");
            File.WriteAllText($"{barLower}.meta", "fileFormatVersion: 2\nguid: cccccccc333333333333333333333333\n");
            File.WriteAllText(barUpper, "public class Bar {}\n");
            File.WriteAllText($"{barUpper}.meta", "fileFormatVersion: 2\nguid: dddddddd444444444444444444444444\n");

            File.WriteAllText(Path.Combine(srcDir, "bar.cs"), "public class bar { public int X = 7; }\n");
            File.WriteAllText(Path.Combine(srcDir, "Bar.cs"), "public class Bar { public int Y = 8; }\n");
            expectedCopied += 2;
        }

        var fixes = new UnityProjectFixesService();
        var res = fixes.OverlayScripts(srcDir, destRoot, projectDir, [], dryRun: false);
        Assert.Equal(expectedCopied, res.Copied);

        Assert.Contains("class foo", File.ReadAllText(fooLower));
        Assert.Contains("struct Helper", File.ReadAllText(fooLower));
        Assert.DoesNotContain("class Foo", File.ReadAllText(fooLower));

        Assert.Contains("class Foo", File.ReadAllText(fooUpper));
        Assert.DoesNotContain("class foo", File.ReadAllText(fooUpper));
        Assert.DoesNotContain("struct Helper", File.ReadAllText(fooUpper));

        if (IsCaseSensitiveFileSystem(_temp))
        {
            Assert.Contains("X = 7", File.ReadAllText(barLower));
            Assert.Contains("Y = 8", File.ReadAllText(barUpper));
            Assert.False(File.Exists(Path.Combine(destRoot, "bar.cs")));
            Assert.False(File.Exists(Path.Combine(destRoot, "Bar.cs")));
        }

        // Duplicate same-case disambiguated stems must fail loudly instead of silently dropping one
        var dupSrc = Path.Combine(_temp, "dup-src");
        var dupDest = Path.Combine(projectDir, "Assets", "Scripts", "Dup");
        Directory.CreateDirectory(dupSrc);
        Directory.CreateDirectory(Path.Combine(dupDest, "11111111"));
        Directory.CreateDirectory(Path.Combine(dupDest, "22222222"));
        File.WriteAllText(Path.Combine(dupDest, "11111111", "Same.cs"), "public class Same {}\n");
        File.WriteAllText(Path.Combine(dupDest, "11111111", "Same.cs.meta"), "fileFormatVersion: 2\nguid: 11111111aaaaaaaaaaaaaaaaaaaaaaaa\n");
        File.WriteAllText(Path.Combine(dupDest, "22222222", "Same.cs"), "public class Same {}\n");
        File.WriteAllText(Path.Combine(dupDest, "22222222", "Same.cs.meta"), "fileFormatVersion: 2\nguid: 22222222bbbbbbbbbbbbbbbbbbbbbbbb\n");
        File.WriteAllText(Path.Combine(dupSrc, "Same.cs"), "public class Same {}\n");
        Assert.Throws<InvalidDataException>(() => fixes.OverlayScripts(dupSrc, dupDest, projectDir, [], dryRun: false));

        // Conditional #if hiding a colliding declaration must fail loudly
        var ifSrc = Path.Combine(_temp, "if-src");
        var ifDest = Path.Combine(projectDir, "Assets", "Scripts", "Cond");
        Directory.CreateDirectory(ifSrc);
        Directory.CreateDirectory(Path.Combine(ifDest, "33333333"));
        Directory.CreateDirectory(Path.Combine(ifDest, "44444444"));
        File.WriteAllText(Path.Combine(ifDest, "33333333", "baz.cs"), "public class baz {}\n");
        File.WriteAllText(Path.Combine(ifDest, "33333333", "baz.cs.meta"), "fileFormatVersion: 2\nguid: 33333333aaaaaaaaaaaaaaaaaaaaaaaa\n");
        File.WriteAllText(Path.Combine(ifDest, "44444444", "Baz.cs"), "public class Baz {}\n");
        File.WriteAllText(Path.Combine(ifDest, "44444444", "Baz.cs.meta"), "fileFormatVersion: 2\nguid: 44444444bbbbbbbbbbbbbbbbbbbbbbbb\n");
        File.WriteAllText(Path.Combine(ifSrc, "baz.cs"), """
            public class baz {}
            #if UNITY_EDITOR
            public class Baz {}
            #endif
            """ + "\n");
        Assert.Throws<InvalidDataException>(() => fixes.OverlayScripts(ifSrc, ifDest, projectDir, [], dryRun: false));

        // Top-level #if at EOF in a merged split file must also fail loudly (would otherwise duplicate into every split output)
        var splitIfSrc = Path.Combine(_temp, "split-if-src");
        var splitIfDest = Path.Combine(projectDir, "Assets", "Scripts", "SplitCond");
        Directory.CreateDirectory(splitIfSrc);
        Directory.CreateDirectory(Path.Combine(splitIfDest, "55555555"));
        Directory.CreateDirectory(Path.Combine(splitIfDest, "66666666"));
        File.WriteAllText(Path.Combine(splitIfDest, "55555555", "qux.cs"), "public class qux {}\n");
        File.WriteAllText(Path.Combine(splitIfDest, "55555555", "qux.cs.meta"), "fileFormatVersion: 2\nguid: 55555555aaaaaaaaaaaaaaaaaaaaaaaa\n");
        File.WriteAllText(Path.Combine(splitIfDest, "66666666", "Qux.cs"), "public class Qux {}\n");
        File.WriteAllText(Path.Combine(splitIfDest, "66666666", "Qux.cs.meta"), "fileFormatVersion: 2\nguid: 66666666bbbbbbbbbbbbbbbbbbbbbbbb\n");
        File.WriteAllText(Path.Combine(splitIfSrc, "qux.cs"), """
            public class qux {}
            public class Qux {}
            #if UNITY_EDITOR
            public class QUX {}
            #endif
            """ + "\n");
        Assert.Throws<InvalidDataException>(() => fixes.OverlayScripts(splitIfSrc, splitIfDest, projectDir, [], dryRun: false));

        // Ordinary #if UNITY_EDITOR inside a class body must NOT falsely abort non-merged disambiguated scripts
        var bodyIfSrc = Path.Combine(_temp, "body-if-src");
        var bodyIfDest = Path.Combine(projectDir, "Assets", "Scripts", "BodyCond");
        Directory.CreateDirectory(bodyIfSrc);
        Directory.CreateDirectory(Path.Combine(bodyIfDest, "77777777"));
        Directory.CreateDirectory(Path.Combine(bodyIfDest, "88888888"));
        var bodyLower = Path.Combine(bodyIfDest, "77777777", "gizmo.cs");
        var bodyUpper = Path.Combine(bodyIfDest, "88888888", "Gizmo.cs");
        File.WriteAllText(bodyLower, "public class gizmo {}\n");
        File.WriteAllText($"{bodyLower}.meta", "fileFormatVersion: 2\nguid: 77777777aaaaaaaaaaaaaaaaaaaaaaaa\n");
        File.WriteAllText(bodyUpper, "public class Gizmo {}\n");
        File.WriteAllText($"{bodyUpper}.meta", "fileFormatVersion: 2\nguid: 88888888bbbbbbbbbbbbbbbbbbbbbbbb\n");
        File.WriteAllText(Path.Combine(bodyIfSrc, "gizmo.cs"), """
            public class gizmo
            {
            #if UNITY_EDITOR
                private void OnDrawGizmos() {}
            #endif
            }
            """ + "\n");
        if (IsCaseSensitiveFileSystem(_temp))
        {
            // Also verify a live non-disambiguated case variant in destRoot is not deleted by stale cleanup
            File.WriteAllText(Path.Combine(bodyIfSrc, "GIZMO.cs"), "public class GIZMO {}\n");
        }

        var bodyRes = fixes.OverlayScripts(bodyIfSrc, bodyIfDest, projectDir, [], dryRun: false);
        Assert.Contains("OnDrawGizmos", File.ReadAllText(bodyLower));
        if (IsCaseSensitiveFileSystem(_temp))
        {
            Assert.Equal(2, bodyRes.Copied);
            Assert.True(File.Exists(Path.Combine(bodyIfDest, "GIZMO.cs")));
            Assert.True(File.Exists(Path.Combine(bodyIfDest, "GIZMO.cs.meta")));
        }
        else
        {
            Assert.Equal(1, bodyRes.Copied);
        }
    }

    [Fact]
    public void WriteAllTextUtf8IfChanged_PreservesBomAndSkipsUnchangedWrites()
    {
        var path = Path.Combine(_temp, "bom.txt");
        FileOps.WriteAllTextUtf8IfChanged(path, "hello\n", FileOps.Utf8Bom);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);

        var mtime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, mtime);
        FileOps.WriteAllTextUtf8IfChanged(path, "hello\n", FileOps.Utf8Bom);
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(path));
    }

    private static bool IsCaseSensitiveFileSystem(string dir)
    {
        var probeLower = Path.Combine(dir, ".case-probe-a");
        var probeUpper = Path.Combine(dir, ".case-probe-A");
        File.WriteAllText(probeLower, "a");
        try
        {
            return !File.Exists(probeUpper);
        }
        finally
        {
            File.Delete(probeLower);
        }
    }
}
