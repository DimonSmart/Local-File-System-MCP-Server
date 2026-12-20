namespace LocalFileSystemMcpServer.FileSystem;

public sealed class ProtectedGitConfigGuard(string rootPath)
{
    private readonly string _rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
    private readonly string _configPath = Path.GetFullPath(Path.Combine(rootPath, ".git", "config"));
    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    public void EnsureMutationAllowed(string relativePath, string resolvedPath)
    {
        var lexicalPath = Path.GetFullPath(relativePath, _rootPath);
        if (AffectsConfig(lexicalPath) || AffectsConfig(resolvedPath))
        {
            throw new FileSystemOperationException(
                "git_config_protected",
                $"Mutation of '{relativePath}' is blocked because it would change or remove the protected .git/config file. Host Git push is enabled for this project root.");
        }
    }

    private bool AffectsConfig(string candidatePath)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
        return string.Equals(normalized, _configPath, PathComparison) ||
            _configPath.StartsWith(normalized + Path.DirectorySeparatorChar, PathComparison) ||
            _configPath.StartsWith(normalized + Path.AltDirectorySeparatorChar, PathComparison);
    }
}
