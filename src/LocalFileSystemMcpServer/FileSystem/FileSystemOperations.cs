using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LocalFileSystemMcpServer.FileSystem;

public sealed record FileSystemEntry(string Name, string Type);

public sealed record FileSystemStat(string Path, string Type, long? SizeBytes, DateTimeOffset LastModifiedUtc);

public sealed record FileSystemReadRequest(string Path, int? StartLine = null, int? EndLine = null);

public sealed record FileSystemReadResult(
    string Path,
    bool IsBinary,
    long SizeBytes,
    int? TotalLines,
    string Sha256,
    string? Content,
    bool Truncated,
    int? StartLine = null,
    int? EndLine = null);

public sealed record FileSystemDirectoryCreateResult(string Path, bool Created);

public sealed record FileSystemWriteResult(string Path, bool Created, long SizeBytes, string Sha256);

public sealed record FileSystemWriteRequest(string Path, string Content, string? ExpectedPreviousSha256 = null);

public sealed record FileSystemWriteError(string Code, string Message);

public sealed record FileSystemWriteItemResult(
    string Path,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Created = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? SizeBytes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Sha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FileSystemWriteError? Error = null);

public sealed record FileSystemTextReplacement(string OldText, string NewText);

public sealed record FileSystemEditResult(string Path, string Sha256, string Diff);

public sealed record FileSystemApplyPatchResult(
    string Path,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Sha256,
    int HunksApplied,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Deleted = null);

public sealed record FileSystemDeleteResult(string Path, bool Deleted);

public sealed record FileSystemMoveResult(string SourcePath, string DestinationPath, bool Overwritten);

public sealed class FileSystemOperations(RootedPathResolver pathResolver, ProtectedGitConfigGuard? protectedGitConfig = null)
{
    private const int MaximumResponseBytes = 65_536;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Regex UnifiedHunkHeader = new(
        @"^@@ -(?<oldStart>[0-9]+)(?:,(?<oldCount>[0-9]+))? \+(?<newStart>[0-9]+)(?:,(?<newCount>[0-9]+))? @@(?: .*)?$",
        RegexOptions.CultureInvariant);

