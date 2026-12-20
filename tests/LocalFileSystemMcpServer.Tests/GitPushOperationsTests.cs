using System.ComponentModel;
using LocalFileSystemMcpServer.Git;
using LocalFileSystemMcpServer.FileSystem;
using LocalFileSystemMcpServer.Projects;

namespace LocalFileSystemMcpServer.Tests;

public sealed class GitPushOperationsTests
{
    [Fact]
    public async Task DisabledProjectIsRejectedBeforeGitRuns()
    {
        using var directory = new TemporaryDirectory();
        var runner = new FakeGitCommandRunner();
        var operations = new GitPushOperations(runner);

        var exception = await Assert.ThrowsAsync<GitPushException>(() => operations.PushAsync(CreateProject(directory.RootPath, enabled: false)));

        Assert.Equal("git_push_disabled", exception.Code);
        Assert.Empty(runner.Invocations);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("worktree")]
    public async Task UnsupportedGitLayoutIsRejected(string layout)
    {
        using var directory = new TemporaryDirectory();
        if (layout == "worktree")
        {
            File.WriteAllText(Path.Combine(directory.RootPath, ".git"), "gitdir: ../metadata/worktrees/app\n");
        }

        var runner = new FakeGitCommandRunner();
        var operations = new GitPushOperations(runner);

        var exception = await Assert.ThrowsAsync<GitPushException>(() => operations.PushAsync(CreateProject(directory.RootPath)));

        Assert.Equal("git_repository_layout_unsupported", exception.Code);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task MissingOriginReturnsActionableError()
    {
        using var directory = CreateRepository();
        var runner = new FakeGitCommandRunner(new GitCommandResult(1, string.Empty, string.Empty));
        var operations = new GitPushOperations(runner);

        var exception = await Assert.ThrowsAsync<GitPushException>(() => operations.PushAsync(CreateProject(directory.RootPath)));

        Assert.Equal("git_origin_missing", exception.Code);
        Assert.Contains("remote.origin.url", exception.Message, StringComparison.Ordinal);
        Assert.Single(runner.Invocations);
        Assert.Contains("--file", runner.Invocations[0].Arguments);
        Assert.Contains(Path.Combine(directory.RootPath, ".git", "config"), runner.Invocations[0].Arguments);
    }

    [Theory]
    [InlineData("ssh://git@example.com/team/app.git\0")]
    [InlineData("https://user:token@example.com/team/app.git\0")]
    [InlineData("https://example.com/team/app.git?token=secret\0")]
    [InlineData("https://example.com/first.git\0https://example.com/second.git\0")]
    public async Task InvalidOrAmbiguousOriginIsRejected(string originOutput)
    {
        using var directory = CreateRepository();
        var runner = new FakeGitCommandRunner(new GitCommandResult(0, originOutput, string.Empty));
        var operations = new GitPushOperations(runner);

        var exception = await Assert.ThrowsAsync<GitPushException>(() => operations.PushAsync(CreateProject(directory.RootPath)));

        Assert.Equal("git_origin_invalid", exception.Code);
        Assert.Single(runner.Invocations);
    }

    [Fact]
    public async Task MissingCurrentBranchDoesNotAttemptPush()
    {
        using var directory = CreateRepository();
        var runner = new FakeGitCommandRunner(
            OriginResult(),
            new GitCommandResult(1, string.Empty, "fatal: detached HEAD"));
        var operations = new GitPushOperations(runner);

        var exception = await Assert.ThrowsAsync<GitPushException>(() => operations.PushAsync(CreateProject(directory.RootPath)));

        Assert.Equal("git_branch_missing", exception.Code);
        Assert.Equal(2, runner.Invocations.Count);
        Assert.Contains("symbolic-ref", runner.Invocations[1].Arguments);
    }

    [Fact]
    public async Task SuccessfulPushUsesConfiguredOriginAndSameLocalBranch()
    {
        using var directory = CreateRepository();
        var runner = new FakeGitCommandRunner(
            OriginResult(),
            new GitCommandResult(0, "feature/ready\n", string.Empty),
            new GitCommandResult(0, "To https://example.com/team/app.git\n", string.Empty));
        var operations = new GitPushOperations(runner);

        var result = await operations.PushAsync(CreateProject(directory.RootPath));

        Assert.Equal("alpha", result.Project);
        Assert.Equal("https://example.com/team/app.git", result.Destination);
        Assert.Equal("feature/ready", result.Branch);
        Assert.Equal("pushed", result.Outcome);
        Assert.Equal(3, runner.Invocations.Count);
        Assert.Equal(
            ["-c", "core.askPass=", "-c", "credential.interactive=false", "push", "--no-follow-tags", "--recurse-submodules=no", "--", "https://example.com/team/app.git", "refs/heads/feature/ready:refs/heads/feature/ready"],
            runner.Invocations[2].Arguments);
    }

    [Theory]
    [InlineData("remote: permission denied", "git_push_failed")]
    [InlineData("fatal: could not read Username for 'https://example.com': terminal prompts disabled", "git_authentication_required")]
    public async Task FailedPushReturnsCodedErrorWithoutRawGitOutput(string pushError, string expectedCode)
    {
        using var directory = CreateRepository();
        var runner = new FakeGitCommandRunner(
            OriginResult(),
            new GitCommandResult(0, "main\n", string.Empty),
            new GitCommandResult(128, string.Empty, pushError + " PRIVATE-OUTPUT"));
        var operations = new GitPushOperations(runner);

        var exception = await Assert.ThrowsAsync<GitPushException>(() => operations.PushAsync(CreateProject(directory.RootPath)));

        Assert.Equal(expectedCode, exception.Code);
        Assert.DoesNotContain("PRIVATE-OUTPUT", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("could not read Username", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnavailableHostGitReturnsCodedError()
    {
        using var directory = CreateRepository();
        var runner = new FakeGitCommandRunner(new Win32Exception("private executable details"));
        var operations = new GitPushOperations(runner);

        var exception = await Assert.ThrowsAsync<GitPushException>(() => operations.PushAsync(CreateProject(directory.RootPath)));

        Assert.Equal("git_unavailable", exception.Code);
        Assert.DoesNotContain("private executable details", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvocationIsNonInteractiveAndReadsOriginOnEachCall()
    {
        using var directory = CreateRepository();
        var runner = new FakeGitCommandRunner(
            OriginResult(),
            new GitCommandResult(0, "main\n", string.Empty),
            new GitCommandResult(0, string.Empty, string.Empty),
            new GitCommandResult(0, "https://example.com/team/next.git\0", string.Empty),
            new GitCommandResult(0, "main\n", string.Empty),
            new GitCommandResult(0, string.Empty, string.Empty));
        var operations = new GitPushOperations(runner);
        var project = CreateProject(directory.RootPath);

        var first = await operations.PushAsync(project);
        var second = await operations.PushAsync(project);

        Assert.Equal("https://example.com/team/app.git", first.Destination);
        Assert.Equal("https://example.com/team/next.git", second.Destination);
        Assert.Equal(6, runner.Invocations.Count);
        Assert.Equal(2, runner.Invocations.Count(invocation => invocation.Arguments.Contains("remote.origin.url")));
        foreach (var invocation in runner.Invocations)
        {
            Assert.Equal("0", invocation.EnvironmentVariables["GIT_TERMINAL_PROMPT"]);
            Assert.Equal("never", invocation.EnvironmentVariables["GCM_INTERACTIVE"]);
            Assert.Equal(string.Empty, invocation.EnvironmentVariables["GIT_ASKPASS"]);
            Assert.Equal(string.Empty, invocation.EnvironmentVariables["SSH_ASKPASS"]);
            Assert.DoesNotContain("token", string.Join(' ', invocation.Arguments), StringComparison.OrdinalIgnoreCase);
        }
    }

    private static TemporaryDirectory CreateRepository()
    {
        var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.RootPath, ".git"));
        File.WriteAllText(Path.Combine(directory.RootPath, ".git", "config"), "[core]\n\trepositoryformatversion = 0\n");
        return directory;
    }

    private static ConfiguredProject CreateProject(string rootPath, bool enabled = true) => new(
        "alpha",
        "alpha",
        ServerRoot.Resolve(rootPath),
        new ProjectDockerSettings(null, null),
        enabled,
        []);

    private static GitCommandResult OriginResult() => new(0, "https://example.com/team/app.git\0", string.Empty);

    private sealed class FakeGitCommandRunner(params object[] responses) : IGitCommandRunner
    {
        private readonly Queue<object> _responses = new(responses);

        public List<GitCommandInvocation> Invocations { get; } = [];

        public Task<GitCommandResult> RunAsync(GitCommandInvocation invocation, CancellationToken cancellationToken)
        {
            Invocations.Add(invocation);
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException("The fake Git runner has no queued response.");
            }

            var response = _responses.Dequeue();
            if (response is Exception exception)
            {
                throw exception;
            }

            return Task.FromResult((GitCommandResult)response);
        }
    }
}
