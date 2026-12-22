using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using LocalFileSystemMcpServer.FileSystem;
using LocalFileSystemMcpServer.Projects;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LocalFileSystemMcpServer.Tests;

public sealed class McpTransportTests
{
    [Fact]
    public async Task GitPushIsDiscoverableAndUsesPerCallProjectGating()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.RootPath, "Alpha"));
        var catalogPath = Path.Combine(directory.RootPath, "projects.json");
        File.WriteAllText(catalogPath, """
        {
          "projects": [ { "path": "./Alpha", "gitPushEnabled": false } ]
        }
        """);
        await using var app = Program.BuildHttpApplication(ProjectCatalog.Load(catalogPath), port: 0);
        await app.StartAsync();
        var address = Assert.Single(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tool = Assert.Single(await client.ListToolsAsync(), item => item.Name == "git_push");
        Assert.Contains("gitPushEnabled", tool.Description, StringComparison.Ordinal);
        Assert.Contains("HTTPS origin", tool.Description, StringComparison.Ordinal);
        Assert.Contains("non-interactive", tool.Description, StringComparison.Ordinal);

        var missingProject = await client.CallToolAsync("git_push", new Dictionary<string, object?>());
        using var missingProjectBody = JsonDocument.Parse(Assert.Single(missingProject.Content.OfType<TextContentBlock>()).Text);
        Assert.True(missingProject.IsError);
        Assert.Equal("project_id_required", missingProjectBody.RootElement.GetProperty("error").GetProperty("code").GetString());

        var disabled = await client.CallToolAsync("git_push", new Dictionary<string, object?> { ["projectId"] = "Alpha" });
        using var disabledBody = JsonDocument.Parse(Assert.Single(disabled.Content.OfType<TextContentBlock>()).Text);
        Assert.True(disabled.IsError);
        Assert.Equal("git_push_disabled", disabledBody.RootElement.GetProperty("error").GetProperty("code").GetString());
        await app.StopAsync();
    }

    [Fact]
    public async Task DockerContainerOperationsAreDiscoveredAndRequireDockerMode()
    {
        using var directory = new TemporaryDirectory();
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();
        var address = Assert.Single(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        var statusTool = Assert.Single(tools, tool => tool.Name == "container_status");
        var restartTool = Assert.Single(tools, tool => tool.Name == "container_restart");
        Assert.Contains("never creates", statusTool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("preserving its files", restartTool.Description, StringComparison.OrdinalIgnoreCase);

        var result = await client.CallToolAsync("container_status", new Dictionary<string, object?>());
        using var body = JsonDocument.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
        Assert.True(result.IsError);
        Assert.Equal("docker_mode_disabled", body.RootElement.GetProperty("error").GetProperty("code").GetString());
        await app.StopAsync();
    }

    [Fact]
    public async Task CatalogToolsSelectProjectsPerCallAndScopeProcessIds()
    {
        using var directory = new TemporaryDirectory();
        var firstRoot = Directory.CreateDirectory(Path.Combine(directory.RootPath, "First")).FullName;
        var secondRoot = Directory.CreateDirectory(Path.Combine(directory.RootPath, "Second")).FullName;
        File.WriteAllText(Path.Combine(firstRoot, "value.txt"), "first project\n");
        File.WriteAllText(Path.Combine(secondRoot, "value.txt"), "second project\n");
        File.WriteAllText(Path.Combine(firstRoot, "search.txt"), "first marker");
        File.WriteAllText(Path.Combine(secondRoot, "search.txt"), "second marker");
        var catalogPath = Path.Combine(directory.RootPath, "projects.json");
        File.WriteAllText(catalogPath, """
        {
          "projects": [
            { "path": "./First" },
            { "path": "./Second", "alias": "second" }
          ]
        }
        """);
        await using var app = Program.BuildHttpApplication(ProjectCatalog.Load(catalogPath), port: 0);
        await app.StartAsync();
        var address = Assert.Single(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var projects = await client.CallToolAsync("list_projects", new Dictionary<string, object?>());
        using var projectList = JsonDocument.Parse(Assert.Single(projects.Content.OfType<TextContentBlock>()).Text);
        var listedProjects = projectList.RootElement.GetProperty("projects");
        Assert.Equal("First", listedProjects[0].GetProperty("projectId").GetString());
        Assert.False(listedProjects[0].GetProperty("gitPushEnabled").GetBoolean());
        Assert.False(listedProjects[0].TryGetProperty("image", out _));
        Assert.Equal("second", listedProjects[1].GetProperty("projectId").GetString());
        Assert.False(listedProjects[0].TryGetProperty("sharedRootWith", out _));
        Assert.False(listedProjects[1].TryGetProperty("sharedRootWith", out _));

        var missingProject = await client.CallToolAsync("fs_read", new Dictionary<string, object?> { ["path"] = "value.txt" });
        using var missingProjectBody = JsonDocument.Parse(Assert.Single(missingProject.Content.OfType<TextContentBlock>()).Text);
        Assert.True(missingProject.IsError);
        Assert.Equal("project_id_required", missingProjectBody.RootElement.GetProperty("error").GetProperty("code").GetString());

        var missingSearchProject = await client.CallToolAsync("fs_search", new Dictionary<string, object?> { ["query"] = "marker" });
        using var missingSearchBody = JsonDocument.Parse(Assert.Single(missingSearchProject.Content.OfType<TextContentBlock>()).Text);
        Assert.True(missingSearchProject.IsError);
        Assert.Equal("project_id_required", missingSearchBody.RootElement.GetProperty("error").GetProperty("code").GetString());

        var missingPatchProject = await client.CallToolAsync("fs_apply_patch", new Dictionary<string, object?>
        {
            ["patch"] = "--- /dev/null\n+++ b/new.txt\n@@ -0,0 +1 @@\n+new\n"
        });
        using var missingPatchBody = JsonDocument.Parse(Assert.Single(missingPatchProject.Content.OfType<TextContentBlock>()).Text);
        Assert.True(missingPatchProject.IsError);
        Assert.Equal("project_id_required", missingPatchBody.RootElement.GetProperty("error").GetProperty("code").GetString());

        foreach (var (projectId, expectedContent) in new[] { ("First", "first project\n"), ("second", "second project\n") })
        {
            var read = await client.CallToolAsync("fs_read", new Dictionary<string, object?>
            {
                ["path"] = "value.txt",
                ["projectId"] = projectId
            });
            using var readBody = JsonDocument.Parse(Assert.Single(read.Content.OfType<TextContentBlock>()).Text);
            Assert.NotEqual(true, read.IsError);
            Assert.Equal(expectedContent, readBody.RootElement.GetProperty("content").GetString());
        }

        var selectedPatch = await client.CallToolAsync("fs_apply_patch", new Dictionary<string, object?>
        {
            ["patch"] = "--- a/value.txt\n+++ b/value.txt\n@@ -1 +1 @@\n-second project\n+patched second project\n",
            ["projectId"] = "second"
        });
        using var selectedPatchBody = JsonDocument.Parse(Assert.Single(selectedPatch.Content.OfType<TextContentBlock>()).Text);
        Assert.NotEqual(true, selectedPatch.IsError);
        Assert.Equal("value.txt", selectedPatchBody.RootElement[0].GetProperty("path").GetString());
        Assert.Equal("first project\n", File.ReadAllText(Path.Combine(firstRoot, "value.txt")));
        Assert.Equal("patched second project\n", File.ReadAllText(Path.Combine(secondRoot, "value.txt")));

        var search = await client.CallToolAsync("fs_search", new Dictionary<string, object?>
        {
            ["query"] = "second marker",
            ["projectId"] = "second"
        });
        using var searchBody = JsonDocument.Parse(Assert.Single(search.Content.OfType<TextContentBlock>()).Text);
        Assert.NotEqual(true, search.IsError);
        Assert.Equal("search.txt", searchBody.RootElement.GetProperty("matches")[0].GetProperty("path").GetString());

        var (executable, arguments) = ProcessTestCommand.Create(directory, OperatingSystem.IsWindows()
            ? "Start-Sleep -Seconds 5"
            : "sleep 5");
        var started = await client.CallToolAsync("process_start", new Dictionary<string, object?>
        {
            ["executable"] = executable,
            ["arguments"] = arguments,
            ["projectId"] = "First"
        });
        using var startedBody = JsonDocument.Parse(Assert.Single(started.Content.OfType<TextContentBlock>()).Text);
        var processId = startedBody.RootElement.GetProperty("processId").GetString()!;

        var crossProjectStatus = await client.CallToolAsync("process_status", new Dictionary<string, object?>
        {
            ["processId"] = processId,
            ["projectId"] = "second"
        });
        using var crossProjectBody = JsonDocument.Parse(Assert.Single(crossProjectStatus.Content.OfType<TextContentBlock>()).Text);
        Assert.True(crossProjectStatus.IsError);
        Assert.Equal("process_not_found", crossProjectBody.RootElement.GetProperty("error").GetProperty("code").GetString());

        var crossProjectList = await client.CallToolAsync("process_list", new Dictionary<string, object?> { ["projectId"] = "second" });
        using var crossProjectListBody = JsonDocument.Parse(Assert.Single(crossProjectList.Content.OfType<TextContentBlock>()).Text);
        Assert.NotEqual(true, crossProjectList.IsError);
        Assert.Empty(crossProjectListBody.RootElement.GetProperty("processes").EnumerateArray());

        var crossProjectCancel = await client.CallToolAsync("process_cancel", new Dictionary<string, object?>
        {
            ["processId"] = processId,
            ["projectId"] = "second"
        });
        using var crossProjectCancelBody = JsonDocument.Parse(Assert.Single(crossProjectCancel.Content.OfType<TextContentBlock>()).Text);
        Assert.True(crossProjectCancel.IsError);
        Assert.Equal("process_not_found", crossProjectCancelBody.RootElement.GetProperty("error").GetProperty("code").GetString());

        var cancelled = await client.CallToolAsync("process_cancel", new Dictionary<string, object?>
        {
            ["processId"] = processId,
            ["projectId"] = "First"
        });
        Assert.NotEqual(true, cancelled.IsError);
    }

    [Fact]
    public async Task FsEditIsDiscoverableAndInvokesOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "edit.txt"), "before\nkeep\nafter\n");
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();
        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"), TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tool = Assert.Single(await client.ListToolsAsync(), item => item.Name == "fs_edit");
        Assert.Contains("expectedSha256", tool.Description, StringComparison.Ordinal);
        var result = await client.CallToolAsync("fs_edit", new Dictionary<string, object?>
        {
            ["path"] = "edit.txt",
            ["replacements"] = new object[] { new Dictionary<string, object?> { ["oldText"] = "before", ["newText"] = "changed" } }
        });
        using var response = JsonDocument.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);

        Assert.NotEqual(true, result.IsError);
        Assert.Contains("-before", response.RootElement.GetProperty("diff").GetString(), StringComparison.Ordinal);
        Assert.Equal("changed\nkeep\nafter\n", File.ReadAllText(System.IO.Path.Combine(directory.RootPath, "edit.txt")));
    }

    [Fact]
    public async Task FsApplyPatchIsDiscoverableAndAppliesUnifiedDiffWithCodedErrorsOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        const string original = "first\nsecond\nthird\nfourth\n";
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "patch.txt"), original, new UTF8Encoding(false));
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();
        var address = Assert.Single(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tool = Assert.Single(await client.ListToolsAsync(), item => item.Name == "fs_apply_patch");
        Assert.Contains("unified diff", tool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("multiple file sections", tool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"path\"", JsonSerializer.Serialize(tool.ProtocolTool.InputSchema), StringComparison.Ordinal);
        const string patch = "--- a/patch.txt\n+++ b/patch.txt\n@@ -1 +1 @@\n-first\n+FIRST\n@@ -4 +4 @@\n-fourth\n+FOURTH\n";
        var result = await client.CallToolAsync("fs_apply_patch", new Dictionary<string, object?>
        {
            ["patch"] = patch
        });
        using var response = JsonDocument.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
        var expected = "FIRST\nsecond\nthird\nFOURTH\n";

        Assert.NotEqual(true, result.IsError);
        Assert.Equal(JsonValueKind.Array, response.RootElement.ValueKind);
        Assert.Equal("patch.txt", response.RootElement[0].GetProperty("path").GetString());
        Assert.Equal(2, response.RootElement[0].GetProperty("hunksApplied").GetInt32());
        Assert.False(response.RootElement[0].TryGetProperty("content", out _));
        Assert.Equal(expected, File.ReadAllText(System.IO.Path.Combine(directory.RootPath, "patch.txt"), new UTF8Encoding(false)));

        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "delete.txt"), "remove me\n", new UTF8Encoding(false));
        var deletion = await client.CallToolAsync("fs_apply_patch", new Dictionary<string, object?>
        {
            ["patch"] = "--- a/delete.txt\n+++ /dev/null\n@@ -1 +0,0 @@\n-remove me\n"
        });
        using var deleted = JsonDocument.Parse(Assert.Single(deletion.Content.OfType<TextContentBlock>()).Text);
        Assert.NotEqual(true, deletion.IsError);
        Assert.True(deleted.RootElement[0].GetProperty("deleted").GetBoolean());
        Assert.False(deleted.RootElement[0].TryGetProperty("sha256", out _));
        Assert.False(File.Exists(System.IO.Path.Combine(directory.RootPath, "delete.txt")));

        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "keep.txt"), "keep\n", new UTF8Encoding(false));
        var failedDeletion = await client.CallToolAsync("fs_apply_patch", new Dictionary<string, object?>
        {
            ["patch"] = "--- a/keep.txt\n+++ /dev/null\n@@ -1 +0,0 @@\n-wrong\n"
        });
        Assert.True(failedDeletion.IsError);
        Assert.Equal("keep\n", File.ReadAllText(System.IO.Path.Combine(directory.RootPath, "keep.txt"), new UTF8Encoding(false)));

        var creation = await client.CallToolAsync("fs_apply_patch", new Dictionary<string, object?>
        {
            ["patch"] = "--- /dev/null\n+++ b/created.txt\n@@ -0,0 +1,2 @@\n+hello\n+new file\n"
        });
        using var created = JsonDocument.Parse(Assert.Single(creation.Content.OfType<TextContentBlock>()).Text);
        Assert.NotEqual(true, creation.IsError);
        Assert.Equal("created.txt", created.RootElement[0].GetProperty("path").GetString());
        Assert.Equal("hello\nnew file\n", File.ReadAllText(System.IO.Path.Combine(directory.RootPath, "created.txt"), new UTF8Encoding(false)));

        var invalid = await client.CallToolAsync("fs_apply_patch", new Dictionary<string, object?>
        {
            ["patch"] = "--- a/patch.txt\n+++ b/patch.txt\n@@ -2 +2 @@\n-not-second\n+changed\n"
        });
        using var error = JsonDocument.Parse(Assert.Single(invalid.Content.OfType<TextContentBlock>()).Text);

        Assert.True(invalid.IsError);
        Assert.Equal("patch_not_applicable", error.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("-not-second", error.RootElement.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(expected, File.ReadAllText(System.IO.Path.Combine(directory.RootPath, "patch.txt"), new UTF8Encoding(false)));
    }

    [Fact]
    public async Task FsDeleteIsDiscoverableAndDeletesWithCodedErrorsOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "remove.txt"), "content");
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();
        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"), TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tool = Assert.Single(await client.ListToolsAsync(), item => item.Name == "fs_delete");
        var result = await client.CallToolAsync("fs_delete", new Dictionary<string, object?> { ["path"] = "remove.txt" });
        var body = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
        using var response = JsonDocument.Parse(body);
        Assert.NotEqual(true, result.IsError);
        Assert.Contains("recursive", tool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.True(response.RootElement.GetProperty("deleted").GetBoolean());
        Assert.False(File.Exists(System.IO.Path.Combine(directory.RootPath, "remove.txt")));

        var errorResult = await client.CallToolAsync("fs_delete", new Dictionary<string, object?> { ["path"] = "." });
        using var error = JsonDocument.Parse(Assert.Single(errorResult.Content.OfType<TextContentBlock>()).Text);
        Assert.True(errorResult.IsError);
        Assert.Equal("root_delete_forbidden", error.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task FsMoveIsDiscoverableAndInvokesWithOverwriteProtectionOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "source.txt"), "moved");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "existing.txt"), "old");
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();
        var address = Assert.Single(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri($"{address}/mcp"), TransportMode = HttpTransportMode.StreamableHttp });
        await using var client = await McpClient.CreateAsync(transport);
        var tool = Assert.Single(await client.ListToolsAsync(), item => item.Name == "fs_move");
        Assert.Contains("overwrite", tool.Description, StringComparison.OrdinalIgnoreCase);
        var blocked = await client.CallToolAsync("fs_move", new Dictionary<string, object?> { ["sourcePath"] = "source.txt", ["destinationPath"] = "existing.txt" });
        using var blockedBody = JsonDocument.Parse(Assert.Single(blocked.Content.OfType<TextContentBlock>()).Text);
        Assert.True(blocked.IsError);
        Assert.Equal("destination_exists", blockedBody.RootElement.GetProperty("error").GetProperty("code").GetString());
        var result = await client.CallToolAsync("fs_move", new Dictionary<string, object?> { ["sourcePath"] = "source.txt", ["destinationPath"] = "existing.txt", ["overwrite"] = true });
        Assert.NotEqual(true, result.IsError);
        Assert.Equal("moved", File.ReadAllText(System.IO.Path.Combine(directory.RootPath, "existing.txt")));
    }

    [Fact]
    public async Task FsStatIsDiscoverableAndReturnsMetadataAndActionableErrorsOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "visible.txt"), "content");
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();

        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tool = Assert.Single(await client.ListToolsAsync(), tool => tool.Name == "fs_stat");
        var result = await client.CallToolAsync("fs_stat", new Dictionary<string, object?> { ["path"] = "visible.txt" });
        var content = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
        using var response = JsonDocument.Parse(content);

        Assert.NotEqual(true, result.IsError);
        Assert.Contains("last modified time in UTC", tool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("visible.txt", response.RootElement.GetProperty("path").GetString());
        Assert.Equal("file", response.RootElement.GetProperty("type").GetString());
        Assert.Equal(7, response.RootElement.GetProperty("sizeBytes").GetInt64());
        Assert.True(response.RootElement.TryGetProperty("lastModifiedUtc", out _));

        var errorResult = await client.CallToolAsync("fs_stat", new Dictionary<string, object?> { ["path"] = "../outside" });
        var errorContent = Assert.Single(errorResult.Content.OfType<TextContentBlock>()).Text;
        using var error = JsonDocument.Parse(errorContent);

        Assert.True(errorResult.IsError);
        Assert.Equal("path_outside_root", error.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("selected root", error.RootElement.GetProperty("error").GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FsReadIsDiscoverableAndReturnsRangesHashAndRootEscapeErrorsOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        const string text = "first\nsecond\nthird\n";
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "visible.txt"), text, new UTF8Encoding(false));
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();

        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        var tool = Assert.Single(tools, tool => tool.Name == "fs_read");
        var readManyTool = Assert.Single(tools, tool => tool.Name == "fs_read_many");
        Assert.Contains("one-based inclusive line range", tool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("multiple files", readManyTool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        Assert.NotNull(readManyTool.ProtocolTool.OutputSchema);

        var result = await client.CallToolAsync("fs_read", new Dictionary<string, object?>
        {
            ["path"] = "visible.txt",
            ["startLine"] = 2,
            ["endLine"] = 3
        });
        var content = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
        using var response = JsonDocument.Parse(content);

        Assert.NotEqual(true, result.IsError);
        var file = result.StructuredContent!.Value;
        Assert.True(JsonElement.DeepEquals(response.RootElement, file));
        Assert.Equal(2, file.GetProperty("startLine").GetInt32());
        Assert.Equal(3, file.GetProperty("endLine").GetInt32());
        Assert.Equal("second\nthird", file.GetProperty("content").GetString());
        Assert.Equal(3, response.RootElement.GetProperty("totalLines").GetInt32());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant(), response.RootElement.GetProperty("sha256").GetString());
        Assert.False(response.RootElement.GetProperty("isBinary").GetBoolean());
        Assert.False(response.RootElement.GetProperty("truncated").GetBoolean());

        var errorResult = await client.CallToolAsync("fs_read", new Dictionary<string, object?> { ["path"] = "../outside/secret.txt" });
        var errorContent = Assert.Single(errorResult.Content.OfType<TextContentBlock>()).Text;
        using var error = JsonDocument.Parse(errorContent);

        Assert.True(errorResult.IsError);
        Assert.Equal("path_outside_root", error.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task FsReadManyIsDiscoverableAndReturnsPerFileResultsAndCodedErrorsOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        const string text = "first\nsecond\nthird\n";
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "visible.txt"), text, new UTF8Encoding(false));
        File.WriteAllBytes(System.IO.Path.Combine(directory.RootPath, "payload.bin"), [0x00, 0x01, 0xFF]);
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();

        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tool = Assert.Single(await client.ListToolsAsync(), tool => tool.Name == "fs_read_many");
        Assert.Contains("same order", tool.Description, StringComparison.OrdinalIgnoreCase);
        var result = await client.CallToolAsync("fs_read_many", new Dictionary<string, object?>
        {
            ["requests"] = new object[]
            {
                new Dictionary<string, object?> { ["path"] = "visible.txt", ["startLine"] = 2, ["endLine"] = 3 },
                new Dictionary<string, object?> { ["path"] = "payload.bin" }
            }
        });
        using var response = JsonDocument.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);

        Assert.NotEqual(true, result.IsError);
        Assert.True(JsonElement.DeepEquals(response.RootElement, result.StructuredContent!.Value));
        var reads = result.StructuredContent.Value.GetProperty("files").EnumerateArray().ToArray();
        Assert.Equal(2, reads.Length);
        Assert.Equal("visible.txt", reads[0].GetProperty("path").GetString());
        Assert.Equal("second\nthird", reads[0].GetProperty("content").GetString());
        Assert.Equal(3, reads[0].GetProperty("totalLines").GetInt32());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant(), reads[0].GetProperty("sha256").GetString());
        Assert.False(reads[0].GetProperty("truncated").GetBoolean());
        Assert.Equal("payload.bin", reads[1].GetProperty("path").GetString());
        Assert.True(reads[1].GetProperty("isBinary").GetBoolean());
        Assert.Null(reads[1].GetProperty("content").GetString());

        var errorResult = await client.CallToolAsync("fs_read_many", new Dictionary<string, object?>
        {
            ["requests"] = new object[]
            {
                new Dictionary<string, object?> { ["path"] = "visible.txt" },
                new Dictionary<string, object?> { ["path"] = "../outside/secret.txt" }
            }
        });
        using var error = JsonDocument.Parse(Assert.Single(errorResult.Content.OfType<TextContentBlock>()).Text);
        Assert.True(errorResult.IsError);
        Assert.Equal("path_outside_root", error.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task FsMkdirCreatesNestedDirectoriesAndReturnsCodedPathErrorsOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        Directory.CreateSymbolicLink(System.IO.Path.Combine(directory.RootPath, "outside-link"), outside);
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();

        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tool = Assert.Single(await client.ListToolsAsync(), tool => tool.Name == "fs_mkdir");
        Assert.Contains("missing parents", tool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("created: false", tool.Description, StringComparison.OrdinalIgnoreCase);

        var created = await client.CallToolAsync("fs_mkdir", new Dictionary<string, object?> { ["path"] = "new/nested" });
        using var createdResponse = JsonDocument.Parse(Assert.Single(created.Content.OfType<TextContentBlock>()).Text);
        Assert.NotEqual(true, created.IsError);
        Assert.True(createdResponse.RootElement.GetProperty("created").GetBoolean());
        Assert.True(Directory.Exists(System.IO.Path.Combine(directory.RootPath, "new", "nested")));

        var existing = await client.CallToolAsync("fs_mkdir", new Dictionary<string, object?> { ["path"] = "new/nested" });
        using var existingResponse = JsonDocument.Parse(Assert.Single(existing.Content.OfType<TextContentBlock>()).Text);
        Assert.NotEqual(true, existing.IsError);
        Assert.False(existingResponse.RootElement.GetProperty("created").GetBoolean());

        var traversal = await client.CallToolAsync("fs_mkdir", new Dictionary<string, object?> { ["path"] = "../outside/escaped" });
        var traversalContent = Assert.Single(traversal.Content.OfType<TextContentBlock>()).Text;
        using var traversalError = JsonDocument.Parse(traversalContent);
        Assert.True(traversal.IsError);
        Assert.Equal("path_outside_root", traversalError.RootElement.GetProperty("error").GetProperty("code").GetString());

        var absolute = await client.CallToolAsync("fs_mkdir", new Dictionary<string, object?> { ["path"] = outside });
        var absoluteContent = Assert.Single(absolute.Content.OfType<TextContentBlock>()).Text;
        using var absoluteError = JsonDocument.Parse(absoluteContent);
        Assert.True(absolute.IsError);
        Assert.Equal("invalid_path", absoluteError.RootElement.GetProperty("error").GetProperty("code").GetString());

        var symlink = await client.CallToolAsync("fs_mkdir", new Dictionary<string, object?> { ["path"] = "outside-link/escaped" });
        var symlinkContent = Assert.Single(symlink.Content.OfType<TextContentBlock>()).Text;
        using var symlinkError = JsonDocument.Parse(symlinkContent);
        Assert.True(symlink.IsError);
        Assert.Equal("path_outside_root", symlinkError.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.False(Directory.Exists(System.IO.Path.Combine(outside, "escaped")));
    }

    [Fact]
    public async Task FsMkdirRejectsWindowsJunctionEscapeOverStreamableHttp()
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
            await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
            await app.StartAsync();
            var server = app.Services.GetRequiredService<IServer>();
            var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
            await using var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri($"{address}/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp
            });
            await using var client = await McpClient.CreateAsync(transport);

            var result = await client.CallToolAsync("fs_mkdir", new Dictionary<string, object?> { ["path"] = "outside-junction/escaped" });
            var content = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
            using var error = JsonDocument.Parse(content);

            Assert.True(result.IsError);
            Assert.Equal("path_outside_root", error.RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.False(Directory.Exists(System.IO.Path.Combine(outside, "escaped")));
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
    public async Task FsWriteIsDiscoverableAndCreatesOverwritesAndChecksHashesOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        var outside = directory.CreateSiblingDirectory("outside");
        Directory.CreateSymbolicLink(System.IO.Path.Combine(directory.RootPath, "outside-link"), outside);
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();

        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        var tool = Assert.Single(tools, tool => tool.Name == "fs_write");
        Assert.NotNull(Assert.Single(tools, t => t.Name == "fs_write_many").ProtocolTool.OutputSchema);
        Assert.Contains("expectedPreviousSha256", tool.Description, StringComparison.Ordinal);
        Assert.Contains("UTF-8", tool.Description, StringComparison.OrdinalIgnoreCase);

        const string firstText = "first version — UTF-8";
        var created = await client.CallToolAsync("fs_write", new Dictionary<string, object?>
        {
            ["path"] = "new/nested/notes.txt",
            ["content"] = firstText
        });
        using var createdResponse = JsonDocument.Parse(Assert.Single(created.Content.OfType<TextContentBlock>()).Text);
        var firstHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(firstText))).ToLowerInvariant();

        Assert.NotEqual(true, created.IsError);
        Assert.True(createdResponse.RootElement.GetProperty("created").GetBoolean());
        Assert.Equal("new/nested/notes.txt", createdResponse.RootElement.GetProperty("path").GetString());
        Assert.Equal(Encoding.UTF8.GetByteCount(firstText), createdResponse.RootElement.GetProperty("sizeBytes").GetInt64());
        Assert.Equal(firstHash, createdResponse.RootElement.GetProperty("sha256").GetString());
        Assert.Equal(firstText, await File.ReadAllTextAsync(System.IO.Path.Combine(directory.RootPath, "new", "nested", "notes.txt")));

        const string secondText = "updated version";
        var overwritten = await client.CallToolAsync("fs_write", new Dictionary<string, object?>
        {
            ["path"] = "new/nested/notes.txt",
            ["content"] = secondText,
            ["expectedPreviousSha256"] = firstHash
        });
        using var overwrittenResponse = JsonDocument.Parse(Assert.Single(overwritten.Content.OfType<TextContentBlock>()).Text);
        Assert.NotEqual(true, overwritten.IsError);
        Assert.False(overwrittenResponse.RootElement.GetProperty("created").GetBoolean());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secondText))).ToLowerInvariant(), overwrittenResponse.RootElement.GetProperty("sha256").GetString());

        var batch = await client.CallToolAsync("fs_write_many", new Dictionary<string, object?>
        {
            ["requests"] = new object[]
            {
                new { path = "one.txt", content = "one" },
                new { path = "new/nested/notes.txt", content = "stale", expectedPreviousSha256 = firstHash },
                new { path = "../outside/blocked.txt", content = "blocked" },
                new { path = "two.txt", content = "two" }
            }
        });
        Assert.NotEqual(true, batch.IsError);
        var files = batch.StructuredContent!.Value.GetProperty("files");
        Assert.True(files[0].GetProperty("created").GetBoolean());
        Assert.Equal("content_hash_mismatch", files[1].GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("path_outside_root", files[2].GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("two.txt", files[3].GetProperty("path").GetString());
        Assert.Equal("one", File.ReadAllText(Path.Combine(directory.RootPath, "one.txt")));
        Assert.Equal("two", File.ReadAllText(Path.Combine(directory.RootPath, "two.txt")));

        var staleHash = await client.CallToolAsync("fs_write", new Dictionary<string, object?>
        {
            ["path"] = "new/nested/notes.txt",
            ["content"] = "must not be written",
            ["expectedPreviousSha256"] = firstHash
        });
        using var staleHashError = JsonDocument.Parse(Assert.Single(staleHash.Content.OfType<TextContentBlock>()).Text);
        Assert.True(staleHash.IsError);
        Assert.Equal("content_hash_mismatch", staleHashError.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(secondText, await File.ReadAllTextAsync(System.IO.Path.Combine(directory.RootPath, "new", "nested", "notes.txt")));

        var invalid = await client.CallToolAsync("fs_write", new Dictionary<string, object?>
        {
            ["path"] = System.IO.Path.Combine(outside, "absolute.txt"),
            ["content"] = "content"
        });
        var traversal = await client.CallToolAsync("fs_write", new Dictionary<string, object?>
        {
            ["path"] = "../outside/traversal.txt",
            ["content"] = "content"
        });
        var symbolicLink = await client.CallToolAsync("fs_write", new Dictionary<string, object?>
        {
            ["path"] = "outside-link/symlink.txt",
            ["content"] = "content"
        });
        using var invalidError = JsonDocument.Parse(Assert.Single(invalid.Content.OfType<TextContentBlock>()).Text);
        using var traversalError = JsonDocument.Parse(Assert.Single(traversal.Content.OfType<TextContentBlock>()).Text);
        using var symbolicLinkError = JsonDocument.Parse(Assert.Single(symbolicLink.Content.OfType<TextContentBlock>()).Text);

        Assert.True(invalid.IsError);
        Assert.Equal("invalid_path", invalidError.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.True(traversal.IsError);
        Assert.Equal("path_outside_root", traversalError.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.True(symbolicLink.IsError);
        Assert.Equal("path_outside_root", symbolicLinkError.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.False(File.Exists(System.IO.Path.Combine(outside, "traversal.txt")));
        Assert.False(File.Exists(System.IO.Path.Combine(outside, "symlink.txt")));
    }

    [Fact]
    public async Task FsWriteRejectsWindowsJunctionEscapeOverStreamableHttp()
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
            await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
            await app.StartAsync();
            var server = app.Services.GetRequiredService<IServer>();
            var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
            await using var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri($"{address}/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp
            });
            await using var client = await McpClient.CreateAsync(transport);

            var result = await client.CallToolAsync("fs_write", new Dictionary<string, object?>
            {
                ["path"] = "outside-junction/escaped.txt",
                ["content"] = "content"
            });
            var content = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
            using var error = JsonDocument.Parse(content);

            Assert.True(result.IsError);
            Assert.Equal("path_outside_root", error.RootElement.GetProperty("error").GetProperty("code").GetString());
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
    public async Task FsListIsAvailableOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "visible.txt"), "content");
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();

        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        Assert.StartsWith("http://127.0.0.1:", address, StringComparison.OrdinalIgnoreCase);

        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tool = Assert.Single(await client.ListToolsAsync(), tool => tool.Name == "fs_list");
        var moveTool = Assert.Single(await client.ListToolsAsync(), tool => tool.Name == "fs_move");
        var result = await client.CallToolAsync("fs_list", new Dictionary<string, object?> { ["path"] = "." });

        Assert.NotEqual(true, result.IsError);
        Assert.Contains("visible.txt", Assert.Single(result.Content.OfType<TextContentBlock>()).Text, StringComparison.Ordinal);
        Assert.Equal("fs_list", tool.Name);
        Assert.Equal("fs_move", moveTool.Name);
    }

    [Fact]
    public async Task FsListIsAvailableOverStdio()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "visible.txt"), "content\nfind this line\n");
        var repositoryRoot = FindRepositoryRoot();
        var serverProject = System.IO.Path.Combine(repositoryRoot, "src", "LocalFileSystemMcpServer", "LocalFileSystemMcpServer.csproj");
        var buildConfiguration = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar))!.Name;
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "Local File System MCP Server",
            Command = "dotnet",
            Arguments =
            [
                "run", "--no-build", "--project", serverProject,
                "--configuration", buildConfiguration,
                "--", "--root", directory.RootPath, "--transport", "stdio"
            ]
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        var patchTool = Assert.Single(tools, tool => tool.Name == "fs_apply_patch");
        var moveTool = Assert.Single(tools, tool => tool.Name == "fs_move");
        var tool = Assert.Single(tools, tool => tool.Name == "fs_list");
        var treeTool = Assert.Single(tools, tool => tool.Name == "fs_tree");
        var globTool = Assert.Single(tools, tool => tool.Name == "fs_glob");
        var searchTool = Assert.Single(tools, tool => tool.Name == "fs_search");
        var readManyTool = Assert.Single(tools, tool => tool.Name == "fs_read_many");
        var processTool = Assert.Single(tools, tool => tool.Name == "process_run");
        var result = await client.CallToolAsync("fs_list", new Dictionary<string, object?> { ["path"] = "." });
        Assert.Contains("useRegex", searchTool.Description, StringComparison.OrdinalIgnoreCase);
        var search = await client.CallToolAsync("fs_search", new Dictionary<string, object?> { ["query"] = "find this", ["useRegex"] = false });
        using var searchResponse = JsonDocument.Parse(Assert.Single(search.Content.OfType<TextContentBlock>()).Text);
        var glob = await client.CallToolAsync("fs_glob", new Dictionary<string, object?>
        {
            ["pattern"] = "**/*.txt",
            ["respectGitIgnore"] = false
        });
        using var globResponse = JsonDocument.Parse(Assert.Single(glob.Content.OfType<TextContentBlock>()).Text);
        var readMany = await client.CallToolAsync("fs_read_many", new Dictionary<string, object?>
        {
            ["requests"] = new object[]
            {
                new Dictionary<string, object?> { ["path"] = "visible.txt" }
            }
        });
        using var readManyResponse = JsonDocument.Parse(Assert.Single(readMany.Content.OfType<TextContentBlock>()).Text);
        var tree = await client.CallToolAsync("fs_tree", new Dictionary<string, object?> { ["maxDepth"] = 1 });
        using var treeResponse = JsonDocument.Parse(Assert.Single(tree.Content.OfType<TextContentBlock>()).Text);

        Assert.NotEqual(true, result.IsError);
        Assert.Contains("visible.txt", Assert.Single(result.Content.OfType<TextContentBlock>()).Text, StringComparison.Ordinal);
        Assert.Equal("fs_list", tool.Name);
        Assert.Equal("fs_search", searchTool.Name);
        Assert.NotEqual(true, search.IsError);
        Assert.Equal("visible.txt", searchResponse.RootElement.GetProperty("matches")[0].GetProperty("path").GetString());
        Assert.NotEqual(true, glob.IsError);
        Assert.Equal("visible.txt", Assert.Single(globResponse.RootElement.GetProperty("paths").EnumerateArray()).GetString());
        Assert.Equal("fs_glob", globTool.Name);
        Assert.NotEqual(true, readMany.IsError);
        Assert.Equal("visible.txt", readManyResponse.RootElement.GetProperty("files")[0].GetProperty("path").GetString());
        Assert.Contains("git_push", processTool.Description, StringComparison.Ordinal);
        Assert.Equal("fs_read_many", readManyTool.Name);
        Assert.NotEqual(true, tree.IsError);
        Assert.Equal("visible.txt", treeResponse.RootElement.GetProperty("entries")[0].GetProperty("path").GetString());
        Assert.Equal("fs_tree", treeTool.Name);
        Assert.Contains("waitMilliseconds", processTool.Description, StringComparison.Ordinal);
        var processResult = await client.CallToolAsync("process_run", new Dictionary<string, object?>
        {
            ["executable"] = "dotnet",
            ["arguments"] = new[] { "--version" },
            ["waitMilliseconds"] = 15000
        });
        using var processResponse = JsonDocument.Parse(Assert.Single(processResult.Content.OfType<TextContentBlock>()).Text);
        Assert.NotEqual(true, processResult.IsError);
        Assert.Equal("completed", processResponse.RootElement.GetProperty("state").GetString());
        Assert.Equal(0, processResponse.RootElement.GetProperty("exitCode").GetInt32());
        Assert.False(string.IsNullOrEmpty(processResponse.RootElement.GetProperty("processId").GetString()));
        var moveResult = await client.CallToolAsync("fs_move", new Dictionary<string, object?> { ["sourcePath"] = "visible.txt", ["destinationPath"] = "renamed.txt" });
        Assert.NotEqual(true, moveResult.IsError);
        Assert.Contains("unified diff", patchTool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/dev/null", patchTool.Description, StringComparison.Ordinal);
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "patch.txt"), "before\nafter\n");
        var patchResult = await client.CallToolAsync("fs_apply_patch", new Dictionary<string, object?>
        {
            ["patch"] = "--- a/patch.txt\n+++ b/patch.txt\n@@ -1 +1 @@\n-before\n+changed\n"
        });
        Assert.NotEqual(true, patchResult.IsError);
        Assert.Equal("changed\nafter\n", File.ReadAllText(System.IO.Path.Combine(directory.RootPath, "patch.txt")));
        var createResult = await client.CallToolAsync("fs_apply_patch", new Dictionary<string, object?>
        {
            ["patch"] = "--- /dev/null\n+++ b/new.txt\n@@ -0,0 +1 @@\n+created over stdio\n"
        });
        Assert.NotEqual(true, createResult.IsError);
        Assert.Equal("created over stdio\n", File.ReadAllText(System.IO.Path.Combine(directory.RootPath, "new.txt"), new UTF8Encoding(false)));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "stdio-delete.txt"), "gone\n", new UTF8Encoding(false));
        var deleteResult = await client.CallToolAsync("fs_apply_patch", new Dictionary<string, object?>
        {
            ["patch"] = "--- a/stdio-delete.txt\n+++ /dev/null\n@@ -1 +0,0 @@\n-gone\n"
        });
        using var deleteResponse = JsonDocument.Parse(Assert.Single(deleteResult.Content.OfType<TextContentBlock>()).Text);
        Assert.NotEqual(true, deleteResult.IsError);
        Assert.True(deleteResponse.RootElement[0].GetProperty("deleted").GetBoolean());
        Assert.False(deleteResponse.RootElement[0].TryGetProperty("sha256", out _));
    }

    [Fact]
    public async Task ProcessRunIsDiscoverableOverHttpReturnsLaunchFailuresAndStopsRunningProcessesOnShutdown()
    {
        using var directory = new TemporaryDirectory();
        var workDirectory = Path.Combine(directory.RootPath, "work folder");
        Directory.CreateDirectory(workDirectory);
        var environmentName = $"PROCESS_RUN_MCP_{Guid.NewGuid():N}";
        var script = OperatingSystem.IsWindows()
            ? $"[Console]::WriteLine($args[0]); [Console]::WriteLine($env:{environmentName}); [Console]::WriteLine((Get-Location).Path)"
            : $"printf '%s\\n' \"$1\" \"${environmentName}\" \"$PWD\"";
        var (executable, arguments) = ProcessTestCommand.Create(directory, script, "argument with spaces");
        var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await using var appLifetime = app;
        await app.StartAsync();
        var address = Assert.Single(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);

        await using (var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }))
        await using (var client = await McpClient.CreateAsync(transport))
        {
            var tool = Assert.Single(await client.ListToolsAsync(), item => item.Name == "process_run");
            Assert.Contains("separate argument", tool.Description, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("running", tool.Description, StringComparison.OrdinalIgnoreCase);

            var result = await client.CallToolAsync("process_run", new Dictionary<string, object?>
            {
                ["executable"] = executable,
                ["arguments"] = arguments,
                ["environment"] = new Dictionary<string, string> { [environmentName] = "from-mcp" },
                ["workingDirectory"] = "work folder",
                ["waitMilliseconds"] = 10000
            });
            using var response = JsonDocument.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
            Assert.NotEqual(true, result.IsError);
            Assert.Equal("completed", response.RootElement.GetProperty("state").GetString());
            Assert.Equal(0, response.RootElement.GetProperty("exitCode").GetInt32());
            var output = response.RootElement.GetProperty("standardOutput").GetString()!;
            Assert.Contains("argument with spaces", output, StringComparison.Ordinal);
            Assert.Contains("from-mcp", output, StringComparison.Ordinal);
            Assert.Contains(Path.GetFullPath(workDirectory), output, StringComparison.Ordinal);

            var launchFailure = await client.CallToolAsync("process_run", new Dictionary<string, object?>
            {
                ["executable"] = OperatingSystem.IsWindows() ? "missing-process-run-mcp.exe" : "missing-process-run-mcp",
                ["arguments"] = Array.Empty<string>(),
                ["waitMilliseconds"] = 1000
            });
            using var launchResponse = JsonDocument.Parse(Assert.Single(launchFailure.Content.OfType<TextContentBlock>()).Text);
            Assert.NotEqual(true, launchFailure.IsError);
            Assert.Equal("failed", launchResponse.RootElement.GetProperty("state").GetString());
            Assert.Equal("launch_failed", launchResponse.RootElement.GetProperty("failureCode").GetString());
            var failedProcessId = launchResponse.RootElement.GetProperty("processId").GetString();
            Assert.False(string.IsNullOrWhiteSpace(failedProcessId));

            var failedStatus = await client.CallToolAsync("process_status", new Dictionary<string, object?> { ["processId"] = failedProcessId });
            using var failedStatusResponse = JsonDocument.Parse(Assert.Single(failedStatus.Content.OfType<TextContentBlock>()).Text);
            Assert.Equal("failed", failedStatusResponse.RootElement.GetProperty("state").GetString());
            Assert.Equal("launch_failed", failedStatusResponse.RootElement.GetProperty("failureCode").GetString());

            var marker = Path.Combine(directory.RootPath, "must-not-be-written.txt");
            var longScript = OperatingSystem.IsWindows()
                ? "$job = Start-Job -ArgumentList " + ProcessTestCommand.QuotePowerShellPath(marker) + " -ScriptBlock { param($path) Start-Sleep -Seconds 2; [System.IO.File]::WriteAllText($path, 'finished') }; Start-Sleep -Seconds 30"
                : $"(sleep 2; printf finished > {ProcessTestCommand.QuoteShellPath(marker)}) & wait";
            var (longExecutable, longArguments) = ProcessTestCommand.Create(directory, longScript);
            var running = await client.CallToolAsync("process_run", new Dictionary<string, object?>
            {
                ["executable"] = longExecutable,
                ["arguments"] = longArguments,
                ["waitMilliseconds"] = 150
            });
            using var runningResponse = JsonDocument.Parse(Assert.Single(running.Content.OfType<TextContentBlock>()).Text);
            Assert.NotEqual(true, running.IsError);
            Assert.Equal("running", runningResponse.RootElement.GetProperty("state").GetString());
            Assert.False(string.IsNullOrEmpty(runningResponse.RootElement.GetProperty("processId").GetString()));
        }

        using var shutdownTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await app.StopAsync(shutdownTimeout.Token);
        await Task.Delay(2500);
        Assert.False(File.Exists(Path.Combine(directory.RootPath, "must-not-be-written.txt")));
    }

    [Fact]
    public async Task ProcessStartReturnsImmediatelyAndPassesLaunchOptionsOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        var workDirectory = Path.Combine(directory.RootPath, "start work");
        Directory.CreateDirectory(workDirectory);
        var marker = Path.Combine(directory.RootPath, "started.txt");
        var environmentName = $"PROCESS_START_MCP_{Guid.NewGuid():N}";
        var script = OperatingSystem.IsWindows()
            ? $"[Console]::Out.WriteLine('start output'); Start-Sleep -Seconds 2; [System.IO.File]::WriteAllLines({ProcessTestCommand.QuotePowerShellPath(marker)}, @($args[0], $env:{environmentName}, (Get-Location).Path))"
            : $"printf 'start output\\n'; sleep 2; printf '%s\\n' \"$1\" \"${environmentName}\" \"$PWD\" > {ProcessTestCommand.QuoteShellPath(marker)}";
        var (executable, arguments) = ProcessTestCommand.Create(directory, script, "separate value");
        await using var app = Program.BuildHttpApplication(
            ServerRoot.Resolve(directory.RootPath),
            port: 0,
            configurationArgs: ["--Processes:MaxConcurrentProcesses=1"]);
        await app.StartAsync();
        var address = Assert.Single(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri($"{address}/mcp"), TransportMode = HttpTransportMode.StreamableHttp });
        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        var tool = Assert.Single(tools, item => item.Name == "process_start");
        foreach (var name in new[] { "process_run", "process_start", "process_status", "process_output", "process_wait", "process_cancel", "process_list" })
        {
            Assert.Contains(tools, item => item.Name == name);
        }
        Assert.Contains("immediately", tool.Description, StringComparison.OrdinalIgnoreCase);
        var result = await client.CallToolAsync("process_start", new Dictionary<string, object?>
        {
            ["executable"] = executable,
            ["arguments"] = arguments,
            ["environment"] = new Dictionary<string, string> { [environmentName] = "from-mcp" },
            ["workingDirectory"] = "start work"
        });
        using var response = JsonDocument.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
        Assert.NotEqual(true, result.IsError);
        Assert.Equal("running", response.RootElement.GetProperty("state").GetString());
        Assert.False(string.IsNullOrWhiteSpace(response.RootElement.GetProperty("processId").GetString()));
        Assert.False(File.Exists(marker));
        using (var markerTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (!File.Exists(marker))
            {
                await Task.Delay(50, markerTimeout.Token);
            }
        }
        var lines = File.ReadAllLines(marker);
        Assert.Equal("separate value", lines[0]);
        Assert.Equal("from-mcp", lines[1]);
        Assert.Equal(Path.GetFullPath(workDirectory), lines[2]);

        var waited = await client.CallToolAsync("process_wait", new Dictionary<string, object?>
        {
            ["processId"] = response.RootElement.GetProperty("processId").GetString(),
            ["waitMilliseconds"] = 1000
        });
        using var waitResponse = JsonDocument.Parse(Assert.Single(waited.Content.OfType<TextContentBlock>()).Text);
        Assert.False(waitResponse.RootElement.GetProperty("timedOut").GetBoolean());
        Assert.Equal("completed", waitResponse.RootElement.GetProperty("state").GetString());

        var status = await client.CallToolAsync("process_status", new Dictionary<string, object?> { ["processId"] = response.RootElement.GetProperty("processId").GetString() });
        using var statusResponse = JsonDocument.Parse(Assert.Single(status.Content.OfType<TextContentBlock>()).Text);
        Assert.Equal("completed", statusResponse.RootElement.GetProperty("state").GetString());

        var output = await client.CallToolAsync("process_output", new Dictionary<string, object?>
        {
            ["processId"] = response.RootElement.GetProperty("processId").GetString(),
            ["stream"] = "stdout",
            ["lastLines"] = 2
        });
        using var outputResponse = JsonDocument.Parse(Assert.Single(output.Content.OfType<TextContentBlock>()).Text);
        Assert.Contains("start output", outputResponse.RootElement.GetProperty("output").GetString(), StringComparison.Ordinal);
        Assert.Equal("stdout", outputResponse.RootElement.GetProperty("stream").GetString());

        var listed = await client.CallToolAsync("process_list", new Dictionary<string, object?> { ["limit"] = 10 });
        using var listResponse = JsonDocument.Parse(Assert.Single(listed.Content.OfType<TextContentBlock>()).Text);
        Assert.Contains(listResponse.RootElement.GetProperty("processes").EnumerateArray(), item => item.GetProperty("processId").GetString() == response.RootElement.GetProperty("processId").GetString());

        var cancelScript = OperatingSystem.IsWindows()
            ? "[Console]::Out.WriteLine('output survives cancellation'); Start-Sleep -Seconds 30"
            : "printf 'output survives cancellation\\n'; sleep 30";
        var (cancelExecutable, cancelArguments) = ProcessTestCommand.Create(directory, cancelScript);
        var cancelling = await client.CallToolAsync("process_start", new Dictionary<string, object?>
        {
            ["executable"] = cancelExecutable,
            ["arguments"] = cancelArguments
        });
        using var cancellingResponse = JsonDocument.Parse(Assert.Single(cancelling.Content.OfType<TextContentBlock>()).Text);
        var cancelId = cancellingResponse.RootElement.GetProperty("processId").GetString()!;
        using (var outputTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (true)
            {
                var probe = await client.CallToolAsync("process_output", new Dictionary<string, object?>
                {
                    ["processId"] = cancelId,
                    ["stream"] = "stdout",
                    ["maxResponseBytes"] = 100
                }, cancellationToken: outputTimeout.Token);
                using var probeResponse = JsonDocument.Parse(Assert.Single(probe.Content.OfType<TextContentBlock>()).Text);
                if (probeResponse.RootElement.GetProperty("output").GetString()!.Contains("output survives cancellation", StringComparison.Ordinal))
                {
                    break;
                }

                await Task.Delay(25, outputTimeout.Token);
            }
        }

        var overLimit = await client.CallToolAsync("process_start", new Dictionary<string, object?>
        {
            ["executable"] = cancelExecutable,
            ["arguments"] = cancelArguments
        });
        using var overLimitResponse = JsonDocument.Parse(Assert.Single(overLimit.Content.OfType<TextContentBlock>()).Text);
        Assert.True(overLimit.IsError);
        Assert.Equal("process_limit_reached", overLimitResponse.RootElement.GetProperty("error").GetProperty("code").GetString());

        var cancelled = await client.CallToolAsync("process_cancel", new Dictionary<string, object?> { ["processId"] = cancelId });
        using var cancelledResponse = JsonDocument.Parse(Assert.Single(cancelled.Content.OfType<TextContentBlock>()).Text);
        Assert.Equal("cancelled", cancelledResponse.RootElement.GetProperty("state").GetString());
        var retained = await client.CallToolAsync("process_output", new Dictionary<string, object?>
        {
            ["processId"] = cancelId,
            ["stream"] = "stdout"
        });
        using var retainedResponse = JsonDocument.Parse(Assert.Single(retained.Content.OfType<TextContentBlock>()).Text);
        Assert.Contains("output survives cancellation", retainedResponse.RootElement.GetProperty("output").GetString(), StringComparison.Ordinal);

        var invalid = await client.CallToolAsync("process_start", new Dictionary<string, object?> { ["executable"] = "", ["arguments"] = Array.Empty<string>() });
        using var invalidResponse = JsonDocument.Parse(Assert.Single(invalid.Content.OfType<TextContentBlock>()).Text);
        Assert.True(invalid.IsError);
        Assert.Equal("invalid_request", invalidResponse.RootElement.GetProperty("error").GetProperty("code").GetString());

        var launchFailure = await client.CallToolAsync("process_start", new Dictionary<string, object?>
        {
            ["executable"] = OperatingSystem.IsWindows() ? "missing-process-start-mcp.exe" : "missing-process-start-mcp",
            ["arguments"] = Array.Empty<string>()
        });
        using var launchFailureResponse = JsonDocument.Parse(Assert.Single(launchFailure.Content.OfType<TextContentBlock>()).Text);
        Assert.NotEqual(true, launchFailure.IsError);
        Assert.Equal("failed", launchFailureResponse.RootElement.GetProperty("state").GetString());
        Assert.Equal("launch_failed", launchFailureResponse.RootElement.GetProperty("failureCode").GetString());
        var failedProcessId = launchFailureResponse.RootElement.GetProperty("processId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(failedProcessId));
        var failedWait = await client.CallToolAsync("process_wait", new Dictionary<string, object?>
        {
            ["processId"] = failedProcessId,
            ["waitMilliseconds"] = 1000
        });
        using var failedWaitResponse = JsonDocument.Parse(Assert.Single(failedWait.Content.OfType<TextContentBlock>()).Text);
        Assert.False(failedWaitResponse.RootElement.GetProperty("timedOut").GetBoolean());
        Assert.Equal("failed", failedWaitResponse.RootElement.GetProperty("state").GetString());
        Assert.Equal("launch_failed", failedWaitResponse.RootElement.GetProperty("failureCode").GetString());

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await app.StopAsync(timeout.Token);
    }

    [Fact]
    public async Task FsGlobIsDiscoverableAndReturnsBoundedRootRelativeMatchesOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "src", "nested"));
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "src", "skip"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, ".gitignore"), "src/ignored.txt\n");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "src", "visible.txt"), "visible");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "src", "nested", "other.txt"), "other");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "src", "skip", "excluded.txt"), "excluded");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "src", "ignored.txt"), "ignored");
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();

        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tool = Assert.Single(await client.ListToolsAsync(), tool => tool.Name == "fs_glob");
        Assert.Contains(".gitignore", tool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("truncated", tool.Description, StringComparison.OrdinalIgnoreCase);

        var result = await client.CallToolAsync("fs_glob", new Dictionary<string, object?>
        {
            ["pattern"] = "**/*.txt",
            ["startDirectory"] = "src",
            ["excludePatterns"] = new[] { "skip/" },
            ["resultLimit"] = 1
        });
        using var response = JsonDocument.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal(new[] { "src/nested/other.txt" }, response.RootElement.GetProperty("paths").EnumerateArray().Select(path => path.GetString()));
        Assert.True(response.RootElement.GetProperty("truncated").GetBoolean());

        var escaping = await client.CallToolAsync("fs_glob", new Dictionary<string, object?>
        {
            ["pattern"] = "**/*.txt",
            ["startDirectory"] = "../outside"
        });
        using var error = JsonDocument.Parse(Assert.Single(escaping.Content.OfType<TextContentBlock>()).Text);
        Assert.True(escaping.IsError);
        Assert.Equal("path_outside_root", error.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task FsSearchIsDiscoverableAndReturnsMatchingLinesOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "note.txt"), "alpha\nFind me\nnearby Find me\nomega\n");
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();
        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri($"{address}/mcp"), TransportMode = HttpTransportMode.StreamableHttp });
        await using var client = await McpClient.CreateAsync(transport);
        var tool = Assert.Single(await client.ListToolsAsync(), item => item.Name == "fs_search");
        Assert.Contains("contextBefore", tool.Description, StringComparison.OrdinalIgnoreCase);
        var result = await client.CallToolAsync("fs_search", new Dictionary<string, object?> { ["query"] = "Find me", ["caseSensitive"] = true, ["resultLimit"] = 1, ["contextBefore"] = 1, ["contextAfter"] = 1 });
        using var response = JsonDocument.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
        Assert.NotEqual(true, result.IsError);
        Assert.Equal("note.txt", response.RootElement.GetProperty("matches")[0].GetProperty("path").GetString());
        Assert.Equal(2, response.RootElement.GetProperty("matches")[0].GetProperty("lineNumber").GetInt32());
        var hit = response.RootElement.GetProperty("matches")[0];
        Assert.Equal("Find me", hit.GetProperty("text").GetString());
        Assert.Equal(1, hit.GetProperty("contextBefore").GetArrayLength());
        Assert.Equal(3, hit.GetProperty("contextAfter")[0].GetProperty("lineNumber").GetInt32());
        Assert.True(response.RootElement.GetProperty("truncated").GetBoolean());
        var noContext = await client.CallToolAsync("fs_search", new Dictionary<string, object?> { ["query"] = "Find me", ["resultLimit"] = 2 });
        using var zeroContextResponse = JsonDocument.Parse(Assert.Single(noContext.Content.OfType<TextContentBlock>()).Text);
        var zeroContextHit = zeroContextResponse.RootElement.GetProperty("matches")[0];
        Assert.Equal(0, zeroContextHit.GetProperty("contextBefore").GetArrayLength());
        Assert.Equal(0, zeroContextHit.GetProperty("contextAfter").GetArrayLength());
    }

    [Fact]
    public async Task FsTreeIsDiscoverableAndReturnsBoundedRootRelativeEntriesOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "src", "nested"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "src", "a.txt"), "a");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "src", "nested", "child.cs"), "child");
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();

        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tool = Assert.Single(await client.ListToolsAsync(), tool => tool.Name == "fs_tree");
        Assert.Contains("truncated", tool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fileFilter", tool.Description, StringComparison.OrdinalIgnoreCase);

        var result = await client.CallToolAsync("fs_tree", new Dictionary<string, object?>
        {
            ["startDirectory"] = "src",
            ["maxDepth"] = 2,
            ["resultLimit"] = 1
        });
        using var response = JsonDocument.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal("src/a.txt", response.RootElement.GetProperty("entries")[0].GetProperty("path").GetString());
        Assert.Equal(1, response.RootElement.GetProperty("entries")[0].GetProperty("depth").GetInt32());
        Assert.True(response.RootElement.GetProperty("truncated").GetBoolean());

        var filtered = await client.CallToolAsync("fs_tree", new Dictionary<string, object?>
        {
            ["startDirectory"] = "src",
            ["fileFilter"] = "*.txt"
        });
        using var filteredResponse = JsonDocument.Parse(Assert.Single(filtered.Content.OfType<TextContentBlock>()).Text);
        Assert.Equal("src/a.txt", filteredResponse.RootElement.GetProperty("entries")[0].GetProperty("path").GetString());

        var escaping = await client.CallToolAsync("fs_tree", new Dictionary<string, object?>
        {
            ["startDirectory"] = "../outside"
        });
        using var error = JsonDocument.Parse(Assert.Single(escaping.Content.OfType<TextContentBlock>()).Text);
        Assert.True(escaping.IsError);
        Assert.Equal("path_outside_root", error.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task FsTreeExcludesHiddenEntriesByDefaultAndIncludesThemWhenRequestedOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, ".private"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, ".private", "secret.txt"), "secret");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, ".hidden.txt"), "hidden");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "visible.txt"), "visible");
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();

        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{address}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tool = Assert.Single(await client.ListToolsAsync(), tool => tool.Name == "fs_tree");
        Assert.Contains("includeHidden", tool.Description, StringComparison.Ordinal);
        var defaultResult = await client.CallToolAsync("fs_tree", new Dictionary<string, object?> { ["maxDepth"] = 2 });
        var inclusiveResult = await client.CallToolAsync("fs_tree", new Dictionary<string, object?>
        {
            ["maxDepth"] = 2,
            ["includeHidden"] = true
        });
        using var defaultResponse = JsonDocument.Parse(Assert.Single(defaultResult.Content.OfType<TextContentBlock>()).Text);
        using var inclusiveResponse = JsonDocument.Parse(Assert.Single(inclusiveResult.Content.OfType<TextContentBlock>()).Text);

        Assert.NotEqual(true, defaultResult.IsError);
        Assert.Equal(new[] { "visible.txt" }, defaultResponse.RootElement.GetProperty("entries").EnumerateArray()
            .Select(entry => entry.GetProperty("path").GetString()));
        Assert.NotEqual(true, inclusiveResult.IsError);
        Assert.Equal(new[] { ".hidden.txt", ".private", ".private/secret.txt", "visible.txt" },
            inclusiveResponse.RootElement.GetProperty("entries").EnumerateArray()
                .Select(entry => entry.GetProperty("path").GetString()));
    }

    [Fact]
    public async Task FsTreeAppliesDefaultExclusionsAndAllowsDisablingThemOverStreamableHttp()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(directory.RootPath, "nested", "bin"));
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, ".gitignore"), "ignored.txt\n");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "nested", ".gitignore"), "*.tmp\n!important.tmp\n");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "ignored.txt"), "x");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "nested", "skip.tmp"), "x");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "nested", "important.tmp"), "x");
        File.WriteAllText(System.IO.Path.Combine(directory.RootPath, "nested", "bin", "tool.dll"), "x");
        await using var app = Program.BuildHttpApplication(ServerRoot.Resolve(directory.RootPath), port: 0);
        await app.StartAsync();
        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri($"{address}/mcp"), TransportMode = HttpTransportMode.StreamableHttp });
        await using var client = await McpClient.CreateAsync(transport);

        var tool = Assert.Single(await client.ListToolsAsync(), tool => tool.Name == "fs_tree");
        Assert.Contains("respectDefaultExclusions", tool.Description, StringComparison.Ordinal);
        var defaults = await client.CallToolAsync("fs_tree", new Dictionary<string, object?> { ["maxDepth"] = 4, ["includeHidden"] = true });
        var disabled = await client.CallToolAsync("fs_tree", new Dictionary<string, object?> { ["maxDepth"] = 4, ["respectDefaultExclusions"] = false });
        using var defaultResponse = JsonDocument.Parse(Assert.Single(defaults.Content.OfType<TextContentBlock>()).Text);
        using var disabledResponse = JsonDocument.Parse(Assert.Single(disabled.Content.OfType<TextContentBlock>()).Text);
        var defaultPaths = defaultResponse.RootElement.GetProperty("entries").EnumerateArray().Select(x => x.GetProperty("path").GetString()).ToArray();
        var disabledPaths = disabledResponse.RootElement.GetProperty("entries").EnumerateArray().Select(x => x.GetProperty("path").GetString()).ToArray();
        Assert.Contains("nested/important.tmp", defaultPaths);
        Assert.DoesNotContain("nested/skip.tmp", defaultPaths);
        Assert.DoesNotContain("nested/bin", defaultPaths);
        Assert.Contains("ignored.txt", disabledPaths);
        Assert.Contains("nested/bin/tool.dll", disabledPaths);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(directory.FullName, "src", "LocalFileSystemMcpServer", "LocalFileSystemMcpServer.csproj")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not locate the repository root from the test output directory.");
    }
}
