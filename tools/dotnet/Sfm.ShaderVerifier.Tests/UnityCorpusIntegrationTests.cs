using System.Collections.Concurrent;
using Xunit;

namespace Sfm.ShaderVerifier.Tests;

[Trait("Category", "UnityCorpus")]
public sealed class UnityCorpusIntegrationTests
{
    [Fact]
    public void DefaultUnityVersionPassesGraphicsComputeCorpusAndCatchesNegatives()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Direct3D 11 WARP corpus tests require Windows.");

        var unityDir = UnityCorpusHarness.TryResolveDefaultUnityDir();
        Assert.SkipUnless(unityDir is not null, "No Unity Editor configured in game.local.yaml.");

        var result = UnityCorpusHarness.RunVersionSuite(unityDir, runNegatives: true);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{result.UnityVersion} ({result.ProtocolName}): {result.Positives.Count} positive, {result.Negatives.Count} negative");
        AssertVersionResult(result, expectNegatives: true);
    }

    [Fact]
    public void AllInstalledUnityVersionsPassGraphicsComputeCorpus()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Direct3D 11 WARP corpus tests require Windows.");
        Assert.SkipUnless(
            string.Equals(Environment.GetEnvironmentVariable("SFM_TEST_ALL_UNITY_VERSIONS"), "1", StringComparison.Ordinal),
            "Set SFM_TEST_ALL_UNITY_VERSIONS=1 to run the full multi-version Unity corpus.");

        var unityDirs = UnityCorpusHarness.DiscoverInstalledUnityDirs();
        Assert.NotEmpty(unityDirs);

        var negativeDirs = SelectNegativeCheckDirs(unityDirs);
        var results = new ConcurrentDictionary<string, UnityVersionCorpusResult>(StringComparer.OrdinalIgnoreCase);

        Parallel.ForEach(
            unityDirs,
            new ParallelOptions { MaxDegreeOfParallelism = 3 },
            unityDir =>
            {
                var runNegatives = negativeDirs.Contains(unityDir);
                results[unityDir] = UnityCorpusHarness.RunVersionSuite(unityDir, runNegatives);
            });

        var failures = new List<string>();
        foreach (var unityDir in unityDirs)
        {
            var result = results[unityDir];
            var expectNegatives = negativeDirs.Contains(unityDir);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{result.UnityVersion} ({result.ProtocolName}): {result.Positives.Count} positive, {result.Negatives.Count} negative");
            CollectFailures(result, expectNegatives, failures);
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static HashSet<string> SelectNegativeCheckDirs(IReadOnlyList<string> unityDirs)
    {
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var defaultDir = UnityCorpusHarness.TryResolveDefaultUnityDir();
        if (defaultDir is not null && unityDirs.Contains(defaultDir, StringComparer.OrdinalIgnoreCase))
            selected.Add(defaultDir);
        else
            selected.Add(unityDirs[0]);

        selected.Add(unityDirs[^1]);
        return selected;
    }

    private static void AssertVersionResult(UnityVersionCorpusResult result, bool expectNegatives)
    {
        var failures = new List<string>();
        CollectFailures(result, expectNegatives, failures);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static void CollectFailures(
        UnityVersionCorpusResult result,
        bool expectNegatives,
        List<string> failures)
    {
        var header = $"[{result.UnityVersion} ({result.ProtocolName})]";

        if (result.Positives.Count != UnityCorpusHarness.PositiveCaseCount)
        {
            failures.Add(
                $"{header} Expected {UnityCorpusHarness.PositiveCaseCount} positive cases, got {result.Positives.Count}.");
        }

        foreach (var c in result.Positives)
        {
            if (!c.Passed)
                failures.Add($"{header} POSITIVE FAIL {c.CaseId}: {string.Join(" | ", c.Errors)}");
        }

        if (!expectNegatives)
            return;

        if (result.Negatives.Count != UnityCorpusHarness.NegativeCaseCount)
        {
            failures.Add(
                $"{header} Expected {UnityCorpusHarness.NegativeCaseCount} negative cases, got {result.Negatives.Count}.");
        }

        foreach (var n in result.Negatives)
        {
            if (!n.CaughtAsExpected || n.Errors.Count == 0)
            {
                failures.Add(
                    $"{header} NEGATIVE MISSED {n.CaseId}: caught={n.CaughtAsExpected}, errors={n.Errors.Count} ({string.Join(" | ", n.Errors)})");
            }
        }
    }
}
