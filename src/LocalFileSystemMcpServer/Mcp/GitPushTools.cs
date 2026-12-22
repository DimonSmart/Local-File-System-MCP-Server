using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalFileSystemMcpServer.Git;
using LocalFileSystemMcpServer.Projects;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalFileSystemMcpServer.Mcp;

[McpServerToolType]
public sealed class GitPushTools(ProjectCatalog catalog, GitPushOperations gitPush)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [McpServerTool(Name = "git_push")]
    [Description("Pushes the current local branch for the selected project to the same branch at its single direct HTTPS origin. Requires gitPushEnabled in list_projects. Use process_run for ordinary Git commands such as git diff. Reads the selected project's local .git/config on every call and uses the host Git installation with the server user's existing non-interactive credentials; no URL, branch, credential, or Git arguments are accepted. Returns project, destination, branch, and outcome. Unsupported repository layouts, invalid or missing origin, no current branch, unavailable Git, authentication requiring interaction, and push failures return coded errors without raw Git output.")]
    public async Task<CallToolResult> Push(
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup; host Git push is disabled for single-root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var project = catalog.Resolve(projectId);
            var result = await gitPush.PushAsync(project, cancellationToken).ConfigureAwait(false);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = JsonSerializer.Serialize(result, JsonOptions) }]
            };
        }
        catch (ProjectSelectionException exception)
        {
            return ProjectToolErrors.Create(exception);
        }
        catch (GitPushException exception)
        {
            var error = new { error = new { code = exception.Code, message = exception.Message } };
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = JsonSerializer.Serialize(error, JsonOptions) }]
            };
        }
    }
}
