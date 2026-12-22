using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LocalFileSystemMcpServer.FileSystem;
using LocalFileSystemMcpServer.Processes;
using LocalFileSystemMcpServer.Projects;
using Microsoft.Extensions.Options;

namespace LocalFileSystemMcpServer.Tests;

public sealed class DockerContainerManagerTests
{
    [Fact]
    public async Task DockerUnavailableRejectsProcessStartWithoutRunningTheHostExecutable()
    {
        using var directory = new TemporaryDirectory();
        var marker = Path.Combine(directory.RootPath, "host-fallback.txt");
        var command = OperatingSystem.IsWindows()
            ? $"[System.IO.File]::WriteAllText({ProcessTestCommand.QuotePowerShellPath(marker)}, 'host')"
            : $"printf host > {ProcessTestCommand.QuoteShellPath(marker)}";
        var (executable, arguments) = ProcessTestCommand.Create(directory, command);
        var catalog = ProjectCatalog.ForSingleRoot(ServerRoot.Resolve(directory.RootPath));
        var docker = new FakeDockerCli((args, _) => args[0] == "info"
            ? new DockerCommandResult(1, string.Empty, "Cannot connect to Docker Engine" )
            : new DockerCommandResult(0, string.Empty, string.Empty));
        var manager = new DockerContainerManager(
            Options.Create(new DockerExecutionOptions { Enabled = true, Image = "dev:latest" }),
            catalog,
            docker);
        var processes = new ProcessOperations(Options.Create(new ProcessManagementOptions()), manager);

        var error = await Assert.ThrowsAsync<ProcessOperationException>(() => processes.StartProcessAsync(
            executable, arguments, project: catalog.Projects[0]));

        Assert.Equal("docker_unavailable", error.Code);
        Assert.False(File.Exists(marker));
        Assert.Single(docker.Calls);
        Assert.Equal("info", docker.Calls[0][0]);
    }

    [Fact]
    public async Task StatusReportsStoppedInspectionWithoutInventingLiveMetrics()
    {
        using var directory = new TemporaryDirectory();
        var project = ProjectCatalog.ForSingleRoot(ServerRoot.Resolve(directory.RootPath)).Projects[0];
        var name = ContainerName(project);
        var docker = new FakeDockerCli((args, _) => args[0] switch
        {
            "info" => Success("27.0.0"),
            "inspect" => Success(Inspection(project, name, "exited", exitCode: 137, oomKilled: true)),
            _ => throw new InvalidOperationException($"Unexpected Docker command: {string.Join(' ', args)}")
        });
        var manager = CreateManager(project, docker);

        var status = await manager.GetStatusAsync(project);

        Assert.True(status.ContainerExists);
        Assert.Equal("dev:latest", status.Image);
        Assert.Equal("exited", status.State);
        Assert.Equal(137, status.ExitCode);
        Assert.True(status.OomKilled);
        Assert.False(status.LiveStatisticsAvailable);
        Assert.Contains("stopped", status.LiveStatisticsUnavailableReason, StringComparison.OrdinalIgnoreCase);
        Assert.Null(status.MemoryUsageBytes);
        Assert.DoesNotContain(docker.Calls, call => call[0] == "stats");
        Assert.DoesNotContain(docker.Calls, call => call[0] == "create");
    }

    [Fact]
    public async Task MissingContainerStatusDoesNotCreateAndRestartReportsNotFound()
    {
        using var directory = new TemporaryDirectory();
        var project = ProjectCatalog.ForSingleRoot(ServerRoot.Resolve(directory.RootPath)).Projects[0];
        var docker = new FakeDockerCli((args, _) => args[0] switch
        {
            "info" => Success("27.0.0"),
            "inspect" => new DockerCommandResult(1, string.Empty, "Error: No such object: missing"),
            _ => throw new InvalidOperationException($"Unexpected Docker command: {string.Join(' ', args)}")
        });
        var manager = CreateManager(project, docker);

        var status = await manager.GetStatusAsync(project);
        var restart = await Assert.ThrowsAsync<ProcessOperationException>(() => manager.RestartLockedAsync(project));

        Assert.False(status.ContainerExists);
        Assert.Null(status.Image);
        Assert.Equal("container_not_found", restart.Code);
        Assert.DoesNotContain(docker.Calls, call => call[0] == "create");
        Assert.DoesNotContain(docker.Calls, call => call[0] == "restart");
    }

