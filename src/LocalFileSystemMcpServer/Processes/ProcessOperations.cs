using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using LocalFileSystemMcpServer.FileSystem;
using LocalFileSystemMcpServer.Projects;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace LocalFileSystemMcpServer.Processes;

public sealed record ProcessRunResult(
    string ProcessId,
    string State,
    int? ExitCode = null,
    string? StandardOutput = null,
    string? StandardError = null,
    bool? OutputTruncated = null,
    string? FailureCode = null);

public sealed record ProcessStatusResult(
    string ProcessId,
    string State,
    int? ExitCode,
    string? FailureCode,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt);

public sealed record ProcessWaitResult(
    string ProcessId,
    string State,
    int? ExitCode,
    bool TimedOut,
    string? FailureCode);

public sealed record ProcessOutputResult(
    string ProcessId,
    string State,
    string Stream,
    long StartPosition,
    long NextPosition,
    string Output,
    bool Truncated,
    int MaxResponseBytes);

public sealed record ProcessListEntry(
    string ProcessId,
    string State,
    int? ExitCode,
    string? FailureCode,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt);

public sealed record ProcessListResult(IReadOnlyList<ProcessListEntry> Processes, bool Truncated);

public sealed class ProcessOperations : IHostedService
{
    private const int OutputReadBufferSize = 4096;
    private readonly object _gate = new();
    private readonly Dictionary<string, ManagedProcess> _managedProcesses = new(StringComparer.Ordinal);
    private readonly ConfiguredProject? _defaultProject;
    private readonly ProcessManagementOptions _options;
    private readonly DockerContainerManager? _docker;
    private bool _stopping;

    public ProcessOperations(IOptions<ProcessManagementOptions> options, DockerContainerManager docker)
    {
        _options = options.Value;
        _docker = docker;
        ValidateOptions(_options);
    }

    public ProcessOperations(IOptions<ProcessManagementOptions> options)
    {
        _options = options.Value;
        ValidateOptions(_options);
    }

    public ProcessOperations(ServerRoot root, IOptions<ProcessManagementOptions> options)
        : this(options)
    {
        _defaultProject = ProjectCatalog.ForSingleRoot(root).Projects[0];
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _stopping = false;
        }