    public FileSystemMoveResult Move(string sourcePath, string destinationPath, bool overwrite = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = pathResolver.ResolveExistingPath(sourcePath);
        var destination = pathResolver.ResolveDirectoryCreationPath(destinationPath);
        protectedGitConfig?.EnsureMutationAllowed(sourcePath, source);
        protectedGitConfig?.EnsureMutationAllowed(destinationPath, destination);
        if (IsSelectedRoot(source) || IsSelectedRoot(destination))
            throw new FileSystemOperationException("root_move_forbidden", "The selected root cannot be moved or replaced. Choose paths beneath the root.");
        if (string.Equals(source, destination, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new FileSystemOperationException("same_path", "Source and destination identify the same path. Choose a different destination.");

        var sourceIsDirectory = Directory.Exists(source);
        var sourceIsFile = File.Exists(source);
        if (!sourceIsDirectory && !sourceIsFile)
            throw new FileSystemOperationException("path_not_found", $"Source '{sourcePath}' does not exist under the selected root.");
        if (sourceIsDirectory && destination.StartsWith(System.IO.Path.TrimEndingDirectorySeparator(source) + System.IO.Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new FileSystemOperationException("move_into_self", "A directory cannot be moved into itself or one of its descendants.");

        var destinationExists = File.Exists(destination) || Directory.Exists(destination);
        if (destinationExists && !overwrite)
            throw new FileSystemOperationException("destination_exists", $"Destination '{destinationPath}' already exists. Set overwrite to true to replace it.");
        if (destinationExists && Directory.Exists(destination) != sourceIsDirectory)
            throw new FileSystemOperationException("destination_type_mismatch", "Source and destination must both be files or both be directories.");

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var overwritten = destinationExists;
            if (destinationExists)
            {
                if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
                else File.Delete(destination);
            }
            if (sourceIsDirectory) Directory.Move(source, destination);
            else File.Move(source, destination);
            return new FileSystemMoveResult(sourcePath, destinationPath, overwritten);
        }
        catch (UnauthorizedAccessException) { throw new FileSystemOperationException("access_denied", "The source or destination cannot be moved."); }
        catch (FileNotFoundException) { throw new FileSystemOperationException("path_not_found", $"Source '{sourcePath}' does not exist under the selected root."); }
        catch (DirectoryNotFoundException) { throw new FileSystemOperationException("path_not_found", $"A source or destination parent for '{sourcePath}' or '{destinationPath}' is unavailable."); }
        catch (IOException exception) { throw new FileSystemOperationException("io_error", $"The move from '{sourcePath}' to '{destinationPath}' failed: {exception.Message}"); }
    }

    private bool IsSelectedRoot(string path) => string.Equals(
        System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path)),
        System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(pathResolver.RootPath)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public FileSystemDeleteResult Delete(string relativePath, bool recursive = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targetPath = pathResolver.ResolveExistingPath(relativePath);
        protectedGitConfig?.EnsureMutationAllowed(relativePath, targetPath);
        if (string.Equals(
                System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(targetPath)),
                System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(pathResolver.RootPath)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new FileSystemOperationException("root_delete_forbidden", "The selected root cannot be deleted. Choose a file or directory beneath the root.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(targetPath))
            {
                if (!recursive && Directory.EnumerateFileSystemEntries(targetPath).Any())
                {
                    throw new FileSystemOperationException("directory_not_empty", $"Directory '{relativePath}' is not empty. Set recursive to true to delete it and its contents.");
                }

                Directory.Delete(targetPath, recursive);
            }
            else
            {
                File.Delete(targetPath);
            }

            return new FileSystemDeleteResult(relativePath, true);
        }
        catch (FileSystemOperationException)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            throw new FileSystemOperationException("access_denied", $"Path '{relativePath}' cannot be deleted.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new FileSystemOperationException("path_not_found", $"Path '{relativePath}' does not exist under the selected root.");
        }
        catch (FileNotFoundException)
        {
            throw new FileSystemOperationException("path_not_found", $"Path '{relativePath}' does not exist under the selected root.");
        }
        catch (IOException exception)
        {
            throw new FileSystemOperationException("io_error", $"Path '{relativePath}' could not be deleted: {exception.Message}");
        }
    }

    public FileSystemStat Stat(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targetPath = pathResolver.ResolveExistingPath(relativePath);

        try
        {
            var attributes = File.GetAttributes(targetPath);
            var lastModifiedUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(targetPath));
            if ((attributes & FileAttributes.Directory) != 0)
            {
                return new FileSystemStat(relativePath, "directory", null, lastModifiedUtc);
            }

            return new FileSystemStat(relativePath, "file", new FileInfo(targetPath).Length, lastModifiedUtc);
        }
        catch (FileNotFoundException)
        {
            throw new FileSystemOperationException("path_not_found", $"Path '{relativePath}' does not exist under the selected root.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new FileSystemOperationException("path_not_found", $"Path '{relativePath}' does not exist under the selected root.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new FileSystemOperationException("access_denied", $"Path '{relativePath}' cannot be inspected.");
        }
        catch (IOException exception)
        {
            throw new FileSystemOperationException("io_error", $"Path '{relativePath}' could not be inspected: {exception.Message}");
        }
    }

    public IReadOnlyList<FileSystemEntry> List(string relativePath, CancellationToken cancellationToken = default)
    {
        var directoryPath = pathResolver.ResolveExistingDirectory(relativePath);
        var entries = new List<FileSystemEntry>();

        try
        {
            foreach (var entryPath in Directory.EnumerateFileSystemEntries(directoryPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(entryPath);
                var type = (attributes & FileAttributes.ReparsePoint) != 0
                    ? "link"
                    : (attributes & FileAttributes.Directory) != 0 ? "directory" : "file";
                entries.Add(new FileSystemEntry(System.IO.Path.GetFileName(entryPath), type));
            }
        }
        catch (UnauthorizedAccessException)
        {
            throw new FileSystemOperationException("access_denied", $"Directory '{relativePath}' cannot be listed.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new FileSystemOperationException("path_not_found", $"Directory '{relativePath}' does not exist under the selected root.");
        }

        return entries.OrderBy(entry => entry.Name, StringComparer.Ordinal).ToArray();
    }

    public FileSystemDirectoryCreateResult CreateDirectory(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targetPath = pathResolver.ResolveDirectoryCreationPath(relativePath);
        protectedGitConfig?.EnsureMutationAllowed(relativePath, targetPath);
        if (File.Exists(targetPath))
        {
            throw new FileSystemOperationException(
                "path_exists_not_directory",
                $"Path '{relativePath}' already exists as a file. Choose a directory path that is not an existing file.");
        }

        var existed = Directory.Exists(targetPath);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(targetPath);
            return new FileSystemDirectoryCreateResult(relativePath, !existed);
        }
        catch (UnauthorizedAccessException)
        {
            throw new FileSystemOperationException("access_denied", $"Directory '{relativePath}' cannot be created.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new FileSystemOperationException("path_not_found", $"A parent directory for '{relativePath}' is unavailable.");
        }
        catch (IOException) when (File.Exists(targetPath))
        {
            throw new FileSystemOperationException(
                "path_exists_not_directory",
                $"Path '{relativePath}' already exists as a file. Choose a directory path that is not an existing file.");
        }
        catch (IOException exception)
        {
            throw new FileSystemOperationException("io_error", $"Directory '{relativePath}' could not be created: {exception.Message}");
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FileSystemOperationException("invalid_path", $"The relative path is invalid: {exception.Message}");
        }
    }

    public async Task<IReadOnlyList<FileSystemWriteItemResult>> WriteManyAsync(
        IReadOnlyList<FileSystemWriteRequest> requests,
        CancellationToken cancellationToken = default)
    {
        if (requests is null)
            throw new FileSystemOperationException("invalid_request", "Provide a list of file writes.");

        var results = new List<FileSystemWriteItemResult>(requests.Count);
        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request?.Path is null || request.Content is null)
            {
                results.Add(new(request?.Path ?? "", Error: new("invalid_request", "Each write requires path and content.")));
                continue;
            }

            try
            {
                var write = await WriteAsync(request.Path, request.Content, request.ExpectedPreviousSha256, cancellationToken);
                results.Add(new(write.Path, write.Created, write.SizeBytes, write.Sha256));
            }
            catch (FileSystemOperationException exception)
            {
                results.Add(new(request.Path, Error: new(exception.Code, exception.Message)));
            }
        }

        return results;
    }

    public async Task<FileSystemWriteResult> WriteAsync(
        string relativePath,
        string content,
        string? expectedPreviousSha256 = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (expectedPreviousSha256 is not null &&
            (expectedPreviousSha256.Length != 64 || expectedPreviousSha256.Any(character => !Uri.IsHexDigit(character))))
        {
            throw new FileSystemOperationException(
                "invalid_hash",
                "expectedPreviousSha256 must contain exactly 64 hexadecimal characters representing a SHA-256 hash.");
        }

        byte[] bytes;
        try
        {
            bytes = StrictUtf8.GetBytes(content);
        }
        catch (EncoderFallbackException)
        {
            throw new FileSystemOperationException("invalid_content", "Content must be valid UTF-8 text.");
        }

        var targetPath = pathResolver.ResolveDirectoryCreationPath(relativePath);
        protectedGitConfig?.EnsureMutationAllowed(relativePath, targetPath);
        if (Directory.Exists(targetPath))
        {
            throw new FileSystemOperationException("not_a_file", $"Path '{relativePath}' is a directory. Choose a file path.");
        }

        if (expectedPreviousSha256 is not null && !File.Exists(targetPath))
        {
            throw new FileSystemOperationException(
                "content_hash_mismatch",
                $"File '{relativePath}' does not exist, so its previous content hash cannot match. Remove expectedPreviousSha256 to create it.");
        }

        try
        {
            var parentPath = System.IO.Path.GetDirectoryName(targetPath);
            if (parentPath is null)
            {
                throw new FileSystemOperationException("invalid_path", "The file path must identify a file beneath the selected root.");
            }

            Directory.CreateDirectory(parentPath);
            targetPath = pathResolver.ResolveDirectoryCreationPath(relativePath);
            protectedGitConfig?.EnsureMutationAllowed(relativePath, targetPath);

            if (Directory.Exists(targetPath))
            {
                throw new FileSystemOperationException("not_a_file", $"Path '{relativePath}' is a directory. Choose a file path.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var created = !File.Exists(targetPath);
            if (expectedPreviousSha256 is null)
            {
                await using var stream = new FileStream(
                    targetPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    useAsync: true);
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            else
            {
                try
                {
                    await using var stream = new FileStream(
                        targetPath,
                        FileMode.Open,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        bufferSize: 4096,
                        useAsync: true);
                    var previousHash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
                    if (!string.Equals(previousHash, expectedPreviousSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new FileSystemOperationException(
                            "content_hash_mismatch",
                            $"File '{relativePath}' changed since it was read. Expected SHA-256 {expectedPreviousSha256}, but found {previousHash}; read it again before writing.");
                    }

                    stream.Position = 0;
                    stream.SetLength(0);
                    await stream.WriteAsync(bytes, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    created = false;
                }
                catch (FileNotFoundException)
                {
                    throw new FileSystemOperationException(
                        "content_hash_mismatch",
                        $"File '{relativePath}' no longer exists, so its previous content hash cannot match; read it again before writing.");
                }
                catch (DirectoryNotFoundException)
                {
                    throw new FileSystemOperationException(
                        "content_hash_mismatch",
                        $"File '{relativePath}' no longer exists, so its previous content hash cannot match; read it again before writing.");
                }
            }

            return new FileSystemWriteResult(
                relativePath,
                created,
                bytes.LongLength,
                Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        }
        catch (UnauthorizedAccessException)
        {
            throw new FileSystemOperationException("access_denied", $"File '{relativePath}' cannot be written.");
        }
        catch (FileNotFoundException)
        {
            throw new FileSystemOperationException("path_not_found", $"A parent directory for '{relativePath}' is unavailable.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new FileSystemOperationException("path_not_found", $"A parent directory for '{relativePath}' is unavailable.");
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FileSystemOperationException("invalid_path", $"The relative path is invalid: {exception.Message}");
        }
        catch (IOException exception)
        {
            throw new FileSystemOperationException("io_error", $"File '{relativePath}' could not be written: {exception.Message}");
        }
    }

    public async Task<FileSystemEditResult> EditAsync(
        string relativePath,
        IReadOnlyList<FileSystemTextReplacement> replacements,
        string? expectedSha256 = null,
        CancellationToken cancellationToken = default)
    {
        if (replacements is null || replacements.Count == 0 || replacements.Any(r => r is null || string.IsNullOrEmpty(r.OldText) || r.NewText is null))
            throw new FileSystemOperationException("invalid_replacements", "Provide a non-empty list of replacements with non-empty oldText and newText values.");
        if (expectedSha256 is not null && (expectedSha256.Length != 64 || expectedSha256.Any(c => !Uri.IsHexDigit(c))))
            throw new FileSystemOperationException("invalid_hash", "expectedSha256 must contain exactly 64 hexadecimal characters representing a SHA-256 hash.");

        var target = pathResolver.ResolveExistingPath(relativePath);
        protectedGitConfig?.EnsureMutationAllowed(relativePath, target);
        try
        {
            if (Directory.Exists(target)) throw new FileSystemOperationException("not_a_file", $"Path '{relativePath}' is a directory, not a file.");
            var originalBytes = await File.ReadAllBytesAsync(target, cancellationToken);
            string original;
            try { original = StrictUtf8.GetString(originalBytes); }
            catch (DecoderFallbackException) { throw new FileSystemOperationException("not_utf8_text", $"File '{relativePath}' is not valid UTF-8 text."); }
            if (original.Contains('\0')) throw new FileSystemOperationException("not_utf8_text", $"File '{relativePath}' contains binary data and cannot be edited as text.");
            var hash = Convert.ToHexString(SHA256.HashData(originalBytes)).ToLowerInvariant();
            if (expectedSha256 is not null && !string.Equals(hash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new FileSystemOperationException("content_hash_mismatch", $"File '{relativePath}' changed since it was read; expected SHA-256 {expectedSha256}, found {hash}. Read it again before editing.");
            var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var updated = original;
            for (var i = 0; i < replacements.Count; i++)
            {
                var replacement = replacements[i];
                var first = updated.IndexOf(replacement.OldText, StringComparison.Ordinal);
                if (first < 0) throw new FileSystemOperationException("edit_match_not_found", $"Replacement {i + 1} did not match. Check oldText against the current file content.");
                if (updated.IndexOf(replacement.OldText, first + replacement.OldText.Length, StringComparison.Ordinal) >= 0)
                    throw new FileSystemOperationException("edit_match_ambiguous", $"Replacement {i + 1} matched more than once. Make oldText more specific.");
                var normalizedNewText = replacement.NewText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal);
                updated = string.Concat(updated.AsSpan(0, first), normalizedNewText, updated.AsSpan(first + replacement.OldText.Length));
            }
            var updatedBytes = StrictUtf8.GetBytes(updated);
            var diff = CreateEditDiff(relativePath, original, updated);
            await File.WriteAllBytesAsync(target, updatedBytes, cancellationToken);
            return new FileSystemEditResult(relativePath, Convert.ToHexString(SHA256.HashData(updatedBytes)).ToLowerInvariant(), diff);
        }
        catch (FileSystemOperationException) { throw; }
        catch (FileNotFoundException) { throw new FileSystemOperationException("path_not_found", $"File '{relativePath}' does not exist under the selected root."); }
        catch (DirectoryNotFoundException) { throw new FileSystemOperationException("path_not_found", $"File '{relativePath}' does not exist under the selected root."); }
        catch (UnauthorizedAccessException) { throw new FileSystemOperationException("access_denied", $"File '{relativePath}' cannot be edited."); }
        catch (IOException ex) { throw new FileSystemOperationException("io_error", $"File '{relativePath}' could not be edited: {ex.Message}"); }
    }

    public async Task<IReadOnlyList<FileSystemApplyPatchResult>> ApplyPatchAsync(
        string patch,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(patch))
        {
            throw CreatePatchException("invalid_patch", "(patch)", "(empty patch)", "Provide a unified diff with file headers and at least one hunk.");
        }

        var lines = SplitUnifiedPatchLines(patch, "(patch)");
        var sections = ParseUnifiedPatchSections(lines);
        var prepared = new List<PreparedFilePatch>(sections.Count);
        foreach (var section in sections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            prepared.Add(await PreparePatchSectionAsync(section, cancellationToken));
        }

        foreach (var item in prepared)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await EnsurePreparedPatchIsCurrentAsync(item, cancellationToken);
        }

        var results = new List<FileSystemApplyPatchResult>(prepared.Count);
        foreach (var item in prepared)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await WritePreparedPatchAsync(item, cancellationToken));
        }

        return results;
    }

    private async Task<PreparedFilePatch> PreparePatchSectionAsync(PatchSection section, CancellationToken cancellationToken)
    {
        string targetPath;
        try
        {
            targetPath = section.IsCreation
                ? ResolvePatchCreationPath(section.Path)
                : ResolvePatchTargetPath(section.Path, section.Path);
            protectedGitConfig?.EnsureMutationAllowed(section.Path, targetPath);
        }
        catch (FileSystemOperationException exception)
        {
            throw CreatePatchException(exception.Code, section.Path, section.HeaderFragment, exception.Message);
        }

        if (section.IsCreation && (File.Exists(targetPath) || Directory.Exists(targetPath)))
        {
            throw CreatePatchException("path_exists", section.Path, section.HeaderFragment, "The target already exists and cannot be created by a patch.");
        }

        if (!section.IsCreation && Directory.Exists(targetPath))
        {
            throw CreatePatchException("not_a_file", section.Path, section.HeaderFragment, "The patch target is a directory. Choose a file instead.");
        }

        byte[]? originalBytes = null;
        var hasUtf8Bom = false;
        string originalText = string.Empty;
        if (!section.IsCreation)
        {
            try
            {
                originalBytes = await File.ReadAllBytesAsync(targetPath, cancellationToken);
            }
            catch (FileNotFoundException)
            {
                throw CreatePatchException("path_not_found", section.Path, section.HeaderFragment, "The file no longer exists under the selected root.");
            }
            catch (DirectoryNotFoundException)
            {
                throw CreatePatchException("path_not_found", section.Path, section.HeaderFragment, "The file no longer exists under the selected root.");
            }
            catch (UnauthorizedAccessException)
            {
                throw CreatePatchException("access_denied", section.Path, section.HeaderFragment, "The file cannot be read for patch preflight.");
            }
            catch (IOException exception)
            {
                throw CreatePatchException("io_error", section.Path, section.HeaderFragment, $"The file could not be read for patch preflight: {exception.Message}");
            }

            hasUtf8Bom = originalBytes.Length >= 3 && originalBytes[0] == 0xEF && originalBytes[1] == 0xBB && originalBytes[2] == 0xBF;
            try
            {
                originalText = StrictUtf8.GetString(originalBytes, hasUtf8Bom ? 3 : 0, originalBytes.Length - (hasUtf8Bom ? 3 : 0));
            }
            catch (DecoderFallbackException)
            {
                throw CreatePatchException("not_utf8_text", section.Path, section.HeaderFragment, "The file is not valid UTF-8 text and cannot be patched.");
            }

            if (originalText.Contains('\0'))
            {
                throw CreatePatchException("not_utf8_text", section.Path, section.HeaderFragment, "The file contains binary data and cannot be patched as text.");
            }
        }

        IReadOnlyList<PatchFileLine> sourceLines = section.IsCreation ? Array.Empty<PatchFileLine>() : ParsePatchFileLines(originalText);
        List<PatchFileLine> updatedLines;
        int hunkCount;
        if (section.Lines.Count == 2)
        {
            if (section.IsDeletion && originalBytes?.Length != 0)
            {
                throw CreatePatchException("patch_not_applicable", section.Path, section.HeaderFragment, "A deletion without hunks can remove only an empty file.");
            }

            updatedLines = [];
            hunkCount = 0;
        }
        else
        {
            updatedLines = ApplyUnifiedHunks(sourceLines, section.Lines, 2, section.Path, out hunkCount);
        }
        if (section.IsDeletion && updatedLines.Count != 0)
        {
            throw CreatePatchException("partial_deletion", section.Path, section.Lines[^1], "Deletion hunks must remove the entire file.");
        }

        byte[]? updatedBytes = null;
        if (!section.IsDeletion)
        {
            var updatedText = string.Concat(updatedLines.Select(line => line.Text + line.Terminator));
            if (!section.IsCreation && string.Equals(originalText, updatedText, StringComparison.Ordinal))
            {
                throw CreatePatchException("patch_no_changes", section.Path, section.Lines[^1], "The patch does not change the file.");
            }

            var updatedBody = StrictUtf8.GetBytes(updatedText);
            if (hasUtf8Bom)
            {
                updatedBytes = new byte[updatedBody.Length + 3];
                updatedBytes[0] = 0xEF;
                updatedBytes[1] = 0xBB;
                updatedBytes[2] = 0xBF;
                updatedBody.CopyTo(updatedBytes, 3);
            }
            else
            {
                updatedBytes = updatedBody;
            }
        }

        return new PreparedFilePatch(section, targetPath, originalBytes, updatedBytes, hunkCount);
    }

    private async Task EnsurePreparedPatchIsCurrentAsync(PreparedFilePatch item, CancellationToken cancellationToken)
    {
        var section = item.Section;
        string currentPath;
        try
        {
            currentPath = section.IsCreation
                ? ResolvePatchCreationPath(section.Path)
                : ResolvePatchTargetPath(section.Path, section.Path);
        }
        catch (FileSystemOperationException exception)
        {
            throw CreatePatchException("path_changed", section.Path, section.HeaderFragment, exception.Message);
        }

        if (!PathsEqual(item.TargetPath, currentPath))
        {
            throw CreatePatchException("path_changed", section.Path, section.HeaderFragment, "The path resolved to a different target after preflight. Read the file again and retry.");
        }

        if (section.IsCreation)
        {
            if (File.Exists(currentPath) || Directory.Exists(currentPath))
            {
                throw CreatePatchException("path_changed", section.Path, section.HeaderFragment, "The target was created after patch preflight. Read the file again and retry.");
            }

            return;
        }

        try
        {
            var currentBytes = await File.ReadAllBytesAsync(currentPath, cancellationToken);
            if (item.OriginalBytes is null || !currentBytes.AsSpan().SequenceEqual(item.OriginalBytes))
            {
                throw CreatePatchException("path_changed", section.Path, section.HeaderFragment, "The file changed after patch preflight. Read it again and retry.");
            }
        }
        catch (FileSystemOperationException)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            throw CreatePatchException("path_changed", section.Path, section.HeaderFragment, "The file no longer exists after patch preflight. Read it again and retry.");
        }
        catch (DirectoryNotFoundException)
        {
            throw CreatePatchException("path_changed", section.Path, section.HeaderFragment, "The file no longer exists after patch preflight. Read it again and retry.");
        }
    }

    private static async Task<FileSystemApplyPatchResult> WritePreparedPatchAsync(PreparedFilePatch item, CancellationToken cancellationToken)
    {
        var section = item.Section;
        try
        {
            if (section.IsDeletion)
            {
                File.Delete(item.TargetPath);
                return new FileSystemApplyPatchResult(section.Path, null, item.HunkCount, true);
            }

            var bytes = item.UpdatedBytes ?? throw new InvalidOperationException("A non-deletion patch must contain prepared file bytes.");
            if (section.IsCreation)
            {
                await using var stream = new FileStream(item.TargetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await stream.WriteAsync(bytes, cancellationToken);
            }
            else
            {
                await File.WriteAllBytesAsync(item.TargetPath, bytes, cancellationToken);
            }

            return new FileSystemApplyPatchResult(section.Path, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), item.HunkCount);
        }
        catch (UnauthorizedAccessException)
        {
            throw CreatePatchException("access_denied", section.Path, section.HeaderFragment, "The file cannot be changed.");
        }
        catch (DirectoryNotFoundException)
        {
            throw CreatePatchException("path_not_found", section.Path, section.HeaderFragment, "The file or parent directory no longer exists under the selected root.");
        }
        catch (FileNotFoundException)
        {
            throw CreatePatchException("path_not_found", section.Path, section.HeaderFragment, "The file no longer exists under the selected root.");
        }
        catch (IOException exception)
        {
            throw CreatePatchException("io_error", section.Path, section.HeaderFragment, $"The file could not be changed: {exception.Message}");
        }
    }

    private List<PatchSection> ParseUnifiedPatchSections(IReadOnlyList<string> lines)
    {
        var sections = new List<PatchSection>();
        var targets = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var index = 0;
        while (index < lines.Count)
        {
            while (index < lines.Count && lines[index].Length == 0)
            {
                index++;
            }

            if (index >= lines.Count)
            {
                break;
            }

            string? gitOldPath = null;
            string? gitNewPath = null;
            var newFileMode = false;
            var deletedFileMode = false;
            if (lines[index].StartsWith("diff --git ", StringComparison.Ordinal))
            {
                (gitOldPath, gitNewPath) = ParseGitDiffHeader(lines[index], "(patch)");
                index++;
                while (index < lines.Count && !lines[index].StartsWith("--- ", StringComparison.Ordinal))
                {
                    var metadata = lines[index];
                    if (metadata.StartsWith("index ", StringComparison.Ordinal))
                    {
                        index++;
                        continue;
                    }

                    if (metadata.StartsWith("new file mode ", StringComparison.Ordinal))
                    {
                        newFileMode = true;
                        index++;
                        continue;
                    }

                    if (metadata.StartsWith("deleted file mode ", StringComparison.Ordinal))
                    {
                        deletedFileMode = true;
                        index++;
                        continue;
                    }

                    if (metadata.StartsWith("rename ", StringComparison.Ordinal) || metadata.StartsWith("copy ", StringComparison.Ordinal))
                    {
                        throw CreatePatchException("unsupported_patch", "(patch)", metadata, "Rename and copy patches are not supported.");
                    }

                    throw CreatePatchException("invalid_patch", "(patch)", metadata, "Expected file headers after the optional Git diff metadata.");
                }
            }

            if (index + 1 >= lines.Count || !lines[index].StartsWith("--- ", StringComparison.Ordinal))
            {
                var fragment = index < lines.Count ? lines[index] : "(missing file headers)";
                throw CreatePatchException("invalid_patch", "(patch)", fragment, "Each file section must begin with a '---' header followed by a '+++' header.");
            }

            var headerIndex = index;
            var oldHeader = lines[index++];
            var newHeader = lines[index++];
            if (!newHeader.StartsWith("+++ ", StringComparison.Ordinal))
            {
                throw CreatePatchException("invalid_patch", "(patch)", newHeader, "The '+++' header must follow the '---' header.");
            }

            var oldValue = ParseUnifiedFileHeaderPath(oldHeader, "--- ", "(patch)");
            var newValue = ParseUnifiedFileHeaderPath(newHeader, "+++ ", "(patch)");
            var oldIsNull = IsNullDiffPath(oldValue);
            var newIsNull = IsNullDiffPath(newValue);
            if (oldIsNull && newIsNull)
            {
                throw CreatePatchException("invalid_patch", "(patch)", $"{oldHeader} | {newHeader}", "A file section cannot use /dev/null for both headers.");
            }

            var isCreation = oldIsNull;
            var isDeletion = newIsNull;
            if ((newFileMode && !isCreation) || (deletedFileMode && !isDeletion) || (newFileMode && deletedFileMode))
            {
                throw CreatePatchException("invalid_patch", "(patch)", lines[headerIndex], "Git file mode metadata does not match the creation or deletion headers.");
            }

            var oldRelativePath = oldIsNull ? null : NormalizeDiffHeaderPath(oldValue, "a", oldHeader);
            var newRelativePath = newIsNull ? null : NormalizeDiffHeaderPath(newValue, "b", newHeader);
            var relativePath = oldRelativePath ?? newRelativePath!;
            var targetPath = ResolveDiffHeaderTarget(relativePath, oldRelativePath is null ? newHeader : oldHeader);
            if (oldRelativePath is not null && newRelativePath is not null)
            {
                var newTargetPath = ResolveDiffHeaderTarget(newRelativePath, newHeader);
                if (!PathsEqual(targetPath, newTargetPath))
                {
                    throw CreatePatchException("patch_path_mismatch", relativePath, $"{oldHeader} | {newHeader}", "The old and new headers must identify the same file. Rename patches are not supported.");
                }
            }

            if (gitOldPath is not null && gitNewPath is not null)
            {
                var gitFragment = $"diff --git {gitOldPath} {gitNewPath}";
                var gitOldRelative = NormalizeDiffHeaderPath(gitOldPath, "a", gitFragment);
                var gitNewRelative = NormalizeDiffHeaderPath(gitNewPath, "b", gitFragment);
                var gitOldTarget = ResolveDiffHeaderTarget(gitOldRelative, gitFragment);
                var gitNewTarget = ResolveDiffHeaderTarget(gitNewRelative, gitFragment);
                if (!PathsEqual(gitOldTarget, targetPath) || !PathsEqual(gitNewTarget, targetPath))
                {
                    throw CreatePatchException("patch_path_mismatch", relativePath, gitFragment, "The Git diff header does not identify the file named by the unified file headers.");
                }
            }

            var sectionEnd = FindUnifiedHunkSectionEnd(lines, index, relativePath, isCreation || isDeletion);
            var sectionLines = lines.Skip(headerIndex).Take(sectionEnd - headerIndex).ToArray();
            var targetKey = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(targetPath));
            if (!targets.Add(targetKey))
            {
                throw CreatePatchException("duplicate_patch_path", relativePath, oldHeader, "Each file may appear only once in a patch.");
            }

            sections.Add(new PatchSection(relativePath, isCreation, isDeletion, sectionLines, $"{oldHeader} | {newHeader}"));
            index = sectionEnd;
        }

        if (sections.Count == 0)
        {
            throw CreatePatchException("invalid_patch", "(patch)", "(empty patch)", "Provide at least one unified diff file section.");
        }

        return sections;
    }

    private int FindUnifiedHunkSectionEnd(IReadOnlyList<string> lines, int hunkStart, string relativePath, bool allowNoHunks)
    {
        var index = hunkStart;
        var hunkCount = 0;
        while (index < lines.Count && lines[index].StartsWith("@@ ", StringComparison.Ordinal))
        {
            var hunkHeader = lines[index];
            var match = UnifiedHunkHeader.Match(hunkHeader);
            if (!match.Success)
            {
                throw CreatePatchException("invalid_patch", relativePath, hunkHeader, "Expected a valid unified hunk header such as '@@ -1,2 +1,2 @@'.");
            }

            var oldCount = match.Groups["oldCount"].Success ? ParseHunkNumber(match.Groups["oldCount"].Value, hunkHeader, relativePath) : 1;
            var newCount = match.Groups["newCount"].Success ? ParseHunkNumber(match.Groups["newCount"].Value, hunkHeader, relativePath) : 1;
            index++;
            var consumedOld = 0;
            var consumedNew = 0;
            while (consumedOld < oldCount || consumedNew < newCount)
            {
                if (index >= lines.Count)
                {
                    throw CreatePatchException("invalid_patch", relativePath, "(end of patch)", "The hunk ended before its declared line counts were satisfied.");
                }

                var patchLine = lines[index++];
                if (patchLine.Length == 0 || patchLine[0] is not (' ' or '-' or '+'))
                {
                    throw CreatePatchException("invalid_patch", relativePath, patchLine, "Hunk lines must start with a space, '+' or '-'.");
                }

                if (patchLine[0] is ' ' or '-')
                {
                    consumedOld++;
                }

                if (patchLine[0] is ' ' or '+')
                {
                    consumedNew++;
                }

                if (consumedOld > oldCount || consumedNew > newCount)
                {
                    throw CreatePatchException("invalid_patch", relativePath, patchLine, "The hunk contains more lines than its header declares.");
                }

                if (index < lines.Count && lines[index] == "\\ No newline at end of file")
                {
                    index++;
                }
            }

            hunkCount++;
        }

        if (hunkCount == 0 && !allowNoHunks)
        {
            var fragment = hunkStart < lines.Count ? lines[hunkStart] : "(missing hunk)";
            throw CreatePatchException("invalid_patch", relativePath, fragment, "A unified diff file section must contain at least one hunk.");
        }

        if (index < lines.Count && lines[index].Length != 0 &&
            !lines[index].StartsWith("diff --git ", StringComparison.Ordinal) &&
            !lines[index].StartsWith("--- ", StringComparison.Ordinal))
        {
            throw CreatePatchException("invalid_patch", relativePath, lines[index], "Unexpected content after the file's hunks.");
        }

        return index;
    }

    private string NormalizeDiffHeaderPath(string headerPath, string prefix, string fragment)
    {
        if (IsNullDiffPath(headerPath))
        {
            throw CreatePatchException("invalid_patch", "(patch)", fragment, "A /dev/null header does not identify a file path.");
        }

        var relativePath = headerPath.StartsWith($"{prefix}/", StringComparison.Ordinal)
            ? headerPath[(prefix.Length + 1)..]
            : headerPath;
        try
        {
            ValidateRelativePatchPath(relativePath);
        }
        catch (FileSystemOperationException exception)
        {
            throw CreatePatchException(exception.Code, relativePath, fragment, exception.Message);
        }

        return relativePath;
    }

    private string ResolveDiffHeaderTarget(string relativePath, string fragment)
    {
        try
        {
            ValidateRelativePatchPath(relativePath);
            return pathResolver.ResolveDirectoryCreationPath(relativePath);
        }
        catch (FileSystemOperationException exception)
        {
            throw CreatePatchException(exception.Code, relativePath, fragment, exception.Message);
        }
    }

    private static bool IsNullDiffPath(string path) =>
        path.Equals("/dev/null", StringComparison.OrdinalIgnoreCase) || path.Equals("NUL", StringComparison.OrdinalIgnoreCase);
    private string ResolvePatchCreationPath(string path)
    {
        try
        {
            ValidateRelativePatchPath(path);
            var targetPath = pathResolver.ResolveDirectoryCreationPath(path);
            var parentPath = System.IO.Path.GetDirectoryName(targetPath);
            if (parentPath is null || !Directory.Exists(parentPath))
            {
                throw new FileSystemOperationException("path_not_found", $"Parent directory for '{path}' does not exist under the selected root.");
            }

            return targetPath;
        }
        catch (FileSystemOperationException ex) { throw new FileSystemOperationException(ex.Code, $"Patch path '{path}' cannot be created: {ex.Message}"); }
    }

    private string ResolvePatchTargetPath(string path, string relativePath)
    {
        try
        {
            ValidateRelativePatchPath(path);
            return pathResolver.ResolveExistingPath(path);
        }
        catch (FileSystemOperationException exception)
        {
            throw new FileSystemOperationException(
                exception.Code,
                $"Patch path '{relativePath}' cannot use path fragment '{path}': {exception.Message}");
        }
    }

    private static void ValidateRelativePatchPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new FileSystemOperationException("invalid_path", "Path must identify an existing file relative to the selected root.");
        }

        if (IsAbsolutePatchPath(path))
        {
            throw new FileSystemOperationException("invalid_path", "Absolute paths are not accepted. Provide a path relative to the selected root.");
        }

        if (ContainsParentTraversal(path))
        {
            throw new FileSystemOperationException("path_outside_root", "Parent traversal segments ('..') are not accepted in patch paths.");
        }
    }

    private static bool IsAbsolutePatchPath(string path) =>
        System.IO.Path.IsPathRooted(path) ||
        path.Length > 0 && (path[0] == '/' || path[0] == '\\') ||
        path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';

    private static bool ContainsParentTraversal(string path) =>
        path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Any(segment => segment == "..");

    private IReadOnlyList<string> SplitUnifiedPatchLines(string patch, string relativePath)
    {
        if (patch.StartsWith('\uFEFF'))
        {
            patch = patch[1..];
        }

        var lines = patch.Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        for (var index = 0; index < lines.Count; index++)
        {
            if (lines[index].EndsWith('\r'))
            {
                lines[index] = lines[index][..^1];
            }

            if (lines[index].Contains('\r'))
            {
                throw CreatePatchException("invalid_patch", relativePath, lines[index], "Patch lines must use LF or CRLF line endings.");
            }

            if (lines[index].Contains('\0'))
            {
                throw CreatePatchException("invalid_patch", relativePath, lines[index], "NUL characters are not supported in text patches.");
            }

            try
            {
                _ = StrictUtf8.GetByteCount(lines[index]);
            }
            catch (EncoderFallbackException)
            {
                throw CreatePatchException("invalid_patch", relativePath, lines[index], "Patch content must be valid UTF-8 text.");
            }
        }

        return lines;
    }

    private static (string OldPath, string NewPath) ParseGitDiffHeader(string line, string relativePath)
    {
        var position = "diff --git ".Length;
        var oldPath = ReadGitPathToken(line, ref position, relativePath);
        var newPath = ReadGitPathToken(line, ref position, relativePath);
        SkipSpaces(line, ref position);
        if (oldPath is null || newPath is null || position != line.Length)
        {
            throw CreatePatchException("invalid_patch", relativePath, line, "The 'diff --git' header must name exactly one old and one new file path.");
        }

        return (oldPath, newPath);
    }

    private static string? ReadGitPathToken(string line, ref int position, string relativePath)
    {
        SkipSpaces(line, ref position);
        if (position >= line.Length)
        {
            return null;
        }

        if (line[position] != '"')
        {
            var start = position;
            while (position < line.Length && line[position] != ' ')
            {
                position++;
            }

            return line[start..position];
        }

        var tokenStart = position++;
        var escaped = false;
        var closed = false;
        while (position < line.Length)
        {
            var character = line[position++];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (character == '\\')
            {
                escaped = true;
            }
            else if (character == '"')
            {
                closed = true;
                break;
            }
        }

        if (!closed || position < line.Length && line[position] != ' ')
        {
            throw CreatePatchException("invalid_patch", relativePath, line, "The quoted Git path is malformed or not closed.");
        }

        return DecodeQuotedDiffPath(line[tokenStart..position], relativePath, line);
    }

    private static void SkipSpaces(string value, ref int position)
    {
        while (position < value.Length && value[position] == ' ')
        {
            position++;
        }
    }

    private static string ParseUnifiedFileHeaderPath(string line, string marker, string relativePath)
    {
        var value = line[marker.Length..];
        var timestampIndex = value.IndexOf('\t');
        if (timestampIndex >= 0)
        {
            value = value[..timestampIndex];
        }

        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            value = DecodeQuotedDiffPath(value, relativePath, line);
        }
        else if (value.StartsWith('"') || value.EndsWith('"'))
        {
            throw CreatePatchException("invalid_patch", relativePath, line, "The quoted file path is malformed.");
        }

        if (value.Length == 0)
        {
            throw CreatePatchException("invalid_patch", relativePath, line, "The file header must name an existing file.");
        }

        return value;
    }

    private static string DecodeQuotedDiffPath(string value, string relativePath, string fragment)
    {
        var bytes = new List<byte>();
        for (var index = 1; index < value.Length - 1; index++)
        {
            var character = value[index];
            if (character == '\\')
            {
                if (++index >= value.Length - 1)
                {
                    throw CreatePatchException("invalid_patch", relativePath, fragment, "The quoted file path is not closed.");
                }

                character = value[index];
                if (character is >= '0' and <= '7')
                {
                    var octalValue = character - '0';
                    var digits = 1;
                    while (digits < 3 && index + 1 < value.Length - 1 && value[index + 1] is >= '0' and <= '7')
                    {
                        index++;
                        digits++;
                        octalValue = octalValue * 8 + value[index] - '0';
                    }

                    if (octalValue > byte.MaxValue)
                    {
                        throw CreatePatchException("invalid_patch", relativePath, fragment, "An octal escape in the quoted file path is outside the byte range.");
                    }

                    bytes.Add((byte)octalValue);
                    continue;
                }

                var escapedByte = character switch
                {
                    'a' => (byte)7,
                    'b' => (byte)8,
                    't' => (byte)9,
                    'n' => (byte)10,
                    'v' => (byte)11,
                    'f' => (byte)12,
                    'r' => (byte)13,
                    '"' => (byte)'"',
                    '\\' => (byte)'\\',
                    _ => throw CreatePatchException("invalid_patch", relativePath, fragment, "The quoted file path uses an unsupported escape sequence.")
                };
                bytes.Add(escapedByte);
                continue;
            }

            var text = char.IsHighSurrogate(character) && index + 1 < value.Length - 1 && char.IsLowSurrogate(value[index + 1])
                ? value.Substring(index++, 2)
                : character.ToString();
            try
            {
                bytes.AddRange(StrictUtf8.GetBytes(text));
            }
            catch (EncoderFallbackException)
            {
                throw CreatePatchException("invalid_patch", relativePath, fragment, "The quoted file path is not valid UTF-8.");
            }
        }

        try
        {
            return StrictUtf8.GetString(bytes.ToArray());
        }
        catch (DecoderFallbackException)
        {
            throw CreatePatchException("invalid_patch", relativePath, fragment, "The quoted file path is not valid UTF-8.");
        }
    }

    private List<PatchFileLine> ApplyUnifiedHunks(
        IReadOnlyList<PatchFileLine> sourceLines,
        IReadOnlyList<string> patchLines,
        int hunkStart,
        string relativePath,
        out int hunkCount)
    {
        var updatedLines = new List<PatchFileLine>();
        var sourceCursor = 0;
        var anyChange = false;
        hunkCount = 0;
        var index = hunkStart;

        while (index < patchLines.Count)
        {
            var hunkHeader = patchLines[index];
            if (hunkHeader.StartsWith("diff --git ", StringComparison.Ordinal) || hunkHeader.StartsWith("--- ", StringComparison.Ordinal))
            {
                throw CreatePatchException("unsupported_patch", relativePath, hunkHeader, "A patch may modify only one file.");
            }

            var match = UnifiedHunkHeader.Match(hunkHeader);
            if (!match.Success)
            {
                throw CreatePatchException("invalid_patch", relativePath, hunkHeader, "Expected a valid unified hunk header such as '@@ -1,2 +1,2 @@'.");
            }

            var oldStart = ParseHunkNumber(match.Groups["oldStart"].Value, hunkHeader, relativePath);
            var oldCount = match.Groups["oldCount"].Success ? ParseHunkNumber(match.Groups["oldCount"].Value, hunkHeader, relativePath) : 1;
            var newStart = ParseHunkNumber(match.Groups["newStart"].Value, hunkHeader, relativePath);
            var newCount = match.Groups["newCount"].Success ? ParseHunkNumber(match.Groups["newCount"].Value, hunkHeader, relativePath) : 1;
            if (oldCount == 0 && oldStart > sourceLines.Count || oldCount > 0 && oldStart == 0 ||
                newCount > 0 && newStart == 0)
            {
                throw CreatePatchException("patch_not_applicable", relativePath, hunkHeader, "The hunk line numbers are outside the file's line range.");
            }

            var oldIndex = oldCount == 0 ? oldStart : oldStart - 1;
            if (oldIndex < sourceCursor || oldIndex > sourceLines.Count)
            {
                throw CreatePatchException("patch_not_applicable", relativePath, hunkHeader, "Hunks must refer to ordered, non-overlapping lines within the existing file.");
            }

            while (sourceCursor < oldIndex)
            {
                updatedLines.Add(sourceLines[sourceCursor++]);
            }

            var newIndex = newCount == 0 ? newStart : newStart - 1;
            if (newIndex != updatedLines.Count)
            {
                throw CreatePatchException("patch_not_applicable", relativePath, hunkHeader, "The new-side line number does not match the result of the preceding hunks.");
            }

            index++;
            var consumedOld = 0;
            var consumedNew = 0;
            var hunkChanged = false;
            while (consumedOld < oldCount || consumedNew < newCount)
            {
                if (index >= patchLines.Count)
                {
                    throw CreatePatchException("invalid_patch", relativePath, "(end of patch)", "The hunk ended before its declared line counts were satisfied.");
                }

                var patchLine = patchLines[index++];
                if (patchLine.Length == 0 || patchLine[0] is not (' ' or '-' or '+'))
                {
                    throw CreatePatchException("invalid_patch", relativePath, patchLine, "Hunk lines must start with a space, '+' or '-'.");
                }

                var operation = patchLine[0];
                var content = patchLine[1..];
                var hasNoNewlineMarker = index < patchLines.Count && patchLines[index] == "\\ No newline at end of file";
                if (hasNoNewlineMarker)
                {
                    index++;
                }

                if (operation is ' ' or '-')
                {
                    if (consumedOld >= oldCount || sourceCursor >= sourceLines.Count)
                    {
                        throw CreatePatchException("invalid_patch", relativePath, patchLine, "The hunk consumes more old lines than its header declares.");
                    }

                    var sourceLine = sourceLines[sourceCursor];
                    if (!string.Equals(sourceLine.Text, content, StringComparison.Ordinal))
                    {
                        throw CreatePatchException("patch_not_applicable", relativePath, patchLine, $"The old line does not match file line {sourceCursor + 1}.");
                    }

                    if ((sourceLine.Terminator.Length == 0) != hasNoNewlineMarker)
                    {
                        throw CreatePatchException("patch_not_applicable", relativePath, hasNoNewlineMarker ? "\\ No newline at end of file" : patchLine, $"The newline state at file line {sourceCursor + 1} does not match the patch.");
                    }

                    if (operation == ' ')
                    {
                        updatedLines.Add(sourceLine);
                    }
                    else
                    {
                        hunkChanged = true;
                    }

                    sourceCursor++;
                    consumedOld++;
                }

                if (operation is ' ' or '+')
                {
                    if (consumedNew >= newCount)
                    {
                        throw CreatePatchException("invalid_patch", relativePath, patchLine, "The hunk adds more new lines than its header declares.");
                    }

                    if (operation == '+')
                    {
                        if (updatedLines.Count > 0 && updatedLines[^1].Terminator.Length == 0)
                        {
                            var previous = updatedLines[^1];
                            if (previous.ExplicitNoNewlineMarker)
                            {
                                throw CreatePatchException("patch_not_applicable", relativePath, patchLine, "A line marked as having no final newline cannot be followed by another line.");
                            }

                            updatedLines[^1] = previous with { Terminator = SelectLineEnding(sourceLines, sourceCursor) };
                        }

                        updatedLines.Add(new PatchFileLine(content, hasNoNewlineMarker ? string.Empty : SelectLineEnding(sourceLines, sourceCursor), hasNoNewlineMarker));
                        hunkChanged = true;
                    }

                    consumedNew++;
                }
            }

            if (!hunkChanged)
            {
                throw CreatePatchException("invalid_patch", relativePath, hunkHeader, "Each hunk must add or remove at least one line.");
            }

            anyChange = true;
            hunkCount++;
        }

        while (sourceCursor < sourceLines.Count)
        {
            updatedLines.Add(sourceLines[sourceCursor++]);
        }

        for (var lineIndex = 0; lineIndex < updatedLines.Count - 1; lineIndex++)
        {
            if (updatedLines[lineIndex].Terminator.Length == 0)
            {
                throw CreatePatchException("patch_not_applicable", relativePath, "\\ No newline at end of file", "A line without a newline cannot appear before the end of the resulting file.");
            }
        }

        if (!anyChange || hunkCount == 0)
        {
            throw CreatePatchException("patch_no_changes", relativePath, patchLines[hunkStart], "The patch does not contain any applicable changes.");
        }

        return updatedLines;
    }

    private static int ParseHunkNumber(string value, string hunkHeader, string relativePath)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            throw CreatePatchException("invalid_patch", relativePath, hunkHeader, "The hunk line number is too large or malformed.");
        }

        return number;
    }