    [Fact]
    public async Task StatusParsesAvailableMetricsAndNetworkDetails()
    {
        using var directory = new TemporaryDirectory();
        var project = ProjectCatalog.ForSingleRoot(ServerRoot.Resolve(directory.RootPath)).Projects[0];
        var name = ContainerName(project);
        var docker = new FakeDockerCli((args, _) => args[0] switch
        {
            "info" => Success("27.0.0"),
            "inspect" => Success(Inspection(project, name, "running", includeNetwork: true, memoryBytes: 4L * 1024 * 1024 * 1024)),
            "stats" => Success("""{"MemUsage":"32MiB / 4GiB","CPUPerc":"12.5%","PIDs":"7","NetIO":"1.5kB / 2KiB","BlockIO":"3MiB / 4MiB"}"""),
            _ => throw new InvalidOperationException($"Unexpected Docker command: {string.Join(' ', args)}")
        });
        var manager = CreateManager(project, docker, memoryMb: 4096);

        var status = await manager.GetStatusAsync(project);

        Assert.True(status.LiveStatisticsAvailable);
        Assert.Equal("dev:latest", status.Image);
        Assert.Equal(32L * 1024 * 1024, status.MemoryUsageBytes);
        Assert.Equal(4L * 1024 * 1024 * 1024, status.EffectiveMemoryLimitBytes);
        Assert.Equal(12.5, status.CpuPercent);
        Assert.Equal(7, status.Pids);
        Assert.Equal(1500, status.NetworkReceiveBytes);
        Assert.Equal(2048, status.NetworkTransmitBytes);
        Assert.Equal(3L * 1024 * 1024, status.BlockReadBytes);
        Assert.Equal(4L * 1024 * 1024, status.BlockWriteBytes);
        Assert.Equal("172.18.0.2", status.InternalIpAddresses!["bridge"]);
        Assert.Equal(["127.0.0.1:8080"], status.PublishedPorts!["8080/tcp"]);
    }

    [Fact]
    public async Task RunningContainerReportsUnavailableLiveStatisticsWithoutZeroValues()
    {
        using var directory = new TemporaryDirectory();
        var project = ProjectCatalog.ForSingleRoot(ServerRoot.Resolve(directory.RootPath)).Projects[0];
        var name = ContainerName(project);
        var docker = new FakeDockerCli((args, _) => args[0] switch
        {
            "info" => Success("27.0.0"),
            "inspect" => Success(Inspection(project, name, "running")),
            "stats" => new DockerCommandResult(1, string.Empty, "statistics are temporarily unavailable"),
            _ => throw new InvalidOperationException($"Unexpected Docker command: {string.Join(' ', args)}")
        });
        var manager = CreateManager(project, docker);

        var status = await manager.GetStatusAsync(project);

        Assert.False(status.LiveStatisticsAvailable);
        Assert.Contains("temporarily unavailable", status.LiveStatisticsUnavailableReason, StringComparison.OrdinalIgnoreCase);
        Assert.Null(status.MemoryUsageBytes);
        Assert.Null(status.EffectiveMemoryLimitBytes);
        Assert.Null(status.CpuPercent);
        Assert.Null(status.Pids);
    }

    [Fact]
    public async Task StatusRejectsUnexpectedNestedMount()
    {
        using var directory = new TemporaryDirectory();
        var project = ProjectCatalog.ForSingleRoot(ServerRoot.Resolve(directory.RootPath)).Projects[0];
        var name = ContainerName(project);
        var mounts = CreateMounts(project, protectedConfig: false)
            .Append(new { Type = "bind", Source = project.Root.Path, Destination = "/workspace/nested", RW = true })
            .ToArray();
        var docker = new FakeDockerCli((args, _) => args[0] switch
        {
            "info" => Success("27.0.0"),
            "inspect" => Success(Inspection(project, name, "running", mounts: mounts)),
            _ => throw new InvalidOperationException($"Unexpected Docker command: {string.Join(' ', args)}")
        });
        var manager = CreateManager(project, docker);

        var error = await Assert.ThrowsAsync<ProcessOperationException>(() => manager.GetStatusAsync(project));

        Assert.Equal("container_unusable", error.Code);
        Assert.DoesNotContain(docker.Calls, call => call[0] == "stats");
    }

