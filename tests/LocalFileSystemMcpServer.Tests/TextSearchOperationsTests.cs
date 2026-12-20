using LocalFileSystemMcpServer.FileSystem;
using LocalFileSystemMcpServer.Search;

namespace LocalFileSystemMcpServer.Tests;

public sealed class TextSearchOperationsTests
{
    [Fact]
    public void SearchesLinesWithIncludeCaseLimitAndBinarySkipping()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.RootPath, "src"));
        File.WriteAllText(Path.Combine(directory.RootPath, "src", "a.cs"), "Needle\nneedle here\nother\n");
        File.WriteAllText(Path.Combine(directory.RootPath, "skip.txt"), "needle\n");
        File.WriteAllBytes(Path.Combine(directory.RootPath, "binary.txt"), [0, 1, 2]);
        var root = ServerRoot.Resolve(directory.RootPath);
        var operations = new TextSearchOperations(root, new RootedPathResolver(root));
        var result = operations.Search("needle", "**/*.cs", resultLimit: 1);
        Assert.Equal(new TextSearchMatch("src/a.cs", 1, "Needle"), Assert.Single(result.Matches));
        Assert.True(result.Truncated);
        Assert.Single(operations.Search("Needle", "**/*.cs", caseSensitive: true).Matches);
    }

    [Fact]
    public void RejectsInvalidInputsAndRootEscapesAndSkipsLinks()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "findme");
        Directory.CreateSymbolicLink(Path.Combine(directory.RootPath, "linked"), outside);
        var root = ServerRoot.Resolve(directory.RootPath);
        var operations = new TextSearchOperations(root, new RootedPathResolver(root));
        Assert.Equal("invalid_query", Assert.Throws<FileSystemOperationException>(() => operations.Search(" ")).Code);
        Assert.Equal("invalid_result_limit", Assert.Throws<FileSystemOperationException>(() => operations.Search("x", resultLimit: 0)).Code);
        Assert.Equal("path_outside_root", Assert.Throws<FileSystemOperationException>(() => operations.Search("x", "../*.txt")).Code);
        Assert.Empty(operations.Search("findme").Matches);
    }

    [Fact]
    public void RegexMatchesEachLineWithCaseOptionsAndStableErrors()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.RootPath, "note.txt"), "Alpha 12\nalpha 34\nnone\n");
        File.AppendAllText(Path.Combine(directory.RootPath, "note.txt"), new string('a', 5000) + "!\n");
        var root = ServerRoot.Resolve(directory.RootPath);
        var operations = new TextSearchOperations(root, new RootedPathResolver(root));

        var result = operations.Search("^alpha \\d+$", caseSensitive: false, useRegex: true);
        Assert.Equal(new[] { 1, 2 }, result.Matches.Select(match => match.LineNumber));
        Assert.Equal("Alpha 12", result.Matches[0].Text);
        Assert.Single(operations.Search("^alpha \\d+$", caseSensitive: true, useRegex: true).Matches);
        Assert.Equal("invalid_regex", Assert.Throws<FileSystemOperationException>(() => operations.Search("[", useRegex: true)).Code);
        Assert.Equal("regex_timeout", Assert.Throws<FileSystemOperationException>(() => operations.Search("(a+)+$", useRegex: true)).Code);
    }
}
