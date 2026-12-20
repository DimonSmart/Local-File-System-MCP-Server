using LocalFileSystemMcpServer.CommandLine;

namespace LocalFileSystemMcpServer.FileSystem;

public sealed class ServerRoot
{
    private ServerRoot(string path) => Path = path;

    public string Path { get; }

    public static ServerRoot Resolve(string suppliedPath, string? workingDirectory = null, string settingName = "--root")
    {
        if (string.IsNullOrWhiteSpace(suppliedPath))
        {
            throw new ServerStartupException($"{settingName} requires a path to an existing directory.");
        }

        string fullPath;
        try
        {
            fullPath = System.IO.Path.TrimEndingDirectorySeparator(
                System.IO.Path.GetFullPath(suppliedPath, workingDirectory ?? Environment.CurrentDirectory));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ServerStartupException($"The {settingName} path '{suppliedPath}' is invalid: {exception.Message}");
        }

        if (!Directory.Exists(fullPath))
        {
            var detail = File.Exists(fullPath)
                ? "The selected path is a file, not a directory."
                : "The directory does not exist or cannot be accessed.";
            throw new ServerStartupException($"The {settingName} directory '{fullPath}' is unavailable. {detail} Select an existing accessible directory.");
        }

        try
        {
            var resolvedPath = RootedPathResolver.ResolvePhysicalPath(fullPath);
            if (!Directory.Exists(resolvedPath))
            {
                throw new ServerStartupException($"The {settingName} path '{fullPath}' does not resolve to a directory.");
            }

            return new ServerRoot(System.IO.Path.TrimEndingDirectorySeparator(resolvedPath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ServerStartupException($"The {settingName} directory '{fullPath}' could not be resolved: {exception.Message}");
        }
    }
}
