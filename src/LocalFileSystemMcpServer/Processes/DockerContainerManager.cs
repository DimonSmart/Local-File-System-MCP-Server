using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using LocalFileSystemMcpServer.Projects;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace LocalFileSystemMcpServer.Processes;

public sealed record DockerCommandResult(int ExitCode, string StandardOutput, string StandardError);

public interface IDockerCli
{
    Task<DockerCommandResult> RunAsync(string cliPath, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default);
}

public sealed class DockerCli : IDockerCli
{
    public async Task<DockerCommandResult> RunAsync(string cliPath, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = cliPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return new DockerCommandResult(-1, string.Empty, $"Docker CLI '{cliPath}' did not start.");
            }

            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return new DockerCommandResult(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new DockerCommandResult(-1, string.Empty, exception.Message);
        }
    }
}

public sealed record ContainerStatusResult(
    string ProjectId,
    IReadOnlyList<string>? SharedRootWith,
    DateTimeOffset ObservedAt,
    bool ContainerExists,
    string? ContainerName,
    string? Image,
    string? State,
    string? Health,
    int? ExitCode,
    bool? OomKilled,
    long? ConfiguredMemoryLimitBytes,
    bool LiveStatisticsAvailable,
    string? LiveStatisticsUnavailableReason,
    long? EffectiveMemoryLimitBytes,
    long? MemoryUsageBytes,
    double? CpuPercent,
    long? Pids,
    long? NetworkReceiveBytes,
    long? NetworkTransmitBytes,
    long? BlockReadBytes,
    long? BlockWriteBytes,
    IReadOnlyDictionary<string, string>? InternalIpAddresses,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? PublishedPorts);

public sealed record ContainerRestartResult(string ProjectId, string ContainerName, string State, DateTimeOffset RestartedAt);

public sealed class DockerContainerManager : IHostedService
{
    private const string ProjectKeyLabel = "localfilesystemmcp.project-key";
    private const string ProjectRootLabel = "localfilesystemmcp.project-root";
    private const string ContainerMount = "/workspace";
    private const string RuntimeRoot = "/run/localfs-mcp";
    private const string RuntimeTmpfsOptions = "rw,nosuid,nodev,size=16m,mode=1777";
    private const string UserSecretsHome = RuntimeRoot + "/userhome";
    private const string UserSecretsSubPath = ".microsoft/usersecrets";
    private const string KeepAliveCommand = "while :; do sleep 3600; done";
    private const string StartProcessScript = "pidFile=$1; shift; mkdir -p \"$(dirname \"$pidFile\")\"; if command -v setsid >/dev/null 2>&1; then setsid \"$@\" & else \"$@\" & fi; child=$!; printf '%s\\n' \"$child\" > \"$pidFile\"; wait \"$child\"; status=$?; rm -f \"$pidFile\"; exit \"$status\"";
    private readonly DockerExecutionOptions _options;
    private readonly ProjectCatalog _catalog;
    private readonly IDockerCli _docker;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _projectGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _sessionContainers = new(StringComparer.Ordinal);

    public DockerContainerManager(
        IOptions<DockerExecutionOptions> options,
        ProjectCatalog catalog,
        IDockerCli docker)
    {
        _options = options.Value;
        _catalog = catalog;
        _docker = docker;
        ValidateOptions(_options);
    }

