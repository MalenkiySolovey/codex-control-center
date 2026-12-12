using CodexSwitcher.Core.Tests.TestSupport;
using CodexSwitcher.Infra.Codex.Runtime;

namespace CodexSwitcher.Core.Tests;

public sealed class CodexWorkspaceCopyPublicationTests
{
    [Fact]
    public void PublicationMovesThePreparedHomeWithoutChangingTheSource()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var original = temp.Combine("source.txt");
        File.WriteAllText(original, "source");
        var destination = temp.Combine("destination");
        var copy = CodexWorkspaceCopyPublication.Begin(destination);
        string? batch = null;
        copy.Prepare((staging, path) =>
        {
            batch = staging;
            Assert.Equal(destination, path);
            StageMarker(staging);
        });

        Assert.False(Directory.Exists(destination));
        copy.Publish();

        Assert.Equal("project", File.ReadAllText(Path.Combine(destination, "marker")));
        Assert.Equal("source", File.ReadAllText(original));
        Assert.False(Directory.Exists(batch));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LateDestinationCollisionDoesNotOverwriteOrMerge(bool directory)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var destination = temp.Combine("destination");
        var copy = CodexWorkspaceCopyPublication.Begin(destination);
        string? prepared = null;
        copy.Prepare((staging, _) => prepared = StageMarker(staging));
        var winner = directory ? Path.Combine(Directory.CreateDirectory(destination).FullName, "winner") : destination;
        File.WriteAllText(winner, "unrelated data");

        Assert.Throws<IOException>(() => copy.Publish());

        Assert.Equal("unrelated data", File.ReadAllText(winner));
        Assert.True(File.Exists(prepared));
        if (directory) Assert.Single(Directory.EnumerateFileSystemEntries(destination));
    }

    [Fact]
    public void InterruptedPreparationCannotPublishPartialContent()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var destination = temp.Combine("destination");
        var copy = CodexWorkspaceCopyPublication.Begin(destination);

        Assert.Throws<OperationCanceledException>(() => copy.Prepare((staging, _) =>
        {
            StageMarker(staging);
            throw new OperationCanceledException();
        }));
        Assert.Throws<InvalidOperationException>(() => copy.Publish());
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public void CancellationBeforeTheMoveKeepsTheDestinationAbsent()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var destination = temp.Combine("destination");
        var copy = CodexWorkspaceCopyPublication.Begin(destination);
        string? prepared = null;
        copy.Prepare((staging, _) => prepared = StageMarker(staging));

        Assert.Throws<OperationCanceledException>(() => copy.Publish(new CancellationToken(canceled: true)));

        Assert.False(Directory.Exists(destination));
        Assert.True(File.Exists(prepared));
    }

    [Fact]
    public void PublicationRefusesStagingContainingRawSnapshots()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var destination = temp.Combine("destination");
        var copy = CodexWorkspaceCopyPublication.Begin(destination);
        copy.Prepare((staging, _) =>
        {
            StageMarker(staging);
            Directory.CreateDirectory(Path.Combine(staging, "snapshots"));
        });

        Assert.Throws<InvalidDataException>(() => copy.Publish());
        Assert.False(Directory.Exists(destination));
    }

    private static string StageMarker(string staging)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(staging, CodexWorkspaceCopyPublication.WorkspaceDirectoryName));
        var marker = Path.Combine(workspace.FullName, "marker");
        File.WriteAllText(marker, "project");
        return marker;
    }
}
