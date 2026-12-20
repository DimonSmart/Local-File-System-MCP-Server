using LocalFileSystemMcpServer.CommandLine;
using LocalFileSystemMcpServer.FileSystem;

namespace LocalFileSystemMcpServer.Tests;

public sealed class ServerRootTests
{
    [Fact]
    public void RootArgumentIsRequired()
    {
        var exception = Assert.Throws<ServerStartupException>(() => ServerOptions.Parse([]));

        Assert.Contains("Specify either --root", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesAbsoluteRoot()
    {
        using var directory = new TemporaryDirectory();

        var root = ServerRoot.Resolve(directory.RootPath);

        Assert.Equal(System.IO.Path.GetFullPath(directory.RootPath), root.Path);
    }

    [Fact]
    public void ResolvesRelativeRootAgainstWorkingDirectory()
    {
        using var directory = new TemporaryDirectory();
        var childPath = Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "project")).FullName;

        var root = ServerRoot.Resolve("project", directory.RootPath);

        Assert.Equal(childPath, root.Path);
    }

    [Fact]
    public void RejectsMissingRootWithActionableError()
    {
        using var directory = new TemporaryDirectory();

        var exception = Assert.Throws<ServerStartupException>(() =>
            ServerRoot.Resolve(System.IO.Path.Combine(directory.RootPath, "missing")));

        Assert.Contains("does not exist", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("existing accessible directory", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsFileAsRoot()
    {
        using var directory = new TemporaryDirectory();
        var filePath = System.IO.Path.Combine(directory.RootPath, "file.txt");
        File.WriteAllText(filePath, "content");

        var exception = Assert.Throws<ServerStartupException>(() => ServerRoot.Resolve(filePath));

        Assert.Contains("file, not a directory", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsInvalidRootPath()
    {
        var exception = Assert.Throws<ServerStartupException>(() => ServerRoot.Resolve("invalid\0path"));

        Assert.Contains("is invalid", exception.Message, StringComparison.Ordinal);
    }
}
