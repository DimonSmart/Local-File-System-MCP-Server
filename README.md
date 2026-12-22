# Local File System MCP Server

Targets Windows and macOS and requires the .NET 10 SDK. No configuration file is required.

Start the server with stdio, the default transport:

```powershell
dotnet run --project src/LocalFileSystemMcpServer -- --root "C:\Projects\my-app"
```

Use the Streamable HTTP transport instead:

```powershell
dotnet run --project src/LocalFileSystemMcpServer -- --root "C:\Projects\my-app" --transport http
```

The HTTP endpoint is `http://127.0.0.1:3001/mcp` by default. Choose another local port with `--port`; standard ASP.NET Core configuration can also set the URL. Relative `--root` paths are resolved from the process working directory. Startup fails with an actionable error if `--root` is missing, invalid, unavailable, or does not identify a directory. The resolved root stays fixed for that server process.

Use a JSON project catalog when one server should expose several configured roots:

```powershell
dotnet run --project src/LocalFileSystemMcpServer -- --config "C:\Projects\mcp-projects.json"
```

The catalog path is resolved from the process working directory. Relative project `path` values are resolved from the directory containing the catalog file. The catalog must contain a non-empty `projects` array. Each entry requires `path`; `alias` is optional and otherwise uses the final directory name. Aliases must be unique, but distinct aliases may refer to the same canonical root.

```json
{
  "defaults": {
    "docker": { "image": "local-dev:latest", "memoryMb": 4096 }
  },
  "projects": [
    { "path": "./FigVam" },
    {
      "path": "./OllamaChat",
      "alias": "ollama",
      "docker": { "memoryMb": 8192 },
      "gitPushEnabled": true
    }
  ]
}
```

`defaults.docker` contains Docker defaults only. Project `docker` values override specified fields, so `memoryMb` inherits the default `image` in the example. `gitPushEnabled` is a separate per-project setting and defaults to `false`. Global forwarding settings remain server-wide. Use `list_projects` to discover aliases, their individual `gitPushEnabled` settings and any aliases sharing a canonical root. In Docker mode, `image` shows each alias’s effective configured image when set, even before its container exists. Every filesystem, search, and process tool call, along with `git_push`, requires the matching `projectId` in catalog mode; a missing or unknown alias returns an actionable error. Process identifiers are limited to the project that started them. With `--root`, existing tools continue to work without `projectId`; host Git push remains disabled.

Docker process execution is disabled unless the operator enables it through standard .NET configuration. Set `DockerExecution` in `appsettings.json` or use environment variables such as `DockerExecution__Enabled=true` and `DockerExecution__Image=local-dev:latest`:

```json
{
  "DockerExecution": {
    "Enabled": true,
    "CliPath": "docker",
    "Image": "local-dev:latest",
    "MemoryMb": 4096,
    "ForwardUserSecrets": false,
    "ForwardEnvironmentVariables": [ "NUGET_PACKAGES" ]
  }
}
```

The Docker CLI and a running Docker Engine must be available to the server. `DockerExecution.Image` and `MemoryMb` provide global defaults when a project catalog does not specify those values; catalog `defaults.docker` values override the global defaults, and each project's `docker` values override only the catalog fields it specifies. Docker mode never falls back to running a command on the host. A missing, unavailable, or incompatible container returns a coded error and remains available for operator inspection.

In Docker mode, each configured project entry has its own persistent container, including entries that share the same root. Containers mount the selected project read-write at `/workspace`; process working directories remain relative to that project root. Installed tools and files outside the mounted project remain in the container across server restarts. Server shutdown terminates the processes started through MCP but keeps the containers. Docker images must provide `/bin/sh` and `sleep` so the server can keep a reusable container running.

`container_status` reports the selected project's container lifecycle, health, exit and out-of-memory state, configured memory limit, available live resource and I/O metrics, network addresses, port mappings, and shared-root aliases. Memory values and limits are bytes; network and block-device byte counters are cumulative, not rates. A stopped container keeps its inspection fields and reports live metrics as unavailable. For running and stopped containers, `image` is the original image reference reported by Docker. The persistent environment may have changed since creation. Ask the server operator for a different image if needed. A missing container is reported without creating it or returning `image`. `container_restart` restarts that same container and preserves its files. New process starts for that project wait until the restart finishes; active managed processes are marked cancelled and their collected output remains readable.

Docker host environment forwarding is opt-in by variable name through `ForwardEnvironmentVariables` (for example, `DockerExecution__ForwardEnvironmentVariables__0=NUGET_PACKAGES`). Only the configured names are passed from the server environment to commands. Per-command `environment` values set only those command values and do not grant access to other host variables. .NET User Secrets forwarding is separately opt-in with `ForwardUserSecrets`. When enabled, the server statically scans project files under the selected root, including nested `.csproj` files, for directly declared `UserSecretsId` values and exposes only matching host secret sets at the .NET lookup path. It does not evaluate MSBuild or copy secret values into the project or persistent container layer. Transient forwarded files live in a container tmpfs and are cleared at server startup and shutdown when the Docker Engine is available. Secrets are intended for trusted development commands.

