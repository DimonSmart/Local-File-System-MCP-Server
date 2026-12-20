using LocalFileSystemMcpServer.FileSystem;
using LocalFileSystemMcpServer.Search;

namespace LocalFileSystemMcpServer.Tests;

public sealed class GlobSearchOperationsTests
{
    [Fact]
    public void MatchesGlobPatternsFromStartingDirectoryAndReturnsRootRelativePaths()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "src", "nested"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "src", "a.cs"), "a");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "src", "nested", "b.cs"), "b");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "src", "nested", "c.txt"), "c");

        var result = CreateOperations(directory.RootPath).Search(
            "**/*.cs",
            startDirectory: "src",
            respectGitIgnore: false);

        Assert.Equal(new[] { "src/a.cs", "src/nested/b.cs" }, result.Paths);
        Assert.False(result.Truncated);
    }

    [Fact]
    public void AppliesNestedGitIgnoreRulesExclusionsAndResultLimit()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "nested"));
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "ignored"));
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "skip"));
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "visible"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, ".gitignore"), "ignored/\n*.tmp\nnested/*.txt\n");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "nested", ".gitignore"), "!keep.txt\n");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "nested", "keep.txt"), "keep");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "nested", "secret.txt"), "secret");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "ignored", "hidden.txt"), "hidden");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "skip", "excluded.txt"), "excluded");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "visible", "one.txt"), "one");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "visible", "two.txt"), "two");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "visible", "notes.tmp"), "temp");

        var result = CreateOperations(directory.RootPath).Search(
            "**/*.txt",
            excludePatterns: ["skip/"],
            resultLimit: 2);

        Assert.Equal(new[] { "nested/keep.txt", "visible/one.txt" }, result.Paths);
        Assert.True(result.Truncated);
    }

    [Fact]
    public void RejectsEscapingStartPathsAndPatternsAndDoesNotTraverseLinks()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "visible.txt"), "inside");
        File.WriteAllText(System.IO.Path.Combine(outside, "secret.txt"), "outside");
        Directory.CreateSymbolicLink(System.IO.Path.Combine(directory.RootPath, "outside-link"), outside);
        var operations = CreateOperations(directory.RootPath);

        var traversal = Assert.Throws<FileSystemOperationException>(() => operations.Search("../outside/*.txt"));
        var link = Assert.Throws<FileSystemOperationException>(() => operations.Search("**/*.txt", startDirectory: "outside-link"));
        var absolute = Assert.Throws<FileSystemOperationException>(() => operations.Search(System.IO.Path.Combine(outside, "*.txt")));
        var invalidLimit = Assert.Throws<FileSystemOperationException>(() => operations.Search("**/*.txt", resultLimit: 0));
        var matches = operations.Search("**/*.txt", respectGitIgnore: false);

        Assert.Equal("path_outside_root", traversal.Code);
        Assert.Equal("path_outside_root", link.Code);
        Assert.Equal("invalid_pattern", absolute.Code);
        Assert.Equal("invalid_result_limit", invalidLimit.Code);
        Assert.Equal(new[] { "visible.txt" }, matches.Paths);
    }

    [Fact]
    public void RejectsWindowsJunctionEscapeAndDoesNotTraverseIt()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside-junction-target");
        File.WriteAllText(System.IO.Path.Combine(outside, "secret.txt"), "outside");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "visible.txt"), "inside");
        var junction = System.IO.Path.Combine(directory.RootPath, "outside-junction");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junction}\" \"{outside}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        }) ?? throw new InvalidOperationException("Could not create the junction test process.");
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"Could not create a test junction: {process.StandardError.ReadToEnd()} {process.StandardOutput.ReadToEnd()}");

        try
        {
            var operations = CreateOperations(directory.RootPath);
            var matches = operations.Search("**/*.txt", respectGitIgnore: false);
            var exception = Assert.Throws<FileSystemOperationException>(
                () => operations.Search("**/*.txt", startDirectory: "outside-junction", respectGitIgnore: false));

            Assert.Equal(new[] { "visible.txt" }, matches.Paths);
            Assert.Equal("path_outside_root", exception.Code);
        }
        finally
        {
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction);
            }
        }
    }

    private static GlobSearchOperations CreateOperations(string rootPath)
    {
        var root = ServerRoot.Resolve(rootPath);
        return new GlobSearchOperations(root, new RootedPathResolver(root));
    }
}
