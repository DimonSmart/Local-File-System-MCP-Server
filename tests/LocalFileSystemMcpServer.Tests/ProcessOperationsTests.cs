using LocalFileSystemMcpServer.FileSystem;
using LocalFileSystemMcpServer.Processes;
using Microsoft.Extensions.Options;

namespace LocalFileSystemMcpServer.Tests;

public sealed class ProcessOperationsTests
{
    [Fact]
    public async Task StartsWithArgumentsEnvironmentAndRootRelativeWorkingDirectory()
    {
        using var directory = new TemporaryDirectory();
        var workingDirectory = Path.Combine(directory.RootPath, "working folder");
        Directory.CreateDirectory(workingDirectory);
        var marker = Path.Combine(directory.RootPath, "received.txt");
        var envName = $"PROCESS_START_{Guid.NewGuid():N}";
        var script = OperatingSystem.IsWindows()
            ? $"Start-Sleep -Seconds 1; [System.IO.File]::WriteAllLines({ProcessTestCommand.QuotePowerShellPath(marker)}, @($args[0], $env:{envName}, (Get-Location).Path))"
            : $"sleep 1; printf '%s\\n' \"$1\" \"${envName}\" \"$PWD\" > {ProcessTestCommand.QuoteShellPath(marker)}";
        var (executable, arguments) = ProcessTestCommand.Create(directory, script, "separate value");
        var operations = CreateOperations(directory);

        var result = await operations.StartProcessAsync(executable, arguments, new Dictionary<string, string> { [envName] = "received" }, "working folder");

        Assert.Equal("running", result.State);
        Assert.NotEmpty(result.ProcessId);
        var completion = await operations.WaitAsync(result.ProcessId, TimeSpan.FromSeconds(5));
        Assert.Equal("completed", completion.State);
        var lines = File.ReadAllLines(marker);
        Assert.Equal("separate value", lines[0]);
        Assert.Equal("received", lines[1]);
        Assert.Equal(Path.GetFullPath(workingDirectory), lines[2]);
        await operations.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RunUsesInheritedAndOverriddenEnvironmentAndSeparateArguments()
    {
        using var directory = new TemporaryDirectory();
        var workingDirectory = Path.Combine(directory.RootPath, "working folder");
        Directory.CreateDirectory(workingDirectory);
        var inheritedName = $"PROCESS_RUN_INHERITED_{Guid.NewGuid():N}";
        var overrideName = $"PROCESS_RUN_OVERRIDE_{Guid.NewGuid():N}";
        var previousValue = Environment.GetEnvironmentVariable(inheritedName);
        Environment.SetEnvironmentVariable(inheritedName, "inherited-value");
        try
        {
            var script = OperatingSystem.IsWindows()
                ? $"[Console]::WriteLine($args[0]); [Console]::WriteLine($args[1]); [Console]::WriteLine($env:{inheritedName}); [Console]::WriteLine($env:{overrideName}); [Console]::WriteLine((Get-Location).Path)"
                : $"printf '%s\\n' \"$1\" \"$2\" \"${inheritedName}\" \"${overrideName}\" \"$PWD\"";
            var (executable, arguments) = ProcessTestCommand.Create(directory, script, "first argument", "second");
            var operations = CreateOperations(directory);

            var result = await operations.RunAsync(
                executable,
                arguments,
                TimeSpan.FromSeconds(10),
                new Dictionary<string, string> { [overrideName] = "from-request" },
                "working folder");

            Assert.Equal("completed", result.State);
            Assert.Equal(0, result.ExitCode);
            var lines = NormalizeLines(result.StandardOutput).Split('\n');
            Assert.Equal("first argument", lines[0]);
            Assert.Equal("second", lines[1]);
            Assert.Equal("inherited-value", lines[2]);
            Assert.Equal("from-request", lines[3]);
            Assert.Equal(Path.GetFullPath(workingDirectory), lines[4]);
            Assert.NotEmpty(result.ProcessId);
            await operations.StopAsync(CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(inheritedName, previousValue);
        }
    }

    [Fact]
    public async Task CapturesBothStreamsAndMarksNonzeroExitAsFailed()
    {
        using var directory = new TemporaryDirectory();
        var script = OperatingSystem.IsWindows()
            ? "[Console]::Out.WriteLine('from stdout'); [Console]::Error.WriteLine('from stderr'); exit 7"
            : "printf 'from stdout\\n'; printf 'from stderr\\n' >&2; exit 7";
        var (executable, arguments) = ProcessTestCommand.Create(directory, script);
        var operations = CreateOperations(directory);

        var result = await operations.RunAsync(executable, arguments, TimeSpan.FromSeconds(10));

        Assert.Equal("failed", result.State);
        Assert.Equal(7, result.ExitCode);
        Assert.Equal("nonzero_exit", result.FailureCode);
        Assert.Contains("from stdout", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("from stderr", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("from stderr", operations.GetOutput(result.ProcessId, "stderr").Output, StringComparison.Ordinal);
        Assert.Contains("from stdout", operations.GetOutput(result.ProcessId, "combined").Output, StringComparison.Ordinal);
        var status = operations.GetStatus(result.ProcessId);
        Assert.Equal("failed", status.State);
        Assert.Equal(7, status.ExitCode);
        await operations.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task DrainsLargeStdoutAndStderrWithoutFillingChildPipes()
    {
        using var directory = new TemporaryDirectory();
        var script = OperatingSystem.IsWindows()
            ? "[Console]::Out.Write('o' * 262144); [Console]::Error.Write('e' * 262144)"
            : "dd if=/dev/zero bs=262144 count=1 2>/dev/null | tr '\\000' 'o'; dd if=/dev/zero bs=262144 count=1 2>/dev/null | tr '\\000' 'e' >&2";
        var (executable, arguments) = ProcessTestCommand.Create(directory, script);
        var operations = CreateOperations(directory);

        var result = await operations.RunAsync(executable, arguments, TimeSpan.FromSeconds(15));

        Assert.Equal("completed", result.State);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(32_768, System.Text.Encoding.UTF8.GetByteCount(result.StandardOutput ?? string.Empty));
        Assert.Equal(32_768, System.Text.Encoding.UTF8.GetByteCount(result.StandardError ?? string.Empty));
        Assert.True(result.OutputTruncated);
        await operations.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ReturnsRunningOnRunTimeoutAndShutdownTerminatesManagedProcess()
    {
        using var directory = new TemporaryDirectory();
        var marker = Path.Combine(directory.RootPath, "should-not-exist.txt");
        var script = OperatingSystem.IsWindows()
            ? $"Start-Sleep -Seconds 30; [System.IO.File]::WriteAllText({ProcessTestCommand.QuotePowerShellPath(marker)}, 'finished')"
            : $"sleep 30; printf finished > {ProcessTestCommand.QuoteShellPath(marker)}";
        var (executable, arguments) = ProcessTestCommand.Create(directory, script);
        var operations = CreateOperations(directory);

        var result = await operations.RunAsync(executable, arguments, TimeSpan.FromMilliseconds(150));
        Assert.Equal("running", result.State);
        Assert.Null(result.ExitCode);
        Assert.Null(result.StandardOutput);
        Assert.Null(result.StandardError);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await operations.StopAsync(timeout.Token);
        await Task.Delay(150);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task ReadsIncrementalOutputAndBoundsRetainedAndReturnedBytes()
    {
        using var directory = new TemporaryDirectory();
        var text = string.Concat(Enumerable.Range(0, 40).Select(index => (index % 10).ToString()));
        var script = OperatingSystem.IsWindows()
            ? $"[Console]::Out.Write('{text}')"
            : $"printf '%s' '{text}'";
        var (executable, arguments) = ProcessTestCommand.Create(directory, script);
        var operations = CreateOperations(directory, new ProcessManagementOptions
        {
            MaxRetainedOutputBytes = 20,
            MaxResponseBytes = 10
        });

        var started = await operations.StartProcessAsync(executable, arguments);
        var finished = await operations.WaitAsync(started.ProcessId, TimeSpan.FromSeconds(5));
        Assert.Equal("completed", finished.State);

        var first = operations.GetOutput(started.ProcessId, "stdout", maxResponseBytes: 5);
        Assert.True(first.Truncated);
        Assert.Equal(20, first.StartPosition);
        Assert.Equal(25, first.NextPosition);
        Assert.Equal(5, System.Text.Encoding.UTF8.GetByteCount(first.Output));

        var next = operations.GetOutput(started.ProcessId, "stdout", position: first.NextPosition, maxResponseBytes: 5);
        Assert.Equal(25, next.StartPosition);
        Assert.Equal(30, next.NextPosition);
        Assert.Equal(5, next.Output.Length);

        var stalePosition = operations.GetOutput(started.ProcessId, "stdout", position: 0, maxResponseBytes: 5);
        Assert.True(stalePosition.Truncated);
        Assert.Equal(20, stalePosition.StartPosition);
        var retainedTail = operations.GetOutput(started.ProcessId, "stdout", maxResponseBytes: 100);
        Assert.True(retainedTail.Truncated);
        Assert.Equal(20, retainedTail.StartPosition);

        var synchronous = await operations.RunAsync(executable, arguments, TimeSpan.FromSeconds(5));
        Assert.True(synchronous.OutputTruncated);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(synchronous.StandardOutput ?? string.Empty) <= 5);

        await operations.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task LastLinesSelectsTailAndRejectsConflictingPosition()
    {
        using var directory = new TemporaryDirectory();
        var script = OperatingSystem.IsWindows()
            ? "[Console]::Out.WriteLine('first'); [Console]::Out.WriteLine('second'); [Console]::Out.WriteLine('third')"
            : "printf 'first\\nsecond\\nthird\\n'";
        var (executable, arguments) = ProcessTestCommand.Create(directory, script);
        var operations = CreateOperations(directory);
        var result = await operations.RunAsync(executable, arguments, TimeSpan.FromSeconds(5));

        var tail = operations.GetOutput(result.ProcessId, "stdout", lastLines: 2);
        Assert.Contains("second", tail.Output, StringComparison.Ordinal);
        Assert.Contains("third", tail.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("first", tail.Output, StringComparison.Ordinal);
        var invalid = Assert.Throws<ProcessOperationException>(() => operations.GetOutput(result.ProcessId, position: 1, lastLines: 2));
        Assert.Equal("invalid_request", invalid.Code);
        await operations.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CancelPreservesOutputAndEnforcesConcurrentProcessLimit()
    {
        using var directory = new TemporaryDirectory();
        var script = OperatingSystem.IsWindows()
            ? "[Console]::Out.WriteLine('available before cancel'); Start-Sleep -Seconds 30"
            : "printf 'available before cancel\\n'; sleep 30";
        var (executable, arguments) = ProcessTestCommand.Create(directory, script);
        var operations = CreateOperations(directory, new ProcessManagementOptions { MaxConcurrentProcesses = 1 });

        var started = await operations.StartProcessAsync(executable, arguments);
        var limit = await Assert.ThrowsAsync<ProcessOperationException>(() => operations.StartProcessAsync(executable, arguments));
        Assert.Equal("process_limit_reached", limit.Code);
        await WaitForOutputAsync(operations, started.ProcessId, "available before cancel");
        var wait = await operations.WaitAsync(started.ProcessId, TimeSpan.FromMilliseconds(50));
        Assert.True(wait.TimedOut);
        Assert.Equal("running", wait.State);

        var cancelled = await operations.CancelAsync(started.ProcessId);
        Assert.Equal("cancelled", cancelled.State);
        var output = operations.GetOutput(started.ProcessId, "stdout");
        Assert.Contains("available before cancel", output.Output, StringComparison.Ordinal);
        Assert.Equal("cancelled", operations.GetStatus(started.ProcessId).State);
        Assert.Contains(operations.List().Processes, process => process.ProcessId == started.ProcessId);
        await operations.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task MaximumDurationStopsProcessAndCompletedMetadataIsBounded()
    {
        using var directory = new TemporaryDirectory();
        var script = OperatingSystem.IsWindows() ? "Start-Sleep -Seconds 10" : "sleep 10";
        var (executable, arguments) = ProcessTestCommand.Create(directory, script);
        var operations = CreateOperations(directory, new ProcessManagementOptions
        {
            MaxDurationSeconds = 1,
            CompletedMetadataCount = 1
        });

        var first = await operations.StartProcessAsync(executable, arguments);
        var firstResult = await operations.WaitAsync(first.ProcessId, TimeSpan.FromSeconds(5));
        Assert.Equal("failed", firstResult.State);
        Assert.Equal("duration_limit", firstResult.FailureCode);

        var second = await operations.RunAsync(executable, arguments, TimeSpan.FromSeconds(5));
        Assert.Equal("failed", second.State);
        Assert.Equal("duration_limit", second.FailureCode);
        var missing = Assert.Throws<ProcessOperationException>(() => operations.GetStatus(first.ProcessId));
        Assert.Equal("process_not_found", missing.Code);
        Assert.Single(operations.List().Processes);
        await operations.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ReturnsLaunchFailuresAsFailedResultsWithRetainedProcessMetadata()
    {
        using var directory = new TemporaryDirectory();
        var operations = CreateOperations(directory);
        var executable = OperatingSystem.IsWindows() ? "missing-process-run-executable.exe" : "missing-process-run-executable";

        var run = await operations.RunAsync(executable, [], TimeSpan.FromSeconds(1));
        Assert.Equal("failed", run.State);
        Assert.Equal("launch_failed", run.FailureCode);
        Assert.Null(run.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(run.ProcessId));

        var runStatus = operations.GetStatus(run.ProcessId);
        Assert.Equal("failed", runStatus.State);
        Assert.Equal("launch_failed", runStatus.FailureCode);
        Assert.NotNull(runStatus.CompletedAt);
        var runWait = await operations.WaitAsync(run.ProcessId, TimeSpan.FromSeconds(1));
        Assert.False(runWait.TimedOut);
        Assert.Equal("failed", runWait.State);
        Assert.Equal("launch_failed", runWait.FailureCode);
        Assert.Equal("failed", operations.GetOutput(run.ProcessId).State);

        var start = await operations.StartProcessAsync(executable, []);
        Assert.Equal("failed", start.State);
        Assert.Equal("launch_failed", start.FailureCode);
        Assert.False(string.IsNullOrWhiteSpace(start.ProcessId));
        Assert.Equal("launch_failed", operations.GetStatus(start.ProcessId).FailureCode);
        Assert.Contains(operations.List().Processes, process => process.ProcessId == start.ProcessId && process.FailureCode == "launch_failed");

        await operations.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task MapsInvalidRequestsAndMissingDirectoriesToStableErrors()
    {
        using var directory = new TemporaryDirectory();
        var operations = CreateOperations(directory);

        var invalid = await Assert.ThrowsAsync<ProcessOperationException>(() => operations.RunAsync("dotnet", [], TimeSpan.Zero));
        Assert.Equal("invalid_request", invalid.Code);
        var missingDirectory = await Assert.ThrowsAsync<ProcessOperationException>(() => operations.RunAsync("dotnet", [], TimeSpan.FromSeconds(1), workingDirectory: "missing"));
        Assert.Equal("working_directory_not_found", missingDirectory.Code);
        var unknown = Assert.Throws<ProcessOperationException>(() => operations.GetStatus("unknown"));
        Assert.Equal("process_not_found", unknown.Code);
        await operations.StopAsync(CancellationToken.None);
    }

    private static ProcessOperations CreateOperations(TemporaryDirectory directory, ProcessManagementOptions? options = null) =>
        new(ServerRoot.Resolve(directory.RootPath), Options.Create(options ?? new ProcessManagementOptions()));

    private static async Task WaitForOutputAsync(ProcessOperations operations, string processId, string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!operations.GetOutput(processId, "stdout").Output.Contains(expected, StringComparison.Ordinal))
        {
            await Task.Delay(25, timeout.Token);
        }
    }

    private static string NormalizeLines(string? text) => (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
}
