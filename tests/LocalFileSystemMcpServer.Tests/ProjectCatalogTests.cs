using LocalFileSystemMcpServer.CommandLine;
using LocalFileSystemMcpServer.Projects;

namespace LocalFileSystemMcpServer.Tests;

public sealed class ProjectCatalogTests
{
    [Fact]
    public void ConfigOptionIsExclusiveWithSingleRootOption()
    {
        var catalogOptions = ServerOptions.Parse(["--config", "projects.json"]);

        Assert.Equal("projects.json", catalogOptions.ConfigPath);
        Assert.Null(catalogOptions.RootPath);

        var exception = Assert.Throws<ServerStartupException>(() =>
            ServerOptions.Parse(["--root", ".", "--config", "projects.json"]));

        Assert.Contains("either --root or --config", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadsCatalogWithRelativeRootsAndPerFieldDockerOverrides()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.RootPath, "Alpha"));
        Directory.CreateDirectory(Path.Combine(directory.RootPath, "Beta"));
        var configPath = WriteCatalog(directory, """
        {
          "defaults": { "docker": { "image": "dev:latest", "memoryMb": 4096 } },
          "projects": [
            { "path": "./Alpha", "docker": { "memoryMb": 8192 } },
            { "path": "./Beta", "alias": "beta", "docker": { "image": "special:latest" }, "gitPushEnabled": true }
          ]
        }
        """);

        var catalog = ProjectCatalog.Load(configPath);
        var alpha = catalog.Resolve("Alpha");
        var beta = catalog.Resolve("beta");

        Assert.True(catalog.IsCatalogMode);
        Assert.Equal(Path.GetFullPath(Path.Combine(directory.RootPath, "Alpha")), alpha.Root.Path);
        Assert.Equal("dev:latest", alpha.Docker.Image);
        Assert.Equal(8192, alpha.Docker.MemoryMb);
        Assert.Equal("special:latest", beta.Docker.Image);
        var projects = catalog.ListProjects(dockerEnabled: true, serverImage: "global:latest");
        Assert.Equal("dev:latest", projects[0].Image);
        Assert.Equal("special:latest", projects[1].Image);
        Assert.All(catalog.ListProjects(dockerEnabled: false, serverImage: "global:latest"), item => Assert.Null(item.Image));
        Assert.Equal(4096, beta.Docker.MemoryMb);
        Assert.True(beta.GitPushEnabled);
        Assert.False(alpha.GitPushEnabled);
    }

    [Fact]
    public void AllowsDifferentAliasesForOneCanonicalRootAndListsPeersOnlyWhenShared()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.RootPath, "Shared"));
        Directory.CreateDirectory(Path.Combine(directory.RootPath, "Separate"));
        var configPath = WriteCatalog(directory, """
        {
          "projects": [
            { "path": "./Shared", "alias": "first" },
            { "path": "./Shared", "alias": "second", "docker": { "image": "custom:latest" } },
            { "path": "./Separate", "alias": "solo" }
          ]
        }
        """);

        var projects = ProjectCatalog.Load(configPath).ListProjects(dockerEnabled: true, serverImage: "global:latest");

        Assert.Equal(["first", "second", "solo"], projects.Select(project => project.ProjectId));
        Assert.Equal("global:latest", projects[0].Image);
        Assert.Equal("custom:latest", projects[1].Image);
        Assert.Equal(["second"], projects[0].SharedRootWith);
        Assert.Equal(["first"], projects[1].SharedRootWith);
        Assert.Null(projects[2].SharedRootWith);
    }

    [Fact]
    public void ProtectsGitConfigForEveryAliasThatSharesAnEnabledRoot()
    {
        using var directory = new TemporaryDirectory();
        var sharedRoot = Directory.CreateDirectory(Path.Combine(directory.RootPath, "Shared")).FullName;
        Directory.CreateDirectory(Path.Combine(directory.RootPath, "Separate"));
        var configPath = WriteCatalog(directory, """
        {
          "projects": [
            { "path": "./Shared", "alias": "push-enabled", "gitPushEnabled": true },
            { "path": "./Shared", "alias": "shared-peer" },
            { "path": "./Separate", "alias": "separate" }
          ]
        }
        """);

        var catalog = ProjectCatalog.Load(configPath);

        Assert.True(catalog.IsGitConfigProtected(catalog.Resolve("push-enabled").Root));
        var projects = catalog.ListProjects(dockerEnabled: true, serverImage: null);
        Assert.Null(projects[0].Image);
        Assert.True(projects[0].GitPushEnabled);
        Assert.False(projects[1].GitPushEnabled);
        Assert.True(catalog.IsGitConfigProtected(catalog.Resolve("shared-peer").Root));
        Assert.False(catalog.IsGitConfigProtected(catalog.Resolve("separate").Root));
        Assert.Equal(sharedRoot, catalog.Resolve("shared-peer").Root.Path);
    }

    [Fact]
    public void RejectsDuplicateAliasesWithBothEntriesInTheError()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.RootPath, "First"));
        Directory.CreateDirectory(Path.Combine(directory.RootPath, "Second"));
        var configPath = WriteCatalog(directory, """
        {
          "projects": [
            { "path": "./First", "alias": "same" },
            { "path": "./Second", "alias": "SAME" }
          ]
        }
        """);

        var exception = Assert.Throws<ServerStartupException>(() => ProjectCatalog.Load(configPath));

        Assert.Contains("projects[0]", exception.Message, StringComparison.Ordinal);
        Assert.Contains("projects[1]", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Set unique aliases", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsUnavailableConfiguredRootsAtStartup()
    {
        using var directory = new TemporaryDirectory();
        var configPath = WriteCatalog(directory, """
        {
          "projects": [ { "path": "./Missing", "alias": "missing" } ]
        }
        """);

        var exception = Assert.Throws<ServerStartupException>(() => ProjectCatalog.Load(configPath));

        Assert.Contains("projects[0]", exception.Message, StringComparison.Ordinal);
        Assert.Contains("existing accessible directory", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CatalogResolutionRequiresAnExistingAlias()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.RootPath, "Alpha"));
        var configPath = WriteCatalog(directory, """
        {
          "projects": [ { "path": "./Alpha" } ]
        }
        """);
        var catalog = ProjectCatalog.Load(configPath);

        var missing = Assert.Throws<ProjectSelectionException>(() => catalog.Resolve(null));
        var unknown = Assert.Throws<ProjectSelectionException>(() => catalog.Resolve("other"));

        Assert.Equal("project_id_required", missing.Code);
        Assert.Contains("list_projects", missing.Message, StringComparison.Ordinal);
        Assert.Equal("project_not_found", unknown.Code);
        Assert.Contains("Alpha", unknown.Message, StringComparison.Ordinal);
    }

    private static string WriteCatalog(TemporaryDirectory directory, string json)
    {
        var path = Path.Combine(directory.RootPath, "projects.json");
        File.WriteAllText(path, json);
        return path;
    }
}