When `gitPushEnabled` is true for any catalog entry, `.git/config` is mounted read-only in Docker containers for every entry sharing that root. Filesystem tools also reject edits, replacement, deletion, or moves that affect `.git/config`, including operations on a parent directory. Ordinary project edits and Git commits remain writable.

## Host Git push

The `git_push` tool is available only for a catalog project whose `gitPushEnabled` value is `true`. It accepts only `projectId`; URLs, branches, credentials, and Git arguments are not caller inputs. Each call reads that project's local `.git/config` and requires a direct `.git` directory, exactly one direct HTTPS `remote.origin.url`, and no embedded URL credentials. The tool reads the current local branch and pushes it to the same branch at that origin. Worktrees and redirected Git directories are not supported.

The tool runs the host Git installation as the MCP server user and uses that user's existing Git credential setup. Git terminal prompts and interactive credential-manager behavior are disabled; if authentication requires interaction, the tool returns a coded error with guidance to configure non-interactive credentials. Credentials are not passed to Docker or returned with Git output. `git_push` is disabled for `--root` startup because push permission is configured per catalog project.

The `fs_list` tool lists the immediate entries of a directory whose path is relative to the selected root. Use `.` to list the root itself. The `fs_stat` tool returns an existing file or directory's type and last modified time in UTC; files also include their size in bytes. The `fs_read` tool returns a UTF-8 text file's contents, total line count, size, and SHA-256 hash. Omit `startLine` and `endLine` to read the whole file, or set a one-based inclusive range. Text output is limited to 65,536 UTF-8 bytes and reports `truncated: true` when clipped. Binary files are identified with `isBinary: true` and no text content. The `fs_read_many` tool accepts multiple root-relative file requests, each with its own optional one-based inclusive line range, and returns the same metadata and truncation behavior as `fs_read` for each file.

`fs_read` and `fs_read_many` expose `outputSchema` and `structuredContent`. A single read returns the file object directly. A batch returns a `files` array in request order. The returned `startLine` and `endLine` describe the actual text, including a partially returned last line. Both are null for binary or empty files.

The `fs_write` tool creates or overwrites a UTF-8 text file, creates missing parent directories, and returns a compact result with the path, whether the file was created, its byte size, and its SHA-256 hash. Use `fs_write_many` with a `requests` array of `{ path, content, expectedPreviousSha256? }` objects for independent writes in one project. Its structured `files` array reports each write result or a path and error in request order. Check each item before retrying. Successful writes remain in place if another fails.

The `fs_edit` tool applies ordered literal replacements to an existing UTF-8 file; each `oldText` must match exactly once at its step. Optionally provide `expectedSha256` for the original content. It preserves line endings and returns a diff and updated hash, without returning the full file. The `fs_apply_patch` tool accepts a unified diff with multiple file sections and derives each root-relative path from the `---` and `+++` headers, without a separate path argument. Each call uses its selected project root. `/dev/null` on the old side creates a file when its parent exists; `/dev/null` on the new side deletes a file when the hunks remove its full contents, and an empty file can be deleted without hunks. Every file and hunk is preflighted before any file is changed; a detected mismatch reports its file and patch fragment. It returns an array with one path and applied hunk count per file, plus an updated SHA-256 for each write; deletions report `deleted: true` without a hash. Rename and copy patches are unsupported. Absolute paths, traversal, symbolic link and junction escapes, and patches affecting protected `.git/config` are rejected. The `fs_mkdir` tool creates a root-relative directory and any missing parent directories; an existing directory succeeds with `created: false`, while a newly created target returns `created: true`. The `fs_delete` tool removes a file or directory; deleting a non-empty directory requires `recursive: true`, while empty directories need no flag. The `fs_move` tool moves a file or directory to another root-relative path; an existing destination requires `overwrite: true`, and the selected root cannot be moved or replaced. These tools reject absolute paths, traversal outside the root, and paths that escape through symbolic links or Windows junctions. Filesystem errors include a machine-readable code and an actionable message.

The `fs_glob` search tool finds matching files and directories with glob patterns such as `**/*.cs`. Patterns are evaluated relative to an optional root-relative starting directory, and results use paths relative to the server root. Optional exclusion patterns filter matching paths, `.gitignore` rules are applied by default, and `resultLimit` bounds the response with an explicit `truncated` flag. Starting directories that escape the root are rejected; discovered symbolic links and Windows junctions are not traversed.

