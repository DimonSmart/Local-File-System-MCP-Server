using System.Text.Json;
using LocalFileSystemMcpServer.CommandLine;
using LocalFileSystemMcpServer.FileSystem;

namespace LocalFileSystemMcpServer.Projects;

public sealed record ProjectDockerSettings(string? Image, int? MemoryMb)
{
    public string? ResolveImage(string? serverDefault) => Image ?? serverDefault;
}

public sealed record ConfiguredProject(
    string Key,
    string? Alias,
    ServerRoot Root,
    ProjectDockerSettings Docker,
    bool GitPushEnabled,
    IReadOnlyList<string> SharedRootWith);

public sealed record ProjectListItem(string ProjectId, bool GitPushEnabled, string? Image, IReadOnlyList<string>? SharedRootWith);

public sealed class ProjectSelectionException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class ProjectCatalog
{
    private static readonly StringComparer AliasComparer = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string, ConfiguredProject> _projectsByAlias;

    private ProjectCatalog(bool isCatalogMode, IReadOnlyList<ConfiguredProject> projects)
    {
        IsCatalogMode = isCatalogMode;
        Projects = projects;
        _projectsByAlias = projects
            .Where(project => project.Alias is not null)
            .ToDictionary(project => project.Alias!, AliasComparer);
    }

    public bool IsCatalogMode { get; }
    public IReadOnlyList<ConfiguredProject> Projects { get; }

