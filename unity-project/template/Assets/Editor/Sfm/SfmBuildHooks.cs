using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
#if UNITY_2018_1_OR_NEWER
using UnityEditor.Build.Reporting;
#endif
using UnityEngine;

#if UNITY_2018_1_OR_NEWER
public sealed class SfmPreprocessBuildHooks : IPreprocessBuildWithReport
{
    public int callbackOrder => -1000;

    public void OnPreprocessBuild(BuildReport report)
    {
        if (report == null) return;
        var targetGroup = BuildPipeline.GetBuildTargetGroup(report.summary.platform);
        SfmXrAudit.ValidateXrBuildSettings(logAsWarning: true, targetGroupOverride: targetGroup);
    }
}

public sealed class SfmPostprocessBuildHooks : IPostprocessBuildWithReport
{
    public int callbackOrder => 100;

    public void OnPostprocessBuild(BuildReport report)
    {
        if (report == null) return;
        SyncUnitySubsystems(report.summary.platform, report.summary.outputPath);
    }
#else
public sealed class SfmPreprocessBuildHooks : IPreprocessBuild
{
    public int callbackOrder => -1000;

    public void OnPreprocessBuild(BuildTarget target, string path)
    {
        var targetGroup = BuildPipeline.GetBuildTargetGroup(target);
        SfmXrAudit.ValidateXrBuildSettings(logAsWarning: true, targetGroupOverride: targetGroup);
    }
}

public sealed class SfmPostprocessBuildHooks : IPostprocessBuild
{
    public int callbackOrder => 100;

    public void OnPostprocessBuild(BuildTarget target, string path)
    {
        SyncUnitySubsystems(target, path);
    }
#endif

    private static void SyncUnitySubsystems(BuildTarget platform, string outputPath)
    {
        if (!IsStandaloneDesktopTarget(platform))
            return;

        var dataDir = ResolveStandaloneDataDir(outputPath, platform);
        if (string.IsNullOrEmpty(dataDir) || !Directory.Exists(dataDir))
            return;

        var candidateRoots = new[]
        {
            Path.Combine(Application.dataPath, "Plugins", "UnitySubsystems"),
            Path.Combine(Application.dataPath, "UnitySubsystems"),
        };

        var dstRoot = Path.Combine(dataDir, "UnitySubsystems");
        int copiedFiles = 0;
        int skippedFiles = 0;

        foreach (var srcRoot in candidateRoots)
        {
            if (!Directory.Exists(srcRoot))
                continue;

            SyncSubsystemsRoot(srcRoot, dstRoot, ref copiedFiles, ref skippedFiles);
        }

        if (copiedFiles > 0)
        {
            Debug.Log($"[SfmBuildHooks] Synchronized {copiedFiles} UnitySubsystems file(s) into '{dstRoot}' (unchanged={skippedFiles}).");
        }
    }

    private static bool IsStandaloneDesktopTarget(BuildTarget target) =>
        target == BuildTarget.StandaloneWindows64
        || target == BuildTarget.StandaloneWindows
        || target == BuildTarget.StandaloneLinux64;

    private static string ResolveStandaloneDataDir(string outputPath, BuildTarget platform)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            return null;

        var trimmed = outputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(trimmed))
            return null;