    [Fact]
    public async Task StatusRejectsDuplicateExpectedMount()
    {
        using var directory = new TemporaryDirectory();
        var project = ProjectCatalog.ForSingleRoot(ServerRoot.Resolve(directory.RootPath)).Projects[0];
        var name = ContainerName(project);
        var mounts = CreateMounts(project, protectedConfig: false)
            .Append(new { Type = "bind", Source = project.Root.Path, Destination = "/workspace", RW = true })
            .ToArray();
        var docker = new FakeDockerCli((args, _) => args[0] switch
        {
            "info" => Success("27.0.0"),
            "inspect" => Success(Inspection(project, name, "running", mounts: mounts)),
            _ => throw new InvalidOperationException($"Unexpected Docker command: {string.Join(' ', args)}")
        });
        var manager = CreateManager(project, docker);

        var error = await Assert.ThrowsAsync<ProcessOperationException>(() => manager.GetStatusAsync(project));

        Assert.Equal("container_unusable", error.Code);
        Assert.DoesNotContain(docker.Calls, call => call[0] == "stats");
    }

    [Fact]
    public async Task StatusRejectsUnexpectedConfiguredTmpfs()
    {
        using var directory = new TemporaryDirectory();
        var project = ProjectCatalog.ForSingleRoot(ServerRoot.Resolve(directory.RootPath)).Projects[0];
        var name = ContainerName(project);
        var docker = new FakeDockerCli((args, _) => args[0] switch
        {
            "info" => Success("27.0.0"),
            "inspect" => Success(Inspection(
                project,
                name,
                "running",
                configuredTmpfs: new Dictionary<string, string>
                {
                    ["/run/localfs-mcp"] = "rw,size=16m"
                })),
            _ => throw new InvalidOperationException($"Unexpected Docker command: {string.Join(' ', args)}")
        });
        var manager = CreateManager(project, docker);

        var error = await Assert.ThrowsAsync<ProcessOperationException>(() => manager.GetStatusAsync(project));

        Assert.Equal("container_unusable", error.Code);
        Assert.DoesNotContain(docker.Calls, call => call[0] == "stats");
    }

    [Fact]
    public async Task StatusRejectsProtectedConfigMountWithoutReportedAccessMode()
    {
        using var directory = new TemporaryDirectory();
        var root = Directory.CreateDirectory(Path.Combine(directory.RootPath, "Repository")).FullName;
        var gitDirectory = Directory.CreateDirectory(Path.Combine(root, ".git"));
        var gitConfig = Path.Combine(gitDirectory.FullName, "config");
        File.WriteAllText(gitConfig, "[remote \"origin\"]\nurl = https://example.test/repo.git\n");
        var catalogPath = Path.Combine(directory.RootPath, "projects.json");
        File.WriteAllText(catalogPath, """
        {
          "projects": [ { "path": "./Repository", "alias": "push", "gitPushEnabled": true } ]
        }
        """);
        var catalog = ProjectCatalog.Load(catalogPath);
        var project = catalog.Resolve("push");
        var name = ContainerName(project);
        var mounts = new object[]
        {
            new { Type = "bind", Source = project.Root.Path, Destination = "/workspace", RW = true },
            new { Type = "tmpfs", Source = string.Empty, Destination = "/run/localfs-mcp", RW = true },
            new { Type = "bind", Source = gitConfig, Destination = "/workspace/.git/config" }
        };
        var docker = new FakeDockerCli((args, _) => args[0] switch
        {
            "info" => Success("27.0.0"),
            "inspect" => Success(Inspection(project, name, "running", protectedConfig: true, mounts: mounts)),
            _ => throw new InvalidOperationException($"Unexpected Docker command: {string.Join(' ', args)}")
        });
        var manager = new DockerContainerManager(
            Options.Create(new DockerExecutionOptions { Enabled = true, Image = "dev:latest" }),
            catalog,
            docker);

        var error = await Assert.ThrowsAsync<ProcessOperationException>(() => manager.GetStatusAsync(project));

        Assert.Equal("container_unusable", error.Code);
        Assert.DoesNotContain(docker.Calls, call => call[0] == "stats");
    }

