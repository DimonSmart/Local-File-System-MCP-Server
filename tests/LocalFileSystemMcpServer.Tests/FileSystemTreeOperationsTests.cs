using LocalFileSystemMcpServer.FileSystem;

namespace LocalFileSystemMcpServer.Tests;

public sealed class FileSystemTreeOperationsTests
{
    [Fact]
    public void ReturnsRootRelativeEntriesFromStartingDirectoryAtRequestedDepth()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "src", "nested"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "src", "a.txt"), "a");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "src", "nested", "child.cs"), "child");
        var operations = CreateOperations(directory.RootPath);

        var shallow = operations.Tree(startDirectory: "src", maxDepth: 1);
        var deep = operations.Tree(startDirectory: "src", maxDepth: 2);
        var empty = operations.Tree(startDirectory: "src", maxDepth: 0);

        Assert.Equal(new[] { "src/a.txt", "src/nested" }, shallow.Entries.Select(entry => entry.Path));
        Assert.Equal(new[] { "file", "directory" }, shallow.Entries.Select(entry => entry.Type));
        Assert.All(shallow.Entries, entry => Assert.Equal(1, entry.Depth));
        Assert.Equal(new[] { "src/a.txt", "src/nested", "src/nested/child.cs" }, deep.Entries.Select(entry => entry.Path));
        Assert.Equal(2, deep.Entries[2].Depth);
        Assert.Empty(empty.Entries);
        Assert.False(empty.Truncated);
    }

    [Fact]
    public void AppliesResultLimitAndExplicitlyReportsAdditionalEntries()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "a.txt"), "a");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "b.txt"), "b");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "c.txt"), "c");
        var operations = CreateOperations(directory.RootPath);

        var limited = operations.Tree(resultLimit: 2);
        var complete = operations.Tree(resultLimit: 3);

        Assert.Equal(new[] { "a.txt", "b.txt" }, limited.Entries.Select(entry => entry.Path));
        Assert.True(limited.Truncated);
        Assert.Equal(new[] { "a.txt", "b.txt", "c.txt" }, complete.Entries.Select(entry => entry.Path));
        Assert.False(complete.Truncated);
    }

    [Fact]
    public void FiltersFilesRelativeToStartDirectoryAndKeepsDirectoriesTraversable()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "src", "nested"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "src", "keep.cs"), "keep");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "src", "skip.txt"), "skip");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "src", "nested", "child.cs"), "child");
        var operations = CreateOperations(directory.RootPath);

        var filtered = operations.Tree("src", maxDepth: 2, fileFilter: "**/*.cs");
        var unfiltered = operations.Tree("src", maxDepth: 2);

        Assert.Equal(new[] { "src/keep.cs", "src/nested", "src/nested/child.cs" }, filtered.Entries.Select(entry => entry.Path));
        Assert.Contains(unfiltered.Entries, entry => entry.Path == "src/skip.txt");
    }

    [Fact]
    public void ExcludesHiddenEntriesAndSkipsHiddenDirectoriesUnlessEnabled()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, ".private"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, ".private", "secret.txt"), "secret");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, ".hidden.txt"), "hidden");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "visible.txt"), "visible");
        var hiddenAttributeFile = System.IO.Path.Combine(directory.RootPath, "attribute-hidden.txt");
        File.WriteAllText(hiddenAttributeFile, "hidden");
        File.SetAttributes(hiddenAttributeFile, File.GetAttributes(hiddenAttributeFile) | FileAttributes.Hidden);
        var operations = CreateOperations(directory.RootPath);

        var defaultTree = operations.Tree(maxDepth: 2);
        var inclusiveTree = operations.Tree(maxDepth: 2, includeHidden: true);

        Assert.Equal(new[] { "visible.txt" }, defaultTree.Entries.Select(entry => entry.Path));
        Assert.Equal(new[] { ".hidden.txt", ".private", ".private/secret.txt", "attribute-hidden.txt", "visible.txt" },
            inclusiveTree.Entries.Select(entry => entry.Path));
    }

    [Fact]
    public void AppliesNestedGitIgnoreNegationAndServiceDirectoryExclusionsIndependentlyOfHiddenAndFileFilter()
    {
        using var directory = new TemporaryDirectory();
        foreach (var name in new[] { ".git", "bin", "obj", "node_modules", ".vs" })
        {
            Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "nested", name));
            File.WriteAllText(System.IO.Path.Combine(directory.RootPath, name), "visible");
        }
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "nested", "allowed"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, ".gitignore"), "ignored.txt\n");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "nested", ".gitignore"), "*.tmp\n!important.tmp\n");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "ignored.txt"), "x");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "nested", "skip.tmp"), "x");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "nested", "important.tmp"), "x");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "nested", "bin", "tool.dll"), "x");
        var operations = CreateOperations(directory.RootPath);

        var defaults = operations.Tree(maxDepth: 4, includeHidden: true, fileFilter: "**/*");
        var disabled = operations.Tree(maxDepth: 4, respectDefaultExclusions: false);
        var ignoredStart = operations.Tree(startDirectory: "nested/bin");
        var serviceStart = operations.Tree(startDirectory: "nested/bin", respectDefaultExclusions: false);

        Assert.Equal(new[] { ".git", ".gitignore", ".vs", "bin", "node_modules", "obj", "nested", "nested/.gitignore", "nested/allowed", "nested/important.tmp" }.OrderBy(x => x), defaults.Entries.Select(x => x.Path).OrderBy(x => x));
        Assert.Contains("ignored.txt", disabled.Entries.Select(x => x.Path));
        Assert.Contains("nested/bin/tool.dll", disabled.Entries.Select(x => x.Path));
        Assert.Contains("nested/skip.tmp", disabled.Entries.Select(x => x.Path));
        Assert.All(new[] { ".git", "bin", "obj", "node_modules", ".vs" }, name =>
        {
            Assert.Contains(name, defaults.Entries.Select(x => x.Path));
            Assert.DoesNotContain($"nested/{name}", defaults.Entries.Select(x => x.Path));
        });
        Assert.Empty(ignoredStart.Entries);
        Assert.Contains("nested/bin/tool.dll", serviceStart.Entries.Select(x => x.Path));
    }

    [Theory]
    [InlineData("../*.cs", "path_outside_root")]
    [InlineData("/rooted/*.cs", "invalid_pattern")]
    [InlineData("C:/rooted/*.cs", "invalid_pattern")]
    public void RejectsInvalidOrEscapingFileFilters(string pattern, string code)
    {
        using var directory = new TemporaryDirectory();
        var exception = Assert.Throws<FileSystemOperationException>(() => CreateOperations(directory.RootPath).Tree(fileFilter: pattern));
        Assert.Equal(code, exception.Code);
    }

    [Fact]
    public void RejectsEscapingAndInvalidStartPathsAndBounds()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "file.txt"), "file");
        var operations = CreateOperations(directory.RootPath);

        var traversal = Assert.Throws<FileSystemOperationException>(() => operations.Tree(startDirectory: "../outside"));
        var absolute = Assert.Throws<FileSystemOperationException>(() => operations.Tree(startDirectory: outside));
        var missing = Assert.Throws<FileSystemOperationException>(() => operations.Tree(startDirectory: "missing"));
        var file = Assert.Throws<FileSystemOperationException>(() => operations.Tree(startDirectory: "file.txt"));
        var invalidDepth = Assert.Throws<FileSystemOperationException>(() => operations.Tree(maxDepth: -1));
        var invalidLimit = Assert.Throws<FileSystemOperationException>(() => operations.Tree(resultLimit: 0));

        Assert.Equal("path_outside_root", traversal.Code);
        Assert.Equal("invalid_path", absolute.Code);
        Assert.Equal("path_not_found", missing.Code);
        Assert.Equal("not_a_directory", file.Code);
        Assert.Equal("invalid_depth", invalidDepth.Code);
        Assert.Equal("invalid_result_limit", invalidLimit.Code);
    }

    [Fact]
    public void DoesNotTraverseSymbolicLinksAndRejectsLinkedStartDirectory()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "target"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "target", "secret.txt"), "secret");
        Directory.CreateSymbolicLink(
            System.IO.Path.Combine(directory.RootPath, "linked"),
            System.IO.Path.Combine(directory.RootPath, "target"));
        var operations = CreateOperations(directory.RootPath);

        var tree = operations.Tree(maxDepth: 3);
        var linkedStart = Assert.Throws<FileSystemOperationException>(() => operations.Tree(startDirectory: "linked"));

        Assert.Equal(new[] { "target", "target/secret.txt" }, tree.Entries.Select(entry => entry.Path));
        Assert.Equal("invalid_path", linkedStart.Code);
    }

    [Fact]
    public void RejectsEscapingWindowsJunctionAndDoesNotTraverseIt()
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
            var tree = operations.Tree(maxDepth: 3);
            var linkedStart = Assert.Throws<FileSystemOperationException>(
                () => operations.Tree(startDirectory: "outside-junction"));

            Assert.Equal(new[] { "visible.txt" }, tree.Entries.Select(entry => entry.Path));
            Assert.Equal("path_outside_root", linkedStart.Code);
        }
        finally
        {
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction);
            }
        }
    }

    private static FileSystemTreeOperations CreateOperations(string rootPath)
    {
        var root = ServerRoot.Resolve(rootPath);
        return new FileSystemTreeOperations(root, new RootedPathResolver(root));
    }
}
