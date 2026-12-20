using System.ComponentModel;
using System.Text.Json;
using LocalFileSystemMcpServer.FileSystem;
using LocalFileSystemMcpServer.Search;
using LocalFileSystemMcpServer.Projects;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalFileSystemMcpServer.Mcp;

[McpServerToolType]
public sealed class SearchTools(ProjectOperationResolver projects)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [McpServerTool(Name = "fs_glob")]
    [Description("Finds files and directories under the selected server root with a glob pattern such as **/*.cs. Patterns are relative to startDirectory, which defaults to the root; results are returned as root-relative paths. Optional excludePatterns filter matches, .gitignore rules are applied by default, and resultLimit bounds the response with an explicit truncated flag. Absolute patterns, traversal outside the root, and a starting directory that escapes through a symbolic link or junction are rejected with actionable coded errors; discovered links are not traversed.")]
    public CallToolResult Glob(
        [Description("Relative glob pattern to match, such as **/*.cs. Use ** to match across directory levels.")] string pattern,
        [Description("Optional directory path relative to the selected server root from which matching begins. Defaults to the root.")] string startDirectory = ".",
        [Description("Optional list of glob patterns to exclude. Patterns are relative to startDirectory; a directory match excludes its descendants.")] string[]? excludePatterns = null,
        [Description("Maximum number of matching paths to return. The default is 1000; truncated is true when more matches were found.")] int resultLimit = 1000,
        [Description("Whether to apply .gitignore files from the server root through each searched directory. Defaults to true.")] bool respectGitIgnore = true,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var operations = projects.Resolve(projectId).GlobSearch;
            var result = operations.Search(pattern, startDirectory, excludePatterns, resultLimit, respectGitIgnore, cancellationToken);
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

    [McpServerTool(Name = "fs_search")]
    [Description("Searches text lines under the selected root. Each matches entry is a true query hit with root-relative path, one-based lineNumber, matching text, and contextBefore/contextAfter arrays of {lineNumber,text} items (empty when not requested). Query is plain text by default; useRegex=true enables per-line regular expressions. Defaults: caseSensitive=false, resultLimit=1000, useRegex=false, contextBefore=0, contextAfter=0. resultLimit and truncated count true hits only; context is listed separately for each hit in file order. Binary files are skipped.")]
    public CallToolResult TextSearch(
        [Description("Non-empty text to find in each line; interpreted as a literal substring by default or as a regular expression when useRegex is true.")] string query,
        [Description("Optional root-relative fs_glob pattern such as **/*.cs.")] string? includePattern = null,
        [Description("Match letter case. Defaults to false.")] bool caseSensitive = false,
        [Description("Maximum matching lines to return; defaults to 1000. truncated is true when additional matches exist.")] int resultLimit = 1000,
        [Description("Treat query as a regular expression. Defaults to false; each file line is tested independently with a 250 ms match timeout.")] bool useRegex = false,
        [Description("Number of preceding lines to include for each match. Defaults to zero; must be non-negative.")] int contextBefore = 0,
        [Description("Number of following lines to include for each match. Defaults to zero; must be non-negative.")] int contextAfter = 0,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var textSearch = projects.Resolve(projectId).TextSearch;
            var result = textSearch.Search(query, includePattern, caseSensitive, resultLimit, useRegex, contextBefore, contextAfter, cancellationToken);
            return new CallToolResult { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(result, JsonOptions) }] };
        }
        catch (ProjectSelectionException exception)
        {
            return ProjectToolErrors.Create(exception);
        }
        catch (FileSystemOperationException exception)
        {
            var error = new { error = new { code = exception.Code, message = exception.Message } };
            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = JsonSerializer.Serialize(error, JsonOptions) }] };
        }
    }
}
