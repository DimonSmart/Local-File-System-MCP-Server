using LocalFileSystemMcpServer.Search;

namespace LocalFileSystemMcpServer.FileSystem;

public sealed record FileSystemTreeEntry(string Path, string Type, int Depth);

public sealed record FileSystemTreeResult(IReadOnlyList<FileSystemTreeEntry> Entries, bool Truncated);

public sealed class FileSystemTreeOperations(ServerRoot root, RootedPathResolver pathResolver)
{
    private readonly StringComparison _pathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
    private readonly StringComparer _nameComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    public FileSystemTreeResult Tree(
        string? startDirectory = ".",
        int maxDepth = 3,
        int resultLimit = 1000,
        string? fileFilter = null,
        bool includeHidden = false,
        bool respectDefaultExclusions = true,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maxDepth < 0)
        {
            throw new FileSystemOperationException("invalid_depth", "maxDepth must be zero or greater.");
        }

        if (resultLimit <= 0)
        {
            throw new FileSystemOperationException("invalid_result_limit", "resultLimit must be greater than zero.");
        }

        var parsedFileFilter = fileFilter is null
            ? null
            : GlobSearchOperations.ParseGlobPattern(fileFilter, "fileFilter");

        var relativeStartDirectory = startDirectory ?? ".";
        var startPath = pathResolver.ResolveExistingDirectory(relativeStartDirectory);
        var lexicalStartPath = System.IO.Path.TrimEndingDirectorySeparator(
            System.IO.Path.GetFullPath(relativeStartDirectory, root.Path));
        if (!PathsEqual(startPath, lexicalStartPath))
        {
            throw new FileSystemOperationException(
                "invalid_path",
                "startDirectory must not traverse a symbolic link or Windows junction; linked directories are not traversed.");
        }

        var startRelativePath = ToRootRelativePath(startPath);
        var ignoreRules = new List<GlobSearchOperations.GitIgnoreRule>();
        if (respectDefaultExclusions)
        {
            LoadIgnoreRules(string.Empty, ignoreRules, cancellationToken);
            var current = string.Empty;
            foreach (var segment in GlobSearchOperations.SplitPath(startRelativePath))
            {
                current = GlobSearchOperations.CombineRelativePath(current, segment);
                if (IsDefaultDirectory(current) || GlobSearchOperations.IsIgnored(current, true, ignoreRules))
                    return new FileSystemTreeResult(Array.Empty<FileSystemTreeEntry>(), false);
                LoadIgnoreRules(current, ignoreRules, cancellationToken);
            }
        }
        var entries = new List<FileSystemTreeEntry>(Math.Min(resultLimit, 256));
        var truncated = false;

        if (maxDepth == 0)
        {
            return new FileSystemTreeResult(entries, Truncated: false);
        }

