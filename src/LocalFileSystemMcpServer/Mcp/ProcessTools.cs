using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalFileSystemMcpServer.Processes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalFileSystemMcpServer.Mcp;

[McpServerToolType]
public sealed class ProcessTools(ProcessOperations operations)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [McpServerTool(Name = "process_run")]
    [Description("Runs one local executable with separate arguments and no interactive terminal. The child inherits the server environment and may receive overrides; workingDirectory is relative to the selected root and defaults to it. Execution is not sandboxed. stdout and stderr are drained asynchronously. A positive waitMilliseconds value returns processId, final state, exitCode, and bounded output with outputTruncated, or processId and running if the wait elapses first. Non-zero exits and launch failures have state failed; launch failures include failureCode launch_failed and a retained processId. Invalid requests and process limits return coded errors. Managed processes stop when the server stops.")]
    public async Task<CallToolResult> Run(
        [Description("Executable name or path to launch.")] string executable,
        [Description("Arguments passed as separate values without shell parsing. Use an empty array when there are no arguments.")] string[] arguments,
        [Description("Optional environment variables to add or override. Other server environment values are inherited.")] Dictionary<string, string>? environment = null,
        [Description("Optional working directory relative to the selected server root. Defaults to the root.")] string? workingDirectory = null,
        [Description("Positive number of milliseconds to wait for completion. Defaults to 30000.")] int waitMilliseconds = 30000,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteAsync(async () => await operations.RunAsync(
            executable,
            arguments,
            TimeSpan.FromMilliseconds(waitMilliseconds),
            environment,
            workingDirectory,
            cancellationToken));
    }

    [McpServerTool(Name = "process_start")]
    [Description("Starts one local executable with separate arguments and returns its opaque processId and current state immediately without waiting for completion. Launch failures return failed state, failureCode launch_failed, and a retained processId. The child inherits the server environment and may receive overrides; workingDirectory is relative to the selected root and defaults to it. Execution is not sandboxed. stdout and stderr are drained asynchronously, and managed processes stop when the server stops. Invalid requests and process limits return coded errors.")]
    public Task<CallToolResult> Start(
        [Description("Executable name or path to launch.")] string executable,
        [Description("Arguments passed as separate values without shell parsing. Use an empty array when there are no arguments.")] string[] arguments,
        [Description("Optional environment variables to add or override. Other server environment values are inherited.")] Dictionary<string, string>? environment = null,
        [Description("Optional working directory relative to the selected server root. Defaults to the root.")] string? workingDirectory = null) =>
        ExecuteAsync(() => operations.StartProcessAsync(executable, arguments, environment, workingDirectory));

    [McpServerTool(Name = "process_status")]
    [Description("Returns the current state, exit code, failure code, and timestamps for a retained processId. States are running, completed, failed, and cancelled. Completed metadata can expire after the configured retention limit. Unknown or expired IDs return a coded process_not_found error.")]
    public Task<CallToolResult> Status(
        [Description("Opaque processId returned by process_run or process_start.")] string processId) =>
        ExecuteAsync(() => Task.FromResult(operations.GetStatus(processId)));

    [McpServerTool(Name = "process_output")]
    [Description("Reads retained process output from stdout, stderr, or combined streams. Use position for incremental reads, or lastLines for a tail; these options cannot be combined. position and nextPosition count UTF-16 text characters. maxResponseBytes bounds the returned UTF-8 output and is capped by server configuration. The result includes startPosition, nextPosition, state, and truncated; truncation is true when earlier output was discarded or clipped. Output remains available after cancellation while process metadata is retained.")]
    public Task<CallToolResult> Output(
        [Description("Opaque processId returned by process_run or process_start.")] string processId,
        [Description("Output stream to read: stdout, stderr, or combined. Defaults to combined.")] string stream = "combined",
        [Description("Optional zero-based UTF-16 character position for incremental retrieval. Defaults to the oldest retained output.")] long? position = null,
        [Description("Optional number of most recent lines. Cannot be combined with position.")] int? lastLines = null,
        [Description("Maximum UTF-8 bytes returned, capped by server configuration. Defaults to 16384.")] int? maxResponseBytes = null) =>
        ExecuteAsync(() => Task.FromResult(operations.GetOutput(processId, stream, position, lastLines, maxResponseBytes)));

    [McpServerTool(Name = "process_wait")]
    [Description("Waits up to waitMilliseconds for a retained process to finish. Returns its current state, exitCode, and timedOut; when timedOut is true the process remains managed and can be checked with process_status or process_output. Invalid wait values and unknown IDs return coded errors.")]
    public Task<CallToolResult> Wait(
        [Description("Opaque processId returned by process_run or process_start.")] string processId,
        [Description("Positive number of milliseconds to wait. Defaults to 30000.")] int waitMilliseconds = 30000,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(() => operations.WaitAsync(processId, TimeSpan.FromMilliseconds(waitMilliseconds), cancellationToken));

    [McpServerTool(Name = "process_cancel")]
    [Description("Terminates a retained running process and its child-process tree where the platform permits, then returns its final state. Output already collected remains available through process_output. Completed process states are returned unchanged; termination failures include a coded error.")]
    public Task<CallToolResult> Cancel(
        [Description("Opaque processId returned by process_run or process_start.")] string processId) =>
        ExecuteAsync(() => operations.CancelAsync(processId));

    [McpServerTool(Name = "process_list")]
    [Description("Lists retained running and completed processes, newest first. limit bounds the response and is capped by server configuration. The result includes truncated when more process metadata was available than returned.")]
    public Task<CallToolResult> List(
        [Description("Optional maximum number of processes to return. Defaults to the configured server limit.")] int? limit = null) =>
        ExecuteAsync(() => Task.FromResult(operations.List(limit)));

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
    }
}