    private static List<PatchFileLine> ParsePatchFileLines(string text)
    {
        var result = new List<PatchFileLine>();
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] is not ('\r' or '\n'))
            {
                continue;
            }

            var terminator = text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n' ? "\r\n" : text[index].ToString();
            result.Add(new PatchFileLine(text[start..index], terminator));
            if (terminator.Length == 2)
            {
                index++;
            }

            start = index + 1;
        }

        if (start < text.Length)
        {
            result.Add(new PatchFileLine(text[start..], string.Empty));
        }

        return result;
    }

    private static string SelectLineEnding(IReadOnlyList<PatchFileLine> sourceLines, int insertionIndex)
    {
        for (var index = Math.Min(insertionIndex - 1, sourceLines.Count - 1); index >= 0; index--)
        {
            if (sourceLines[index].Terminator.Length > 0)
            {
                return sourceLines[index].Terminator;
            }
        }

        for (var index = Math.Max(0, insertionIndex); index < sourceLines.Count; index++)
        {
            if (sourceLines[index].Terminator.Length > 0)
            {
                return sourceLines[index].Terminator;
            }
        }

        return "\n";
    }

    private static bool PathsEqual(string left, string right) => string.Equals(
        System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(left)),
        System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(right)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static FileSystemOperationException CreatePatchException(string code, string relativePath, string fragment, string detail)
    {
        var visibleFragment = fragment.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
        if (visibleFragment.Length > 180)
        {
            visibleFragment = visibleFragment[..180] + "…";
        }

        return new FileSystemOperationException(code, $"Patch for '{relativePath}' was rejected at '{visibleFragment}': {detail}");
    }

    private static string CreateEditDiff(string path, string original, string updated)
    {
        var oldLines = original.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var newLines = updated.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var lines = new List<string> { $"--- a/{path}", $"+++ b/{path}" };
        var oldCursor = 0;
        var newCursor = 0;
        while (oldCursor < oldLines.Length || newCursor < newLines.Length)
        {
            while (oldCursor < oldLines.Length && newCursor < newLines.Length && oldLines[oldCursor] == newLines[newCursor])
            {
                oldCursor++;
                newCursor++;
            }
            if (oldCursor == oldLines.Length && newCursor == newLines.Length) break;

            var oldEnd = oldCursor;
            var newEnd = newCursor;
            var nextOld = -1;
            var nextNew = -1;
            var maxDistance = Math.Max(oldLines.Length - oldCursor, newLines.Length - newCursor);
            for (var distance = 0; distance < maxDistance && nextOld < 0; distance++)
            {
                for (var oi = oldCursor; oi <= Math.Min(oldLines.Length - 1, oldCursor + distance); oi++)
                {
                    for (var ni = newCursor; ni <= Math.Min(newLines.Length - 1, newCursor + distance); ni++)
                    {
                        if (oldLines[oi] == newLines[ni]) { nextOld = oi; nextNew = ni; break; }
                    }
                    if (nextOld >= 0) break;
                }
            }
            if (nextOld >= 0) { oldEnd = nextOld; newEnd = nextNew; }
            else { oldEnd = oldLines.Length; newEnd = newLines.Length; }
            lines.AddRange(oldLines.Skip(oldCursor).Take(oldEnd - oldCursor).Select(line => "-" + line));
            lines.AddRange(newLines.Skip(newCursor).Take(newEnd - newCursor).Select(line => "+" + line));
            oldCursor = oldEnd;
            newCursor = newEnd;
        }
        return string.Join("\n", lines);
    }

    public async Task<FileSystemReadResult> ReadAsync(
        string relativePath,
        int? startLine = null,
        int? endLine = null,
        CancellationToken cancellationToken = default)
    {
        if (startLine is <= 0 || endLine is <= 0 || startLine > endLine)
        {
            throw new FileSystemOperationException(
                "invalid_line_range",
                "Line numbers must be positive, and startLine must not be greater than endLine.");
        }

        var targetPath = pathResolver.ResolveExistingPath(relativePath);

        try
        {
            if (Directory.Exists(targetPath))
            {
                throw new FileSystemOperationException("not_a_file", $"Path '{relativePath}' is a directory, not a file.");
            }

            var bytes = await File.ReadAllBytesAsync(targetPath, cancellationToken);
            var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            string text;
            try
            {
                if (bytes.AsSpan().Contains((byte)0))
                {
                    return new FileSystemReadResult(relativePath, true, bytes.LongLength, null, sha256, null, false);
                }

                text = StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return new FileSystemReadResult(relativePath, true, bytes.LongLength, null, sha256, null, false);
            }

            if (text.Length > 0 && text[0] == '\uFEFF')
            {
                text = text[1..];
            }

            var lines = GetLines(text);
            var selectedText = SelectLines(text, lines, relativePath, startLine, endLine);
            var (content, truncated) = LimitContent(selectedText);
            var firstLine = startLine ?? 1;
            var lastLine = endLine ?? lines.Count;
            if (truncated)
            {
                var endOffset = lines[firstLine - 1].Start + content.Length;
                lastLine = firstLine;
                while (lastLine < lines.Count && lines[lastLine].Start < endOffset)
                    lastLine++;
            }

            return new FileSystemReadResult(relativePath, false, bytes.LongLength, lines.Count, sha256, content, truncated,
                lines.Count == 0 ? null : firstLine, lines.Count == 0 ? null : lastLine);
        }
        catch (FileNotFoundException)
        {
            throw new FileSystemOperationException("path_not_found", $"File '{relativePath}' does not exist under the selected root.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new FileSystemOperationException("path_not_found", $"File '{relativePath}' does not exist under the selected root.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new FileSystemOperationException("access_denied", $"File '{relativePath}' cannot be read.");
        }
        catch (IOException exception)
        {
            throw new FileSystemOperationException("io_error", $"File '{relativePath}' could not be read: {exception.Message}");
        }
    }

    public async Task<IReadOnlyList<FileSystemReadResult>> ReadManyAsync(
        IReadOnlyList<FileSystemReadRequest> requests,
        CancellationToken cancellationToken = default)
    {
        if (requests is null)
        {
            throw new FileSystemOperationException("invalid_request", "requests must be a non-null list of file requests.");
        }

        var results = new FileSystemReadResult[requests.Count];
        for (var index = 0; index < requests.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = requests[index];
            if (request is null)
            {
                throw new FileSystemOperationException(
                    "invalid_request",
                    $"File request at index {index} must be an object with a path.");
            }

            results[index] = await ReadAsync(request.Path, request.StartLine, request.EndLine, cancellationToken);
        }

        return results;
    }

    private static List<TextLine> GetLines(string text)
    {
        var lines = new List<TextLine>();
        var lineStart = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] is not ('\r' or '\n'))
            {
                continue;
            }

            lines.Add(new TextLine(lineStart, index - lineStart));
            if (text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
            {
                index++;
            }

            lineStart = index + 1;
        }

        if (lineStart < text.Length)
        {
            lines.Add(new TextLine(lineStart, text.Length - lineStart));
        }

        return lines;
    }

    private static string SelectLines(string text, IReadOnlyList<TextLine> lines, string relativePath, int? startLine, int? endLine)
    {
        if (startLine is null && endLine is null)
        {
            return text;
        }

        var firstLine = startLine ?? 1;
        var lastLine = endLine ?? lines.Count;
        if (firstLine > lines.Count || lastLine > lines.Count || lines.Count == 0)
        {
            throw new FileSystemOperationException(
                "invalid_line_range",
                $"Line range {firstLine}-{lastLine} is outside file '{relativePath}', which has {lines.Count} lines.");
        }

        var first = lines[firstLine - 1];
        var last = lines[lastLine - 1];
        var endOffset = last.Start + last.ContentLength;
        return text[first.Start..endOffset];
    }

    private static (string Content, bool Truncated) LimitContent(string content)
    {
        if (StrictUtf8.GetByteCount(content) <= MaximumResponseBytes)
        {
            return (content, false);
        }

        var builder = new StringBuilder(MaximumResponseBytes);
        var byteCount = 0;
        foreach (var rune in content.EnumerateRunes())
        {
            if (byteCount + rune.Utf8SequenceLength > MaximumResponseBytes)
            {
                break;
            }

            builder.Append(rune.ToString());
            byteCount += rune.Utf8SequenceLength;
        }

        return (builder.ToString(), true);
    }

    private sealed record PatchSection(
        string Path,
        bool IsCreation,
        bool IsDeletion,
        IReadOnlyList<string> Lines,
        string HeaderFragment);

    private sealed record PreparedFilePatch(
        PatchSection Section,
        string TargetPath,
        byte[]? OriginalBytes,
        byte[]? UpdatedBytes,
        int HunkCount);

    private sealed record PatchFileLine(string Text, string Terminator, bool ExplicitNoNewlineMarker = false);

    private sealed record TextLine(int Start, int ContentLength);
}