    [Fact]
    public async Task StartupDoesNotPrepareSessionForContainerWithUnexpectedMount()
    {
        using var directory = new TemporaryDirectory();
        var project = ProjectCatalog.ForSingleRoot(ServerRoot.Resolve(directory.RootPath)).Projects[0];
        var name = ContainerName(project);
        var mounts = CreateMounts(project, protectedConfig: false)
            .Append(new { Type = "bind", Source = project.Root.Path, Destination = "/workspace/cache", RW = true })
            .ToArray();
        var docker = new FakeDockerCli((args, _) => args[0] switch
        {
            "info" => Success("27.0.0"),
            "inspect" => Success(Inspection(project, name, "running", mounts: mounts)),
            _ => throw new InvalidOperationException($"Unexpected Docker command: {string.Join(' ', args)}")
        });
        var manager = new DockerContainerManager(
            Options.Create(new DockerExecutionOptions { Enabled = true, Image = "dev:latest", ForwardUserSecrets = false }),
            ProjectCatalog.ForSingleRoot(project.Root),
            docker);

        await manager.StartAsync(CancellationToken.None);

        Assert.Equal(2, docker.Calls.Count);
        Assert.Equal("info", docker.Calls[0][0]);
        Assert.Equal("inspect", docker.Calls[1][0]);
        Assert.DoesNotContain(docker.Calls, call => call[0] is "exec" or "cp");
    }