    public bool Enabled => _options.Enabled;
    public string CliPath => _options.CliPath;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return;
        }

        var engine = await _docker.RunAsync(_options.CliPath, ["info", "--format", "{{.ServerVersion}}"], cancellationToken).ConfigureAwait(false);
        if (engine.ExitCode != 0)
        {
            return;
        }

        foreach (var project in _catalog.Projects)
        {
            try
            {
                var name = GetContainerName(project);
                var inspection = await TryInspectValidatedAsync(project, name, cancellationToken).ConfigureAwait(false);
                if (inspection is null || !inspection.State.Equals("running", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                await PrepareSessionSettingsAsync(project, name, cancellationToken).ConfigureAwait(false);
            }
            catch (ProcessOperationException)
            {
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken) =>
        await ClearSessionSettingsAsync(cancellationToken).ConfigureAwait(false);

    public async Task<IDisposable> EnterProjectAsync(string projectKey, CancellationToken cancellationToken = default)
    {
        var gate = _projectGates.GetOrAdd(projectKey, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new GateLease(gate);
    }

    public async Task<ProcessStartInfo> CreateProcessStartInfoAsync(
        ConfiguredProject project,
        string processId,
        string executable,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment,
        string containerWorkingDirectory,
        CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        var container = await EnsureContainerAsync(project, cancellationToken).ConfigureAwait(false);
        await PrepareSessionSettingsAsync(project, container.Name, cancellationToken).ConfigureAwait(false);

        var startInfo = new ProcessStartInfo
        {
            FileName = _options.CliPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add("--workdir");
        startInfo.ArgumentList.Add(containerWorkingDirectory);

        var forwardedNames = new HashSet<string>(EnvironmentComparer);
        foreach (var name in _options.ForwardEnvironmentVariables)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (value is null)
            {
                continue;
            }

            startInfo.Environment[name] = value;
            startInfo.ArgumentList.Add("--env");
            startInfo.ArgumentList.Add(name);
            forwardedNames.Add(name);
        }

        if (environment is not null)
        {
            foreach (var (name, value) in environment)
            {
                startInfo.Environment[name] = value;
                if (forwardedNames.Add(name))
                {
                    startInfo.ArgumentList.Add("--env");
                    startInfo.ArgumentList.Add(name);
                }
            }
        }

        if (_options.ForwardUserSecrets && (environment is null || !environment.Keys.Any(name => EnvironmentComparer.Equals(name, "HOME"))))
        {
            startInfo.Environment["HOME"] = UserSecretsHome;
            startInfo.ArgumentList.Add("--env");
            startInfo.ArgumentList.Add("HOME");
        }

        startInfo.ArgumentList.Add(container.Name);
        startInfo.ArgumentList.Add("sh");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(StartProcessScript);
        startInfo.ArgumentList.Add("localfs-exec");
        startInfo.ArgumentList.Add($"{RuntimeRoot}/pids/{processId}");
        startInfo.ArgumentList.Add(executable);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    public async Task<bool> TerminateProcessAsync(ConfiguredProject project, string processId, CancellationToken cancellationToken = default)
    {
        var name = GetContainerName(project);
        var inspection = await TryInspectValidatedAsync(project, name, cancellationToken).ConfigureAwait(false);
        if (inspection is null || !inspection.State.Equals("running", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var pidFile = $"{RuntimeRoot}/pids/{processId}";
        var script = "pidFile=$1; if [ -r \"$pidFile\" ]; then child=$(cat \"$pidFile\"); if [ -n \"$child\" ]; then kill -TERM \"-$child\" 2>/dev/null || kill -TERM \"$child\" 2>/dev/null || true; sleep 1; kill -KILL \"-$child\" 2>/dev/null || kill -KILL \"$child\" 2>/dev/null || true; fi; rm -f \"$pidFile\"; fi";
        var result = await _docker.RunAsync(_options.CliPath,
            ["exec", name, "sh", "-c", script, "localfs-cancel", pidFile], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode == 0)
        {
            return true;
        }

        var detail = NormalizeDiagnostic(result.StandardError);
        return string.IsNullOrEmpty(detail) || detail.Contains("No such container", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("container is not running", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<ContainerStatusResult> GetStatusAsync(ConfiguredProject project, CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        await EnsureEngineAvailableAsync(cancellationToken).ConfigureAwait(false);
        var name = GetContainerName(project);
        var inspection = await TryInspectValidatedAsync(project, name, cancellationToken).ConfigureAwait(false);
        var configuredMemory = GetMemoryBytes(project);
        var peers = project.SharedRootWith.Count == 0 ? null : project.SharedRootWith;
        if (inspection is null)
        {
            return new ContainerStatusResult(
                ProjectId: project.Alias ?? "single-root",
                SharedRootWith: peers,
                ObservedAt: DateTimeOffset.UtcNow,
                ContainerExists: false,
                ContainerName: name,
                Image: null,
                State: null,
                Health: null,
                ExitCode: null,
                OomKilled: null,
                ConfiguredMemoryLimitBytes: configuredMemory,
                LiveStatisticsAvailable: false,
                LiveStatisticsUnavailableReason: "No container is associated with this project yet.",
                EffectiveMemoryLimitBytes: null,
                MemoryUsageBytes: null,
                CpuPercent: null,
                Pids: null,
                NetworkReceiveBytes: null,
                NetworkTransmitBytes: null,
                BlockReadBytes: null,
                BlockWriteBytes: null,
                InternalIpAddresses: null,
                PublishedPorts: null);
        }

        var stats = inspection.State.Equals("running", StringComparison.OrdinalIgnoreCase)
            ? await TryGetStatisticsAsync(name, cancellationToken).ConfigureAwait(false)
            : null;
        var unavailableReason = inspection.State.Equals("running", StringComparison.OrdinalIgnoreCase)
            ? string.IsNullOrWhiteSpace(stats?.UnavailableReason) && stats is { Available: false }
                ? "Docker live statistics are temporarily unavailable."
                : stats?.UnavailableReason
            : "Live Docker statistics are unavailable while the container is stopped.";

        return new ContainerStatusResult(
            project.Alias ?? "single-root",
            peers,
            DateTimeOffset.UtcNow,
            true,
            name,
            inspection.Image,
            inspection.State,
            inspection.Health,
            inspection.State.Equals("exited", StringComparison.OrdinalIgnoreCase) || inspection.State.Equals("dead", StringComparison.OrdinalIgnoreCase)
                ? inspection.ExitCode
                : null,
            inspection.OomKilled,
            configuredMemory,
            stats is { Available: true },
            unavailableReason,
            stats?.EffectiveMemoryLimitBytes,
            stats?.MemoryUsageBytes,
            stats?.CpuPercent,
            stats?.Pids,
            stats?.NetworkReceiveBytes,
            stats?.NetworkTransmitBytes,
            stats?.BlockReadBytes,
            stats?.BlockWriteBytes,
            inspection.InternalIpAddresses,
            inspection.PublishedPorts);
    }

    public async Task<ContainerRestartResult> RestartLockedAsync(ConfiguredProject project, CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        await EnsureEngineAvailableAsync(cancellationToken).ConfigureAwait(false);
        var name = GetContainerName(project);
        var inspection = await TryInspectValidatedAsync(project, name, cancellationToken).ConfigureAwait(false)
            ?? throw new ProcessOperationException("container_not_found", $"Project '{project.Alias ?? "single-root"}' has no associated Docker container. Start a process to create it before restarting.");

        var restart = await _docker.RunAsync(_options.CliPath, ["restart", name], cancellationToken).ConfigureAwait(false);
        EnsureCommandSucceeded(restart, "container_restart_failed", $"Docker could not restart container '{name}'.");
        _sessionContainers.TryRemove(project.Key, out _);

        var restarted = await TryInspectValidatedAsync(project, name, cancellationToken).ConfigureAwait(false);
        if (restarted is null || !restarted.State.Equals("running", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProcessOperationException("container_restart_failed", $"Docker did not confirm that container '{name}' is running after restart.");
        }

        await PrepareSessionSettingsAsync(project, name, cancellationToken).ConfigureAwait(false);
        return new ContainerRestartResult(project.Alias ?? "single-root", name, restarted.State, DateTimeOffset.UtcNow);
    }

    public async Task ClearSessionSettingsAsync(CancellationToken cancellationToken = default)
    {
        foreach (var (projectKey, name) in _sessionContainers.ToArray())
        {
            var project = _catalog.Projects.FirstOrDefault(candidate => string.Equals(candidate.Key, projectKey, StringComparison.Ordinal));
            if (project is null)
            {
                continue;
            }

            ContainerInspection? inspection;
            try
            {
                inspection = await TryInspectValidatedAsync(project, name, cancellationToken).ConfigureAwait(false);
            }
            catch (ProcessOperationException)
            {
                continue;
            }

            if (inspection is null || !inspection.State.Equals("running", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var result = await _docker.RunAsync(_options.CliPath,
                ["exec", name, "sh", "-c", "rm -rf /run/localfs-mcp/userhome /run/localfs-mcp/pids; mkdir -p /run/localfs-mcp/pids", "localfs-cleanup"],
                cancellationToken).ConfigureAwait(false);
            if (result.ExitCode == 0)
            {
                _sessionContainers.TryRemove(projectKey, out _);
            }
        }
    }

    private async Task<ContainerInspection> EnsureContainerAsync(ConfiguredProject project, CancellationToken cancellationToken)
    {
        await EnsureEngineAvailableAsync(cancellationToken).ConfigureAwait(false);
        var name = GetContainerName(project);
        var inspection = await TryInspectValidatedAsync(project, name, cancellationToken).ConfigureAwait(false);
        if (inspection is null)
        {
            var created = await _docker.RunAsync(_options.CliPath, BuildCreateArguments(project, name), cancellationToken).ConfigureAwait(false);
            EnsureCommandSucceeded(created, "container_create_failed", $"Docker could not create the configured project container '{name}'.");
            inspection = await TryInspectValidatedAsync(project, name, cancellationToken).ConfigureAwait(false)
                ?? throw new ProcessOperationException("container_create_failed", $"Docker created container '{name}' but could not inspect it.");
        }

        if (!inspection.State.Equals("running", StringComparison.OrdinalIgnoreCase))
        {
            var started = await _docker.RunAsync(_options.CliPath, ["start", name], cancellationToken).ConfigureAwait(false);
            EnsureCommandSucceeded(started, "container_start_failed", $"Docker could not start project container '{name}'.");
            _sessionContainers.TryRemove(project.Key, out _);
            inspection = await TryInspectValidatedAsync(project, name, cancellationToken).ConfigureAwait(false)
                ?? throw new ProcessOperationException("container_unusable", $"Docker started container '{name}' but could not inspect it.");
        }

        if (!inspection.State.Equals("running", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProcessOperationException("container_unusable", $"Project container '{name}' is not running after Docker start.");
        }

        return inspection;
    }

    private async Task PrepareSessionSettingsAsync(ConfiguredProject project, string name, CancellationToken cancellationToken)
    {
        await RequireRunningContainerAsync(project, name, cancellationToken).ConfigureAwait(false);
        if (_sessionContainers.TryGetValue(project.Key, out var initializedName) && string.Equals(initializedName, name, StringComparison.Ordinal))
        {
            return;
        }

        var clear = await _docker.RunAsync(_options.CliPath,
            ["exec", name, "sh", "-c", "rm -rf /run/localfs-mcp/userhome; mkdir -p /run/localfs-mcp/userhome /run/localfs-mcp/pids", "localfs-session-init"],
            cancellationToken).ConfigureAwait(false);
        EnsureCommandSucceeded(clear, "container_unusable", $"Docker could not prepare transient settings in project container '{name}'.");

        if (_options.ForwardUserSecrets)
        {
            var secretSets = UserSecretsDiscovery.Find(project.Root.Path);
            foreach (var secretSet in secretSets)
            {
                var targetDirectory = $"{UserSecretsHome}/{UserSecretsSubPath}/{secretSet.Id}";
                await RequireRunningContainerAsync(project, name, cancellationToken).ConfigureAwait(false);
                var makeDirectory = await _docker.RunAsync(_options.CliPath,
                    ["exec", name, "sh", "-c", "mkdir -p \"$1\"", "localfs-secrets", targetDirectory],
                    cancellationToken).ConfigureAwait(false);
                EnsureCommandSucceeded(makeDirectory, "user_secrets_forward_failed", $"Docker could not prepare the matching secret location for project '{project.Alias ?? "single-root"}'.");
                await RequireRunningContainerAsync(project, name, cancellationToken).ConfigureAwait(false);
                var copied = await _docker.RunAsync(_options.CliPath,
                    ["cp", secretSet.Path, $"{name}:{targetDirectory}/secrets.json"], cancellationToken).ConfigureAwait(false);
                EnsureCommandSucceeded(copied, "user_secrets_forward_failed", $"Docker could not forward a matching .NET User Secrets set for project '{project.Alias ?? "single-root"}'.");
            }
        }

        _sessionContainers[project.Key] = name;
    }

    private IReadOnlyList<string> BuildCreateArguments(ConfiguredProject project, string name)
    {
        var image = GetImage(project);
        var root = project.Root.Path;
        if (root.Contains(',', StringComparison.Ordinal))
        {
            throw new ProcessOperationException("container_configuration_invalid", "Docker bind mount paths cannot contain commas. Choose a project root without commas or use local execution.");
        }

        var arguments = new List<string>
        {
            "create",
            "--name", name,
            "--label", $"{ProjectKeyLabel}={project.Key}",
            "--label", $"{ProjectRootLabel}={root}",
            "--mount", $"type=bind,source={root},target={ContainerMount}",
            "--tmpfs", $"{RuntimeRoot}:{RuntimeTmpfsOptions}",
            "--workdir", ContainerMount,
            "--entrypoint", "sh"
        };
        var memoryBytes = GetMemoryBytes(project);
        if (memoryBytes is { } memory)
        {
            arguments.Add("--memory");
            arguments.Add(memory.ToString(CultureInfo.InvariantCulture));
        }

        if (_catalog.IsGitConfigProtected(project.Root))
        {
            var gitDirectory = Path.Combine(root, ".git");
            var gitConfig = Path.Combine(gitDirectory, "config");
            if (!Directory.Exists(gitDirectory) || !File.Exists(gitConfig) || IsReparsePoint(gitDirectory) || IsReparsePoint(gitConfig))
            {
                throw new ProcessOperationException("git_config_unavailable", $"Docker cannot protect .git/config for project '{project.Alias ?? "single-root"}' because the repository does not have a directly accessible .git/config file.");
            }

            if (gitConfig.Contains(',', StringComparison.Ordinal))
            {
                throw new ProcessOperationException("container_configuration_invalid", "The .git/config path cannot contain commas when it is mounted read-only by Docker.");
            }

            arguments.Add("--mount");
            arguments.Add($"type=bind,source={gitConfig},target={ContainerMount}/.git/config,readonly");
        }

        arguments.Add(image);
        arguments.Add("-c");
        arguments.Add(KeepAliveCommand);
        return arguments;
    }

    private async Task EnsureEngineAvailableAsync(CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var result = await _docker.RunAsync(_options.CliPath, ["info", "--format", "{{.ServerVersion}}"], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var detail = NormalizeDiagnostic(result.StandardError);
            throw new ProcessOperationException(
                "docker_unavailable",
                string.IsNullOrWhiteSpace(detail)
                    ? $"Docker is unavailable. Start the Docker Engine and make sure '{_options.CliPath}' is accessible to the server."
                    : $"Docker is unavailable: {detail} Start the Docker Engine and verify '{_options.CliPath}' access.");
        }
    }

    private async Task<ContainerInspection?> TryInspectAsync(string name, CancellationToken cancellationToken)
    {
        var result = await _docker.RunAsync(_options.CliPath, ["inspect", name], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var detail = NormalizeDiagnostic(result.StandardError);
            if (detail.Contains("No such object", StringComparison.OrdinalIgnoreCase) ||
                detail.Contains("No such container", StringComparison.OrdinalIgnoreCase) ||
                detail.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            throw new ProcessOperationException("docker_unavailable", $"Docker could not inspect project container '{name}': {detail}");
        }

        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            var root = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().First()
                : document.RootElement;
            return ParseInspection(root);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or InvalidDataException)
        {
            throw new ProcessOperationException("container_unusable", $"Docker returned incomplete inspection data for project container '{name}'.");
        }
    }

    private async Task<ContainerInspection?> TryInspectValidatedAsync(
        ConfiguredProject project,
        string name,
        CancellationToken cancellationToken)
    {
        var inspection = await TryInspectAsync(name, cancellationToken).ConfigureAwait(false);
        if (inspection is not null)
        {
            ValidateInspection(project, inspection);
        }

        return inspection;
    }

    private async Task RequireRunningContainerAsync(
        ConfiguredProject project,
        string name,
        CancellationToken cancellationToken)
    {
        var inspection = await TryInspectValidatedAsync(project, name, cancellationToken).ConfigureAwait(false);
        if (inspection is null || !inspection.State.Equals("running", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProcessOperationException(
                "container_unusable",
                $"Docker container '{name}' is not an inspected, running container for project '{project.Alias ?? "single-root"}'. Inspect or remove it manually before retrying.");
        }
    }

    private void ValidateInspection(ConfiguredProject project, ContainerInspection inspection)
    {
        var expectedName = GetContainerName(project);
        var root = project.Root.Path;
        var expectedImage = GetImage(project);
        var expectedMemory = GetMemoryBytes(project) ?? 0;
        var protectedConfig = _catalog.IsGitConfigProtected(project.Root);
        var expectedBindMountCount = protectedConfig ? 2 : 1;
        var bindMounts = inspection.Mounts.Where(mount => string.Equals(mount.Type, "bind", StringComparison.Ordinal)).ToArray();
        var tmpfsMounts = inspection.Mounts.Where(mount => string.Equals(mount.Type, "tmpfs", StringComparison.Ordinal)).ToArray();
        var configuredTmpfsMatches = inspection.ConfiguredTmpfs.Count == 1 &&
            inspection.ConfiguredTmpfs.TryGetValue(RuntimeRoot, out var tmpfsOptions) &&
            string.Equals(tmpfsOptions, RuntimeTmpfsOptions, StringComparison.Ordinal);
        var mountsMatch = bindMounts.Length == expectedBindMountCount &&
            inspection.Mounts.Count == bindMounts.Length + tmpfsMounts.Length &&
            tmpfsMounts.Length <= 1 &&
            configuredTmpfsMatches &&
            (tmpfsMounts.Length == 0 || HasSingleMount(tmpfsMounts, RuntimeRoot, "tmpfs", source: null, readWrite: true)) &&
            HasSingleMount(bindMounts, ContainerMount, "bind", root, readWrite: true) &&
            (!protectedConfig || HasSingleMount(
                bindMounts,
                ContainerMount + "/.git/config",
                "bind",
                Path.Combine(root, ".git", "config"),
                readWrite: false));
        if (!HasProjectAssociation(project, inspection) ||
            !mountsMatch ||
            !string.Equals(inspection.Image, expectedImage, StringComparison.Ordinal) ||
            inspection.MemoryBytes != expectedMemory ||
            !string.Equals(inspection.WorkingDirectory, ContainerMount, StringComparison.Ordinal) ||
            !inspection.EntryPoint.SequenceEqual(["sh"], StringComparer.Ordinal) ||
            !inspection.Command.SequenceEqual(["-c", KeepAliveCommand], StringComparer.Ordinal))
        {
            throw new ProcessOperationException(
                "container_unusable",
                $"Docker container '{expectedName}' does not match project '{project.Alias ?? "single-root"}' and its exact configured mount set, image, resources, or .git/config protection. It was left unchanged; inspect or remove it manually before retrying.");
        }
    }

    private static bool HasSingleMount(
        IReadOnlyList<ContainerMountInfo> mounts,
        string destination,
        string type,
        string? source,
        bool readWrite)
    {
        var matches = mounts.Where(mount => string.Equals(mount.Destination, destination, StringComparison.Ordinal)).ToArray();
        return matches.Length == 1 &&
            string.Equals(matches[0].Type, type, StringComparison.Ordinal) &&
            matches[0].ReadWrite == readWrite &&
            (source is null || PathsEqual(matches[0].Source, source));
    }

    private bool HasProjectAssociation(ConfiguredProject project, ContainerInspection inspection)
    {
        return string.Equals(inspection.Name, GetContainerName(project), StringComparison.Ordinal) &&
            inspection.Labels.TryGetValue(ProjectKeyLabel, out var projectKey) && string.Equals(projectKey, project.Key, StringComparison.Ordinal) &&
            inspection.Labels.TryGetValue(ProjectRootLabel, out var projectRoot) && PathsEqual(projectRoot, project.Root.Path);
    }

    private async Task<ContainerStatistics?> TryGetStatisticsAsync(string name, CancellationToken cancellationToken)
    {
        var result = await _docker.RunAsync(_options.CliPath,
            ["stats", "--no-stream", "--format", "{{json .}}", name], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            return new ContainerStatistics(false, NormalizeDiagnostic(result.StandardError), null, null, null, null, null, null, null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            var data = document.RootElement;
            var memory = SplitPair(GetString(data, "MemUsage"));
            var network = SplitPair(GetString(data, "NetIO"));
            var block = SplitPair(GetString(data, "BlockIO"));
            var memoryUsage = ParseBytes(memory.Left);
            var memoryLimit = ParseBytes(memory.Right);
            var cpuPercent = ParsePercent(GetString(data, "CPUPerc"));
            var pids = ParseLong(GetString(data, "PIDs"));
            var networkReceive = ParseBytes(network.Left);
            var networkTransmit = ParseBytes(network.Right);
            var blockRead = ParseBytes(block.Left);
            var blockWrite = ParseBytes(block.Right);
            var available = memoryUsage.HasValue || memoryLimit.HasValue || cpuPercent.HasValue || pids.HasValue ||
                networkReceive.HasValue || networkTransmit.HasValue || blockRead.HasValue || blockWrite.HasValue;
            return new ContainerStatistics(
                available,
                available ? null : "Docker returned no usable live statistics for this container.",
                memoryUsage,
                memoryLimit,
                cpuPercent,
                pids,
                networkReceive,
                networkTransmit,
                blockRead,
                blockWrite);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            return new ContainerStatistics(false, "Docker returned live statistics in an unsupported format.", null, null, null, null, null, null, null, null);
        }
    }

    private static ContainerInspection ParseInspection(JsonElement root)
    {
        var config = root.GetProperty("Config");
        var state = root.GetProperty("State");
        var hostConfig = root.GetProperty("HostConfig");
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (config.TryGetProperty("Labels", out var labelsJson) && labelsJson.ValueKind == JsonValueKind.Object)
        {
            foreach (var label in labelsJson.EnumerateObject())
            {
                if (label.Value.ValueKind == JsonValueKind.String)
                {
                    labels[label.Name] = label.Value.GetString()!;
                }
            }
        }

        var mounts = root.GetProperty("Mounts").EnumerateArray().Select(mount => new ContainerMountInfo(
            GetString(mount, "Source") ?? string.Empty,
            GetString(mount, "Destination") ?? string.Empty,
            mount.TryGetProperty("RW", out var rw) && rw.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? rw.GetBoolean()
                : null,
            GetString(mount, "Type") ?? string.Empty)).ToArray();
        var configuredTmpfs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (hostConfig.TryGetProperty("Tmpfs", out var tmpfsJson) && tmpfsJson.ValueKind == JsonValueKind.Object)
        {
            foreach (var tmpfs in tmpfsJson.EnumerateObject())
            {
                if (tmpfs.Value.ValueKind == JsonValueKind.String)
                {
                    configuredTmpfs[tmpfs.Name] = tmpfs.Value.GetString()!;
                }
            }
        }

        var internalIps = new Dictionary<string, string>(StringComparer.Ordinal);
        var ports = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (root.TryGetProperty("NetworkSettings", out var networkSettings))
        {
            if (networkSettings.TryGetProperty("Networks", out var networks) && networks.ValueKind == JsonValueKind.Object)
            {
                foreach (var network in networks.EnumerateObject())
                {
                    var ip = GetString(network.Value, "IPAddress");
                    if (!string.IsNullOrWhiteSpace(ip))
                    {
                        internalIps[network.Name] = ip;
                    }
                }
            }

            if (networkSettings.TryGetProperty("Ports", out var publishedPorts) && publishedPorts.ValueKind == JsonValueKind.Object)
            {
                foreach (var port in publishedPorts.EnumerateObject())
                {
                    if (port.Value.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    var mappings = port.Value.EnumerateArray()
                        .Select(mapping => $"{GetString(mapping, "HostIp") ?? string.Empty}:{GetString(mapping, "HostPort") ?? string.Empty}")
                        .ToArray();
                    if (mappings.Length > 0)
                    {
                        ports[port.Name] = mappings;
                    }
                }
            }
        }

        string? health = null;
        if (state.TryGetProperty("Health", out var healthJson))
        {
            health = GetString(healthJson, "Status");
        }

        return new ContainerInspection(
            (GetString(root, "Name") ?? string.Empty).TrimStart('/'),
            GetString(config, "Image") ?? string.Empty,
            GetString(config, "WorkingDir") ?? string.Empty,
            ReadStringArray(config, "Entrypoint"),
            ReadStringArray(config, "Cmd"),
            GetString(state, "Status") ?? "unknown",
            health,
            state.TryGetProperty("ExitCode", out var exitCode) && exitCode.TryGetInt32(out var exit) ? exit : null,
            state.TryGetProperty("OOMKilled", out var oom) && oom.ValueKind is JsonValueKind.True or JsonValueKind.False ? oom.GetBoolean() : null,
            hostConfig.TryGetProperty("Memory", out var memory) && memory.TryGetInt64(out var bytes) ? bytes : 0,
            configuredTmpfs,
            labels,
            mounts,
            internalIps.Count == 0 ? null : internalIps,
            ports.Count == 0 ? null : ports);
    }

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IReadOnlyList<string> ReadStringArray(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray()
            : [];

    private string GetContainerName(ConfiguredProject project)
    {
        var source = $"{project.Key}\0{project.Root.Path}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant();
        return $"localfs-mcp-{hash[..24]}";
    }

    private string GetImage(ConfiguredProject project) =>
        project.Docker.ResolveImage(_options.Image) ?? throw new ProcessOperationException(
            "docker_image_required",
            $"Docker mode is enabled, but project '{project.Alias ?? "single-root"}' has no image. Set DockerExecution:Image or a catalog defaults.docker.image/project docker.image value.");

    private long? GetMemoryBytes(ConfiguredProject project)
    {
        var memoryMb = project.Docker.MemoryMb ?? _options.MemoryMb;
        return memoryMb is null ? null : checked((long)memoryMb.Value * 1024 * 1024);
    }

    private static (string? Left, string? Right) SplitPair(string? value)
    {
        if (value is null)
        {
            return (null, null);
        }

        var separator = value.IndexOf('/', StringComparison.Ordinal);
        return separator < 0 ? (value.Trim(), null) : (value[..separator].Trim(), value[(separator + 1)..].Trim());
    }

    private static long? ParseBytes(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = Regex.Match(value.Trim(), @"^(?<number>[0-9]+(?:\.[0-9]+)?)\s*(?<unit>[A-Za-z]*)$", RegexOptions.CultureInvariant);
        if (!match.Success || !decimal.TryParse(match.Groups["number"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }

        var unit = match.Groups["unit"].Value.ToUpperInvariant();
        var factor = unit switch
        {
            "" or "B" => 1m,
            "KB" => 1_000m,
            "MB" => 1_000_000m,
            "GB" => 1_000_000_000m,
            "TB" => 1_000_000_000_000m,
            "KIB" => 1024m,
            "MIB" => 1024m * 1024m,
            "GIB" => 1024m * 1024m * 1024m,
            "TIB" => 1024m * 1024m * 1024m * 1024m,
            _ => 0m
        };
        return factor == 0 ? null : checked((long)(number * factor));
    }

    private static double? ParsePercent(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim().TrimEnd('%');
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : null;
    }

    private static long? ParseLong(string? value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;

    private static bool PathsEqual(string? left, string? right)
    {
        if (left is null || right is null || !Path.IsPathFullyQualified(left) || !Path.IsPathFullyQualified(right))
        {
            return false;
        }

        string normalizedLeft;
        string normalizedRight;
        try
        {
            normalizedLeft = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left));
            normalizedRight = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        return string.Equals(normalizedLeft, normalizedRight, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or IOException)
        {
            return true;
        }
    }

    private static string NormalizeDiagnostic(string? value)
    {
        var normalized = string.Join(' ', (value ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= 500 ? normalized : normalized[..500];
    }

    private static void EnsureCommandSucceeded(DockerCommandResult result, string code, string message)
    {
        if (result.ExitCode == 0)
        {
            return;
        }

        var detail = NormalizeDiagnostic(result.StandardError);
        throw new ProcessOperationException(code, string.IsNullOrWhiteSpace(detail) ? message : $"{message} Docker reported: {detail}");
    }

    private void EnsureEnabled()
    {
        if (!_options.Enabled)
        {
            throw new ProcessOperationException("docker_mode_disabled", "Docker process execution is disabled. Enable DockerExecution:Enabled in server configuration.");
        }
    }

    private static void ValidateOptions(DockerExecutionOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.CliPath))
        {
            throw new InvalidOperationException("DockerExecution:CliPath must identify the Docker CLI executable.");
        }

        if (options.MemoryMb is <= 0)
        {
            throw new InvalidOperationException("DockerExecution:MemoryMb must be greater than zero when specified.");
        }

        if (options.Image is not null && string.IsNullOrWhiteSpace(options.Image))
        {
            throw new InvalidOperationException("DockerExecution:Image must be non-empty when specified.");
        }

        if (options.ForwardEnvironmentVariables is null || options.ForwardEnvironmentVariables.Any(name =>
                string.IsNullOrWhiteSpace(name) || name.Contains('=') || name.Contains('\0')))
        {
            throw new InvalidOperationException("DockerExecution:ForwardEnvironmentVariables must contain valid host environment variable names.");
        }

        if (options.ForwardEnvironmentVariables.Distinct(EnvironmentComparer).Count() != options.ForwardEnvironmentVariables.Count)
        {
            throw new InvalidOperationException("DockerExecution:ForwardEnvironmentVariables cannot contain duplicate names.");
        }
    }

    private static readonly StringComparer EnvironmentComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private sealed record ContainerMountInfo(string Source, string Destination, bool? ReadWrite, string Type);

    private sealed record ContainerInspection(
        string Name,
        string Image,
        string WorkingDirectory,
        IReadOnlyList<string> EntryPoint,
        IReadOnlyList<string> Command,
        string State,
        string? Health,
        int? ExitCode,
        bool? OomKilled,
        long MemoryBytes,
        IReadOnlyDictionary<string, string> ConfiguredTmpfs,
        IReadOnlyDictionary<string, string> Labels,
        IReadOnlyList<ContainerMountInfo> Mounts,
        IReadOnlyDictionary<string, string>? InternalIpAddresses,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? PublishedPorts);

    private sealed record ContainerStatistics(
        bool Available,
        string? UnavailableReason,
        long? MemoryUsageBytes,
        long? EffectiveMemoryLimitBytes,
        double? CpuPercent,
        long? Pids,
        long? NetworkReceiveBytes,
        long? NetworkTransmitBytes,
        long? BlockReadBytes,
        long? BlockWriteBytes);

    private sealed class GateLease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}

public static class UserSecretsDiscovery
{
    public static IReadOnlyList<UserSecretSet> Find(string projectRoot)
        => Find(projectRoot, GetHostSecretRoot());

    public static IReadOnlyList<UserSecretSet> Find(string projectRoot, string? secretRootPath)
    {
        var root = Path.GetFullPath(projectRoot);
        if (secretRootPath is null || !Directory.Exists(root))
        {
            return [];
        }

        var secretRoot = Path.GetFullPath(secretRootPath);

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var projectFile in EnumerateProjectFiles(root))
        {
            XDocument document;
            try
            {
                using var reader = XmlReader.Create(projectFile, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                document = XDocument.Load(reader, LoadOptions.None);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
            {
                throw new ProcessOperationException("user_secrets_discovery_failed", $"Could not inspect nested project file '{Path.GetRelativePath(root, projectFile)}' for a directly declared UserSecretsId.");
            }

            var declaredIds = document.Root?.Elements()
                .Where(element => element.Name.LocalName == "PropertyGroup")
                .SelectMany(group => group.Elements())
                .Where(element => element.Name.LocalName == "UserSecretsId")
                .Select(element => element.Value.Trim()) ?? [];
            foreach (var id in declaredIds.Where(id => id.Length > 0))
            {
                if (id.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, ':', '\0']) >= 0 || id is "." or "..")
                {
                    throw new ProcessOperationException("user_secrets_discovery_failed", $"Nested project '{Path.GetRelativePath(root, projectFile)}' declares an unsafe UserSecretsId path.");
                }

                ids.Add(id);
            }
        }

        var sets = new List<UserSecretSet>();
        foreach (var id in ids)
        {
            var file = Path.GetFullPath(Path.Combine(secretRoot, id, "secrets.json"));
            var relative = Path.GetRelativePath(secretRoot, file);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith($"..{Path.DirectorySeparatorChar}", OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new ProcessOperationException("user_secrets_discovery_failed", "A declared UserSecretsId resolves outside the host User Secrets directory.");
            }

            if (File.Exists(file))
            {
                sets.Add(new UserSecretSet(id, file));
            }
        }

        return sets;
    }

    private static IEnumerable<string> EnumerateProjectFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(directory).ToArray();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new ProcessOperationException("user_secrets_discovery_failed", $"Could not inspect directory '{Path.GetRelativePath(root, directory)}' for nested project files.");
            }

            foreach (var entry in entries)
            {
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(entry);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    var name = Path.GetFileName(entry);
                    if (name is not (".git" or "bin" or "obj" or "node_modules"))
                    {
                        pending.Push(entry);
                    }
                }
                else if (string.Equals(Path.GetExtension(entry), ".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    yield return entry;
                }
            }
        }
    }

    private static string? GetHostSecretRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return string.IsNullOrWhiteSpace(appData) ? null : Path.Combine(appData, "Microsoft", "UserSecrets");
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(userProfile) ? null : Path.Combine(userProfile, ".microsoft", "usersecrets");
    }
}

public sealed record UserSecretSet(string Id, string Path);