The `fs_search` tool finds a query in text lines beneath the selected root. Each `matches` entry is a true query hit with a root-relative `path`, one-based `lineNumber`, matching `text`, and `contextBefore` and `contextAfter` arrays. Each context item has a one-based `lineNumber` and `text`; arrays are empty when no context is requested. Context is attached to each hit in file order, so nearby hits may share context lines. Set `useRegex` to `true` to match each line with a regular expression; it defaults to `false` for plain-text matching. Matching is case-insensitive by default. Regex matches have a 250 ms per-line timeout; invalid patterns and timeouts return actionable coded errors. Use optional `includePattern` with the same glob syntax as `fs_glob`; `resultLimit` defaults to 1000. Set non-negative `contextBefore` and `contextAfter` to include surrounding lines. Context lines do not count toward `resultLimit`, and `truncated` reports additional true hits only. Binary files are skipped.

The `fs_tree` tool lists file and directory entries beneath an optional root-relative `startDirectory`. `maxDepth` counts direct children as depth 1, and `resultLimit` bounds the root-relative `entries` array with an explicit `truncated` flag. Optional `fileFilter` uses the `fs_glob` pattern syntax and platform case behavior to match file paths relative to `startDirectory`; directories remain visible and traversable regardless of the filter. Hidden entries (dot-prefixed names or entries with the platform Hidden attribute) are excluded by default; set `includeHidden` to `true` to include them. Hidden directories are not traversed unless enabled. Root and nested `.gitignore` rules, including negation, and `.git`, `bin`, `obj`, `node_modules`, and `.vs` directories are excluded by default; set `respectDefaultExclusions` to `false` to disable these exclusions. `includeHidden` does not bypass them. Invalid, rooted, or escaping filter patterns return coded errors. Absolute or escaping starting paths return coded errors; symbolic links and Windows junctions are not traversed.

The root boundary applies to filesystem tools. In local process mode, commands run with the permissions of the user running the server and may access resources outside the selected root. In Docker mode, commands run in the selected project's container with the project mount and configured environment forwarding.

The process tools provide one general interface for local or Docker build, test, package-manager, Git, and other development commands. They launch an arbitrary executable with each `arguments` entry passed separately, without opening an interactive terminal. In local mode, children inherit the server environment and can receive additional or overriding `environment` values. In Docker mode, commands use the container environment plus only operator-configured host variable names and explicit per-command values. `workingDirectory` is relative to the selected root and defaults to that root.

`process_run` starts a command and waits for the requested positive `waitMilliseconds` (30 seconds by default). A completed command returns `processId`, `state`, `exitCode`, `standardOutput`, and `standardError`; a non-zero exit has state `failed`. If the wait elapses first, it returns the ID and `running` state while management continues. `process_start` returns without waiting for completion. stdout and stderr are drained asynchronously, so a child cannot block on a full pipe. Process states are `running`, `completed`, `failed`, and `cancelled`; launch failures and non-zero exits are `failed`. A launch failure from `process_run` or `process_start` returns a `processId` and `failureCode: "launch_failed"` in the failed process result, and that ID can be used with the other process tools while its metadata is retained. Invalid requests and process limit violations remain coded tool errors.

Use `process_status` to inspect a retained process, `process_wait` to wait for completion (30 seconds by default), `process_cancel` to stop it, and `process_list` to list retained processes. Cancellation terminates the child-process tree where the platform permits and preserves output already collected. Completed metadata and output remain available until evicted by the configured completed-process retention count. `process_output` reads `stdout`, `stderr`, or `combined` output. It supports incremental reads with a zero-based `position` and tail reads with `lastLines`; these values cannot be combined. Positions count UTF-16 text characters. `maxResponseBytes` bounds returned UTF-8 output. Output results include `startPosition`, `nextPosition`, and `truncated`; truncation reports clipped output or output discarded from the retention buffer. `process_run` also reports `outputTruncated` when its bounded output is incomplete. Unknown or expired IDs return actionable coded errors.

Standard .NET configuration controls process limits under the `Processes` section. The default values are 8 concurrent processes, 3600 seconds per process, 1,048,576 retained output bytes per process, 100 completed process records, 65,536 response bytes, and 100 list entries. Set them in `appsettings.json`, through environment variables such as `Processes__MaxConcurrentProcesses`, or with standard .NET command-line configuration:

```json
{
  "Processes": {
    "MaxConcurrentProcesses": 8,
    "MaxDurationSeconds": 3600,
    "MaxRetainedOutputBytes": 1048576,
    "CompletedMetadataCount": 100,
    "MaxResponseBytes": 65536,
    "MaxListResults": 100
  }
}
```

The server rejects new processes after reaching the concurrency limit, terminates a process when its maximum duration is reached, bounds retained output and MCP responses, and terminates managed processes when the server stops. Invalid configuration values fail startup with an actionable message.

Run the focused xUnit suite with:

```powershell
dotnet test LocalFileSystemMcpServer.slnx
```
