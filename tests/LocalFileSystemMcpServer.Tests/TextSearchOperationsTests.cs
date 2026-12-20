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
        var match = Assert.Single(result.Matches);
        Assert.Equal(new TextSearchMatch("src/a.cs", 1, "Needle", [], []), match);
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

    [Fact]
    public void ReturnsBeforeAfterAndCombinedContextWithoutCountingItAsMatches()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.RootPath, "note.txt"), "zero\none hit\ntwo\nthree hit\nfour\nfive\n");
        var root = ServerRoot.Resolve(directory.RootPath);
        var operations = new TextSearchOperations(root, new RootedPathResolver(root));

        var before = operations.Search("hit", contextBefore: 1).Matches;
        Assert.Equal(new[] { 2, 4 }, before.Select(x => x.LineNumber));
        Assert.Equal(new[] { 1 }, before[0].ContextBefore.Select(x => x.LineNumber));
        Assert.Equal(new[] { 3 }, before[1].ContextBefore.Select(x => x.LineNumber));
        Assert.All(before, match => Assert.Empty(match.ContextAfter));
        var after = operations.Search("hit", contextAfter: 1).Matches;
        Assert.Equal(new[] { 2, 4 }, after.Select(x => x.LineNumber));
        Assert.Equal(new[] { 3 }, after[0].ContextAfter.Select(x => x.LineNumber));
        Assert.Equal(new[] { 5 }, after[1].ContextAfter.Select(x => x.LineNumber));
        var combined = operations.Search("hit", resultLimit: 2, contextBefore: 1, contextAfter: 1);
        Assert.Equal(new[] { 2, 4 }, combined.Matches.Select(x => x.LineNumber));
        Assert.Equal(new[] { 1 }, combined.Matches[0].ContextBefore.Select(x => x.LineNumber));
        Assert.Equal(new[] { 3 }, combined.Matches[0].ContextAfter.Select(x => x.LineNumber));
        Assert.Equal(new[] { 3 }, combined.Matches[1].ContextBefore.Select(x => x.LineNumber));
        Assert.Equal(new[] { 5 }, combined.Matches[1].ContextAfter.Select(x => x.LineNumber));
        Assert.False(combined.Truncated);
        Assert.True(operations.Search("hit", resultLimit: 1, contextAfter: 2).Truncated);
        var adjacent = operations.Search("hit", resultLimit: 1, contextBefore: 1, contextAfter: 1);
        Assert.Single(adjacent.Matches);
        Assert.Equal(new[] { 3 }, adjacent.Matches[0].ContextAfter.Select(x => x.LineNumber));
        Assert.Empty(operations.Search("hit").Matches[0].ContextBefore);
        Assert.Equal("invalid_context_before", Assert.Throws<FileSystemOperationException>(() => operations.Search("hit", contextBefore: -1)).Code);
        Assert.Equal("invalid_context_after", Assert.Throws<FileSystemOperationException>(() => operations.Search("hit", contextAfter: -1)).Code);
    }

    [Fact]
    public void AdjacentHitsRemainSeparateAndMayShareContext()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.RootPath, "note.txt"), "before\nhit one\nhit two\nafter\n");
        var root = ServerRoot.Resolve(directory.RootPath);
        var result = new TextSearchOperations(root, new RootedPathResolver(root)).Search("hit", contextBefore: 1, contextAfter: 1);
        Assert.Equal(new[] { 2, 3 }, result.Matches.Select(x => x.LineNumber));
        Assert.Equal(new[] { 3 }, result.Matches[0].ContextAfter.Select(x => x.LineNumber));
        Assert.Equal(new[] { 2 }, result.Matches[1].ContextBefore.Select(x => x.LineNumber));
        Assert.Equal("before", result.Matches[0].ContextBefore[0].Text);
        Assert.Equal("after", result.Matches[1].ContextAfter[0].Text);
    }
}
