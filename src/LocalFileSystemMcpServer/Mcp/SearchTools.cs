using System.ComponentModel;
using System.Text.Json;
using LocalFileSystemMcpServer.FileSystem;
using LocalFileSystemMcpServer.Search;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalFileSystemMcpServer.Mcp;

[McpServerToolType]
public sealed class SearchTools(GlobSearchOperations operations, TextSearchOperations textSearch)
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
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = operations.Search(pattern, startDirectory, excludePatterns, resultLimit, respectGitIgnore, cancellationToken);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = JsonSerializer.Serialize(result, JsonOptions) }]
            };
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
    [Description("Searches text lines under the selected root and returns root-relative paths, one-based line numbers, and full matching line text. Query is plain text by default; useRegex=true enables per-line regular expressions. Defaults: caseSensitive=false, resultLimit=1000, useRegex=false. Binary files are skipped; truncated reports additional matches. Coded errors cover invalid query, includePattern, or regex, invalid resultLimit, regex timeout, root escape, and file or directory access failures. Surrounding context is unsupported.")]
    public CallToolResult TextSearch(
        [Description("Non-empty text to find in each line; interpreted as a literal substring by default or as a regular expression when useRegex is true.")] string query,
        [Description("Optional root-relative fs_glob pattern such as **/*.cs.")] string? includePattern = null,
        [Description("Match letter case. Defaults to false.")] bool caseSensitive = false,
        [Description("Maximum matching lines to return; defaults to 1000. truncated is true when additional matches exist.")] int resultLimit = 1000,
        [Description("Treat query as a regular expression. Defaults to false; each file line is tested independently with a 250 ms match timeout.")] bool useRegex = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = textSearch.Search(query, includePattern, caseSensitive, resultLimit, useRegex, cancellationToken);
            return new CallToolResult { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(result, JsonOptions) }] };
        }
        catch (FileSystemOperationException exception)
        {
            var error = new { error = new { code = exception.Code, message = exception.Message } };
            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = JsonSerializer.Serialize(error, JsonOptions) }] };
        }
    }
}