    [Fact]
    public async Task RestartRestartsTheAssociatedContainerAndRehydratesTransientSettings()
    {
        using var directory = new TemporaryDirectory();
        var project = ProjectCatalog.ForSingleRoot(ServerRoot.Resolve(directory.RootPath)).Projects[0];
        var name = ContainerName(project);
        var inspectCount = 0;
        var docker = new FakeDockerCli((args, _) => args[0] switch
        {
            "info" => Success("27.0.0"),
            "inspect" => Success(Inspection(project, name, ++inspectCount == 1 ? "exited" : "running")),
            "restart" => Success(name),
            "exec" => Success(string.Empty),
            _ => throw new InvalidOperationException($"Unexpected Docker command: {string.Join(' ', args)}")
        });
        var manager = CreateManager(project, docker);

        using var gate = await manager.EnterProjectAsync(project.Key);
        var result = await manager.RestartLockedAsync(project);

        Assert.Equal("running", result.State);
        Assert.Equal(name, result.ContainerName);
        Assert.Contains(docker.Calls, call => call.SequenceEqual(["restart", name]));
        Assert.DoesNotContain(docker.Calls, call => call[0] == "create");
        Assert.Contains(docker.Calls, call => call[0] == "exec" && string.Join(' ', call).Contains("localfs-session-init", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProcessEnvironmentPassesOnlyConfiguredHostNamesAndExplicitCommandValues()
    {
        using var directory = new TemporaryDirectory();
        var project = ProjectCatalog.ForSingleRoot(ServerRoot.Resolve(directory.RootPath)).Projects[0];
        var name = ContainerName(project);
        var allowedName = $"DOCKER_ALLOWED_{Guid.NewGuid():N}";
        var blockedName = $"DOCKER_BLOCKED_{Guid.NewGuid():N}";
        var commandName = $"DOCKER_COMMAND_{Guid.NewGuid():N}";
        var previousAllowed = Environment.GetEnvironmentVariable(allowedName);
        var previousBlocked = Environment.GetEnvironmentVariable(blockedName);
        var previousCommand = Environment.GetEnvironmentVariable(commandName);
        Environment.SetEnvironmentVariable(allowedName, "forwarded-host-value");
        Environment.SetEnvironmentVariable(blockedName, "not-forwarded-value");
        Environment.SetEnvironmentVariable(commandName, "host-value-is-overridden");
        try
        {
            var inspectCount = 0;
            var docker = new FakeDockerCli((args, _) => args[0] switch
            {
                "info" => Success("27.0.0"),
                "inspect" => ++inspectCount == 1
                    ? new DockerCommandResult(1, string.Empty, $"Error: No such object: {name}")
                    : Success(Inspection(
                        project,
                        name,
                        inspectCount == 2 ? "created" : "running",
                        mounts: inspectCount == 2 ? CreateCreatedMounts(project, protectedConfig: false) : null)),
                "create" or "start" or "exec" => Success(string.Empty),
                _ => throw new InvalidOperationException($"Unexpected Docker command: {string.Join(' ', args)}")
            });
            var manager = new DockerContainerManager(
                Options.Create(new DockerExecutionOptions
                {
                    Enabled = true,
                    Image = "dev:latest",
                    ForwardEnvironmentVariables = [allowedName]
                }),
                ProjectCatalog.ForSingleRoot(project.Root),
                docker);

            var startInfo = await manager.CreateProcessStartInfoAsync(
                project,
                "process-id",
                "dotnet",
                ["build", "Project.csproj"],
                new Dictionary<string, string> { [commandName] = "explicit-command-value" },
                "/workspace/src");

            Assert.Equal("forwarded-host-value", startInfo.Environment[allowedName]);
            Assert.Equal("explicit-command-value", startInfo.Environment[commandName]);
            Assert.Contains(allowedName, startInfo.ArgumentList);
            Assert.Contains(commandName, startInfo.ArgumentList);
            Assert.DoesNotContain(blockedName, startInfo.ArgumentList);
            Assert.DoesNotContain("forwarded-host-value", startInfo.ArgumentList);
            Assert.DoesNotContain("explicit-command-value", startInfo.ArgumentList);
            Assert.Contains("/workspace/src", startInfo.ArgumentList);
        }
        finally
        {
            Environment.SetEnvironmentVariable(allowedName, previousAllowed);
            Environment.SetEnvironmentVariable(blockedName, previousBlocked);
            Environment.SetEnvironmentVariable(commandName, previousCommand);
        }
    }

    [Fact]
    public async Task HostPushProjectMountsGitConfigReadOnlyInItsDockerContainer()
    {
        using var directory = new TemporaryDirectory();
        var root = Directory.CreateDirectory(Path.Combine(directory.RootPath, "Repository")).FullName;
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        File.WriteAllText(Path.Combine(root, ".git", "config"), "[remote \"origin\"]\nurl = https://example.test/repo.git\n");
        var catalogPath = Path.Combine(directory.RootPath, "projects.json");
        File.WriteAllText(catalogPath, """
        {
          "projects": [ { "path": "./Repository", "alias": "push", "gitPushEnabled": true } ]
        }
        """);
        var catalog = ProjectCatalog.Load(catalogPath);
        var project = catalog.Resolve("push");
        var name = ContainerName(project);
        var inspectCount = 0;
        var docker = new FakeDockerCli((args, _) => args[0] switch
        {
            "info" => Success("27.0.0"),
            "inspect" => ++inspectCount == 1
                ? new DockerCommandResult(1, string.Empty, $"Error: No such object: {name}")
                : Success(Inspection(
                    project,
                    name,
                    inspectCount == 2 ? "created" : "running",
                    protectedConfig: true,
                    mounts: inspectCount == 2 ? CreateCreatedMounts(project, protectedConfig: true) : null)),
            "create" or "start" or "exec" => Success(string.Empty),
            _ => throw new InvalidOperationException($"Unexpected Docker command: {string.Join(' ', args)}")
        });
        var manager = new DockerContainerManager(
            Options.Create(new DockerExecutionOptions { Enabled = true, Image = "dev:latest" }),
            catalog,
            docker);

        await manager.CreateProcessStartInfoAsync(project, "process-id", "dotnet", ["build"], null, "/workspace");

        var create = Assert.Single(docker.Calls, call => call[0] == "create");
        Assert.Contains(create, argument => argument.Contains("target=/workspace/.git/config,readonly", StringComparison.Ordinal));
    }

    [Fact]
    public void DiscoversOnlyDirectlyDeclaredNestedProjectSecretIds()
    {
        using var directory = new TemporaryDirectory();
        var projectRoot = Path.Combine(directory.RootPath, "project");
        var nestedRoot = Path.Combine(projectRoot, "src", "Nested");
        var secretsRoot = Path.Combine(directory.RootPath, "host-secrets");
        Directory.CreateDirectory(nestedRoot);
        Directory.CreateDirectory(Path.Combine(secretsRoot, "matching-id"));
        Directory.CreateDirectory(Path.Combine(secretsRoot, "imported-id"));
        File.WriteAllText(Path.Combine(nestedRoot, "Nested.csproj"), """
        <Project>
          <PropertyGroup><UserSecretsId>matching-id</UserSecretsId></PropertyGroup>
          <Import Project="untrusted.targets" />
        </Project>
        """);
        File.WriteAllText(Path.Combine(projectRoot, "Directory.Build.targets"), "<Project><PropertyGroup><UserSecretsId>imported-id</UserSecretsId></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(secretsRoot, "matching-id", "secrets.json"), "{\"key\":\"secret\"}");
        File.WriteAllText(Path.Combine(secretsRoot, "imported-id", "secrets.json"), "{\"key\":\"unrelated\"}");

        var secretSets = UserSecretsDiscovery.Find(projectRoot, secretsRoot);

        var secretSet = Assert.Single(secretSets);
        Assert.Equal("matching-id", secretSet.Id);
        Assert.EndsWith(Path.Combine("matching-id", "secrets.json"), secretSet.Path, StringComparison.Ordinal);
    }

    private static DockerContainerManager CreateManager(ConfiguredProject project, FakeDockerCli docker, int? memoryMb = null)
    {
        var catalog = ProjectCatalog.ForSingleRoot(project.Root);
        return new DockerContainerManager(
            Options.Create(new DockerExecutionOptions { Enabled = true, Image = "dev:latest", MemoryMb = memoryMb }),
            catalog,
            docker);
    }

    private static string ContainerName(ConfiguredProject project)
    {
        var source = $"{project.Key}\0{project.Root.Path}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant();
        return $"localfs-mcp-{hash[..24]}";
    }

    private static string Inspection(
        ConfiguredProject project,
        string name,
        string state,
        int exitCode = 0,
        bool oomKilled = false,
        bool includeNetwork = false,
        long memoryBytes = 0,
        bool protectedConfig = false,
        object[]? mounts = null,
        Dictionary<string, string>? configuredTmpfs = null)
    {
        var networks = includeNetwork
            ? new Dictionary<string, object?> { ["bridge"] = new { IPAddress = "172.18.0.2" } }
            : new Dictionary<string, object?>();
        var ports = includeNetwork
            ? new Dictionary<string, object?> { ["8080/tcp"] = new[] { new { HostIp = "127.0.0.1", HostPort = "8080" } } }
            : new Dictionary<string, object?>();
        return JsonSerializer.Serialize(new[]
        {
            new
            {
                Name = $"/{name}",
                Config = new
                {
                    Image = "dev:latest",
                    WorkingDir = "/workspace",
                    Entrypoint = new[] { "sh" },
                    Cmd = new[] { "-c", "while :; do sleep 3600; done" },
                    Labels = new Dictionary<string, string>
                    {
                        ["localfilesystemmcp.project-key"] = project.Key,
                        ["localfilesystemmcp.project-root"] = project.Root.Path
                    }
                },
                State = new { Status = state, ExitCode = exitCode, OOMKilled = oomKilled },
                HostConfig = new
                {
                    Memory = memoryBytes,
                    Tmpfs = configuredTmpfs ?? new Dictionary<string, string>
                    {
                        ["/run/localfs-mcp"] = "rw,nosuid,nodev,size=16m,mode=1777"
                    }
                },
                Mounts = mounts ?? CreateMounts(project, protectedConfig),
                NetworkSettings = new { Networks = networks, Ports = ports }
            }
        });
    }

    private static DockerCommandResult Success(string stdout) => new(0, stdout, string.Empty);

    private static object[] CreateMounts(ConfiguredProject project, bool protectedConfig)
    {
        var mounts = new List<object>
        {
            new { Type = "bind", Source = project.Root.Path, Destination = "/workspace", RW = true },
            new { Type = "tmpfs", Source = string.Empty, Destination = "/run/localfs-mcp", RW = true }
        };
        if (protectedConfig)
        {
            mounts.Add(new { Type = "bind", Source = Path.Combine(project.Root.Path, ".git", "config"), Destination = "/workspace/.git/config", RW = false });
        }

        return mounts.ToArray();
    }

    private static object[] CreateCreatedMounts(ConfiguredProject project, bool protectedConfig)
    {
        var mounts = new List<object>
        {
            new { Type = "bind", Source = project.Root.Path, Destination = "/workspace", RW = true }
        };
        if (protectedConfig)
        {
            mounts.Add(new
            {
                Type = "bind",
                Source = Path.Combine(project.Root.Path, ".git", "config"),
                Destination = "/workspace/.git/config",
                RW = false
            });
        }

        return mounts.ToArray();
    }

    private sealed class FakeDockerCli(Func<IReadOnlyList<string>, int, DockerCommandResult> response) : IDockerCli
    {
        private int _callCount;
        public List<string[]> Calls { get; } = [];

        public Task<DockerCommandResult> RunAsync(string cliPath, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
        {
            var args = arguments.ToArray();
            Calls.Add(args);
            return Task.FromResult(response(args, Interlocked.Increment(ref _callCount)));
        }
    }
}
