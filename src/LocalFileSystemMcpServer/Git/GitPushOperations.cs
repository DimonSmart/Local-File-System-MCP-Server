using System.ComponentModel;
using System.Diagnostics;
using LocalFileSystemMcpServer.Projects;

namespace LocalFileSystemMcpServer.Git;

public sealed record GitCommandInvocation(
    string WorkingDirectory,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> EnvironmentVariables);

public sealed record GitCommandResult(int ExitCode, string StandardOutput, string StandardError);

public interface IGitCommandRunner
{
    Task<GitCommandResult> RunAsync(GitCommandInvocation invocation, CancellationToken cancellationToken);
}

public sealed class GitCommandRunner : IGitCommandRunner
{
    private static readonly string[] RepositoryEnvironmentVariables =
    [
        "GIT_DIR",
        "GIT_WORK_TREE",
        "GIT_COMMON_DIR",
        "GIT_INDEX_FILE",
        "GIT_OBJECT_DIRECTORY",
        "GIT_ALTERNATE_OBJECT_DIRECTORIES",
        "GIT_PREFIX"
    ];

    public async Task<GitCommandResult> RunAsync(GitCommandInvocation invocation, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = invocation.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in invocation.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var variable in RepositoryEnvironmentVariables)
        {
            startInfo.Environment.Remove(variable);
        }

        foreach (var (name, value) in invocation.EnvironmentVariables)
        {
            startInfo.Environment[name] = value;
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new Win32Exception("The host Git process did not start.");
        }

        process.StandardInput.Close();
        var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var standardError = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(standardOutput, standardError).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or Win32Exception or NotSupportedException)
            {
            }

            throw;
        }

        return new GitCommandResult(process.ExitCode, await standardOutput.ConfigureAwait(false), await standardError.ConfigureAwait(false));
    }
}

public sealed record GitPushResult(string Project, string Destination, string Branch, string Outcome);

public sealed class GitPushException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class GitPushOperations(IGitCommandRunner runner)
{
    private static readonly IReadOnlyDictionary<string, string> NonInteractiveEnvironment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GCM_INTERACTIVE"] = "never",
        ["GIT_ASKPASS"] = string.Empty,
        ["SSH_ASKPASS"] = string.Empty
    };

    public async Task<GitPushResult> PushAsync(ConfiguredProject project, CancellationToken cancellationToken = default)
    {
        if (!project.GitPushEnabled)
        {
            throw new GitPushException(
                "git_push_disabled",
                $"Host Git push is disabled for project '{ProjectName(project)}'. Enable gitPushEnabled for this project in the server catalog.");
        }

        var configPath = GetSupportedConfigPath(project.Root.Path);
        var origin = await ReadOriginAsync(project, configPath, cancellationToken).ConfigureAwait(false);
        var branch = await ReadCurrentBranchAsync(project, cancellationToken).ConfigureAwait(false);
        var refspec = $"refs/heads/{branch}:refs/heads/{branch}";
        var push = await RunGitAsync(
            project,
            ["-c", "core.askPass=", "-c", "credential.interactive=false", "push", "--no-follow-tags", "--recurse-submodules=no", "--", origin, refspec],
            cancellationToken).ConfigureAwait(false);

        if (push.ExitCode != 0)
        {
            if (RequiresInteractiveAuthentication(push))
            {
                throw new GitPushException(
                    "git_authentication_required",
                    $"Git could not authenticate to the configured HTTPS origin for project '{ProjectName(project)}' without interaction. Configure a non-interactive Git credential helper for the server user and retry.");
            }

            throw new GitPushException(
                "git_push_failed",
                $"Git could not push branch '{branch}' for project '{ProjectName(project)}'. Check the server user's Git access and the remote branch protections, then retry.");
        }

        return new GitPushResult(ProjectName(project), origin, branch, "pushed");
    }

    private async Task<string> ReadOriginAsync(ConfiguredProject project, string configPath, CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            project,
            ["config", "--no-includes", "--null", "--file", configPath, "--get-all", "remote.origin.url"],
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode == 1 && string.IsNullOrEmpty(result.StandardOutput))
        {
            throw new GitPushException(
                "git_origin_missing",
                $"Project '{ProjectName(project)}' has no direct origin URL in its local .git/config. Configure one HTTPS remote.origin.url and retry.");
        }

        if (result.ExitCode != 0)
        {
            throw new GitPushException(
                "git_origin_invalid",
                $"Project '{ProjectName(project)}' has an unreadable origin in its local .git/config. Configure exactly one direct HTTPS remote.origin.url without credentials and retry.");
        }

        var values = result.StandardOutput.Split('\0');
        if (values.Length > 0 && values[^1].Length == 0)
        {
            values = values[..^1];
        }

        if (values.Length != 1 || !TryValidateOrigin(values[0], out var origin))
        {
            throw new GitPushException(
                "git_origin_invalid",
                $"Project '{ProjectName(project)}' must have exactly one direct HTTPS origin URL without embedded credentials in its local .git/config.");
        }

        return origin;
    }

    private async Task<string> ReadCurrentBranchAsync(ConfiguredProject project, CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(project, ["symbolic-ref", "--quiet", "--short", "HEAD"], cancellationToken).ConfigureAwait(false);
        var branch = result.StandardOutput.Trim();
        if (result.ExitCode != 0 || branch.Length == 0 || branch.Contains('\n') || branch.Contains('\r'))
        {
            throw new GitPushException(
                "git_branch_missing",
                $"Project '{ProjectName(project)}' has no current local branch to push. Check out a local branch and retry.");
        }

        return branch;
    }

    private async Task<GitCommandResult> RunGitAsync(
        ConfiguredProject project,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            return await runner.RunAsync(
                new GitCommandInvocation(project.Root.Path, arguments, NonInteractiveEnvironment),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is Win32Exception or FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new GitPushException(
                "git_unavailable",
                $"The host Git executable is unavailable for project '{ProjectName(project)}'. Install Git and make it available in the MCP server user's PATH.");
        }
    }

    private static string GetSupportedConfigPath(string projectRoot)
    {
        var gitPath = Path.Combine(projectRoot, ".git");
        var configPath = Path.Combine(gitPath, "config");
        try
        {
            if (!Directory.Exists(gitPath) || File.Exists(gitPath) || IsReparsePoint(gitPath) || !File.Exists(configPath) || IsReparsePoint(configPath))
            {
                throw new GitPushException(
                    "git_repository_layout_unsupported",
                    "Host Git push supports only a project root with a local .git directory and a regular .git/config file. Worktrees, submodules, and redirected Git directories are not supported.");
            }
        }
        catch (GitPushException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new GitPushException(
                "git_repository_layout_unsupported",
                "The project does not have an accessible local .git directory and regular .git/config file.");
        }

        return configPath;
    }

    private static bool IsReparsePoint(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool TryValidateOrigin(string value, out string origin)
    {
        origin = string.Empty;
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host) || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            return false;
        }

        origin = uri.AbsoluteUri.TrimEnd('/');
        return origin.Length > "https://".Length;
    }

    private static bool RequiresInteractiveAuthentication(GitCommandResult result)
    {
        var output = result.StandardError + "\n" + result.StandardOutput;
        return output.Contains("terminal prompts disabled", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("could not read username", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("could not read password", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("authentication failed", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("authentication required", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("interactive authentication", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("interaction is required", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("user interaction is disabled", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("cannot prompt", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("credential manager", StringComparison.OrdinalIgnoreCase) && output.Contains("interactive", StringComparison.OrdinalIgnoreCase);
    }

    private static string ProjectName(ConfiguredProject project) => project.Alias ?? project.Key;
}
