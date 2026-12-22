using System.Security.Cryptography;
using System.Text;
using LocalFileSystemMcpServer.FileSystem;

namespace LocalFileSystemMcpServer.Tests;

public sealed class FileSystemOperationsTests
{
    [Fact]
    public void MoveFilesAndDirectoriesRequiresExplicitOverwriteAndProtectsRoot()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "source.txt"), "source");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "target.txt"), "old");
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "folder"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "folder", "child.txt"), "child");
        var operations = CreateOperations(directory.RootPath);

        Assert.Equal("destination_exists", Assert.Throws<FileSystemOperationException>(() => operations.Move("source.txt", "target.txt")).Code);
        var moved = operations.Move("source.txt", "target.txt", overwrite: true);
        Assert.True(moved.Overwritten);
        Assert.Equal("source", File.ReadAllText(System.IO.Path.Combine(directory.RootPath, "target.txt")));
        var directoryMove = operations.Move("folder", "renamed");
        Assert.False(directoryMove.Overwritten);
        Assert.True(File.Exists(System.IO.Path.Combine(directory.RootPath, "renamed", "child.txt")));
        Assert.Equal("root_move_forbidden", Assert.Throws<FileSystemOperationException>(() => operations.Move("renamed", ".")).Code);
    }

    [Fact]
    public void DeleteHandlesFilesEmptyAndRecursiveDirectoriesAndRejectsRootAndNonEmptyDirectory()
    {
        using var directory = new TemporaryDirectory();
        var file = System.IO.Path.Combine(directory.RootPath, "remove.txt");
        File.WriteAllText(file, "x");
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "empty"));
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "nested", "child"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "nested", "child", "data.txt"), "x");
        var operations = CreateOperations(directory.RootPath);

        Assert.True(operations.Delete("remove.txt").Deleted);
        Assert.True(operations.Delete("empty").Deleted);
        Assert.Equal("directory_not_empty", Assert.Throws<FileSystemOperationException>(() => operations.Delete("nested")).Code);
        Assert.Equal("root_delete_forbidden", Assert.Throws<FileSystemOperationException>(() => operations.Delete(".", recursive: true)).Code);
        Assert.True(operations.Delete("nested", recursive: true).Deleted);
        Assert.False(File.Exists(file));
        Assert.False(Directory.Exists(System.IO.Path.Combine(directory.RootPath, "nested")));
    }

    [Fact]
    public void StatsFilesAndDirectoriesWithCompactMetadata()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "nested"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "readme.txt"), "contents");
        var operations = CreateOperations(directory.RootPath);

        var file = operations.Stat("readme.txt");
        var folder = operations.Stat("nested");

        Assert.Equal("readme.txt", file.Path);
        Assert.Equal("file", file.Type);
        Assert.Equal(8, file.SizeBytes);
        Assert.Equal(TimeSpan.Zero, file.LastModifiedUtc.Offset);
        Assert.NotEqual(default, file.LastModifiedUtc);
        Assert.Equal("nested", folder.Path);
        Assert.Equal("directory", folder.Type);
        Assert.Null(folder.SizeBytes);
        Assert.Equal(TimeSpan.Zero, folder.LastModifiedUtc.Offset);
    }

    [Fact]
    public void StatRejectsMissingAbsoluteAndOutsidePaths()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        var operations = CreateOperations(directory.RootPath);

        var missing = Assert.Throws<FileSystemOperationException>(() => operations.Stat("missing.txt"));
        var absolute = Assert.Throws<FileSystemOperationException>(() => operations.Stat(outside));
        var traversal = Assert.Throws<FileSystemOperationException>(() => operations.Stat("../outside"));

        Assert.Equal("path_not_found", missing.Code);
        Assert.Equal("invalid_path", absolute.Code);
        Assert.Equal("path_outside_root", traversal.Code);
    }

    [Fact]
    public void StatRejectsSymbolicLinkThatLeavesRoot()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        File.WriteAllText(System.IO.Path.Combine(outside, "secret.txt"), "contents");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "secret.txt"), "inside");
        var link = System.IO.Path.Combine(directory.RootPath, "outside-link");
        Directory.CreateSymbolicLink(link, outside);
        var operations = CreateOperations(directory.RootPath);

        var exception = Assert.Throws<FileSystemOperationException>(() => operations.Stat(System.IO.Path.Combine("outside-link", "secret.txt")));
        var linkTraversal = Assert.Throws<FileSystemOperationException>(() => operations.Stat(System.IO.Path.Combine("outside-link", "..", "secret.txt")));

        Assert.Equal("path_outside_root", exception.Code);
        Assert.Equal("path_outside_root", linkTraversal.Code);
    }

    [Fact]
    public void StatRejectsWindowsJunctionThatLeavesRoot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside-junction-target");
        File.WriteAllText(System.IO.Path.Combine(outside, "secret.txt"), "contents");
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
            var exception = Assert.Throws<FileSystemOperationException>(() => CreateOperations(directory.RootPath).Stat(System.IO.Path.Combine("outside-junction", "secret.txt")));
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

    [Fact]
    public void ListsFilesAndDirectoriesInRootRelativeDirectory()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "nested"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "readme.txt"), "contents");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "nested", "child.txt"), "contents");
        var operations = CreateOperations(directory.RootPath);

        var entries = operations.List(".");

        Assert.Collection(entries,
            entry => Assert.Equal(new FileSystemEntry("nested", "directory"), entry),
            entry => Assert.Equal(new FileSystemEntry("readme.txt", "file"), entry));
        Assert.Equal("child.txt", Assert.Single(operations.List("nested")).Name);
    }

    [Fact]
    public void RejectsParentTraversalAndAbsolutePaths()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        var operations = CreateOperations(directory.RootPath);

        var traversal = Assert.Throws<FileSystemOperationException>(() => operations.List("../outside"));
        var absolute = Assert.Throws<FileSystemOperationException>(() => operations.List(outside));

        Assert.Equal("path_outside_root", traversal.Code);
        Assert.Equal("invalid_path", absolute.Code);
    }

    [Fact]
    public void RejectsMissingAndNonDirectoryPaths()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "file.txt"), "contents");
        var operations = CreateOperations(directory.RootPath);

        var missing = Assert.Throws<FileSystemOperationException>(() => operations.List("missing"));
        var file = Assert.Throws<FileSystemOperationException>(() => operations.List("file.txt"));

        Assert.Equal("path_not_found", missing.Code);
        Assert.Equal("not_a_directory", file.Code);
    }

    [Fact]
    public void RejectsSymbolicLinkThatLeavesRoot()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        var link = System.IO.Path.Combine(directory.RootPath, "outside-link");
        Directory.CreateSymbolicLink(link, outside);
        var operations = CreateOperations(directory.RootPath);

        var exception = Assert.Throws<FileSystemOperationException>(() => operations.List("outside-link"));

        Assert.Equal("path_outside_root", exception.Code);
    }

    [Fact]
    public void RejectsWindowsJunctionThatLeavesRoot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside-junction-target");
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
            var exception = Assert.Throws<FileSystemOperationException>(() => CreateOperations(directory.RootPath).List("outside-junction"));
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

    [Fact]
    public void CreatesNestedDirectoriesAndTreatsExistingDirectoriesAsSuccess()
    {
        using var directory = new TemporaryDirectory();
        var operations = CreateOperations(directory.RootPath);

        var created = operations.CreateDirectory(System.IO.Path.Combine("new", "nested"));
        var existing = operations.CreateDirectory(System.IO.Path.Combine("new", "nested"));

        Assert.True(Directory.Exists(System.IO.Path.Combine(directory.RootPath, "new", "nested")));
        Assert.Equal(System.IO.Path.Combine("new", "nested"), created.Path);
        Assert.True(created.Created);
        Assert.Equal(System.IO.Path.Combine("new", "nested"), existing.Path);
        Assert.False(existing.Created);
    }

    [Fact]
    public void CreateDirectoryRejectsInvalidEscapingAndFilePaths()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "file.txt"), "contents");
        var operations = CreateOperations(directory.RootPath);

        var empty = Assert.Throws<FileSystemOperationException>(() => operations.CreateDirectory(" "));
        var absolute = Assert.Throws<FileSystemOperationException>(() => operations.CreateDirectory(outside));
        var traversal = Assert.Throws<FileSystemOperationException>(() => operations.CreateDirectory("../outside/new"));
        var file = Assert.Throws<FileSystemOperationException>(() => operations.CreateDirectory("file.txt"));

        Assert.Equal("invalid_path", empty.Code);
        Assert.Equal("invalid_path", absolute.Code);
        Assert.Equal("path_outside_root", traversal.Code);
        Assert.Equal("path_exists_not_directory", file.Code);
        Assert.False(Directory.Exists(System.IO.Path.Combine(outside, "new")));
    }

    [Fact]
    public void CreateDirectoryRejectsSymbolicLinkEscape()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        Directory.CreateSymbolicLink(System.IO.Path.Combine(directory.RootPath, "outside-link"), outside);
        var operations = CreateOperations(directory.RootPath);

        var exception = Assert.Throws<FileSystemOperationException>(() => operations.CreateDirectory(System.IO.Path.Combine("outside-link", "new")));

        Assert.Equal("path_outside_root", exception.Code);
        Assert.False(Directory.Exists(System.IO.Path.Combine(outside, "new")));
    }

    [Fact]
    public void CreateDirectoryRejectsWindowsJunctionEscape()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside-junction-target");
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
            var exception = Assert.Throws<FileSystemOperationException>(() => CreateOperations(directory.RootPath).CreateDirectory(System.IO.Path.Combine("outside-junction", "new")));
            Assert.Equal("path_outside_root", exception.Code);
            Assert.False(Directory.Exists(System.IO.Path.Combine(outside, "new")));
        }
        finally
        {
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction);
            }
        }
    }

    [Fact]
    public async Task WritesUtf8TextAndCreatesMissingParentDirectories()
    {
        using var directory = new TemporaryDirectory();
        const string text = "first line\n二行目";
        var operations = CreateOperations(directory.RootPath);

        var result = await operations.WriteAsync("new/nested/notes.txt", text);

        var expectedBytes = new UTF8Encoding(false).GetBytes(text);
        Assert.True(result.Created);
        Assert.Equal("new/nested/notes.txt", result.Path);
        Assert.Equal(expectedBytes.LongLength, result.SizeBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(expectedBytes)).ToLowerInvariant(), result.Sha256);
        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(System.IO.Path.Combine(directory.RootPath, "new", "nested", "notes.txt")));
    }

    [Fact]
    public async Task WriteOverwritesAndChecksThePreviousContentHash()
    {
        using var directory = new TemporaryDirectory();
        const string firstText = "first version";
        const string secondText = "second version";
        var operations = CreateOperations(directory.RootPath);
        var created = await operations.WriteAsync("notes.txt", firstText);

        var overwritten = await operations.WriteAsync("notes.txt", secondText, created.Sha256);
        var mismatch = await Assert.ThrowsAsync<FileSystemOperationException>(
            () => operations.WriteAsync("notes.txt", "must not be written", created.Sha256));
        var invalidHash = await Assert.ThrowsAsync<FileSystemOperationException>(
            () => operations.WriteAsync("notes.txt", "must not be written", "not-a-sha256"));

        Assert.True(created.Created);
        Assert.False(overwritten.Created);
        Assert.Equal(Encoding.UTF8.GetByteCount(secondText), overwritten.SizeBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secondText))).ToLowerInvariant(), overwritten.Sha256);
        Assert.Equal("content_hash_mismatch", mismatch.Code);
        Assert.Equal("invalid_hash", invalidHash.Code);
        Assert.Equal(secondText, await File.ReadAllTextAsync(System.IO.Path.Combine(directory.RootPath, "notes.txt")));
    }

    [Fact]
    public async Task WriteRejectsInvalidAndEscapingPaths()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        Directory.CreateSymbolicLink(System.IO.Path.Combine(directory.RootPath, "outside-link"), outside);
        Directory.CreateSymbolicLink(
            System.IO.Path.Combine(directory.RootPath, "dangling-link"),
            System.IO.Path.Combine(outside, "not-created"));
        var operations = CreateOperations(directory.RootPath);

        var empty = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.WriteAsync(" ", "content"));
        var absolute = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.WriteAsync(System.IO.Path.Combine(outside, "absolute.txt"), "content"));
        var traversal = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.WriteAsync("../outside/traversal.txt", "content"));
        var symbolicLink = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.WriteAsync("outside-link/symlink.txt", "content"));
        var danglingLink = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.WriteAsync("dangling-link/dangling.txt", "content"));

        Assert.Equal("invalid_path", empty.Code);
        Assert.Equal("invalid_path", absolute.Code);
        Assert.Equal("path_outside_root", traversal.Code);
        Assert.Equal("path_outside_root", symbolicLink.Code);
        Assert.Contains(danglingLink.Code, new[] { "path_not_found", "path_outside_root" });
        Assert.False(File.Exists(System.IO.Path.Combine(outside, "traversal.txt")));
        Assert.False(File.Exists(System.IO.Path.Combine(outside, "symlink.txt")));
        Assert.False(File.Exists(System.IO.Path.Combine(outside, "not-created", "dangling.txt")));
    }

    [Fact]
    public async Task WriteRejectsWindowsJunctionEscape()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside-junction-target");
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
            var exception = await Assert.ThrowsAsync<FileSystemOperationException>(
                () => CreateOperations(directory.RootPath).WriteAsync("outside-junction/escaped.txt", "content"));

            Assert.Equal("path_outside_root", exception.Code);
            Assert.False(File.Exists(System.IO.Path.Combine(outside, "escaped.txt")));
        }
        finally
        {
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction);
            }
        }
    }

    [Fact]
    public async Task ReadsWholeUtf8FileAndInclusiveLineRangeWithFullFileMetadata()
    {
        using var directory = new TemporaryDirectory();
        const string text = "one\r\ntwo\n三\n";
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "notes.txt"), text, new UTF8Encoding(false));
        var operations = CreateOperations(directory.RootPath);

        var wholeFile = await operations.ReadAsync("notes.txt");
        var range = await operations.ReadAsync("notes.txt", startLine: 2, endLine: 3);

        Assert.False(wholeFile.IsBinary);
        Assert.Equal(text, wholeFile.Content);
        Assert.Equal(3, wholeFile.TotalLines);
        Assert.Equal(Encoding.UTF8.GetByteCount(text), wholeFile.SizeBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant(), wholeFile.Sha256);
        Assert.False(wholeFile.Truncated);
        Assert.Equal("two\n三", range.Content);
        Assert.Equal(3, range.TotalLines);
        Assert.Equal(wholeFile.Sha256, range.Sha256);
    }

    [Fact]
    public async Task IdentifiesBinaryFilesWithoutReturningText()
    {
        using var directory = new TemporaryDirectory();
        var bytes = new byte[] { 0x00, 0xFF, 0x41 };
        var invalidUtf8 = new byte[] { 0xC3, 0x28 };
        File.WriteAllBytes(System.IO.Path.Combine(directory.RootPath, "payload.bin"), bytes);
        File.WriteAllBytes(System.IO.Path.Combine(directory.RootPath, "invalid-utf8.txt"), invalidUtf8);
        var operations = CreateOperations(directory.RootPath);

        var result = await operations.ReadAsync("payload.bin");
        var invalidText = await operations.ReadAsync("invalid-utf8.txt");

        Assert.True(result.IsBinary);
        Assert.Null(result.Content);
        Assert.Null(result.TotalLines);
        Assert.Equal(bytes.LongLength, result.SizeBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), result.Sha256);
        Assert.False(result.Truncated);
        Assert.True(invalidText.IsBinary);
        Assert.Null(invalidText.Content);
        Assert.Null(invalidText.TotalLines);
    }

    [Fact]
    public async Task TruncatesTextAtTheMaximumUtf8ResponseSize()
    {
        using var directory = new TemporaryDirectory();
        var text = new string('a', 65_537);
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "large.txt"), text);

        var result = await CreateOperations(directory.RootPath).ReadAsync("large.txt");

        Assert.False(result.IsBinary);
        Assert.Equal(65_536, Encoding.UTF8.GetByteCount(result.Content ?? string.Empty));
        Assert.True(result.Truncated);
        Assert.Equal(1, result.TotalLines);
        Assert.Equal(text.Length, result.SizeBytes);
    }

    [Fact]
    public async Task ReadRejectsMissingAbsoluteTraversalAndSymbolicLinkEscape()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        File.WriteAllText(System.IO.Path.Combine(outside, "secret.txt"), "outside");
        var link = System.IO.Path.Combine(directory.RootPath, "outside-link");
        Directory.CreateSymbolicLink(link, outside);
        var operations = CreateOperations(directory.RootPath);

        var missing = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.ReadAsync("missing.txt"));
        var absolute = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.ReadAsync(System.IO.Path.Combine(outside, "secret.txt")));
        var traversal = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.ReadAsync("../outside/secret.txt"));
        var symlink = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.ReadAsync(System.IO.Path.Combine("outside-link", "secret.txt")));

        Assert.Equal("path_not_found", missing.Code);
        Assert.Equal("invalid_path", absolute.Code);
        Assert.Equal("path_outside_root", traversal.Code);
        Assert.Equal("path_outside_root", symlink.Code);
    }

    [Fact]
    public async Task ReadRejectsInvalidLineRangesAndDirectories()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "folder"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "notes.txt"), "first\nsecond");
        var operations = CreateOperations(directory.RootPath);

        var nonPositive = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.ReadAsync("notes.txt", startLine: 0));
        var reversed = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.ReadAsync("notes.txt", startLine: 2, endLine: 1));
        var outside = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.ReadAsync("notes.txt", startLine: 3));
        var directoryResult = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.ReadAsync("folder"));

        Assert.Equal("invalid_line_range", nonPositive.Code);
        Assert.Equal("invalid_line_range", reversed.Code);
        Assert.Equal("invalid_line_range", outside.Code);
        Assert.Equal("not_a_file", directoryResult.Code);
    }

    [Fact]
    public async Task ReadManyReturnsPerFileRangesMetadataAndBinaryIdentification()
    {
        using var directory = new TemporaryDirectory();
        const string text = "first\r\nsecond\nthird\n";
        var textBytes = new UTF8Encoding(false).GetBytes(text);
        File.WriteAllBytes(System.IO.Path.Combine(directory.RootPath, "notes.txt"), textBytes);
        var binaryBytes = new byte[] { 0x00, 0x01, 0xFF };
        File.WriteAllBytes(System.IO.Path.Combine(directory.RootPath, "payload.bin"), binaryBytes);
        var operations = CreateOperations(directory.RootPath);

        var results = await operations.ReadManyAsync(
        [
            new FileSystemReadRequest("notes.txt", StartLine: 2, EndLine: 3),
            new FileSystemReadRequest("payload.bin")
        ]);

        Assert.Equal(2, results.Count);
        var textResult = results[0];
        Assert.Equal("notes.txt", textResult.Path);
        Assert.False(textResult.IsBinary);
        Assert.Equal("second\nthird", textResult.Content);
        Assert.Equal(3, textResult.TotalLines);
        Assert.Equal(textBytes.LongLength, textResult.SizeBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(textBytes)).ToLowerInvariant(), textResult.Sha256);
        Assert.False(textResult.Truncated);

        var binaryResult = results[1];
        Assert.Equal("payload.bin", binaryResult.Path);
        Assert.True(binaryResult.IsBinary);
        Assert.Null(binaryResult.Content);
        Assert.Null(binaryResult.TotalLines);
        Assert.Equal(binaryBytes.LongLength, binaryResult.SizeBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(binaryBytes)).ToLowerInvariant(), binaryResult.Sha256);
        Assert.False(binaryResult.Truncated);
    }

    [Fact]
    public async Task ReadManyPreservesExplicitTruncationAndRejectsEscapingPaths()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        File.WriteAllText(System.IO.Path.Combine(outside, "secret.txt"), "outside");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "visible.txt"), "inside");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "large.txt"), "skip\r\nα\r\n" + new string('a', 65_537) + "\nlast");
        Directory.CreateSymbolicLink(System.IO.Path.Combine(directory.RootPath, "outside-link"), outside);
        var operations = CreateOperations(directory.RootPath);

        var result = await operations.ReadManyAsync([new FileSystemReadRequest("large.txt", 2, 4)]);
        var traversal = await Assert.ThrowsAsync<FileSystemOperationException>(
            () => operations.ReadManyAsync([new FileSystemReadRequest("visible.txt"), new FileSystemReadRequest("../outside/secret.txt")]));
        var symlink = await Assert.ThrowsAsync<FileSystemOperationException>(
            () => operations.ReadManyAsync([new FileSystemReadRequest("outside-link/secret.txt")]));

        Assert.True(result[0].Truncated);
        Assert.Equal(2, result[0].StartLine);
        Assert.Equal(3, result[0].EndLine);
        Assert.Equal(65_536, Encoding.UTF8.GetByteCount(result[0].Content ?? string.Empty));
        Assert.Equal("path_outside_root", traversal.Code);
        Assert.Equal("path_outside_root", symlink.Code);
    }

    [Fact]
    public async Task ReadManyRejectsWindowsJunctionEscape()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside-junction-target");
        File.WriteAllText(System.IO.Path.Combine(outside, "secret.txt"), "outside");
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
            var exception = await Assert.ThrowsAsync<FileSystemOperationException>(
                () => CreateOperations(directory.RootPath).ReadManyAsync([new FileSystemReadRequest("outside-junction/secret.txt")]));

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

    [Fact]
    public async Task ReadManyReturnsCodedErrorsForNullRequests()
    {
        using var directory = new TemporaryDirectory();
        var operations = CreateOperations(directory.RootPath);

        var missingList = await Assert.ThrowsAsync<FileSystemOperationException>(
            () => operations.ReadManyAsync(null!));
        var missingItem = await Assert.ThrowsAsync<FileSystemOperationException>(
            () => operations.ReadManyAsync([null!]));

        Assert.Equal("invalid_request", missingList.Code);
        Assert.Equal("invalid_request", missingItem.Code);
    }

    [Fact]
    public async Task EditAppliesOrderedExactReplacementsAndPreservesLineEndingsOnFailure()
    {
        using var directory = new TemporaryDirectory();
        var path = System.IO.Path.Combine(directory.RootPath, "edit.txt");
        const string original = "one\r\ntwo\r\n";
        await File.WriteAllTextAsync(path, original, new System.Text.UTF8Encoding(false));
        var operations = CreateOperations(directory.RootPath);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(original))).ToLowerInvariant();
        var result = await operations.EditAsync("edit.txt", [new("one", "ONE"), new("two", "TWO")], hash);
        Assert.Equal("ONE\r\nTWO\r\n", await File.ReadAllTextAsync(path));
        Assert.Contains("--- a", result.Diff);
        var missing = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.EditAsync("edit.txt", [new("absent", "x")]));
        Assert.Equal("edit_match_not_found", missing.Code);
        Assert.Equal("ONE\r\nTWO\r\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task EditDiffOmitsUnchangedLinesBetweenSeparatedChanges()
    {
        using var directory = new TemporaryDirectory();
        var path = System.IO.Path.Combine(directory.RootPath, "edit.txt");
        await File.WriteAllTextAsync(path, "first\nkeep-a\nkeep-b\nlast\n");
        var result = await CreateOperations(directory.RootPath).EditAsync("edit.txt", [new("first", "FIRST"), new("last", "LAST")]);

        Assert.Contains("-first\n+FIRST", result.Diff, StringComparison.Ordinal);
        Assert.Contains("-last\n+LAST", result.Diff, StringComparison.Ordinal);
        Assert.DoesNotContain("keep-a", result.Diff, StringComparison.Ordinal);
        Assert.DoesNotContain("keep-b", result.Diff, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EditDiffKeepsUnchangedSuffixOutOfMultilineInsertion()
    {
        using var directory = new TemporaryDirectory();
        var path = System.IO.Path.Combine(directory.RootPath, "edit.txt");
        await File.WriteAllTextAsync(path, "before\nafter\nsuffix\n");
        var result = await CreateOperations(directory.RootPath).EditAsync("edit.txt", [new("before", "before\ninserted one\ninserted two")]);

        Assert.Contains("+inserted one\n+inserted two", result.Diff, StringComparison.Ordinal);
        Assert.DoesNotContain("-after", result.Diff, StringComparison.Ordinal);
        Assert.DoesNotContain("+after", result.Diff, StringComparison.Ordinal);
        Assert.DoesNotContain("-suffix", result.Diff, StringComparison.Ordinal);
        Assert.DoesNotContain("+suffix", result.Diff, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EditNormalizesInsertedLineBreaksAndLeavesOriginalOnHashFailure()
    {
        using var directory = new TemporaryDirectory();
        var path = System.IO.Path.Combine(directory.RootPath, "edit.txt");
        const string original = "before\r\nafter\r\n";
        await File.WriteAllTextAsync(path, original, new System.Text.UTF8Encoding(false));
        var operations = CreateOperations(directory.RootPath);
        await operations.EditAsync("edit.txt", [new("before", "one\ntwo\nthree")]);
        var edited = await File.ReadAllBytesAsync(path);
        Assert.Equal("one\r\ntwo\r\nthree\r\nafter\r\n", new System.Text.UTF8Encoding(false).GetString(edited));
        var error = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.EditAsync("edit.txt", [new("one", "changed")], new string('0', 64)));
        Assert.Equal("content_hash_mismatch", error.Code);
        Assert.Equal(edited, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task ApplyPatchAppliesMultipleHunksAndReturnsCompactMetadata()
    {
        using var directory = new TemporaryDirectory();
        var path = System.IO.Path.Combine(directory.RootPath, "patch-é.txt");
        const string original = "first\r\nsecond\r\nthird\r\nfourth\r\nfifth\r\n";
        const string patch = "diff --git \"a/patch-\\303\\251.txt\" \"b/patch-\\303\\251.txt\"\r\nindex 1111111..2222222 100644\r\n--- \"a/patch-\\303\\251.txt\"\r\n+++ \"b/patch-\\303\\251.txt\"\r\n@@ -1 +1 @@\r\n-first\r\n+FIRST\r\n@@ -4 +4 @@\r\n-fourth\r\n+FOURTH\r\n";
        await File.WriteAllTextAsync(path, original, new UTF8Encoding(false));

        var result = Assert.Single(await CreateOperations(directory.RootPath).ApplyPatchAsync(patch));
        var updated = await File.ReadAllTextAsync(path, new UTF8Encoding(false));
        var expected = "FIRST\r\nsecond\r\nthird\r\nFOURTH\r\nfifth\r\n";

        Assert.Equal(expected, updated);
        Assert.Equal("patch-é.txt", result.Path);
        Assert.Equal(2, result.HunksApplied);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(expected))).ToLowerInvariant(), result.Sha256);
    }

    [Fact]
    public async Task ApplyPatchCreatesOneNewFileFromDevNullHeader()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "nested"));
        const string patch = "--- /dev/null\n+++ b/nested/new.txt\n@@ -0,0 +1,2 @@\n+hello\n+world\n";
        var result = Assert.Single(await CreateOperations(directory.RootPath).ApplyPatchAsync(patch));
        Assert.Equal("hello\nworld\n", await File.ReadAllTextAsync(System.IO.Path.Combine(directory.RootPath, "nested", "new.txt"), new UTF8Encoding(false)));
        Assert.Equal(1, result.HunksApplied);
        Assert.DoesNotContain("\"deleted\"", System.Text.Json.JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task ApplyPatchRejectsInvalidCreationPatchesWithoutCreatingFile()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "nested"));
        var operations = CreateOperations(directory.RootPath);
        var cases = new[]
        {
            ("--- /dev/null\n+++ b/nested/missing.txt\n@@ -0,0 +1 @@\n+ok\n@@ -2 +2 @@\n-not-present\n+bad\n", "patch_not_applicable"),
            ("--- /dev/null\n+++ b/absent/missing.txt\n@@ -0,0 +1 @@\n+ok\n", "path_not_found"),
            ("--- /dev/null\n+++ b/../outside.txt\n@@ -0,0 +1 @@\n+bad\n", "path_outside_root")
        };

        foreach (var (patch, expectedCode) in cases)
        {
            var exception = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.ApplyPatchAsync(patch));
            Assert.Equal(expectedCode, exception.Code);
        }

        Assert.Empty(Directory.GetFiles(directory.RootPath, "*.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ApplyPatchRejectsExistingCreationTargetAndDoesNotOverwriteIt()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "nested"));
        var path = System.IO.Path.Combine(directory.RootPath, "nested", "existing.txt");
        var original = new UTF8Encoding(false).GetBytes("keep\n");
        await File.WriteAllBytesAsync(path, original);

        var exception = await Assert.ThrowsAsync<FileSystemOperationException>(() => CreateOperations(directory.RootPath).ApplyPatchAsync(
            "--- /dev/null\n+++ b/nested/existing.txt\n@@ -0,0 +1 @@\n+replace\n"));

        Assert.Equal("path_exists", exception.Code);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task ApplyPatchRejectsNonApplicableLaterHunkWithoutWritingEarlierChanges()
    {
        using var directory = new TemporaryDirectory();
        var path = System.IO.Path.Combine(directory.RootPath, "patch.txt");
        const string original = "first\nsecond\nthird\n";
        const string patch = "--- a/patch.txt\n+++ b/patch.txt\n@@ -1 +1 @@\n-first\n+FIRST\n--- a/later.txt\n+++ b/later.txt\n@@ -1 +1 @@\n-not-later\n+LATER\n";
        var originalBytes = new UTF8Encoding(false).GetBytes(original);
        await File.WriteAllBytesAsync(path, originalBytes);
        var laterPath = System.IO.Path.Combine(directory.RootPath, "later.txt");
        var laterBytes = new UTF8Encoding(false).GetBytes("later\n");
        await File.WriteAllBytesAsync(laterPath, laterBytes);

        var exception = await Assert.ThrowsAsync<FileSystemOperationException>(
            () => CreateOperations(directory.RootPath).ApplyPatchAsync(patch));

        Assert.Equal("patch_not_applicable", exception.Code);
        Assert.Contains("later.txt", exception.Message, StringComparison.Ordinal);
        Assert.Contains("-not-later", exception.Message, StringComparison.Ordinal);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(path));
        Assert.Equal(laterBytes, await File.ReadAllBytesAsync(laterPath));
    }

    [Fact]
    public async Task ApplyPatchDeletionFailuresLeaveOriginalFileUnchanged()
    {
        using var directory = new TemporaryDirectory();
        const string original = "first\nsecond\nthird\n";
        var path = System.IO.Path.Combine(directory.RootPath, "delete.txt");
        var bytes = new UTF8Encoding(false).GetBytes(original);
        await File.WriteAllBytesAsync(path, bytes);
        var cases = new[]
        {
            ("--- a/other.txt\n+++ /dev/null\n@@ -1,3 +0,0 @@\n-first\n-second\n-third\n", "path_not_found"),
            ("--- a/delete.txt\n+++ /dev/null\n@@ -1 +0,0 @@\n-not-first\n", "patch_not_applicable"),
            ("--- a/delete.txt\n+++ /dev/null\n@@ -1 +0,0 @@\n-first\n", "partial_deletion")
        };
        foreach (var (patch, code) in cases)
        {
            var error = await Assert.ThrowsAsync<FileSystemOperationException>(() => CreateOperations(directory.RootPath).ApplyPatchAsync(patch));
            Assert.Equal(code, error.Code);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
    }

    [Fact]
    public async Task ApplyPatchDeletionRejectsNulContainingFileAndLeavesItUnchanged()
    {
        using var directory = new TemporaryDirectory();
        var path = System.IO.Path.Combine(directory.RootPath, "delete.txt");
        var originalBytes = new byte[] { (byte)'o', (byte)'k', 0, (byte)'x', (byte)'\n' };
        await File.WriteAllBytesAsync(path, originalBytes);
        const string patch = "--- a/delete.txt\n+++ /dev/null\n@@ -1 +0,0 @@\n-ok\n";

        var exception = await Assert.ThrowsAsync<FileSystemOperationException>(() =>
            CreateOperations(directory.RootPath).ApplyPatchAsync(patch));

        Assert.Equal("not_utf8_text", exception.Code);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task ApplyPatchRejectsMalformedHunkWithoutWriting()
    {
        using var directory = new TemporaryDirectory();
        var path = System.IO.Path.Combine(directory.RootPath, "patch.txt");
        const string original = "first\nsecond\n";
        const string patch = "--- a/patch.txt\n+++ b/patch.txt\n@@ broken @@\n-first\n+FIRST\n";
        var originalBytes = new UTF8Encoding(false).GetBytes(original);
        await File.WriteAllBytesAsync(path, originalBytes);

        var exception = await Assert.ThrowsAsync<FileSystemOperationException>(
            () => CreateOperations(directory.RootPath).ApplyPatchAsync(patch));

        Assert.Equal("invalid_patch", exception.Code);
        Assert.Contains("patch.txt", exception.Message, StringComparison.Ordinal);
        Assert.Contains("@@ broken @@", exception.Message, StringComparison.Ordinal);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task ApplyPatchAppliesMixedMultiFileChangesAndReturnsEachFileResult()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "nested"));
        var editPath = System.IO.Path.Combine(directory.RootPath, "edit.txt");
        var deletePath = System.IO.Path.Combine(directory.RootPath, "delete.txt");
        await File.WriteAllTextAsync(editPath, "first\nkeep\n", new UTF8Encoding(false));
        await File.WriteAllTextAsync(deletePath, "remove me\n", new UTF8Encoding(false));
        const string patch = "diff --git a/edit.txt b/edit.txt\nindex 1111111..2222222 100644\n--- a/edit.txt\n+++ b/edit.txt\n@@ -1 +1 @@\n-first\n+FIRST\n--- /dev/null\n+++ b/nested/new.txt\n@@ -0,0 +1 @@\n+created\n--- a/delete.txt\n+++ /dev/null\n@@ -1 +0,0 @@\n-remove me\n";

        var results = await CreateOperations(directory.RootPath).ApplyPatchAsync(patch);

        Assert.Collection(results,
            result => { Assert.Equal("edit.txt", result.Path); Assert.Equal(1, result.HunksApplied); Assert.Null(result.Deleted); },
            result => { Assert.Equal("nested/new.txt", result.Path); Assert.Equal(1, result.HunksApplied); Assert.Null(result.Deleted); },
            result => { Assert.Equal("delete.txt", result.Path); Assert.Equal(1, result.HunksApplied); Assert.True(result.Deleted); });
        Assert.Equal("FIRST\nkeep\n", await File.ReadAllTextAsync(editPath, new UTF8Encoding(false)));
        Assert.Equal("created\n", await File.ReadAllTextAsync(System.IO.Path.Combine(directory.RootPath, "nested", "new.txt"), new UTF8Encoding(false)));
        Assert.False(File.Exists(deletePath));
    }

    [Fact]
    public async Task ApplyPatchCreatesAndDeletesEmptyFilesFromHeaderOnlySections()
    {
        using var directory = new TemporaryDirectory();
        var existingEmptyPath = Path.Combine(directory.RootPath, "existing-empty.txt");
        await File.WriteAllBytesAsync(existingEmptyPath, []);
        const string patch = "--- /dev/null\n+++ b/new-empty.txt\n--- a/existing-empty.txt\n+++ /dev/null\n";

        var results = await CreateOperations(directory.RootPath).ApplyPatchAsync(patch);

        Assert.Equal(2, results.Count);
        Assert.Equal("new-empty.txt", results[0].Path);
        Assert.Equal(0, results[0].HunksApplied);
        Assert.Equal(0, new FileInfo(Path.Combine(directory.RootPath, "new-empty.txt")).Length);
        Assert.Equal("existing-empty.txt", results[1].Path);
        Assert.True(results[1].Deleted);
        Assert.False(File.Exists(existingEmptyPath));
    }

    [Fact]
    public async Task ApplyPatchRejectsAbsoluteTraversalAndPatchHeaderEscapesWithoutWriting()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        var outsidePath = System.IO.Path.Combine(outside, "secret.txt");
        var insidePath = System.IO.Path.Combine(directory.RootPath, "inside.txt");
        const string original = "secret\n";
        await File.WriteAllTextAsync(outsidePath, original, new UTF8Encoding(false));
        await File.WriteAllTextAsync(insidePath, "inside\n", new UTF8Encoding(false));
        var operations = CreateOperations(directory.RootPath);

        var absolute = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.ApplyPatchAsync($"--- {outsidePath}\n+++ {outsidePath}\n@@ -1 +1 @@\n-secret\n+changed\n"));
        var traversal = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.ApplyPatchAsync("--- a/../outside/secret.txt\n+++ b/../outside/secret.txt\n@@ -1 +1 @@\n-secret\n+changed\n"));
        var laterEscapePatch = "--- a/inside.txt\n+++ b/inside.txt\n@@ -1 +1 @@\n-inside\n+changed\n--- a/../outside/secret.txt\n+++ b/../outside/secret.txt\n@@ -1 +1 @@\n-secret\n+changed\n";
        var laterEscape = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.ApplyPatchAsync(laterEscapePatch));

        Assert.Equal("invalid_path", absolute.Code);
        Assert.Contains(outsidePath, absolute.Message, StringComparison.Ordinal);
        Assert.Equal("path_outside_root", traversal.Code);
        Assert.Equal("path_outside_root", laterEscape.Code);
        Assert.Equal(original, await File.ReadAllTextAsync(outsidePath, new UTF8Encoding(false)));
        Assert.Equal("inside\n", await File.ReadAllTextAsync(insidePath, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task ApplyPatchRejectsSymbolicLinkEscapeWithoutWritingOutsideRoot()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside-link-target");
        var outsidePath = System.IO.Path.Combine(outside, "secret.txt");
        const string original = "secret\n";
        await File.WriteAllTextAsync(outsidePath, original, new UTF8Encoding(false));
        Directory.CreateSymbolicLink(System.IO.Path.Combine(directory.RootPath, "outside-link"), outside);

        var exception = await Assert.ThrowsAsync<FileSystemOperationException>(
            () => CreateOperations(directory.RootPath).ApplyPatchAsync("--- a/outside-link/secret.txt\n+++ b/outside-link/secret.txt\n@@ -1 +1 @@\n-secret\n+changed\n"));

        Assert.Equal("path_outside_root", exception.Code);
        Assert.Contains("outside-link/secret.txt", exception.Message, StringComparison.Ordinal);
        Assert.Equal(original, await File.ReadAllTextAsync(outsidePath, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task ApplyPatchRejectsNewFileCreationThroughSymbolicLinkEscape()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside-new-file-target");
        Directory.CreateSymbolicLink(System.IO.Path.Combine(directory.RootPath, "outside-link"), outside);

        var exception = await Assert.ThrowsAsync<FileSystemOperationException>(() => CreateOperations(directory.RootPath).ApplyPatchAsync(
            "--- /dev/null\n+++ b/outside-link/new.txt\n@@ -0,0 +1 @@\n+escaped\n"));

        Assert.Equal("path_outside_root", exception.Code);
        Assert.False(File.Exists(System.IO.Path.Combine(outside, "new.txt")));
    }

    [Fact]
    public async Task ApplyPatchRejectsWindowsJunctionEscapeWithoutWritingOutsideRoot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside-patch-junction-target");
        var outsidePath = System.IO.Path.Combine(outside, "secret.txt");
        const string original = "secret\n";
        await File.WriteAllTextAsync(outsidePath, original, new UTF8Encoding(false));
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
            var exception = await Assert.ThrowsAsync<FileSystemOperationException>(
                () => CreateOperations(directory.RootPath).ApplyPatchAsync("--- a/outside-junction/secret.txt\n+++ b/outside-junction/secret.txt\n@@ -1 +1 @@\n-secret\n+changed\n"));

            Assert.Equal("path_outside_root", exception.Code);
            Assert.Equal(original, await File.ReadAllTextAsync(outsidePath, new UTF8Encoding(false)));
        }
        finally
        {
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction);
            }
        }
    }

    [Fact]
    public async Task ApplyPatchRejectsNewFileCreationThroughWindowsJunctionEscape()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside-new-file-junction-target");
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
            var exception = await Assert.ThrowsAsync<FileSystemOperationException>(() => CreateOperations(directory.RootPath).ApplyPatchAsync(
                "--- /dev/null\n+++ b/outside-junction/new.txt\n@@ -0,0 +1 @@\n+escaped\n"));

            Assert.Equal("path_outside_root", exception.Code);
            Assert.False(File.Exists(System.IO.Path.Combine(outside, "new.txt")));
        }
        finally
        {
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction);
            }
        }
    }

    [Fact]
    public async Task ProtectsGitConfigFromDirectAndParentFilesystemMutations()
    {
        using var directory = new TemporaryDirectory();
        var gitDirectory = Path.Combine(directory.RootPath, ".git");
        Directory.CreateDirectory(gitDirectory);
        var gitConfig = Path.Combine(gitDirectory, "config");
        await File.WriteAllTextAsync(gitConfig, "[remote \"origin\"]\nurl = https://example.test/repo.git\n");
        await File.WriteAllTextAsync(Path.Combine(directory.RootPath, "safe.txt"), "safe\n");
        var operations = new FileSystemOperations(
            new RootedPathResolver(ServerRoot.Resolve(directory.RootPath)),
            new ProtectedGitConfigGuard(directory.RootPath));

        var directWrite = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.WriteAsync(".git/config", "changed"));
        var directEdit = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.EditAsync(".git/config", [new("origin", "changed")]));
        var directPatch = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.ApplyPatchAsync(
            "--- a/.git/config\n+++ b/.git/config\n@@ -1,2 +1,2 @@\n-[remote \"origin\"]\n+[remote \"changed\"]\n url = https://example.test/repo.git\n"));
        const string multiFilePatch = "--- a/safe.txt\n+++ b/safe.txt\n@@ -1 +1 @@\n-safe\n+changed\n--- a/.git/config\n+++ b/.git/config\n@@ -1,2 +1,2 @@\n-[remote \"origin\"]\n+[remote \"changed\"]\n url = https://example.test/repo.git\n";
        var multiFilePatchError = await Assert.ThrowsAsync<FileSystemOperationException>(() => operations.ApplyPatchAsync(multiFilePatch));
        var directDelete = Assert.Throws<FileSystemOperationException>(() => operations.Delete(".git/config"));
        var parentDelete = Assert.Throws<FileSystemOperationException>(() => operations.Delete(".git", recursive: true));
        var parentMove = Assert.Throws<FileSystemOperationException>(() => operations.Move(".git", "git-backup"));
        var parentCreate = Assert.Throws<FileSystemOperationException>(() => operations.CreateDirectory(".git"));

        Assert.All([directWrite, directEdit, directPatch, multiFilePatchError], error => Assert.Equal("git_config_protected", error.Code));
        Assert.Equal("safe\n", await File.ReadAllTextAsync(Path.Combine(directory.RootPath, "safe.txt")));
        Assert.All([directDelete, parentDelete, parentMove, parentCreate], error => Assert.Equal("git_config_protected", error.Code));
        Assert.Contains("example.test", await File.ReadAllTextAsync(gitConfig), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(directory.RootPath, "safe.txt")));
        Assert.False(Directory.Exists(Path.Combine(directory.RootPath, "git-backup")));
    }

    private static FileSystemOperations CreateOperations(string rootPath)
    {
        var root = ServerRoot.Resolve(rootPath);
        return new FileSystemOperations(new RootedPathResolver(root));
    }
}