        if (Directory.Exists(trimmed))
        {
            if (trimmed.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
                return trimmed;

            var dataDirs = Directory.GetDirectories(trimmed, "*_Data", SearchOption.TopDirectoryOnly);
            if (dataDirs.Length == 1)
                return dataDirs[0];

            if (dataDirs.Length > 1 && !string.IsNullOrWhiteSpace(PlayerSettings.productName))
            {
                var expected = PlayerSettings.productName + "_Data";
                foreach (var dir in dataDirs)
                {
                    if (string.Equals(Path.GetFileName(dir), expected, StringComparison.OrdinalIgnoreCase))
                        return dir;
                }
            }

            return null;
        }

        var parentDir = Path.GetDirectoryName(trimmed);
        var fileName = Path.GetFileName(trimmed);
        if (string.IsNullOrEmpty(parentDir) || string.IsNullOrEmpty(fileName))
            return null;

        var baseName = fileName;
        if (platform == BuildTarget.StandaloneWindows || platform == BuildTarget.StandaloneWindows64)
        {
            if (baseName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                baseName = baseName.Substring(0, baseName.Length - 4);
        }
        else if (platform == BuildTarget.StandaloneLinux64)
        {
            if (baseName.EndsWith(".x86_64", StringComparison.OrdinalIgnoreCase))
                baseName = baseName.Substring(0, baseName.Length - 7);
            else if (baseName.EndsWith(".x86", StringComparison.OrdinalIgnoreCase))
                baseName = baseName.Substring(0, baseName.Length - 4);
        }

        if (string.IsNullOrEmpty(baseName))
            return null;

        return Path.Combine(parentDir, baseName + "_Data");
    }

    private static void SyncSubsystemsRoot(string srcRoot, string dstRoot, ref int copiedFiles, ref int skippedFiles)
    {
        var manifestDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var manifestFile in Directory.EnumerateFiles(srcRoot, "UnitySubsystemsManifest.json", SearchOption.AllDirectories))
        {
            if (HasHiddenOrTildeSegment(srcRoot, manifestFile))
                continue;

            var dir = Path.GetDirectoryName(manifestFile);
            if (!string.IsNullOrEmpty(dir))
                manifestDirs.Add(dir);
        }

        var topLevelDirs = DeduplicateNestedDirs(manifestDirs);
        foreach (var srcSubDir in topLevelDirs)
        {
            foreach (var srcFile in Directory.EnumerateFiles(srcSubDir, "*", SearchOption.AllDirectories))
            {
                if (srcFile.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (HasHiddenOrTildeSegment(srcRoot, srcFile))
                    continue;

                var relPath = GetRelativePath(srcRoot, srcFile).Replace('/', Path.DirectorySeparatorChar);
                var dstFile = Path.Combine(dstRoot, relPath);
                var dstDir = Path.GetDirectoryName(dstFile);
                if (!string.IsNullOrEmpty(dstDir))
                    Directory.CreateDirectory(dstDir);

                if (File.Exists(dstFile) && FilesAreEqual(srcFile, dstFile))
                {
                    skippedFiles++;
                    continue;
                }

                File.Copy(srcFile, dstFile, overwrite: true);
                copiedFiles++;
            }
        }
    }

    private sealed class DirEntry
    {
        public string Original;
        public string Normalized;
    }

    private static List<string> DeduplicateNestedDirs(HashSet<string> dirs)
    {
        var sorted = dirs
            .Select(d => new DirEntry { Original = d, Normalized = d.Replace('\\', '/').TrimEnd('/') })
            .OrderBy(item => item.Normalized.Length)
            .ThenBy(item => item.Normalized, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var accepted = new List<string>(sorted.Count);
        var acceptedNormalized = new List<string>(sorted.Count);

        foreach (var item in sorted)
        {
            bool nested = false;
            foreach (var parent in acceptedNormalized)
            {
                if (string.Equals(item.Normalized, parent, StringComparison.OrdinalIgnoreCase)
                    || (item.Normalized.Length > parent.Length
                        && item.Normalized.StartsWith(parent, StringComparison.OrdinalIgnoreCase)
                        && item.Normalized[parent.Length] == '/'))
                {
                    nested = true;
                    break;
                }
            }

            if (!nested)
            {
                accepted.Add(item.Original);
                acceptedNormalized.Add(item.Normalized);
            }
        }

        return accepted;
    }

    private static bool HasHiddenOrTildeSegment(string root, string fullPath)
    {
        var rel = GetRelativePath(root, fullPath);
        foreach (var segment in rel.Split('/'))
        {
            if (string.IsNullOrEmpty(segment))
                continue;
            if (segment.StartsWith(".", StringComparison.Ordinal) || segment.EndsWith("~", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string GetRelativePath(string root, string fullPath)
    {
        var normRoot = root.Replace('\\', '/').TrimEnd('/');
        var normPath = fullPath.Replace('\\', '/');
        if (normPath.Length > normRoot.Length
            && normPath.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase)
            && normPath[normRoot.Length] == '/')
        {
            return normPath.Substring(normRoot.Length + 1);
        }
        return Path.GetFileName(fullPath);
    }

    private static bool FilesAreEqual(string pathA, string pathB)
    {
        var infoA = new FileInfo(pathA);
        var infoB = new FileInfo(pathB);
        if (infoA.Length != infoB.Length)
            return false;

        using (var streamA = File.OpenRead(pathA))
        using (var streamB = File.OpenRead(pathB))
        {
            var bufA = new byte[8192];
            var bufB = new byte[8192];
            while (true)
            {
                int readA = streamA.Read(bufA, 0, bufA.Length);
                int readB = streamB.Read(bufB, 0, bufB.Length);
                if (readA != readB)
                    return false;
                if (readA == 0)
                    return true;
                for (int i = 0; i < readA; i++)
                {
                    if (bufA[i] != bufB[i])
                        return false;
                }
            }
        }
    }
}
