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

The `fs_list` tool lists the immediate entries of a directory whose path is relative to the selected root. Use `.` to list the root itself. The `fs_stat` tool returns an existing file or directory's type and last modified time in UTC; files also include their size in bytes. The `fs_read` tool returns a UTF-8 text file's contents, total line count, size, and SHA-256 hash. Omit `startLine` and `endLine` to read the whole file, or set a one-based inclusive range. Text output is limited to 65,536 UTF-8 bytes and reports `truncated: true` when clipped. Binary files are identified with `isBinary: true` and no text content. The `fs_read_many` tool accepts multiple root-relative file requests, each with its own optional one-based inclusive line range, and returns the same metadata and truncation behavior as `fs_read` for each file. The `fs_write` tool creates or overwrites a UTF-8 text file, creates missing parent directories, and returns a compact result with the path, whether the file was created, its byte size, and its SHA-256 hash. The `fs_edit` tool applies ordered literal replacements to an existing UTF-8 file; each `oldText` must match exactly once at its step. Optionally provide `expectedSha256` for the original content. It preserves line endings and returns a diff and updated hash, without returning the full file. The `fs_apply_patch` tool accepts a standard unified diff for one existing UTF-8 file, or creates one new file from a `--- /dev/null` header when the parent directory exists. It validates every hunk before writing and never overwrites an existing file. It returns the file path, updated SHA-256, and hunk count without returning file contents; errors identify the path and offending patch fragment. A deletion patch uses a `+++ /dev/null` header and must remove the entire file; success returns `deleted: true` and the applied hunk count without a content hash. Multi-file, rename, and copy patches are not supported. The `fs_mkdir` tool creates a root-relative directory and any missing parent directories; an existing directory succeeds with `created: false`, while a newly created target returns `created: true`. The `fs_delete` tool removes a file or directory; deleting a non-empty directory requires `recursive: true`, while empty directories need no flag. The `fs_move` tool moves a file or directory to another root-relative path; an existing destination requires `overwrite: true`, and the selected root cannot be moved or replaced. These tools reject absolute paths, traversal outside the root, and paths that escape through symbolic links or Windows junctions. Filesystem errors include a machine-readable code and an actionable message.

The `fs_glob` search tool finds matching files and directories with glob patterns such as `**/*.cs`. Patterns are evaluated relative to an optional root-relative starting directory, and results use paths relative to the server root. Optional exclusion patterns filter matching paths, `.gitignore` rules are applied by default, and `resultLimit` bounds the response with an explicit `truncated` flag. Starting directories that escape the root are rejected; discovered symbolic links and Windows junctions are not traversed.

The `fs_search` tool finds a query in text lines beneath the selected root. Results contain root-relative paths, one-based line numbers, and the full matching line text. Set `useRegex` to `true` to match each line with a regular expression; it defaults to `false` for plain-text matching. Matching is case-insensitive by default. Regex matches have a 250 ms per-line timeout; invalid patterns and timeouts return actionable coded errors. Use optional `includePattern` with the same glob syntax as `fs_glob`; `resultLimit` defaults to 1000. Binary files are skipped, and `truncated` reports when more matching lines were available. Surrounding context is not supported.

The `fs_tree` tool lists file and directory entries beneath an optional root-relative `startDirectory`. `maxDepth` counts direct children as depth 1, and `resultLimit` bounds the root-relative `entries` array with an explicit `truncated` flag. Optional `fileFilter` uses the `fs_glob` pattern syntax and platform case behavior to match file paths relative to `startDirectory`; directories remain visible and traversable regardless of the filter. Hidden entries (dot-prefixed names or entries with the platform Hidden attribute) are excluded by default; set `includeHidden` to `true` to include them. Hidden directories are not traversed unless enabled. Root and nested `.gitignore` rules, including negation, and `.git`, `bin`, `obj`, `node_modules`, and `.vs` directories are excluded by default; set `respectDefaultExclusions` to `false` to disable these exclusions. `includeHidden` does not bypass them. Invalid, rooted, or escaping filter patterns return coded errors. Absolute or escaping starting paths return coded errors; symbolic links and Windows junctions are not traversed.

The root boundary applies to filesystem tools. It does not sandbox launched processes: commands run with the permissions of the user running the server and may access resources outside the selected root.

The process tools provide one general interface for local build, test, package-manager, Git, and other development commands. They launch an arbitrary executable with each `arguments` entry passed separately, without opening an interactive terminal. Children inherit the server environment and can receive additional or overriding `environment` values. `workingDirectory` is relative to the selected root and defaults to that root; commands are not sandboxed to the root.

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
