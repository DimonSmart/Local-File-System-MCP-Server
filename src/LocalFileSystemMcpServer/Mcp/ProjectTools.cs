using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalFileSystemMcpServer.Projects;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalFileSystemMcpServer.Mcp;

[McpServerToolType]
public sealed class ProjectTools(ProjectCatalog catalog)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [McpServerTool(Name = "list_projects")]
    [Description("Lists project aliases, the per-project gitPushEnabled setting for git_push, and shared-root peers. This does not check credentials or origin. Catalog mode returns configured projects; single-root --root mode returns an empty list because it has no project aliases.")]
    public CallToolResult ListProjects()
    {
        var result = new { projects = catalog.ListProjects() };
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
