using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sfm.Common.Services;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Commands.GameProfiles;
using Sfm.Tools.Services.GameProfiles;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class ProfileExeArgsTests
{
    [Fact]
    public void QuoteWindowsArgumentAndPowerShellEscape_HandleEdgeCasesAndRejectControlChars()
    {
        Assert.Equal("-screen-width", WslInterop.QuoteWindowsArgument("-screen-width"));
        Assert.Equal("\"\"", WslInterop.QuoteWindowsArgument(""));
        Assert.Equal("\"C:\\My Logs\\player.log\"", WslInterop.QuoteWindowsArgument(@"C:\My Logs\player.log"));
        Assert.Equal("\"C:\\My Logs\\\\\"", WslInterop.QuoteWindowsArgument(@"C:\My Logs\"));
        Assert.Equal("\"say \\\"hi\\\"\"", WslInterop.QuoteWindowsArgument("say \"hi\""));
        Assert.Equal("\"a\\\\\\\"b\"", WslInterop.QuoteWindowsArgument("a\\\"b"));

        var joined = WslInterop.JoinWindowsArguments(["-screen-width", "1280", "-logFile", @"D:\Game Logs\orig.log"]);
        Assert.Equal("-screen-width 1280 -logFile \"D:\\Game Logs\\orig.log\"", joined);

        // Windows PowerShell 5.1 treats U+2018..U+201B as single-quote delimiters alongside ASCII '.
        Assert.Equal(
            "a''b\u2018\u2018c\u2019\u2019d\u201A\u201Ae\u201B\u201Bf",
            WslInterop.EscapePowerShellSingleQuoted("a'b\u2018c\u2019d\u201Ae\u201Bf"));

        Assert.Throws<ArgumentException>(() => WslInterop.QuoteWindowsArgument("bad\narg"));
        Assert.Throws<ArgumentException>(() => WslInterop.QuoteWindowsArgument("bad\rarg"));
        Assert.Throws<ArgumentException>(() => WslInterop.QuoteWindowsArgument("bad\0arg"));
    }

    [Fact]
    public void ProfileLoader_ReadsAndValidatesExeArgs()
    {
        var repo = Directory.CreateTempSubdirectory("sfm-exeargs-").FullName;
        try
        {
            var profileDir = Path.Combine(repo, "profiles", "windowed");
            Directory.CreateDirectory(profileDir);
            var loader = new ProfileLoader(
                new CommandFileManager(NullLogger<CommandFileManager>.Instance),
                new SerializationService(NullLogger<SerializationService>.Instance),
                NullLogger<ProfileLoader>.Instance);

            File.WriteAllText(Path.Combine(profileDir, "profile.yaml"), """
                exeArgs:
                  - -screen-width
                  - 1280
                  - -screen-fullscreen
                  - 0
                  - true
                layers:
                  - name: original
                    root: /original/files
                    operations:
                      - { mode: copy, path: / }
                """);

            var loaded = loader.Load(repo, profileDir);
            Assert.Equal(["-screen-width", "1280", "-screen-fullscreen", "0", "true"], loaded.ExeArgs);

            File.WriteAllText(Path.Combine(profileDir, "profile.yaml"), """
                exeArgs: []
                layers:
                  - name: original
                    root: /original/files
                    operations:
                      - { mode: copy, path: / }
                """);
            Assert.Empty(loader.Load(repo, profileDir).ExeArgs);

            foreach (var badYaml in new[]
            {
                "exeArgs:\n  - -screen-width\n  - null\nlayers:\n  - name: original\n    root: /original/files\n    operations:\n      - { mode: copy, path: / }\n",
                "exeArgs:\n  - { nested: true }\nlayers:\n  - name: original\n    root: /original/files\n    operations:\n      - { mode: copy, path: / }\n",
                "exeArgs:\n  - \"line1\\nline2\"\nlayers:\n  - name: original\n    root: /original/files\n    operations:\n      - { mode: copy, path: / }\n",
            })
            {
                File.WriteAllText(Path.Combine(profileDir, "profile.yaml"), badYaml);
                Assert.Throws<ArgumentException>(() => loader.Load(repo, profileDir));
            }
        }
        finally
        {
            Directory.Delete(repo, true);
        }
    }

    [Fact]
    public void ProfileRunCommand_ParsesDoubleDashOverrideAndRejectsMisplacedTokens()
    {
        var root = new RootCommand();
        var services = new ServiceCollection();
        CommandRegistration.Register(root, services);

        var runCmd = root.Subcommands.Single(c => c.Name == "profile").Subcommands.Single(c => c.Name == "run");
        var pathArg = (Argument<string>)runCmd.Arguments.Single(a => a.Name == "path");
        var outputOpt = (Option<string>)runCmd.Options.Single(o => o.Name == "--output");

        var noOverride = root.Parse(["profile", "run", "profiles/vanilla"]);
        Assert.Empty(noOverride.Errors);
        Assert.True(CommandRegistration.TryExtractExeArgsOverride(noOverride, pathArg, out var noOverrideArgs, out _));
        Assert.Null(noOverrideArgs);

        var bareDash = root.Parse(["profile", "run", "profiles/vanilla", "--"]);
        Assert.Empty(bareDash.Errors);
        Assert.True(CommandRegistration.TryExtractExeArgsOverride(bareDash, pathArg, out var bareDashArgs, out _));
        Assert.NotNull(bareDashArgs);
        Assert.Empty(bareDashArgs);

        var withArgs = root.Parse(["profile", "run", "profiles/vanilla", "-o", "out.json", "--", "-screen-width", "1280", "-o", "game-opt", "--help"]);
        Assert.Empty(withArgs.Errors);
        Assert.Equal("out.json", withArgs.GetValue(outputOpt));
        Assert.True(CommandRegistration.TryExtractExeArgsOverride(withArgs, pathArg, out var withOverrideArgs, out _));
        Assert.Equal(["-screen-width", "1280", "-o", "game-opt", "--help"], withOverrideArgs);

        foreach (var badArgs in new[]
        {
            new[] { "profile", "run", "profiles/vanilla", "-screen-width", "1280" },
            new[] { "profile", "run", "profiles/vanilla", "--outpt", "out.json", "--", "-screen-width", "1280" },
            new[] { "profile", "run", "--", "profiles/vanilla" },
            new[] { "profile", "run", "--", "profiles/vanilla", "-screen-width", "1280" },
            new[] { "profile", "run", "-o", "out.json", "--", "profiles/vanilla" },
            new[] { "profile", "run", "profiles/vanilla", "--typo", "--", "-flag" },
        })
        {
            var parsed = root.Parse(badArgs);
            Assert.False(CommandRegistration.TryExtractExeArgsOverride(parsed, pathArg, out _, out var err));
            Assert.NotNull(err);
        }
    }

    [Fact]
    public async Task ProfileRun_RejectsInvalidCliExeArgsBeforeSyncingFiles()
    {
        var repo = Directory.CreateTempSubdirectory("sfm-exeargs-run-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(repo, "original/files"));
            Directory.CreateDirectory(Path.Combine(repo, "profiles/test"));
            File.WriteAllText(Path.Combine(repo, "game.yaml"), "game:\n  exeName: TestGame\n  scriptingBackend: il2cpp\n");
            File.WriteAllText(Path.Combine(repo, "original/files/asset"), "original");
            File.WriteAllText(Path.Combine(repo, "profiles/test/profile.yaml"), """
                layers:
                  - name: original
                    root: /original/files
                    operations:
                      - { mode: copy, path: / }
                """);

            var exitCode = await Program.Main(["profile", "run", Path.Combine(repo, "profiles/test"), "--", "bad\narg"]);
            Assert.Equal(2, exitCode);
            Assert.False(Directory.Exists(Path.Combine(repo, "profiles/test/.run")));
        }
        finally
        {
            Directory.Delete(repo, true);
        }
    }
}
