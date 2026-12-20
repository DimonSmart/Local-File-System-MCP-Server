using System.Text;
using System.Text.RegularExpressions;
using LocalFileSystemMcpServer.FileSystem;

namespace LocalFileSystemMcpServer.Search;

public sealed record TextSearchContextLine(int LineNumber, string Text);
public sealed record TextSearchMatch(string Path, int LineNumber, string Text, IReadOnlyList<TextSearchContextLine> ContextBefore, IReadOnlyList<TextSearchContextLine> ContextAfter);
public sealed record TextSearchResult(IReadOnlyList<TextSearchMatch> Matches, bool Truncated);

public sealed class TextSearchOperations(ServerRoot root, RootedPathResolver resolver)
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    public TextSearchResult Search(string query, string? includePattern = null, bool caseSensitive = false, int resultLimit = 1000, bool useRegex = false, int contextBefore = 0, int contextAfter = 0, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new FileSystemOperationException("invalid_query", "query must contain non-whitespace text.");
        if (resultLimit <= 0) throw new FileSystemOperationException("invalid_result_limit", "resultLimit must be greater than zero.");
        if (contextBefore < 0) throw new FileSystemOperationException("invalid_context_before", "contextBefore must be non-negative.");
        if (contextAfter < 0) throw new FileSystemOperationException("invalid_context_after", "contextAfter must be non-negative.");
        var include = includePattern is null ? null : GlobSearchOperations.ParseGlobPattern(includePattern, "includePattern");
        Regex? regex = null;
        if (useRegex)
        {
            try { regex = new Regex(query, caseSensitive ? RegexOptions.CultureInvariant : RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout); }
            catch (ArgumentException) { throw new FileSystemOperationException("invalid_regex", "query is not a valid regular expression. Correct the pattern and try again."); }
        }
        var matches = new List<TextSearchMatch>();
        var matchCount = 0;
        var truncated = false;
        Visit(root.Path);
        return new(matches, truncated);

        void Visit(string directory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string[] entries;
            try { entries = Directory.EnumerateFileSystemEntries(directory).OrderBy(x => x, StringComparer.Ordinal).ToArray(); }
            catch (DirectoryNotFoundException) { return; }
            catch (UnauthorizedAccessException) { throw new FileSystemOperationException("access_denied", $"Directory '{Relative(directory)}' cannot be enumerated."); }
            catch (IOException e) { throw new FileSystemOperationException("io_error", $"Directory '{Relative(directory)}' could not be enumerated: {e.Message}"); }
            foreach (var path in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                catch (UnauthorizedAccessException) { throw new FileSystemOperationException("access_denied", $"Path '{Relative(path)}' metadata cannot be accessed."); }
                catch (IOException e) { throw new FileSystemOperationException("io_error", $"Path '{Relative(path)}' metadata could not be accessed: {e.Message}"); }
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                var relative = Path.GetRelativePath(root.Path, path).Replace('\\', '/');
                if ((attributes & FileAttributes.Directory) != 0) { Visit(resolver.ResolveExistingDirectory(relative)); continue; }
                if (include is not null && !include.Matches(relative, false, false)) continue;
                byte[] bytes;
                try { bytes = File.ReadAllBytes(resolver.ResolveExistingPath(relative)); }
                catch (FileSystemOperationException) { throw; }
                catch (UnauthorizedAccessException) { throw new FileSystemOperationException("access_denied", $"File '{relative}' cannot be read."); }
                catch (IOException e) { throw new FileSystemOperationException("io_error", $"File '{relative}' could not be read: {e.Message}"); }
                if (bytes.AsSpan().Contains((byte)0)) continue;
                string content;
                try { content = new UTF8Encoding(false, true).GetString(bytes); } catch (DecoderFallbackException) { continue; }
                var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                var lines = content.Split('\n');
                var matchingLines = new List<int>();
                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i].TrimEnd('\r');
                    try
                    {
                        if (regex is not null ? !regex.IsMatch(line) : !line.Contains(query, comparison)) continue;
                    }
                    catch (RegexMatchTimeoutException) { throw new FileSystemOperationException("regex_timeout", "Regular-expression matching exceeded the 250 ms per-line limit. Simplify the pattern and try again."); }
                    matchingLines.Add(i);
                }
                var selectedMatches = matchingLines.Take(Math.Max(0, resultLimit - matchCount)).ToArray();
                matchCount += selectedMatches.Length;
                if (matchingLines.Count > selectedMatches.Length) truncated = true;
                foreach (var match in selectedMatches)
                {
                    var before = Enumerable.Range(Math.Max(0, match - contextBefore), Math.Min(contextBefore, match))
                        .Select(line => new TextSearchContextLine(line + 1, lines[line].TrimEnd('\r'))).ToArray();
                    var afterStart = match + 1;
                    var afterCount = Math.Min(contextAfter, lines.Length - afterStart);
                    var after = Enumerable.Range(afterStart, afterCount)
                        .Select(line => new TextSearchContextLine(line + 1, lines[line].TrimEnd('\r'))).ToArray();
                    matches.Add(new(relative, match + 1, lines[match].TrimEnd('\r'), before, after));
                }
                if (truncated) return;
            }
        }

        string Relative(string path) => Path.GetRelativePath(root.Path, path).Replace('\\', '/');
    }
}