        return Task.CompletedTask;
    }

    public async Task<ProcessRunResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan waitDuration,
        IReadOnlyDictionary<string, string>? environment = null,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default,
        ConfiguredProject? project = null)
    {
        ValidateWaitDuration(waitDuration);
        var managedProcess = await LaunchAsync(ResolveProject(project), executable, arguments, environment, workingDirectory);
        if (managedProcess.Completion.IsCompleted)
        {
            await managedProcess.Completion;
            return CreateRunResult(managedProcess);
        }

        var delay = Task.Delay(waitDuration, cancellationToken);
        if (await Task.WhenAny(managedProcess.Completion, delay) == managedProcess.Completion)
        {
            return CreateRunResult(managedProcess);
        }

        await delay;
        if (IsRunning(managedProcess))
        {
            return new ProcessRunResult(managedProcess.Id, "running");
        }

        await managedProcess.Completion;
        return CreateRunResult(managedProcess);
    }

    public async Task<ProcessRunResult> StartProcessAsync(
        string executable,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        string? workingDirectory = null,
        ConfiguredProject? project = null)
    {
        var managedProcess = await LaunchAsync(ResolveProject(project), executable, arguments, environment, workingDirectory);
        lock (_gate)
        {
            return new ProcessRunResult(
                managedProcess.Id,
                ToStateName(managedProcess.State),
                managedProcess.ExitCode,
                FailureCode: managedProcess.FailureCode);
        }
    }

    public ProcessStatusResult GetStatus(string processId, ConfiguredProject? project = null)
    {
        var managedProcess = GetManagedProcess(processId, ResolveProject(project));
        lock (_gate)
        {
            return ToStatus(managedProcess);
        }
    }

    public async Task<ProcessWaitResult> WaitAsync(
        string processId,
        TimeSpan waitDuration,
        CancellationToken cancellationToken = default,
        ConfiguredProject? project = null)
    {
        ValidateWaitDuration(waitDuration);
        var managedProcess = GetManagedProcess(processId, ResolveProject(project));
        if (!managedProcess.Completion.IsCompleted)
        {
            var delay = Task.Delay(waitDuration, cancellationToken);
            if (await Task.WhenAny(managedProcess.Completion, delay) != managedProcess.Completion)
            {
                await delay;
                if (IsRunning(managedProcess))
                {
                    lock (_gate)
                    {
                        return ToWaitResult(managedProcess, timedOut: true);
                    }
                }
            }
        }

        await managedProcess.Completion;
        lock (_gate)
        {
            return ToWaitResult(managedProcess, timedOut: false);
        }
    }

    public ProcessOutputResult GetOutput(
        string processId,
        string stream = "combined",
        long? position = null,
        int? lastLines = null,
        int? maxResponseBytes = null,
        ConfiguredProject? project = null)
    {
        if (string.IsNullOrWhiteSpace(stream))
        {
            throw new ProcessOperationException("invalid_request", "stream must be 'stdout', 'stderr', or 'combined'.");
        }

        var normalizedStream = stream.ToLowerInvariant();
        if (normalizedStream is not ("stdout" or "stderr" or "combined"))
        {
            throw new ProcessOperationException("invalid_request", "stream must be 'stdout', 'stderr', or 'combined'.");
        }

        if (position is < 0)
        {
            throw new ProcessOperationException("invalid_request", "position must be zero or greater.");
        }

        if (lastLines is <= 0)
        {
            throw new ProcessOperationException("invalid_request", "lastLines must be greater than zero.");
        }

        if (position.HasValue && lastLines.HasValue)
        {
            throw new ProcessOperationException("invalid_request", "position and lastLines cannot be used together.");
        }

        if (maxResponseBytes is <= 0)
        {
            throw new ProcessOperationException("invalid_request", "maxResponseBytes must be greater than zero.");
        }

        var managedProcess = GetManagedProcess(processId, ResolveProject(project));
        var responseLimit = Math.Min(maxResponseBytes ?? 16_384, _options.MaxResponseBytes);
        var buffer = managedProcess.Output.GetSnapshot(normalizedStream);
        var requestedPosition = position ?? buffer.StartPosition;
        var truncated = buffer.StartPosition > 0 || requestedPosition < buffer.StartPosition;
        var startPosition = Math.Max(requestedPosition, buffer.StartPosition);
        startPosition = Math.Min(startPosition, buffer.EndPosition);
        var offset = checked((int)(startPosition - buffer.StartPosition));
        var available = buffer.Text[offset..];

        if (lastLines is { } lineCount)
        {
            var (tail, skippedCharacters) = SelectLastLines(available, lineCount);
            available = tail;
            startPosition += skippedCharacters;
        }

        string output;
        if (lastLines.HasValue)
        {
            output = TakeUtf8Suffix(available, responseLimit, out var omittedCharacters);
            startPosition += omittedCharacters;
            truncated |= omittedCharacters > 0;
        }
        else
        {
            output = TakeUtf8Prefix(available, responseLimit);
            truncated |= output.Length < available.Length;
        }

        lock (_gate)
        {
            return new ProcessOutputResult(
                managedProcess.Id,
                ToStateName(managedProcess.State),
                normalizedStream,
                startPosition,
                startPosition + output.Length,
                output,
                truncated,
                responseLimit);
        }
    }

    public async Task<ProcessStatusResult> CancelAsync(string processId, ConfiguredProject? project = null)
    {
        var managedProcess = GetManagedProcess(processId, ResolveProject(project));
        var terminated = await TryTerminateAsync(managedProcess, TerminationReason.Cancelled).ConfigureAwait(false);
        if (!terminated && IsRunning(managedProcess))
        {
            var process = managedProcess.Process;
            if (process is null || !HasExited(process))
            {
                throw new ProcessOperationException("termination_failed", "The process could not be terminated. It may still be running.");
            }
        }

        await managedProcess.Completion;
        lock (_gate)
        {
            return ToStatus(managedProcess);
        }
    }

    public ProcessListResult List(int? limit = null, ConfiguredProject? project = null)
    {
        if (limit is <= 0)
        {
            throw new ProcessOperationException("invalid_request", "limit must be greater than zero.");
        }

        var selectedProject = ResolveProject(project);
        var resultLimit = Math.Min(limit ?? _options.MaxListResults, _options.MaxListResults);
        lock (_gate)
        {
            var all = _managedProcesses.Values
                .Where(process => string.Equals(process.ProjectKey, selectedProject.Key, StringComparison.Ordinal))
                .OrderByDescending(process => process.StartedAt)
                .Select(ToListEntry)
                .ToArray();
            return new ProcessListResult(all.Take(resultLimit).ToArray(), all.Length > resultLimit);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        ManagedProcess[] managedProcesses;
        lock (_gate)
        {
            _stopping = true;
            managedProcesses = _managedProcesses.Values
                .Where(process => process.State == ManagedProcessState.Running)
                .ToArray();
        }

        List<Exception>? killErrors = null;
        foreach (var managedProcess in managedProcesses)
        {
            if (!await TryTerminateAsync(managedProcess, TerminationReason.Shutdown).ConfigureAwait(false))
            {
                (killErrors ??= []).Add(new Win32Exception("A managed Docker process could not be stopped through the Docker Engine."));
                var process = managedProcess.Process;
                if (process is not null && !HasExited(process))
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or Win32Exception or NotSupportedException)
                    {
                    }
                }
            }
        }

        try
        {
            await Task.WhenAll(managedProcesses.Select(process => process.Completion)).WaitAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new ProcessOperationException("shutdown_cleanup_failed", "A managed process did not finish cleanly during server shutdown.");
        }

        if (killErrors is { Count: > 0 })
        {
            throw new ProcessOperationException("shutdown_cleanup_failed", "One or more managed processes could not be terminated during server shutdown.");
        }

        if (_docker is { Enabled: true })
        {
            await _docker.ClearSessionSettingsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<ContainerStatusResult> GetContainerStatusAsync(ConfiguredProject project, CancellationToken cancellationToken = default)
    {
        if (_docker is not { Enabled: true })
        {
            throw new ProcessOperationException("docker_mode_disabled", "container_status is available only when Docker process execution is enabled in server configuration.");
        }

        return await _docker.GetStatusAsync(project, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ContainerRestartResult> RestartContainerAsync(ConfiguredProject project, CancellationToken cancellationToken = default)
    {
        if (_docker is not { Enabled: true })
        {
            throw new ProcessOperationException("docker_mode_disabled", "container_restart is available only when Docker process execution is enabled in server configuration.");
        }

        using var projectLease = await _docker.EnterProjectAsync(project.Key, cancellationToken).ConfigureAwait(false);
        ManagedProcess[] interrupted;
        lock (_gate)
        {
            interrupted = _managedProcesses.Values
                .Where(process => process.ProjectKey == project.Key && process.State == ManagedProcessState.Running)
                .ToArray();
        }

        foreach (var managedProcess in interrupted)
        {
            await TryTerminateAsync(managedProcess, TerminationReason.ContainerRestart).ConfigureAwait(false);
            if (managedProcess.Process is { } process && HasExited(process))
            {
                await managedProcess.Completion.ConfigureAwait(false);
            }
        }

        var restarted = await _docker.RestartLockedAsync(project, cancellationToken).ConfigureAwait(false);
        foreach (var managedProcess in interrupted)
        {
            lock (_gate)
            {
                if (managedProcess.State == ManagedProcessState.Running)
                {
                    managedProcess.TerminationReason = TerminationReason.ContainerRestart;
                }
            }

            if (managedProcess.Process is { } process && !HasExited(process))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or Win32Exception or NotSupportedException)
                {
                }
            }
        }

        await Task.WhenAll(interrupted.Select(process => process.Completion)).ConfigureAwait(false);
        return restarted;
    }

    private async Task<ManagedProcess> LaunchAsync(
        ConfiguredProject project,
        string executable,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment,
        string? workingDirectory)
    {
        ValidateRequest(executable, arguments, environment, workingDirectory);
        var resolvedWorkingDirectory = ResolveWorkingDirectory(project.Root, workingDirectory);
        var processId = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            if (_stopping)
            {
                throw new ProcessOperationException("server_stopping", "The server is stopping and cannot start another process.");
            }

            var activeCount = _managedProcesses.Values.Count(process => process.State == ManagedProcessState.Running);
            if (activeCount >= _options.MaxConcurrentProcesses)
            {
                throw new ProcessOperationException("process_limit_reached", $"The server already manages the maximum of {_options.MaxConcurrentProcesses} concurrent processes.");
            }
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = resolvedWorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        var dockerMode = _docker is { Enabled: true };
        IDisposable? projectLease = null;
        try
        {
            if (dockerMode)
            {
                projectLease = await _docker!.EnterProjectAsync(project.Key).ConfigureAwait(false);
                startInfo = await _docker.CreateProcessStartInfoAsync(
                    project,
                    processId,
                    executable,
                    arguments,
                    environment,
                    GetContainerWorkingDirectory(project.Root, resolvedWorkingDirectory)).ConfigureAwait(false);
            }
            else
            {
                foreach (var argument in arguments)
                {
                    startInfo.ArgumentList.Add(argument);
                }

                if (environment is not null)
                {
                    foreach (var (name, value) in environment)
                    {
                        startInfo.Environment[name] = value;
                    }
                }
            }

            lock (_gate)
            {
                if (_stopping)
                {
                    throw new ProcessOperationException("server_stopping", "The server is stopping and cannot start another process.");
                }

                var activeCount = _managedProcesses.Values.Count(process => process.State == ManagedProcessState.Running);
                if (activeCount >= _options.MaxConcurrentProcesses)
                {
                    throw new ProcessOperationException("process_limit_reached", $"The server already manages the maximum of {_options.MaxConcurrentProcesses} concurrent processes.");
                }

                var process = new Process { StartInfo = startInfo };
                try
                {
                    if (!process.Start())
                    {
                        process.Dispose();
                        if (dockerMode)
                        {
                            throw new ProcessOperationException("docker_unavailable", $"Docker CLI '{_docker!.CliPath}' did not start the project command.");
                        }

                        return RegisterFailedLaunch(project);
                    }
                }
                catch (ProcessOperationException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
                {
                    process.Dispose();
                    if (dockerMode)
                    {
                        throw new ProcessOperationException("docker_unavailable", $"Could not start Docker CLI '{_docker!.CliPath}': {exception.Message}");
                    }

                    return RegisterFailedLaunch(project);
                }

                var managedProcess = new ManagedProcess(
                    processId,
                    project,
                    process,
                    dockerMode,
                    DateTimeOffset.UtcNow,
                    new OutputCapture(_options.MaxRetainedOutputBytes));
                _managedProcesses.Add(managedProcess.Id, managedProcess);
                managedProcess.StandardOutputDrain = DrainAsync(process.StandardOutput, "stdout", managedProcess);
                managedProcess.StandardErrorDrain = DrainAsync(process.StandardError, "stderr", managedProcess);
                managedProcess.DurationMonitor = MonitorDurationAsync(managedProcess);
                managedProcess.Completion = CompleteAsync(managedProcess);
                return managedProcess;
            }
        }
        finally
        {
            projectLease?.Dispose();
        }
    }

    private ManagedProcess RegisterFailedLaunch(ConfiguredProject project)
    {
        var now = DateTimeOffset.UtcNow;
        var managedProcess = new ManagedProcess(
            Guid.NewGuid().ToString("N"),
            project,
            null,
            isDocker: false,
            now,
            new OutputCapture(_options.MaxRetainedOutputBytes))
        {
            State = ManagedProcessState.Failed,
            FailureCode = "launch_failed",
            CompletedAt = now
        };
        managedProcess.DurationCancellation.Dispose();
        _managedProcesses.Add(managedProcess.Id, managedProcess);
        TrimCompletedMetadata();
        return managedProcess;
    }

    private async Task DrainAsync(StreamReader reader, string stream, ManagedProcess managedProcess)
    {
        var buffer = new char[OutputReadBufferSize];
        try
        {
            while (true)
            {
                var count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (count == 0)
                {
                    return;
                }

                managedProcess.Output.Append(stream, new string(buffer, 0, count));
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            managedProcess.OutputCaptureFailed = true;
        }
    }

    private async Task CompleteAsync(ManagedProcess managedProcess)
    {
        try
        {
            var process = managedProcess.Process ?? throw new InvalidOperationException("A running process has no process handle.");
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(managedProcess.StandardOutputDrain, managedProcess.StandardErrorDrain).ConfigureAwait(false);
            var exitCode = process.ExitCode;
            lock (_gate)
            {
                managedProcess.ExitCode = exitCode;
                managedProcess.CompletedAt = DateTimeOffset.UtcNow;
                if (managedProcess.OutputCaptureFailed)
                {
                    managedProcess.State = ManagedProcessState.Failed;
                    managedProcess.FailureCode = "output_capture_failed";
                }
                else if (managedProcess.TerminationReason == TerminationReason.Cancelled || managedProcess.TerminationReason == TerminationReason.Shutdown)
                {
                    managedProcess.State = ManagedProcessState.Cancelled;
                }
                else if (managedProcess.TerminationReason == TerminationReason.DurationLimit)
                {
                    managedProcess.State = ManagedProcessState.Failed;
                    managedProcess.FailureCode = "duration_limit";
                }
                else
                {
                    managedProcess.State = exitCode == 0 ? ManagedProcessState.Completed : ManagedProcessState.Failed;
                    managedProcess.FailureCode = exitCode == 0 ? null : "nonzero_exit";
                }

                TrimCompletedMetadata();
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException)
        {
            lock (_gate)
            {
                if (managedProcess.TerminationReason is TerminationReason.Cancelled or TerminationReason.Shutdown or TerminationReason.ContainerRestart)
                {
                    managedProcess.State = ManagedProcessState.Cancelled;
                    managedProcess.FailureCode = null;
                }
                else
                {
                    managedProcess.State = ManagedProcessState.Failed;
                    managedProcess.FailureCode = "process_wait_failed";
                }

                managedProcess.CompletedAt = DateTimeOffset.UtcNow;
                TrimCompletedMetadata();
            }
        }
        finally
        {
            managedProcess.DurationCancellation.Cancel();
            await managedProcess.DurationMonitor.ConfigureAwait(false);
            managedProcess.DurationCancellation.Dispose();
            managedProcess.Process?.Dispose();
        }
    }

    private async Task MonitorDurationAsync(ManagedProcess managedProcess)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(_options.MaxDurationSeconds), managedProcess.DurationCancellation.Token).ConfigureAwait(false);
            await TryTerminateAsync(managedProcess, TerminationReason.DurationLimit).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (managedProcess.DurationCancellation.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> TryTerminateAsync(ManagedProcess managedProcess, TerminationReason reason)
    {
        Process? process;
        lock (_gate)
        {
            if (managedProcess.State != ManagedProcessState.Running)
            {
                return true;
            }

            process = managedProcess.Process;
            if (process is null)
            {
                return false;
            }

            if (HasExited(process))
            {
                return true;
            }
        }

        if (managedProcess.IsDocker)
        {
            if (_docker is null || !await _docker.TerminateProcessAsync(managedProcess.Project, managedProcess.Id).ConfigureAwait(false))
            {
                if (reason is TerminationReason.DurationLimit or TerminationReason.Shutdown)
                {
                    lock (_gate)
                    {
                        managedProcess.TerminationReason ??= reason;
                    }

                    try
                    {
                        if (!HasExited(process))
                        {
                            process.Kill(entireProcessTree: true);
                        }
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or Win32Exception or NotSupportedException)
                    {
                    }
                }

                return false;
            }
        }

        lock (_gate)
        {
            if (managedProcess.State != ManagedProcessState.Running)
            {
                return true;
            }

            managedProcess.TerminationReason ??= reason;
        }

        try
        {
            if (!HasExited(process))
            {
                if (managedProcess.IsDocker)
                {
                    var exited = process.WaitForExitAsync();
                    if (await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false) != exited && !HasExited(process))
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                else
                {
                    process.Kill(entireProcessTree: true);
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or Win32Exception or NotSupportedException)
        {
            return HasExited(process);
        }
    }

    private ProcessRunResult CreateRunResult(ManagedProcess managedProcess)
    {
        var stdoutLimit = _options.MaxResponseBytes / 2;
        var stderrLimit = _options.MaxResponseBytes - stdoutLimit;
        var stdout = managedProcess.Output.GetSnapshot("stdout");
        var stderr = managedProcess.Output.GetSnapshot("stderr");
        var stdoutText = TakeUtf8Suffix(stdout.Text, stdoutLimit, out var stdoutOmitted);
        var stderrText = TakeUtf8Suffix(stderr.Text, stderrLimit, out var stderrOmitted);
        lock (_gate)
        {
            return new ProcessRunResult(
                managedProcess.Id,
                ToStateName(managedProcess.State),
                managedProcess.ExitCode,
                stdoutText,
                stderrText,
                stdoutOmitted > 0 || stderrOmitted > 0 || stdout.StartPosition > 0 || stderr.StartPosition > 0,
                managedProcess.FailureCode);
        }
    }

    private ManagedProcess GetManagedProcess(string processId, ConfiguredProject project)
    {
        if (string.IsNullOrWhiteSpace(processId))
        {
            throw new ProcessOperationException("invalid_request", "processId must be a non-empty identifier returned by a process tool.");
        }

        lock (_gate)
        {
            if (_managedProcesses.TryGetValue(processId, out var managedProcess))
            {
                if (!string.Equals(managedProcess.ProjectKey, project.Key, StringComparison.Ordinal))
                {
                    throw new ProcessOperationException(
                        "process_not_found",
                        $"Process '{processId}' is not available in project '{project.Alias ?? "single-root"}'. Select the project that started it with projectId.");
                }

                return managedProcess;
            }
        }

        throw new ProcessOperationException("process_not_found", $"Process '{processId}' is not currently retained. It may have expired from completed-process metadata.");
    }

    private void ValidateRequest(
        string executable,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment,
        string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(executable) || executable.Contains('\0'))
        {
            throw new ProcessOperationException("invalid_request", "executable must identify a non-empty program name or path.");
        }

        if (arguments is null || arguments.Any(argument => argument is null || argument.Contains('\0')))
        {
            throw new ProcessOperationException("invalid_request", "arguments must be an array of strings without null characters.");
        }

        if (workingDirectory is not null && (string.IsNullOrWhiteSpace(workingDirectory) || Path.IsPathRooted(workingDirectory) || workingDirectory.Contains('\0')))
        {
            throw new ProcessOperationException("invalid_request", "workingDirectory must be a non-empty path relative to the selected server root.");
        }

        if (environment is null)
        {
            return;
        }

        foreach (var (name, value) in environment)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Contains('=') || name.Contains('\0') || value is null || value.Contains('\0'))
            {
                throw new ProcessOperationException("invalid_request", "environment must contain valid variable names and non-null values without null characters.");
            }
        }
    }

    private void ValidateWaitDuration(TimeSpan waitDuration)
    {
        if (waitDuration <= TimeSpan.Zero)
        {
            throw new ProcessOperationException("invalid_request", "waitMilliseconds must be greater than zero.");
        }
    }

    private static string ResolveWorkingDirectory(ServerRoot root, string? workingDirectory)
    {
        string path;
        try
        {
            path = workingDirectory is null
                ? root.Path
                : Path.GetFullPath(workingDirectory, root.Path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ProcessOperationException("invalid_request", $"workingDirectory is not a valid path relative to the selected server root: {exception.Message}");
        }

        if (!Directory.Exists(path))
        {
            throw new ProcessOperationException("working_directory_not_found", $"workingDirectory '{workingDirectory ?? "."}' does not identify an existing directory relative to the selected server root.");
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static string GetContainerWorkingDirectory(ServerRoot root, string resolvedWorkingDirectory)
    {
        var relative = Path.GetRelativePath(root.Path, resolvedWorkingDirectory);
        if (relative == ".")
        {
            return "/workspace";
        }

        return "/workspace/" + relative.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
    }

    private ConfiguredProject ResolveProject(ConfiguredProject? project) =>
        project ?? _defaultProject ?? throw new ProcessOperationException(
            "invalid_request",
            "A selected project is required to run process operations.");

    private void TrimCompletedMetadata()
    {
        var completed = _managedProcesses.Values
            .Where(process => process.State != ManagedProcessState.Running)
            .OrderBy(process => process.CompletedAt)
            .ToArray();
        var excess = completed.Length - _options.CompletedMetadataCount;
        for (var index = 0; index < excess; index++)
        {
            _managedProcesses.Remove(completed[index].Id);
        }
    }

    private static ProcessStatusResult ToStatus(ManagedProcess process) =>
        new(process.Id, ToStateName(process.State), process.ExitCode, process.FailureCode, process.StartedAt, process.CompletedAt);

    private static ProcessWaitResult ToWaitResult(ManagedProcess process, bool timedOut) =>
        new(process.Id, ToStateName(process.State), process.ExitCode, timedOut, process.FailureCode);

    private static ProcessListEntry ToListEntry(ManagedProcess process) =>
        new(process.Id, ToStateName(process.State), process.ExitCode, process.FailureCode, process.StartedAt, process.CompletedAt);

    private bool IsRunning(ManagedProcess process)
    {
        lock (_gate)
        {
            return process.State == ManagedProcessState.Running;
        }
    }

    private static string ToStateName(ManagedProcessState state) => state switch
    {
        ManagedProcessState.Running => "running",
        ManagedProcessState.Completed => "completed",
        ManagedProcessState.Failed => "failed",
        ManagedProcessState.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };

    private static void ValidateOptions(ProcessManagementOptions options)
    {
        if (options.MaxConcurrentProcesses <= 0 || options.MaxDurationSeconds <= 0 || options.MaxRetainedOutputBytes <= 0 ||
            options.CompletedMetadataCount <= 0 || options.MaxResponseBytes < 2 || options.MaxListResults <= 0)
        {
            throw new InvalidOperationException(
                $"Configuration section '{ProcessManagementOptions.SectionName}' must set positive process limits and MaxResponseBytes to at least 2.");
        }
    }

    private static (string Text, long StartPosition, long EndPosition) CreateSnapshot(string text, long startPosition) =>
        (text, startPosition, startPosition + text.Length);

    private static (string Text, int SkippedCharacters) SelectLastLines(string text, int count)
    {
        if (text.Length == 0)
        {
            return (text, 0);
        }

        var scanLength = text.EndsWith('\n') ? text.Length - 1 : text.Length;
        var lineCount = 0;
        var start = scanLength;
        for (var index = scanLength - 1; index >= 0; index--)
        {
            if (text[index] != '\n')
            {
                continue;
            }

            lineCount++;
            if (lineCount == count)
            {
                start = index + 1;
                break;
            }
        }

        if (lineCount < count)
        {
            start = 0;
        }

        return (text[start..], start);
    }

    private static string TakeUtf8Prefix(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var low = 0;
        var high = text.Length;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            if (Encoding.UTF8.GetByteCount(text.AsSpan(0, middle)) <= maxBytes)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        if (low > 0 && low < text.Length && char.IsHighSurrogate(text[low - 1]) && char.IsLowSurrogate(text[low]))
        {
            low--;
        }

        return text[..low];
    }

    private static string TakeUtf8Suffix(string text, int maxBytes, out int omittedCharacters)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            omittedCharacters = 0;
            return text;
        }

        var low = 0;
        var high = text.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (Encoding.UTF8.GetByteCount(text.AsSpan(middle)) <= maxBytes)
            {
                high = middle;
            }
            else
            {
                low = middle + 1;
            }
        }

        var start = low;
        if (start > 0 && start < text.Length && char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1]))
        {
            start++;
        }

        omittedCharacters = start;
        return text[start..];
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            return true;
        }
    }

    private enum ManagedProcessState
    {
        Running,
        Completed,
        Failed,
        Cancelled
    }

    private enum TerminationReason
    {
        Cancelled,
        DurationLimit,
        Shutdown,
        ContainerRestart
    }

    private sealed class ManagedProcess(string id, ConfiguredProject project, Process? process, bool isDocker, DateTimeOffset startedAt, OutputCapture output)
    {
        public string Id { get; } = id;
        public ConfiguredProject Project { get; } = project;
        public string ProjectKey { get; } = project.Key;
        public Process? Process { get; } = process;
        public bool IsDocker { get; } = isDocker;
        public DateTimeOffset StartedAt { get; } = startedAt;
        public DateTimeOffset? CompletedAt { get; set; }
        public OutputCapture Output { get; } = output;
        public CancellationTokenSource DurationCancellation { get; } = new();
        public Task StandardOutputDrain { get; set; } = Task.CompletedTask;
        public Task StandardErrorDrain { get; set; } = Task.CompletedTask;
        public Task Completion { get; set; } = Task.CompletedTask;
        public Task DurationMonitor { get; set; } = Task.CompletedTask;
        public ManagedProcessState State { get; set; } = ManagedProcessState.Running;
        public TerminationReason? TerminationReason { get; set; }
        public int? ExitCode { get; set; }
        public string? FailureCode { get; set; }
        public bool OutputCaptureFailed { get; set; }
    }

    private sealed class OutputCapture(int maxRetainedBytes)
    {
        private readonly object _gate = new();
        private readonly LinkedList<OutputChunk> _chunks = new();
        private long _stdoutSeen;
        private long _stderrSeen;
        private long _combinedSeen;
        private long _stdoutRetained;
        private long _stderrRetained;
        private long _combinedRetained;
        private long _retainedBytes;

        public void Append(string stream, string text)
        {
            if (text.Length == 0)
            {
                return;
            }

            lock (_gate)
            {
                if (stream == "stdout")
                {
                    _stdoutSeen += text.Length;
                }
                else
                {
                    _stderrSeen += text.Length;
                }

                _combinedSeen += text.Length;
                var retained = TakeUtf8Suffix(text, maxRetainedBytes, out _);
                var bytes = Encoding.UTF8.GetByteCount(retained);
                if (retained.Length > 0)
                {
                    _chunks.AddLast(new OutputChunk(stream, retained));
                    _retainedBytes += bytes;
                    _combinedRetained += retained.Length;
                    if (stream == "stdout")
                    {
                        _stdoutRetained += retained.Length;
                    }
                    else
                    {
                        _stderrRetained += retained.Length;
                    }
                }

                while (_retainedBytes > maxRetainedBytes && _chunks.First is { } first)
                {
                    var excess = checked((int)(_retainedBytes - maxRetainedBytes));
                    var chunk = first.Value;
                    var dropCount = CharactersToDrop(chunk.Text, excess);
                    var removed = chunk.Text[..dropCount];
                    var removedBytes = Encoding.UTF8.GetByteCount(removed);
                    AddDropped(chunk.Stream, dropCount);
                    _retainedBytes -= removedBytes;
                    if (dropCount == chunk.Text.Length)
                    {
                        _chunks.RemoveFirst();
                    }
                    else
                    {
                        _chunks.First.Value = chunk with { Text = chunk.Text[dropCount..] };
                    }
                }
            }
        }

        public (string Text, long StartPosition, long EndPosition) GetSnapshot(string stream)
        {
            lock (_gate)
            {
                var builder = new StringBuilder();
                foreach (var chunk in _chunks)
                {
                    if (stream == "combined" || chunk.Stream == stream)
                    {
                        builder.Append(chunk.Text);
                    }
                }

                var retainedCharacters = stream switch
                {
                    "stdout" => _stdoutRetained,
                    "stderr" => _stderrRetained,
                    "combined" => _combinedRetained,
                    _ => throw new ArgumentOutOfRangeException(nameof(stream))
                };
                var seenCharacters = stream switch
                {
                    "stdout" => _stdoutSeen,
                    "stderr" => _stderrSeen,
                    "combined" => _combinedSeen,
                    _ => throw new ArgumentOutOfRangeException(nameof(stream))
                };
                return CreateSnapshot(builder.ToString(), seenCharacters - retainedCharacters);
            }
        }

        private void AddDropped(string stream, int characters)
        {
            if (stream == "stdout")
            {
                _stdoutRetained -= characters;
            }
            else
            {
                _stderrRetained -= characters;
            }

            _combinedRetained -= characters;
        }

        private static int CharactersToDrop(string text, int bytesToFree)
        {
            var low = 0;
            var high = text.Length;
            while (low < high)
            {
                var middle = low + (high - low + 1) / 2;
                if (Encoding.UTF8.GetByteCount(text.AsSpan(0, middle)) <= bytesToFree)
                {
                    low = middle;
                }
                else
                {
                    high = middle - 1;
                }
            }

            if (low == 0 && text.Length > 0)
            {
                low = 1;
            }

            if (low < text.Length && char.IsHighSurrogate(text[low - 1]) && char.IsLowSurrogate(text[low]))
            {
                low++;
            }

            return Math.Min(low, text.Length);
        }

        private sealed record OutputChunk(string Stream, string Text);
    }
}
