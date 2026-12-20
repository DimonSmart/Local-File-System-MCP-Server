namespace LocalFileSystemMcpServer.FileSystem;

public sealed class RootedPathResolver(ServerRoot root)
{
    private readonly string _rootPath = root.Path;

    public string RootPath => _rootPath;

    public string ResolveExistingPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new FileSystemOperationException("invalid_path", "Path must be relative to the selected root.");
        }

        if (System.IO.Path.IsPathRooted(relativePath))
        {
            throw new FileSystemOperationException("invalid_path", "Absolute paths are not accepted. Provide a path relative to the selected root.");
        }

        var segments = relativePath.Split(
            [System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var resolvedPath = _rootPath;

        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                var parentPath = Directory.GetParent(resolvedPath)?.FullName;
                if (parentPath is null)
                {
                    throw new FileSystemOperationException("path_outside_root", "The requested path resolves outside the selected root.");
                }

                EnsureInsideRoot(parentPath);
                resolvedPath = parentPath;
                continue;
            }

            if (System.IO.Path.IsPathRooted(segment))
            {
                throw new FileSystemOperationException("invalid_path", "Absolute paths are not accepted. Provide a path relative to the selected root.");
            }

            string candidatePath;
            try
            {
                candidatePath = System.IO.Path.GetFullPath(System.IO.Path.Combine(resolvedPath, segment));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new FileSystemOperationException("invalid_path", $"The relative path is invalid: {exception.Message}");
            }

            EnsureInsideRoot(candidatePath);

            try
            {
                var attributes = File.GetAttributes(candidatePath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    FileSystemInfo link = (attributes & FileAttributes.Directory) != 0
                        ? new DirectoryInfo(candidatePath)
                        : new FileInfo(candidatePath);
                    var target = link.ResolveLinkTarget(returnFinalTarget: true)
                        ?? throw new FileNotFoundException($"The link '{candidatePath}' could not be resolved.");
                    resolvedPath = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(target.FullName));
                }
                else
                {
                    resolvedPath = candidatePath;
                }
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
                throw new FileSystemOperationException("access_denied", $"Path '{relativePath}' cannot be accessed.");
            }
            catch (IOException exception)
            {
                throw new FileSystemOperationException("io_error", $"Path '{relativePath}' could not be resolved: {exception.Message}");
            }

            EnsureInsideRoot(resolvedPath);
            if (index < segments.Length - 1 && File.Exists(resolvedPath))
            {
                throw new FileSystemOperationException("not_a_directory", $"Path '{relativePath}' contains a file where a directory is required.");
            }
        }

        if (!File.Exists(resolvedPath) && !Directory.Exists(resolvedPath))
        {
            throw new FileSystemOperationException("path_not_found", $"Path '{relativePath}' does not exist under the selected root.");
        }

        return resolvedPath;
    }

    public string ResolveExistingDirectory(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new FileSystemOperationException("invalid_path", "Path must be relative to the selected root. Use '.' to list the root directory.");
        }

        if (System.IO.Path.IsPathRooted(relativePath))
        {
            throw new FileSystemOperationException("invalid_path", "Absolute paths are not accepted. Provide a path relative to the selected root.");
        }

        string candidatePath;
        try
        {
            candidatePath = System.IO.Path.TrimEndingDirectorySeparator(
                System.IO.Path.GetFullPath(relativePath, _rootPath));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FileSystemOperationException("invalid_path", $"The relative path is invalid: {exception.Message}");
        }

        EnsureInsideRoot(candidatePath);

        string resolvedPath;
        try
        {
            resolvedPath = ResolvePhysicalPath(candidatePath);
        }
        catch (FileNotFoundException)
        {
            throw new FileSystemOperationException("path_not_found", $"Directory '{relativePath}' does not exist under the selected root.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new FileSystemOperationException("path_not_found", $"Directory '{relativePath}' does not exist under the selected root.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new FileSystemOperationException("access_denied", $"Directory '{relativePath}' cannot be accessed.");
        }
        catch (IOException exception)
        {
            throw new FileSystemOperationException("invalid_path", $"Directory '{relativePath}' could not be resolved: {exception.Message}");
        }

        EnsureInsideRoot(resolvedPath);

        if (!Directory.Exists(resolvedPath))
        {
            if (File.Exists(resolvedPath))
            {
                throw new FileSystemOperationException("not_a_directory", $"Path '{relativePath}' is a file, not a directory.");
            }

            throw new FileSystemOperationException("path_not_found", $"Directory '{relativePath}' does not exist under the selected root.");
        }

        return resolvedPath;
    }

    public string ResolveDirectoryCreationPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new FileSystemOperationException("invalid_path", "Path must be relative to the selected root.");
        }

        if (System.IO.Path.IsPathRooted(relativePath))
        {
            throw new FileSystemOperationException("invalid_path", "Absolute paths are not accepted. Provide a path relative to the selected root.");
        }

        var segments = relativePath.Split(
            [System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var resolvedPath = _rootPath;

        foreach (var segment in segments)
        {
            EnsureCurrentPathIsDirectory(resolvedPath, relativePath);

            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                var parentPath = Directory.GetParent(resolvedPath)?.FullName;
                if (parentPath is null)
                {
                    throw new FileSystemOperationException("path_outside_root", "The requested path resolves outside the selected root.");
                }

                parentPath = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(parentPath));
                EnsureInsideRoot(parentPath);
                resolvedPath = parentPath;
                continue;
            }

            if (System.IO.Path.IsPathRooted(segment))
            {
                throw new FileSystemOperationException("invalid_path", "Absolute paths are not accepted. Provide a path relative to the selected root.");
            }

            string candidatePath;
            try
            {
                candidatePath = System.IO.Path.GetFullPath(System.IO.Path.Combine(resolvedPath, segment));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new FileSystemOperationException("invalid_path", $"The relative path is invalid: {exception.Message}");
            }

            EnsureInsideRoot(candidatePath);

            try
            {
                var attributes = File.GetAttributes(candidatePath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    FileSystemInfo link = (attributes & FileAttributes.Directory) != 0
                        ? new DirectoryInfo(candidatePath)
                        : new FileInfo(candidatePath);
                    var target = link.ResolveLinkTarget(returnFinalTarget: true)
                        ?? throw new FileNotFoundException($"The link '{candidatePath}' could not be resolved.");
                    resolvedPath = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(target.FullName));
                }
                else
                {
                    resolvedPath = candidatePath;
                }
            }
            catch (FileNotFoundException)
            {
                RejectUnresolvedLink(candidatePath, relativePath);
                resolvedPath = candidatePath;
            }
            catch (DirectoryNotFoundException)
            {
                RejectUnresolvedLink(candidatePath, relativePath);
                resolvedPath = candidatePath;
            }
            catch (UnauthorizedAccessException)
            {
                throw new FileSystemOperationException("access_denied", $"Path '{relativePath}' cannot be accessed.");
            }
            catch (IOException exception)
            {
                throw new FileSystemOperationException("io_error", $"Path '{relativePath}' could not be resolved: {exception.Message}");
            }

            EnsureInsideRoot(resolvedPath);
        }

        return resolvedPath;
    }

    private static void RejectUnresolvedLink(string candidatePath, string relativePath)
    {
        try
        {
            if ((File.GetAttributes(candidatePath) & FileAttributes.ReparsePoint) != 0)
            {
                throw new FileSystemOperationException(
                    "path_not_found",
                    $"Link in path '{relativePath}' has no available target under the selected root.");
            }
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private static void EnsureCurrentPathIsDirectory(string path, string relativePath)
    {
        if (File.Exists(path))
        {
            throw new FileSystemOperationException(
                "not_a_directory",
                $"Path '{relativePath}' contains a file where a directory is required.");
        }
    }

    private void EnsureInsideRoot(string candidatePath)
    {
        var relativePath = System.IO.Path.GetRelativePath(_rootPath, candidatePath);
        if (System.IO.Path.IsPathRooted(relativePath) ||
            relativePath == ".." ||
            relativePath.StartsWith($"..{System.IO.Path.DirectorySeparatorChar}", PathComparison) ||
            relativePath.StartsWith($"..{System.IO.Path.AltDirectorySeparatorChar}", PathComparison))
        {
            throw new FileSystemOperationException("path_outside_root", "The requested path resolves outside the selected root.");
        }
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    internal static string ResolvePhysicalPath(string path)
    {
        var fullPath = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        var volumeRoot = System.IO.Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(volumeRoot))
        {
            throw new IOException($"Path '{path}' has no filesystem root.");
        }

        var currentPath = volumeRoot;
        var remainingPath = fullPath[volumeRoot.Length..];
        var segments = remainingPath.Split(
            [System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var segment in segments)
        {
            var nextPath = System.IO.Path.Combine(currentPath, segment);
            var attributes = File.GetAttributes(nextPath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                FileSystemInfo link = (attributes & FileAttributes.Directory) != 0
                    ? new DirectoryInfo(nextPath)
                    : new FileInfo(nextPath);
                var target = link.ResolveLinkTarget(returnFinalTarget: true)
                    ?? throw new IOException($"The link '{nextPath}' could not be resolved.");
                currentPath = System.IO.Path.GetFullPath(target.FullName);
            }
            else
            {
                currentPath = nextPath;
            }
        }

        return System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(currentPath));
    }
}
