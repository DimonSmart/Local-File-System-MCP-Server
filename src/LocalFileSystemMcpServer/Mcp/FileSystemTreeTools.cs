using System.ComponentModel;
using System.Text.Json;
using LocalFileSystemMcpServer.FileSystem;
using LocalFileSystemMcpServer.Projects;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalFileSystemMcpServer.Mcp;

[McpServerToolType]
public sealed class FileSystemTreeTools(ProjectOperationResolver projects)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [McpServerTool(Name = "fs_tree")]
[Description("Lists files and directories under the selected server root, starting at an optional root-relative startDirectory. maxDepth counts direct children as depth 1; zero returns no entries. Optional fileFilter applies an fs_glob-style pattern to file paths relative to startDirectory; directories remain visible and traversable. Hidden entries are excluded by default; includeHidden enables them. By default, root and nested .gitignore rules and directories named .git, bin, obj, node_modules, and .vs are excluded; respectDefaultExclusions=false disables these exclusions. Results contain root-relative paths, entry types, and depths. resultLimit bounds the entries array, with truncated indicating additional entries. Symbolic links and Windows junctions are not traversed.")]
    public CallToolResult Tree(
        [Description("Optional directory path relative to the selected server root. Defaults to the root directory.")] string startDirectory = ".",
        [Description("Maximum depth from startDirectory. Direct children are depth 1; zero returns no entries. Defaults to 3.")] int maxDepth = 3,
        [Description("Maximum number of entries to return. Defaults to 1000; truncated is true when additional entries exist.")] int resultLimit = 1000,
        [Description("Optional fs_glob-style glob applied to file paths relative to startDirectory. Directories remain visible and traversable regardless of this filter.")] string? fileFilter = null,
        [Description("Include hidden entries whose names start with a dot or have the platform Hidden attribute. Defaults to false.")] bool includeHidden = false,
        [Description("Apply .gitignore rules and exclude .git, bin, obj, node_modules, and .vs directories. Defaults to true.")] bool respectDefaultExclusions = true,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var operations = projects.Resolve(projectId).Tree;
            var result = operations.Tree(startDirectory, maxDepth, resultLimit, fileFilter, includeHidden, respectDefaultExclusions, cancellationToken);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = JsonSerializer.Serialize(result, JsonOptions) }]
            };
        }
        catch (ProjectSelectionException exception)
        {
            return ProjectToolErrors.Create(exception);
        }
        catch (FileSystemOperationException exception)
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