        void Traverse(string directoryPath, string directoryRelativePath, int directoryDepth)
        {
            string[] childPaths;
            try
            {
                childPaths = Directory.EnumerateFileSystemEntries(directoryPath)
                    .OrderBy(path => System.IO.Path.GetFileName(path) ?? string.Empty, _nameComparer)
                    .ToArray();
            }
            catch (UnauthorizedAccessException)
            {
                throw new FileSystemOperationException(
                    "access_denied",
                    $"Directory '{DisplayPath(directoryRelativePath)}' cannot be inspected.");
            }
            catch (DirectoryNotFoundException)
            {
                throw new FileSystemOperationException(
                    "path_not_found",
                    $"Directory '{DisplayPath(directoryRelativePath)}' does not exist under the selected root.");
            }
            catch (IOException exception)
            {
                throw new FileSystemOperationException(
                    "io_error",
                    $"Directory '{DisplayPath(directoryRelativePath)}' could not be inspected: {exception.Message}");
            }

            foreach (var childPath in childPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(childPath);
                }
                catch (FileNotFoundException)
                {
                    continue;
                }
                catch (DirectoryNotFoundException)
                {
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    throw new FileSystemOperationException(
                        "access_denied",
                        $"Path '{ToRootRelativePath(childPath)}' cannot be inspected.");
                }
                catch (IOException exception)
                {
                    throw new FileSystemOperationException(
                        "io_error",
                        $"Path '{ToRootRelativePath(childPath)}' could not be inspected: {exception.Message}");
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var name = System.IO.Path.GetFileName(childPath) ?? string.Empty;
                if (!includeHidden && ((name.Length > 0 && name[0] == '.') ||
                    (attributes & FileAttributes.Hidden) != 0))
                {
                    continue;
                }

                var depth = directoryDepth + 1;
                var rootRelativePath = ToRootRelativePath(childPath);
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                if (respectDefaultExclusions && ((isDirectory && IsDefaultDirectory(name)) || GlobSearchOperations.IsIgnored(rootRelativePath, isDirectory, ignoreRules)))
                    continue;
                var startRelativePath = System.IO.Path.GetRelativePath(startPath, childPath)
                    .Replace(System.IO.Path.DirectorySeparatorChar, '/');
                if (!isDirectory && parsedFileFilter is not null &&
                    !parsedFileFilter.Matches(startRelativePath, isDirectory: false, matchDirectoryDescendants: false))
                {
                    continue;
                }

                entries.Add(new FileSystemTreeEntry(rootRelativePath, isDirectory ? "directory" : "file", depth));
                if (entries.Count > resultLimit)
                {
                    entries.RemoveAt(entries.Count - 1);
                    truncated = true;
                    return;
                }

                if (!isDirectory || depth >= maxDepth)
                {
                    continue;
                }

                string safeDirectoryPath;
                try
                {
                    safeDirectoryPath = pathResolver.ResolveExistingDirectory(rootRelativePath);
                }
                catch (FileSystemOperationException exception) when (exception.Code is "path_not_found" or "path_outside_root")
                {
                    continue;
                }

                if (!PathsEqual(childPath, safeDirectoryPath))
                {
                    continue;
                }

                if (respectDefaultExclusions) LoadIgnoreRules(rootRelativePath, ignoreRules, cancellationToken);
                Traverse(safeDirectoryPath, rootRelativePath, depth);
                if (respectDefaultExclusions && ignoreRules.Count > 0)
                {
                    // Nested rules apply only inside their directory; restore inherited rules on return.
                    ignoreRules.RemoveAll(rule => rule.BaseDirectory == rootRelativePath);
                }
                if (truncated)
                {
                    return;
                }
            }
        }

        Traverse(startPath, startRelativePath, directoryDepth: 0);
        return new FileSystemTreeResult(entries, truncated);
    }

    private void LoadIgnoreRules(string directory, ICollection<GlobSearchOperations.GitIgnoreRule> rules, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var ignorePath = GlobSearchOperations.CombineRelativePath(directory, ".gitignore");
        try
        {
            var path = pathResolver.ResolveExistingPath(ignorePath);
            foreach (var line in File.ReadAllLines(path))
            {
                var rule = GlobSearchOperations.GitIgnoreRule.Parse(line, directory, _pathComparison);
                if (rule is not null) rules.Add(rule);
            }
        }
        catch (FileSystemOperationException ex) when (ex.Code == "path_not_found") { }
        catch (UnauthorizedAccessException) { throw new FileSystemOperationException("access_denied", $"Ignore rules in '{ignorePath}' cannot be read."); }
        catch (IOException ex) { throw new FileSystemOperationException("io_error", $"Ignore rules in '{ignorePath}' could not be read: {ex.Message}"); }
    }

    private static bool IsDefaultDirectory(string path) => new[] { ".git", "bin", "obj", "node_modules", ".vs" }
        .Contains(System.IO.Path.GetFileName(path), OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private string ToRootRelativePath(string path)
    {
        var relativePath = System.IO.Path.GetRelativePath(root.Path, path)
            .Replace(System.IO.Path.DirectorySeparatorChar, '/');
        return relativePath == "." ? string.Empty : relativePath;
    }

    private bool PathsEqual(string first, string second)
    {
        var normalizedFirst = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(first));
        var normalizedSecond = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(second));
        return string.Equals(normalizedFirst, normalizedSecond, _pathComparison);
    }

    private static string DisplayPath(string relativePath) => string.IsNullOrEmpty(relativePath) ? "." : relativePath;
}
