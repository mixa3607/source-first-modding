using CliWrap;
using CliWrap.Buffered;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class CommandRegistrationTests
{
    [Fact]
    public async Task RootHelpListsEachCommandGroupOnce()
    {
        var help = await Cli.Wrap("dotnet")
            .WithArguments([typeof(Program).Assembly.Location, "--help",])
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

        // System.CommandLine help is routed to stderr by Program.Main.
        var lines = help.StandardError.Split('\n').Select(line => line.TrimStart()).ToArray();
        Assert.Single(lines, line => line.StartsWith("profile ", StringComparison.Ordinal));
        Assert.Single(lines, line => line.StartsWith("lfs ", StringComparison.Ordinal));
        Assert.Single(lines, line => line.StartsWith("lower ", StringComparison.Ordinal));
        Assert.Single(lines, line => line.StartsWith("polish ", StringComparison.Ordinal));
        Assert.Single(lines, line => line.StartsWith("reconstruct ", StringComparison.Ordinal));
        Assert.Single(lines, line => line.StartsWith("unity ", StringComparison.Ordinal));
    }
}
