using System.Security.Cryptography;
using System.Text;
using CliWrap;
using Sfm.Common.Services;
using Sfm.Tools.Services.Lfs;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Services.Unity.Upgrade;

internal readonly record struct TreeBlob(string Mode, string Oid);

internal readonly record struct AssetUnit(string AssetPath, TreeBlob? AssetBlob, string MetaPath, TreeBlob MetaBlob);

internal sealed record LfsResolutionContext(GitRepoClient Git, string TargetDir, string LfsObjectsDir);

internal readonly record struct ResolvedBlobPayload(byte[] Bytes, bool Resolved, bool WasLfsPointer);

internal readonly record struct ConflictIndexStages(
    TreeBlob? Base,
    TreeBlob? Ours,
    TreeBlob? Theirs,
    byte[]? BaseSmudged = null,
    byte[]? OursSmudged = null,
    byte[]? TheirsSmudged = null);

internal sealed class GuidIndex(StringComparer pathComparer)
{
    public Dictionary<string, string> AssetPathByFileGuid { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> FolderGuidByPath { get; } = new(pathComparer);
    public HashSet<string> OwnedTreePaths { get; } = new(pathComparer);

    public bool TryGetUnit(string guid, IReadOnlyDictionary<string, TreeBlob> tree, out AssetUnit unit)
    {
        if (AssetPathByFileGuid.TryGetValue(guid, out var assetPath))
        {
            var metaPath = $"{assetPath}.meta";
            var metaBlob = tree[metaPath];
            TreeBlob? assetBlob = tree.TryGetValue(assetPath, out var ab) ? ab : null;
            unit = new AssetUnit(assetPath, assetBlob, metaPath, metaBlob);
            return true;
        }

        unit = default;
        return false;
    }
}

internal static class UnityUpgradeGitHelper
{
    public static string ShortSha(string sha, int len = 8) =>
        sha.Length <= len ? sha : sha[..len];

    public static bool LooksBinaryPayload(ReadOnlySpan<byte> bytes) =>
        bytes[..Math.Min(bytes.Length, 8192)].IndexOf((byte)0) >= 0;

