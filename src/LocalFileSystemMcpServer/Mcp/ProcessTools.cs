using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalFileSystemMcpServer.Processes;
using LocalFileSystemMcpServer.Projects;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalFileSystemMcpServer.Mcp;

[McpServerToolType]
public sealed class ProcessTools(ProjectOperationResolver projects)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [McpServerTool(Name = "process_run")]
    [Description("Runs one executable with separate arguments and no interactive terminal, using the operator-selected local or Docker mode. Use process_run for ordinary Git commands such as git diff. To publish the current branch with host credentials, use git_push when list_projects shows gitPushEnabled. In catalog mode, projectId selects the project root for workingDirectory. Local execution uses the server user's permissions; Docker mode runs only in the selected project's configured container and never falls back to the host. Docker forwards only configured host environment names plus values explicitly supplied for this command. stdout and stderr are drained asynchronously. A positive waitMilliseconds value returns processId, final state, exitCode, and bounded output with outputTruncated, or processId and running if the wait elapses first. Non-zero exits and launch failures have state failed. Invalid requests and process limits return coded errors. Managed processes stop when the server stops.")]
    public async Task<CallToolResult> Run(
        [Description("Executable name or path to launch.")] string executable,
        [Description("Arguments passed as separate values without shell parsing. Use an empty array when there are no arguments.")] string[] arguments,
        [Description("Optional environment variables to add or override for this command. In Docker mode, these do not grant access to other host variables.")] Dictionary<string, string>? environment = null,
        [Description("Optional working directory relative to the selected server root. Defaults to the root.")] string? workingDirectory = null,
        [Description("Positive number of milliseconds to wait for completion. Defaults to 30000.")] int waitMilliseconds = 30000,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteAsync(async () =>
        {
            var selected = projects.Resolve(projectId);
            return await selected.Processes.RunAsync(
                executable,
                arguments,
                TimeSpan.FromMilliseconds(waitMilliseconds),
                environment,
                workingDirectory,
                cancellationToken,
                selected.Project);
        });
    }

    [McpServerTool(Name = "process_start")]
    [Description("Starts one executable in the operator-selected local or Docker mode with separate arguments and returns its opaque processId and current state immediately. In catalog mode, projectId selects the project root for workingDirectory. Docker mode uses the selected project's persistent container and never falls back to host execution. Per-command environment values do not grant access to other host variables. stdout and stderr are drained asynchronously, and managed processes stop when the server stops. Invalid requests, unavailable Docker, and process limits return coded errors.")]
    public Task<CallToolResult> Start(
        [Description("Executable name or path to launch.")] string executable,
        [Description("Arguments passed as separate values without shell parsing. Use an empty array when there are no arguments.")] string[] arguments,
        [Description("Optional environment variables to add or override for this command. In Docker mode, these do not grant access to other host variables.")] Dictionary<string, string>? environment = null,
        [Description("Optional working directory relative to the selected server root. Defaults to the root.")] string? workingDirectory = null,
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null)
    {
        return ExecuteAsync(() =>
        {
            var selected = projects.Resolve(projectId);
            return selected.Processes.StartProcessAsync(executable, arguments, environment, workingDirectory, selected.Project);
        });
    }

    [McpServerTool(Name = "process_status")]
    [Description("Returns the current state, exit code, failure code, and timestamps for a retained processId. In catalog mode, projectId must identify the project that started it. States are running, completed, failed, and cancelled. Completed metadata can expire after the configured retention limit. Unknown, cross-project, or expired IDs return a coded process_not_found error.")]
    public Task<CallToolResult> Status(
        [Description("Opaque processId returned by process_run or process_start.")] string processId,
        [Description("Project alias from list_projects. Required in catalog mode and must match the project that started the process.")] string? projectId = null)
    {
        return ExecuteAsync(() =>
        {
            var selected = projects.Resolve(projectId);
            return Task.FromResult(selected.Processes.GetStatus(processId, selected.Project));
        });
    }

    [McpServerTool(Name = "process_output")]
    [Description("Reads retained process output from stdout, stderr, or combined streams. In catalog mode, projectId must identify the project that started it. Use position for incremental reads, or lastLines for a tail; these options cannot be combined. position and nextPosition count UTF-16 text characters. maxResponseBytes bounds the returned UTF-8 output and is capped by server configuration. The result includes startPosition, nextPosition, state, and truncated; truncation is true when earlier output was discarded or clipped. Output remains available after cancellation while process metadata is retained.")]
    public Task<CallToolResult> Output(
        [Description("Opaque processId returned by process_run or process_start.")] string processId,
        [Description("Output stream to read: stdout, stderr, or combined. Defaults to combined.")] string stream = "combined",
        [Description("Optional zero-based UTF-16 character position for incremental retrieval. Defaults to the oldest retained output.")] long? position = null,
        [Description("Optional number of most recent lines. Cannot be combined with position.")] int? lastLines = null,
        [Description("Maximum UTF-8 bytes returned, capped by server configuration. Defaults to 16384.")] int? maxResponseBytes = null,
        [Description("Project alias from list_projects. Required in catalog mode and must match the project that started the process.")] string? projectId = null)
    {
        return ExecuteAsync(() =>
        {
            var selected = projects.Resolve(projectId);
            return Task.FromResult(selected.Processes.GetOutput(processId, stream, position, lastLines, maxResponseBytes, selected.Project));
        });
    }

    [McpServerTool(Name = "process_wait")]
    [Description("Waits up to waitMilliseconds for a retained process to finish. In catalog mode, projectId must identify the project that started it. Returns its current state, exitCode, and timedOut; when timedOut is true the process remains managed and can be checked with process_status or process_output. Invalid wait values and unknown or cross-project IDs return coded errors.")]
    public Task<CallToolResult> Wait(
        [Description("Opaque processId returned by process_run or process_start.")] string processId,
        [Description("Positive number of milliseconds to wait. Defaults to 30000.")] int waitMilliseconds = 30000,
        [Description("Project alias from list_projects. Required in catalog mode and must match the project that started the process.")] string? projectId = null,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(() =>
        {
            var selected = projects.Resolve(projectId);
            return selected.Processes.WaitAsync(processId, TimeSpan.FromMilliseconds(waitMilliseconds), cancellationToken, selected.Project);
        });

    [McpServerTool(Name = "process_cancel")]
    [Description("Terminates a retained running process and its child-process tree where the platform permits, then returns its final state. In catalog mode, projectId must identify the project that started it. Output already collected remains available through process_output. Completed process states are returned unchanged; cross-project IDs and termination failures return coded errors.")]
    public Task<CallToolResult> Cancel(
        [Description("Opaque processId returned by process_run or process_start.")] string processId,
        [Description("Project alias from list_projects. Required in catalog mode and must match the project that started the process.")] string? projectId = null) =>
        ExecuteAsync(() =>
        {
            var selected = projects.Resolve(projectId);
            return selected.Processes.CancelAsync(processId, selected.Project);
        });

    [McpServerTool(Name = "process_list")]
    [Description("Lists retained processes started for the selected project, newest first. In catalog mode, projectId is required. limit bounds the response and is capped by server configuration. The result includes truncated when more process metadata was available than returned.")]
    public Task<CallToolResult> List(
        [Description("Optional maximum number of processes to return. Defaults to the configured server limit.")] int? limit = null,
        [Description("Project alias from list_projects. Required in catalog mode.")] string? projectId = null) =>
        ExecuteAsync(() =>
        {
            var selected = projects.Resolve(projectId);
            return Task.FromResult(selected.Processes.List(limit, selected.Project));
        });

    [McpServerTool(Name = "container_status")]
    [Description("Returns a timestamped Docker container snapshot for the selected project. This operation is available only in Docker mode and never creates a container. For an existing container, image identifies the original Docker image. Local changes persist across restarts. Ask the server operator for a different image if needed. Reports lifecycle, health, resource limits and usage, network and block I/O, addresses, ports and shared-root aliases. Missing metrics are omitted, not reported as zero; stopped containers retain inspection fields and mark live statistics unavailable. Docker unavailability or an incompatible project mount returns a coded error.")]
    public Task<CallToolResult> ContainerStatus(
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null) =>
        ExecuteAsync(() =>
        {
            var selected = projects.Resolve(projectId);
            return selected.Processes.GetContainerStatusAsync(selected.Project);
        });

    [McpServerTool(Name = "container_restart")]
    [Description("Restarts the existing Docker container for the selected project without recreating it, preserving its files. New process starts for that project wait until restart completes; active managed commands are cancelled with their collected output retained. This operation is available only in Docker mode and never creates a missing container or falls back to the host.")]
    public Task<CallToolResult> ContainerRestart(
        [Description("Project alias from list_projects. Required in catalog mode and omitted with --root startup.")] string? projectId = null) =>
        ExecuteAsync(() =>
        {
            var selected = projects.Resolve(projectId);
            return selected.Processes.RestartContainerAsync(selected.Project);
        });

    private static async Task<CallToolResult> ExecuteAsync<T>(Func<Task<T>> action)
    {
        try
        {
            var result = await action();
            return new CallToolResult { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(result, JsonOptions) }] };
        }
        catch (ProcessOperationException exception)
        {
            var error = new { error = new { code = exception.Code, message = exception.Message } };
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = JsonSerializer.Serialize(error, JsonOptions) }]
            };
        }
        catch (ProjectSelectionException exception)
        {
            return ProjectToolErrors.Create(exception);
        }
    }
}
