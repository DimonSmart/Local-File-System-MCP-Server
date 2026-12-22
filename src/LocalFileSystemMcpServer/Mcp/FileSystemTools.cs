using System.ComponentModel;
using System.Text.Json;
using LocalFileSystemMcpServer.FileSystem;
using LocalFileSystemMcpServer.Projects;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalFileSystemMcpServer.Mcp;

[McpServerToolType]
public sealed class FileSystemTools(ProjectOperationResolver projects)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [McpServerTool(Name = "fs_move")]
    [Description("Moves a file or directory under the selected server root. Existing destinations require overwrite: true. The selected root cannot be moved or replaced; paths escaping through traversal, symbolic links, or Windows junctions are rejected with actionable coded errors. When host Git push is enabled for this root or a shared-root alias, moves that replace .git/config or one of its parent directories are rejected.")]
    public CallToolResult Move(
        [Description("Existing file or directory path relative to the selected server root.")] string sourcePath,
        [Description("Destination path relative to the selected server root. Its parent directory must exist.")] string destinationPath,
        [Description("Set true to replace an existing destination of the same type.")] bool overwrite = false,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var operations = projects.Resolve(projectId).FileSystem;
            var result = operations.Move(sourcePath, destinationPath, overwrite, cancellationToken);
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

    [McpServerTool(Name = "fs_delete")]
    [Description("Deletes a file or directory under the selected server root. Non-empty directories require recursive: true; empty directories can be deleted without it. The selected root cannot be deleted. Absolute paths and paths that escape through traversal, symbolic links, or Windows junctions are rejected with actionable coded errors. When host Git push is enabled for this root or a shared-root alias, .git/config and parent directories that contain it cannot be deleted.")]
    public CallToolResult Delete(
        [Description("Existing file or directory path relative to the selected server root. Use a path beneath the root; the root itself cannot be deleted.")] string path,
        [Description("Set true to delete a directory and all of its contents. Required only for non-empty directories.")] bool recursive = false,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var operations = projects.Resolve(projectId).FileSystem;
            var result = operations.Delete(path, recursive, cancellationToken);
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

    [McpServerTool(Name = "fs_stat")]
    [Description("Returns the type, file size in bytes, and last modified time in UTC for an existing file or directory under the selected server root. Provide a root-relative path; absolute paths and paths that resolve outside the root, including through symbolic links or junctions, are rejected. Errors include a machine-readable code and corrective message.")]
    public CallToolResult Stat(
        [Description("Existing file or directory path relative to the selected server root.")] string path,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var operations = projects.Resolve(projectId).FileSystem;
            var stat = operations.Stat(path, cancellationToken);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = JsonSerializer.Serialize(stat, JsonOptions) }]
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

    private sealed record FileBatch<T>(IReadOnlyList<T> Files);

    private static CallToolResult StructuredResult<T>(T result)
    {
        var data = JsonSerializer.SerializeToElement(result, JsonOptions);
        return new CallToolResult
        {
            StructuredContent = data,
            Content = [new TextContentBlock { Text = data.GetRawText() }]
        };
    }

    [McpServerTool(Name = "fs_read", UseStructuredContent = true, OutputSchemaType = typeof(FileSystemReadResult))]
    [Description("Reads an existing UTF-8 text file under the selected server root, returning structured text content, actual startLine and endLine, total line count, SHA-256 hash, size in bytes, and an explicit truncation flag. Optionally select a one-based inclusive line range. Text output is limited to 65,536 UTF-8 bytes; binary files are identified with content omitted. Absolute paths and paths that resolve outside the root are rejected. Errors include a machine-readable code and corrective message.")]
    public async Task<CallToolResult> Read(
        [Description("Existing file path relative to the selected server root.")] string path,
        [Description("Optional one-based first line to return. Omit both line numbers to read the whole file.")] int? startLine = null,
        [Description("Optional one-based last line to return, inclusive.")] int? endLine = null,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var operations = projects.Resolve(projectId).FileSystem;
            var read = await operations.ReadAsync(path, startLine, endLine, cancellationToken);
            return StructuredResult(read);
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

    [McpServerTool(Name = "fs_read_many", UseStructuredContent = true, OutputSchemaType = typeof(FileBatch<FileSystemReadResult>))]
    [Description("Reads multiple files under the selected server root, returning a structured files array with one fs_read result per request in the same order. Each request can select a one-based inclusive line range; results include file size, full-file SHA-256, total line count, UTF-8 text or binary identification, and an explicit truncation flag. If any path or range is invalid, the tool returns an actionable coded error. Absolute paths and paths that resolve outside the root, including through symbolic links or Windows junctions, are rejected.")]
    public async Task<CallToolResult> ReadMany(
        [Description("File requests to read. Each request has a root-relative path and may include one-based inclusive startLine and endLine values.")] FileSystemReadRequest[] requests,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var operations = projects.Resolve(projectId).FileSystem;
            var reads = await operations.ReadManyAsync(requests, cancellationToken);
            return StructuredResult(new FileBatch<FileSystemReadResult>(reads));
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

    [McpServerTool(Name = "fs_list")]
    [Description("Lists the immediate files, directories, and links in a directory under the selected server root. Use '.' for the root. Absolute paths and paths that resolve outside the root are rejected.")]
    public CallToolResult List(
        [Description("Directory path relative to the selected server root. Use '.' to list the root.")] string path = ".",
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var operations = projects.Resolve(projectId).FileSystem;
            var entries = operations.List(path, cancellationToken);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = JsonSerializer.Serialize(entries, JsonOptions) }]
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

    [McpServerTool(Name = "fs_mkdir")]
    [Description("Creates a root-relative directory and any missing parents. Returns the path and whether the target was newly created; an existing directory succeeds with created: false. Absolute paths and escapes through symbolic links or junctions return a coded, actionable error. When host Git push is enabled for this root or a shared-root alias, creation requests that target .git/config or its parent directories are rejected.")]
    public CallToolResult MakeDirectory(
        [Description("Directory path relative to the selected server root. Missing parent directories are created automatically.")] string path,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var operations = projects.Resolve(projectId).FileSystem;
            var result = operations.CreateDirectory(path, cancellationToken);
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

    [McpServerTool(Name = "fs_write_many", UseStructuredContent = true, OutputSchemaType = typeof(FileBatch<FileSystemWriteItemResult>))]
    [Description("Creates or overwrites multiple UTF-8 files independently in one project. Returns a structured files array in request order with each path and either created, sizeBytes and sha256 or a coded error. A failed write does not stop or undo others. The same root and protected Git config restrictions as fs_write apply.")]
    public async Task<CallToolResult> WriteMany(
        [Description("Each item requires a root-relative path and text content. Optional expectedPreviousSha256 requires an existing matching file.")] FileSystemWriteRequest[] requests,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var operations = projects.Resolve(projectId).FileSystem;
            var writes = await operations.WriteManyAsync(requests, cancellationToken);
            return StructuredResult(new FileBatch<FileSystemWriteItemResult>(writes));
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

    [McpServerTool(Name = "fs_write")]
    [Description("Creates or overwrites a UTF-8 text file under the selected server root, creating missing parent directories. Returns the path, whether the file was created, its byte size, and its SHA-256 hash without returning the content. Optionally provide expectedPreviousSha256 to write only when an existing file still has that hash. Absolute paths and paths that escape through traversal, symbolic links, or Windows junctions are rejected with actionable coded errors. When host Git push is enabled for this root or a shared-root alias, .git/config and parent-directory replacement are rejected.")]
    public async Task<CallToolResult> Write(
        [Description("File path relative to the selected server root. Missing parent directories are created automatically.")] string path,
        [Description("Text content to write as UTF-8 without a byte order mark.")] string content,
        [Description("Optional SHA-256 hash of the existing file content. When supplied, the file must exist and match before it is overwritten.")] string? expectedPreviousSha256 = null,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var operations = projects.Resolve(projectId).FileSystem;
            var result = await operations.WriteAsync(path, content, expectedPreviousSha256, cancellationToken);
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

    [McpServerTool(Name = "fs_edit")]
    [Description("Applies ordered literal text replacements to an existing UTF-8 file under the selected root. Each oldText must occur exactly once at its step. Optionally checks expectedSha256 against the original file. Returns a compact diff and new SHA-256; failures include actionable coded errors. No fuzzy matching is used. When host Git push is enabled for this root or a shared-root alias, .git/config and parent-directory edits are rejected.")]
    public async Task<CallToolResult> Edit(
        [Description("Existing file path relative to the selected server root.")] string path,
        [Description("Ordered literal replacements, each with oldText and newText; every oldText must match exactly once.")] FileSystemTextReplacement[] replacements,
        [Description("Optional SHA-256 of the original file content.")] string? expectedSha256 = null,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var operations = projects.Resolve(projectId).FileSystem;
            var result = await operations.EditAsync(path, replacements, expectedSha256, cancellationToken);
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

    [McpServerTool(Name = "fs_apply_patch")]
    [Description("Applies a unified diff with multiple file sections to UTF-8 files under the selected root. Paths come from each section's diff headers. /dev/null on the old side creates a file; on the new side it deletes a file when the hunks remove all content, while an empty file can be deleted without hunks. All paths and hunks are preflighted before any file is changed. Returns an array with one path and applied hunk count per file, plus SHA-256 for writes or deleted: true for deletion. Absolute paths, traversal, symbolic link and junction escapes, renames, copies, and patches affecting protected .git/config are rejected with coded errors.")]
    public async Task<CallToolResult> ApplyPatch(
        [Description("Unified diff containing one or more file sections. Each section's '---' and '+++' headers identify paths relative to the selected root. Creation uses '--- /dev/null'; deletion uses '+++ /dev/null' and hunks covering the whole file, except an empty file can be deleted without hunks. Creation parents must already exist.")] string patch,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var operations = projects.Resolve(projectId).FileSystem;
            var result = await operations.ApplyPatchAsync(patch, cancellationToken);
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