    public static async Task<string?> TryDescribeUpstreamTagAsync(
        GitRepoClient git,
        string commit,
        CancellationToken cancellationToken)
    {
        var res = await git.ExecuteAsync(
            ["tag", "--points-at", commit, "sfm/upstream-v*"],
            validation: CommandResultValidation.None,
            cancellationToken: cancellationToken);
        if (res.ExitCode != 0)
            return null;

        return res.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .OrderBy(static t => t, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    public static async Task<Dictionary<string, TreeBlob>> LsTreeAsync(
        GitRepoClient git,
        string commit,
        StringComparer pathComparer,
        CancellationToken cancellationToken)
    {
        var output = await git.RunAsync(["ls-tree", "-r", "-z", commit], cancellationToken: cancellationToken);
        var map = new Dictionary<string, TreeBlob>(pathComparer);
        foreach (var entry in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            if (tab <= 0) continue;

            var header = entry[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (header.Length >= 3 && string.Equals(header[1], "blob", StringComparison.Ordinal))
                map[entry[(tab + 1)..]] = new TreeBlob(header[0], header[2]);
        }

        return map;
    }

    public static async Task<GuidIndex> BuildGuidIndexAsync(
        GitRepoClient git,
        string commit,
        IReadOnlyDictionary<string, TreeBlob> tree,
        StringComparer pathComparer,
        CancellationToken cancellationToken)
    {
        var index = new GuidIndex(pathComparer);
        var res = await git.ExecuteAsync(
            ["-c", "core.quotepath=false", "grep", "-I", "-z", "-E", "^(guid:|folderAsset:)", commit, "--", ":(glob)Assets/**/*.meta", ":(glob)Assets/*.meta"],
            validation: CommandResultValidation.None,
            cancellationToken: cancellationToken);

        if (res.ExitCode is not (0 or 1))
            throw new InvalidOperationException($"git grep failed on {commit}: {res.StandardError.Trim()}");

        var prefixLen = commit.Length + 1;
        var rawGuids = new Dictionary<string, string>(pathComparer);
        var folders = new HashSet<string>(pathComparer);

        foreach (var rawLine in res.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length <= prefixLen) continue;
            var nulIdx = line.IndexOf('\0', prefixLen);
            if (nulIdx <= prefixLen) continue;

            var metaPath = line[prefixLen..nulIdx];
            if (!metaPath.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
            var assetPath = metaPath[..^5];
            var content = line[(nulIdx + 1)..];

            if (content.StartsWith("guid:", StringComparison.Ordinal))
            {
                var guid = content["guid:".Length..].Trim().ToLowerInvariant();
                if (UnityMetaFileHelper.IsValidGuid(guid))
                    rawGuids[assetPath] = guid;
            }
            else if (content.StartsWith("folderAsset:", StringComparison.Ordinal))
            {
                var val = content["folderAsset:".Length..].Trim();
                if (val.Equals("yes", StringComparison.OrdinalIgnoreCase) || val.Equals("true", StringComparison.OrdinalIgnoreCase))
                    folders.Add(assetPath);
            }
        }

        foreach (var (assetPath, guid) in rawGuids.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            var metaPath = $"{assetPath}.meta";
            if (folders.Contains(assetPath) || !tree.ContainsKey(assetPath))
            {
                index.OwnedTreePaths.Add(metaPath);
                index.FolderGuidByPath[assetPath] = guid;
            }
            else if (index.AssetPathByFileGuid.TryAdd(guid, assetPath))
            {
                index.OwnedTreePaths.Add(metaPath);
                index.OwnedTreePaths.Add(assetPath);
            }
        }

        // Prevent any folder or orphan .meta under Assets/ (even without a valid guid line) from leaking into nonGuidPaths.
        foreach (var path in tree.Keys)
        {
            if (path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) &&
                path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            {
                var assetPath = path[..^5];
                if (!tree.ContainsKey(assetPath))
                    index.OwnedTreePaths.Add(path);
            }
        }

        return index;
    }

    public static async Task<string> ResolveLfsObjectsDirAsync(
        GitRepoClient git,
        string targetDir,
        CancellationToken cancellationToken)
    {
        var configuredStorage = await git.TryGetConfigAsync("lfs.storage", cancellationToken);
        if (!string.IsNullOrWhiteSpace(configuredStorage))
        {
            var resolvedStorage = await WslInterop.ResolveHostPathAsync(configuredStorage.Trim(), cancellationToken);
            var fullStorage = Path.IsPathRooted(resolvedStorage)
                ? Path.GetFullPath(resolvedStorage)
                : Path.GetFullPath(resolvedStorage, targetDir);
            return Path.Combine(fullStorage, "objects");
        }

        var rawCommonDir = (await git.RunAsync(["rev-parse", "--git-common-dir"], cancellationToken: cancellationToken)).Trim();
        var resolvedCommon = await WslInterop.ResolveHostPathAsync(rawCommonDir, cancellationToken);
        var fullCommon = Path.IsPathRooted(resolvedCommon)
            ? Path.GetFullPath(resolvedCommon)
            : Path.GetFullPath(resolvedCommon, targetDir);
        return Path.Combine(fullCommon, "lfs", "objects");
    }

    public static async Task<HashSet<string>> FindLfsPointerOidsAsync(
        LfsResolutionContext ctx,
        IEnumerable<string> blobOids,
        CancellationToken cancellationToken)
    {
        var lfsOids = new HashSet<string>(StringComparer.Ordinal);
        var distinctOids = blobOids.Distinct(StringComparer.Ordinal).ToList();
        if (distinctOids.Count == 0)
            return lfsOids;

        var checkInput = string.Join('\n', distinctOids) + "\n";
        var checkOutput = await ctx.Git.RunAsync(
            ["cat-file", "--batch-check=%(objectname) %(objectsize)"],
            standardInput: checkInput,
            cancellationToken: cancellationToken);

        var smallOids = new List<string>();
        foreach (var rawLine in checkOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd('\r');
            var spaceIdx = line.IndexOf(' ');
            if (spaceIdx <= 0)
                continue;

            var oid = line[..spaceIdx];
            if (long.TryParse(line[(spaceIdx + 1)..], out var size) && size is >= 0 and <= 1024)
                smallOids.Add(oid);
        }

        if (smallOids.Count == 0)
            return lfsOids;

        var batchInput = Encoding.UTF8.GetBytes(string.Join('\n', smallOids) + "\n");
        var (exitCode, batchBytes, stderr) = await RunGitBinaryWithInputAsync(
            ctx.TargetDir,
            ["cat-file", "--batch"],
            batchInput,
            timeout: TimeSpan.FromMinutes(5),
            cancellationToken);
        if (exitCode != 0)
            throw new InvalidOperationException($"git cat-file --batch failed (exit {exitCode}): {stderr.Trim()}");

        var pos = 0;
        while (pos < batchBytes.Length)
        {
            var lfIdx = Array.IndexOf(batchBytes, (byte)'\n', pos);
            if (lfIdx < 0)
                break;

            var headerEnd = lfIdx > pos && batchBytes[lfIdx - 1] == (byte)'\r' ? lfIdx - 1 : lfIdx;
            var header = Encoding.ASCII.GetString(batchBytes, pos, headerEnd - pos);
            pos = lfIdx + 1;

            var parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 || !string.Equals(parts[1], "blob", StringComparison.Ordinal))
                continue;

            if (!int.TryParse(parts[2], out var size) || size < 0 || pos + size > batchBytes.Length)
                break;

            if (LfsArchiveService.IsLfsPointer(batchBytes.AsSpan(pos, size)))
                lfsOids.Add(parts[0]);

            pos += size;
            if (pos + 1 < batchBytes.Length && batchBytes[pos] == (byte)'\r' && batchBytes[pos + 1] == (byte)'\n')
                pos += 2;
            else if (pos < batchBytes.Length && batchBytes[pos] == (byte)'\n')
                pos++;
        }

        return lfsOids;
    }

    public static async Task<ResolvedBlobPayload> TryResolveBlobPayloadAsync(
        LfsResolutionContext ctx,
        string blobOid,
        CancellationToken cancellationToken)
    {
        var raw = await ctx.Git.RunBinaryAsync(["cat-file", "blob", blobOid], cancellationToken: cancellationToken);
        if (!LfsArchiveService.TryParseLfsPointerOid(raw, out var sha256))
            return new ResolvedBlobPayload(raw, Resolved: true, WasLfsPointer: false);

        var cachePath = Path.Combine(ctx.LfsObjectsDir, sha256[..2], sha256[2..4], sha256);
        if (File.Exists(cachePath))
        {
            var cached = await File.ReadAllBytesAsync(cachePath, cancellationToken);
            return new ResolvedBlobPayload(cached, Resolved: true, WasLfsPointer: true);
        }

        var smudged = await TryRunGitLfsSmudgeAsync(ctx.TargetDir, raw, sha256, cancellationToken);
        return smudged is not null
            ? new ResolvedBlobPayload(smudged, Resolved: true, WasLfsPointer: true)
            : new ResolvedBlobPayload(raw, Resolved: false, WasLfsPointer: true);
    }

    public static async Task<bool> TryMaterializeLfsPointerToFileAsync(
        LfsResolutionContext ctx,
        string blobOid,
        string fullDestPath,
        CancellationToken cancellationToken)
    {
        var raw = await ctx.Git.RunBinaryAsync(["cat-file", "blob", blobOid], cancellationToken: cancellationToken);
        if (!LfsArchiveService.TryParseLfsPointerOid(raw, out var sha256))
            return false;

        var parentDir = Path.GetDirectoryName(fullDestPath);
        var cachePath = Path.Combine(ctx.LfsObjectsDir, sha256[..2], sha256[2..4], sha256);
        if (File.Exists(cachePath))
        {
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);
            File.Copy(cachePath, fullDestPath, overwrite: true);
            return true;
        }

        var smudged = await TryRunGitLfsSmudgeAsync(ctx.TargetDir, raw, sha256, cancellationToken);
        if (smudged is null)
            return false;

        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);
        await File.WriteAllBytesAsync(fullDestPath, smudged, cancellationToken);
        return true;
    }