    public bool IsGitConfigProtected(ServerRoot root)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return Projects.Any(project => project.GitPushEnabled &&
            string.Equals(project.Root.Path, root.Path, comparison));
    }

    public static ProjectCatalog ForSingleRoot(ServerRoot root) => new(
        isCatalogMode: false,
        [new ConfiguredProject("single-root", null, root, new ProjectDockerSettings(null, null), false, [])]);

    public static ProjectCatalog Load(string configPath)
    {
        string fullConfigPath;
        try
        {
            fullConfigPath = Path.GetFullPath(configPath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ServerStartupException($"The --config path '{configPath}' is invalid: {exception.Message}");
        }

        if (!File.Exists(fullConfigPath))
        {
            var detail = Directory.Exists(fullConfigPath)
                ? "The selected path is a directory, not a file."
                : "The file does not exist or cannot be accessed.";
            throw new ServerStartupException($"The project catalog '{fullConfigPath}' is unavailable. {detail} Select an existing JSON file.");
        }

        CatalogFile? configuration;
        try
        {
            configuration = JsonSerializer.Deserialize<CatalogFile>(File.ReadAllText(fullConfigPath), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch (JsonException exception)
        {
            throw new ServerStartupException($"The project catalog '{fullConfigPath}' is not valid JSON: {exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ServerStartupException($"The project catalog '{fullConfigPath}' could not be read: {exception.Message}");
        }

        if (configuration?.Projects is not { Count: > 0 } entries)
        {
            throw new ServerStartupException($"The project catalog '{fullConfigPath}' must contain a non-empty 'projects' array.");
        }

        var defaults = ValidateDocker(configuration.Defaults?.Docker, "defaults.docker");
        var configDirectory = Path.GetDirectoryName(fullConfigPath) ?? Environment.CurrentDirectory;
        var projects = new List<ConfiguredProject>(entries.Count);
        var aliases = new Dictionary<string, (int Index, string Alias, string Path)>(AliasComparer);

        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var entryName = $"projects[{index}]";
            if (entry is null)
            {
                throw new ServerStartupException($"{entryName} must be an object with a 'path' property.");
            }

            if (string.IsNullOrWhiteSpace(entry.Path))
            {
                throw new ServerStartupException($"{entryName}.path is required and must identify an existing directory.");
            }

            var root = ServerRoot.Resolve(entry.Path, configDirectory, entryName);
            var alias = entry.Alias is null ? Path.GetFileName(root.Path) : entry.Alias.Trim();
            if (entry.Alias is not null && alias.Length == 0)
            {
                throw new ServerStartupException($"{entryName}.alias must contain a project identifier when specified.");
            }

            if (string.IsNullOrWhiteSpace(alias))
            {
                throw new ServerStartupException($"{entryName} path '{entry.Path}' has no final directory name; set an explicit alias.");
            }

            if (aliases.TryGetValue(alias, out var conflicting))
            {
                throw new ServerStartupException(
                    $"Project entries projects[{conflicting.Index}] (alias '{conflicting.Alias}', path '{conflicting.Path}') and {entryName} (alias '{alias}', path '{root.Path}') conflict. Set unique aliases; entries may share a root when their aliases differ.");
            }

            aliases.Add(alias, (index, alias, root.Path));
            var overrides = ValidateDocker(entry.Docker, $"{entryName}.docker");
            var effectiveDocker = new ProjectDockerSettings(
                overrides?.Image ?? defaults.Image,
                overrides?.MemoryMb ?? defaults.MemoryMb);
            projects.Add(new ConfiguredProject(alias, alias, root, effectiveDocker, entry.GitPushEnabled, []));
        }

        var rootComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var finalized = projects.Select(project =>
        {
            var peers = projects
                .Where(other => !AliasComparer.Equals(other.Alias, project.Alias) && rootComparer.Equals(other.Root.Path, project.Root.Path))
                .Select(other => other.Alias!)
                .ToArray();
            return project with { SharedRootWith = peers };
        }).ToArray();

        return new ProjectCatalog(isCatalogMode: true, finalized);
    }

    public ConfiguredProject Resolve(string? projectId)
    {
        if (!IsCatalogMode)
        {
            if (!string.IsNullOrWhiteSpace(projectId))
            {
                throw new ProjectSelectionException(
                    "project_id_unavailable",
                    "This server started with --root and has no project aliases. Omit projectId for single-root calls.");
            }

            return Projects[0];
        }

        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new ProjectSelectionException(
                "project_id_required",
                "Catalog mode requires projectId on each filesystem, search, process, and Git push call. Use list_projects to see configured aliases.");
        }

        if (_projectsByAlias.TryGetValue(projectId, out var project))
        {
            return project;
        }

        var configuredAliases = string.Join(", ", Projects.Select(configured => $"'{configured.Alias}'"));
        throw new ProjectSelectionException(
            "project_not_found",
            $"Project '{projectId}' is not configured. Use list_projects to select one of: {configuredAliases}.");
    }

    public IReadOnlyList<ProjectListItem> ListProjects(bool dockerEnabled, string? serverImage) => IsCatalogMode
        ? Projects.Select(project => new ProjectListItem(
            project.Alias!,
            project.GitPushEnabled,
            dockerEnabled ? project.Docker.ResolveImage(serverImage) : null,
            project.SharedRootWith.Count == 0 ? null : project.SharedRootWith)).ToArray()
        : [];

    private static ProjectDockerSettings ValidateDocker(DockerFile? docker, string settingName)
    {
        if (docker is null)
        {
            return new ProjectDockerSettings(null, null);
        }

        if (docker.Image is not null && string.IsNullOrWhiteSpace(docker.Image))
        {
            throw new ServerStartupException($"{settingName}.image must be non-empty when specified.");
        }

        if (docker.MemoryMb is <= 0)
        {
            throw new ServerStartupException($"{settingName}.memoryMb must be greater than zero when specified.");
        }

        return new ProjectDockerSettings(docker.Image, docker.MemoryMb);
    }

    private sealed class CatalogFile
    {
        public DefaultsFile? Defaults { get; init; }
        public List<ProjectFile?>? Projects { get; init; }
    }

    private sealed class DefaultsFile
    {
        public DockerFile? Docker { get; init; }
    }

    private sealed class ProjectFile
    {
        public string? Path { get; init; }
        public string? Alias { get; init; }
        public DockerFile? Docker { get; init; }
        public bool GitPushEnabled { get; init; }
    }

    private sealed class DockerFile
    {
        public string? Image { get; init; }
        public int? MemoryMb { get; init; }
    }
}
