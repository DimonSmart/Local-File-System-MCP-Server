using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalFileSystemMcpServer.Processes;
using LocalFileSystemMcpServer.Projects;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalFileSystemMcpServer.Mcp;

[McpServerToolType]
public sealed class ProjectTools(ProjectCatalog catalog, IOptions<DockerExecutionOptions> docker)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [McpServerTool(Name = "list_projects")]
    [Description("Lists project aliases, gitPushEnabled for git_push, and shared-root peers. In Docker mode, image shows the configured image for each alias when set, even before container creation. Does not contact Docker or check Git credentials. Single-root --root mode returns an empty list.")]
    public CallToolResult ListProjects()
    {
        var result = new { projects = catalog.ListProjects(docker.Value.Enabled, docker.Value.Image) };
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = JsonSerializer.Serialize(result, JsonOptions) }]
        };
    }
}

internal static class ProjectToolErrors
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static CallToolResult Create(ProjectSelectionException exception)
    {
        var error = new { error = new { code = exception.Code, message = exception.Message } };
        return new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock { Text = JsonSerializer.Serialize(error, JsonOptions) }]
        };
    }
}