    public static async Task<byte[]?> TryRunGitLfsSmudgeAsync(
        string targetDir,
        byte[] pointerBytes,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        try
        {
            var (exitCode, stdout, _) = await RunGitBinaryWithInputAsync(
                targetDir,
                ["lfs", "smudge"],
                pointerBytes,
                timeout: TimeSpan.FromSeconds(15),
                cancellationToken);

            if (exitCode != 0 || LfsArchiveService.IsLfsPointer(stdout))
                return null;

            var actualSha = Convert.ToHexStringLower(SHA256.HashData(stdout));
            return string.Equals(actualSha, expectedSha256, StringComparison.Ordinal)
                ? stdout
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    public static async Task<bool> BlobsHaveSamePayloadAsync(
        LfsResolutionContext ctx,
        TreeBlob? left,
        TreeBlob? right,
        CancellationToken cancellationToken)
    {
        if (string.Equals(left?.Oid, right?.Oid, StringComparison.Ordinal))
            return true;
        if (left is null || right is null)
            return false;

        var leftPayload = await TryResolveBlobPayloadAsync(ctx, left.Value.Oid, cancellationToken);
        var rightPayload = await TryResolveBlobPayloadAsync(ctx, right.Value.Oid, cancellationToken);
        return leftPayload.Resolved && rightPayload.Resolved && leftPayload.Bytes.AsSpan().SequenceEqual(rightPayload.Bytes);
    }

    public static async Task<HashSet<string>> CheckLfsFilteredPathsAsync(
        GitRepoClient git,
        IEnumerable<string> paths,
        StringComparer pathComparer,
        CancellationToken cancellationToken)
    {
        var lfsPaths = new HashSet<string>(pathComparer);
        var pathList = paths.Where(static p => !p.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)).ToList();
        if (pathList.Count == 0)
            return lfsPaths;

        var stdin = string.Join('\0', pathList) + "\0";
        var output = await git.RunAsync(
            ["check-attr", "filter", "-z", "--stdin"],
            standardInput: stdin,
            cancellationToken: cancellationToken);
        var parts = output.Split('\0');
        for (var i = 0; i + 2 < parts.Length; i += 3)
        {
            if (string.Equals(parts[i + 1], "filter", StringComparison.Ordinal) &&
                string.Equals(parts[i + 2], "lfs", StringComparison.Ordinal))
            {
                lfsPaths.Add(parts[i]);
            }
        }

        return lfsPaths;
    }

    public static async Task<string> HashObjectAsync(
        string targetDir,
        byte[] content,
        CancellationToken cancellationToken)
    {
        var (exitCode, stdout, stderr) = await RunGitBinaryWithInputAsync(
            targetDir,
            ["hash-object", "-w", "--stdin"],
            content,
            timeout: TimeSpan.FromMinutes(2),
            cancellationToken);
        if (exitCode != 0)
            throw new InvalidOperationException($"git hash-object -w --stdin failed (exit {exitCode}): {stderr.Trim()}");

        return Encoding.ASCII.GetString(stdout).Trim();
    }

    public static Task ForceRemoveFromIndexAsync(
        GitRepoClient git,
        IEnumerable<string> paths,
        CancellationToken cancellationToken) =>
        git.RunAsync(
            ["update-index", "--force-remove", "-z", "--stdin"],
            standardInput: string.Join('\0', paths) + "\0",
            cancellationToken: cancellationToken);

    public static Task StagePathsWithFiltersAsync(
        GitRepoClient git,
        IEnumerable<string> paths,
        CancellationToken cancellationToken)
    {
        var addStdin = string.Join('\0', paths.OrderBy(static p => p, StringComparer.Ordinal)) + "\0";
        return git.RunAsync(
            ["add", "-f", "--pathspec-from-file=-", "--pathspec-file-nul"],
            standardInput: addStdin,
            cancellationToken: cancellationToken);
    }

    public static async Task UpdateIndexAndCheckoutAsync(
        GitRepoClient git,
        IReadOnlyDictionary<string, TreeBlob> blobs,
        CancellationToken cancellationToken)
    {
        var (indexInfo, nulPaths) = BuildIndexAndNulPathInputs(blobs);
        await git.RunAsync(["update-index", "--index-info"], standardInput: indexInfo, cancellationToken: cancellationToken);
        await git.RunAsync(["checkout-index", "-f", "-u", "-z", "--stdin"], standardInput: nulPaths, cancellationToken: cancellationToken);
    }

    public static async Task RenormalizePlainBlobsAsync(
        GitRepoClient git,
        IReadOnlyDictionary<string, TreeBlob> blobs,
        CancellationToken cancellationToken)
    {
        var (indexInfo, nulPaths) = BuildIndexAndNulPathInputs(blobs);
        await git.RunAsync(["update-index", "--index-info"], standardInput: indexInfo, cancellationToken: cancellationToken);
        await git.RunAsync(
            ["-c", "filter.lfs.smudge=", "-c", "filter.lfs.process=", "-c", "filter.lfs.required=false", "checkout-index", "-f", "-u", "-z", "--stdin"],
            standardInput: nulPaths,
            cancellationToken: cancellationToken);
        await git.RunAsync(
            ["add", "-f", "--renormalize", "--pathspec-from-file=-", "--pathspec-file-nul"],
            standardInput: nulPaths,
            cancellationToken: cancellationToken);
    }

    public static async Task WriteConflictStagesAsync(
        LfsResolutionContext ctx,
        IReadOnlyDictionary<string, ConflictIndexStages> conflictStages,
        CancellationToken cancellationToken)
    {
        var stageInfo = new StringBuilder(conflictStages.Count * 180);
        foreach (var (relPath, stages) in conflictStages.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            stageInfo.Append("0 0000000000000000000000000000000000000000 0\t").Append(relPath).Append('\n');
            await AppendStageLineAsync(stageInfo, ctx.TargetDir, relPath, 1, stages.Base, stages.BaseSmudged, cancellationToken);
            await AppendStageLineAsync(stageInfo, ctx.TargetDir, relPath, 2, stages.Ours, stages.OursSmudged, cancellationToken);
            await AppendStageLineAsync(stageInfo, ctx.TargetDir, relPath, 3, stages.Theirs, stages.TheirsSmudged, cancellationToken);
        }

        await ctx.Git.RunAsync(["update-index", "--index-info"], standardInput: stageInfo.ToString(), cancellationToken: cancellationToken);
    }

    private static async Task AppendStageLineAsync(
        StringBuilder stageInfo,
        string targetDir,
        string relPath,
        int stageNumber,
        TreeBlob? blob,
        byte[]? smudgedBytes,
        CancellationToken cancellationToken)
    {
        if (blob is not { } b)
            return;

        var oid = smudgedBytes is { } bytes
            ? await HashObjectAsync(targetDir, bytes, cancellationToken)
            : b.Oid;
        stageInfo.Append(b.Mode).Append(' ').Append(oid).Append(' ').Append(stageNumber).Append('\t').Append(relPath).Append('\n');
    }

    private static (string IndexInfo, string NulPaths) BuildIndexAndNulPathInputs(IReadOnlyDictionary<string, TreeBlob> blobs)
    {
        var indexInfo = new StringBuilder(blobs.Count * 96);
        var nulPaths = new StringBuilder(blobs.Count * 48);
        foreach (var (relPath, blob) in blobs.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            indexInfo.Append(blob.Mode).Append(" blob ").Append(blob.Oid).Append('\t').Append(relPath).Append('\n');
            nulPaths.Append(relPath).Append('\0');
        }

        return (indexInfo.ToString(), nulPaths.ToString());
    }

    private static async Task<(int ExitCode, byte[] StandardOutput, string StandardError)> RunGitBinaryWithInputAsync(
        string targetDir,
        IReadOnlyList<string> args,
        byte[] standardInput,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        var fullTarget = Path.GetFullPath(targetDir);
        var resolvedTarget = Directory.Exists(fullTarget)
            ? new DirectoryInfo(fullTarget).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? fullTarget
            : fullTarget;
        var useWindowsGit = OperatingSystem.IsLinux() && resolvedTarget.StartsWith("/mnt/", StringComparison.Ordinal);
        var gitExe = useWindowsGit ? "git.exe" : "git";
        var repoArg = useWindowsGit ? await WslInterop.ToWindowsPathAsync(resolvedTarget, cancellationToken) : fullTarget;

        var fullArgs = new List<string>(args.Count + 6)
        {
            "-C", repoArg,
            "-c", "core.quotepath=false",
            "-c", "core.longpaths=true",
        };
        fullArgs.AddRange(args);

        var res = await WslInterop.RunExeBinaryAsync(
            gitExe,
            fullArgs,
            isWindowsExe: useWindowsGit,
            workingDirectory: useWindowsGit ? null : fullTarget,
            standardInput: PipeSource.FromBytes(standardInput),
            timeout: timeout,
            validation: CommandResultValidation.None,
            cancellationToken: cancellationToken);

        return (res.ExitCode, res.StandardOutput, res.StandardError);
    }
}
