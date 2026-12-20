using System.Text;
using System.Text.RegularExpressions;
using LocalFileSystemMcpServer.FileSystem;

namespace LocalFileSystemMcpServer.Search;

public sealed record GlobSearchResult(IReadOnlyList<string> Paths, bool Truncated);

public sealed class GlobSearchOperations(ServerRoot root, RootedPathResolver pathResolver)
{
    private readonly StringComparison _pathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
    private readonly StringComparer _pathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    public GlobSearchResult Search(
        string pattern,
        string? startDirectory = null,
        IReadOnlyList<string>? excludePatterns = null,
        int resultLimit = 1000,
        bool respectGitIgnore = true,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (resultLimit <= 0)
        {
            throw new FileSystemOperationException("invalid_result_limit", "resultLimit must be greater than zero.");
        }

        var includePattern = ParseGlobPattern(pattern, "pattern");
        var exclusions = (excludePatterns ?? Array.Empty<string>())
            .Select(exclusion => ParseGlobPattern(exclusion, "excludePatterns"))
            .ToArray();
        var startPath = pathResolver.ResolveExistingDirectory(startDirectory ?? ".");
        var startRelativePath = ToRootRelativePath(startPath);
        var startIgnored = false;
        var ignoreRules = respectGitIgnore
            ? LoadIgnoreRulesForStartDirectory(startRelativePath, cancellationToken, out startIgnored)
            : new List<GitIgnoreRule>();

        if (respectGitIgnore && startIgnored)
        {
            return new GlobSearchResult(Array.Empty<string>(), Truncated: false);
        }

        var matches = new SortedSet<string>(_pathComparer);
        var truncated = false;
        TraverseDirectory(
            startPath,
            startPath,
            startRelativePath,
            includePattern,
            exclusions,
            ignoreRules,
            respectGitIgnore,
            resultLimit,
            matches,
            ref truncated,
            cancellationToken);

        return new GlobSearchResult(matches.ToArray(), truncated);
    }

    private List<GitIgnoreRule> LoadIgnoreRulesForStartDirectory(
        string startRelativePath,
        CancellationToken cancellationToken,
        out bool startIgnored)
    {
        var rules = new List<GitIgnoreRule>();
        var currentRelativePath = string.Empty;
        LoadIgnoreRules(currentRelativePath, rules, cancellationToken);

        foreach (var segment in SplitPath(startRelativePath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            currentRelativePath = CombineRelativePath(currentRelativePath, segment);
            if (IsIgnored(currentRelativePath, isDirectory: true, rules))
            {
                startIgnored = true;
                return rules;
            }

            LoadIgnoreRules(currentRelativePath, rules, cancellationToken);
        }

        startIgnored = false;
        return rules;
    }

    private void TraverseDirectory(
        string startPath,
        string directoryPath,
        string directoryRelativePath,
        GlobPattern includePattern,
        IReadOnlyList<GlobPattern> exclusions,
        IReadOnlyList<GitIgnoreRule> ignoreRules,
        bool respectGitIgnore,
        int resultLimit,
        SortedSet<string> matches,
        ref bool truncated,
        CancellationToken cancellationToken)
    {
        string[] entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(directoryPath)
                .OrderBy(entry => System.IO.Path.GetFileName(entry), _pathComparer)
                .ToArray();
        }
        catch (UnauthorizedAccessException)
        {
            throw new FileSystemOperationException("access_denied", $"Directory '{directoryRelativePath}' cannot be searched.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new FileSystemOperationException("path_not_found", $"Directory '{directoryRelativePath}' does not exist under the selected root.");
        }
        catch (IOException exception)
        {
            throw new FileSystemOperationException("io_error", $"Directory '{directoryRelativePath}' could not be searched: {exception.Message}");
        }

        foreach (var entryPath in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(entryPath);
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                throw new FileSystemOperationException("access_denied", $"Path '{entryPath}' cannot be searched.");
            }
            catch (IOException exception)
            {
                throw new FileSystemOperationException("io_error", $"Path '{entryPath}' could not be searched: {exception.Message}");
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            var rootRelativePath = ToRootRelativePath(entryPath);
            var startRelativeEntryPath = NormalizeSeparators(System.IO.Path.GetRelativePath(startPath, entryPath));
            var isExcluded = exclusions.Any(exclusion => exclusion.Matches(startRelativeEntryPath, isDirectory, matchDirectoryDescendants: true));
            var isIgnored = respectGitIgnore && IsIgnored(rootRelativePath, isDirectory, ignoreRules);

            if (!isExcluded && !isIgnored && includePattern.Matches(startRelativeEntryPath, isDirectory, matchDirectoryDescendants: false))
            {
                if (matches.Add(rootRelativePath) && matches.Count > resultLimit)
                {
                    matches.Remove(matches.Max!);
                    truncated = true;
                }
            }

            if (!isDirectory || isExcluded || isIgnored)
            {
                continue;
            }

            try
            {
                var safeDirectoryPath = pathResolver.ResolveExistingDirectory(rootRelativePath);
                var childIgnoreRules = ignoreRules.ToList();
                if (respectGitIgnore)
                {
                    LoadIgnoreRules(rootRelativePath, childIgnoreRules, cancellationToken);
                }

                TraverseDirectory(
                    startPath,
                    safeDirectoryPath,
                    rootRelativePath,
                    includePattern,
                    exclusions,
                    childIgnoreRules,
                    respectGitIgnore,
                    resultLimit,
                    matches,
                    ref truncated,
                    cancellationToken);
            }
            catch (FileSystemOperationException exception) when (exception.Code is "path_not_found" or "path_outside_root")
            {
                // A directory may disappear or become a link between enumeration and traversal.
            }
        }
    }

    private void LoadIgnoreRules(
        string directoryRelativePath,
        ICollection<GitIgnoreRule> rules,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ignoreRelativePath = CombineRelativePath(directoryRelativePath, ".gitignore");
        string safeIgnorePath;
        string[] lines;
        try
        {
            safeIgnorePath = pathResolver.ResolveExistingPath(ignoreRelativePath);
            lines = File.ReadAllLines(safeIgnorePath);
        }
        catch (FileSystemOperationException exception) when (exception.Code == "path_not_found")
        {
            return;
        }
        catch (FileSystemOperationException)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            throw new FileSystemOperationException("access_denied", $"Ignore rules in '{ignoreRelativePath}' cannot be read.");
        }
        catch (IOException exception)
        {
            throw new FileSystemOperationException("io_error", $"Ignore rules in '{ignoreRelativePath}' could not be read: {exception.Message}");
        }

        foreach (var line in lines)
        {
            var rule = GitIgnoreRule.Parse(line, directoryRelativePath, _pathComparison);
            if (rule is not null)
            {
                rules.Add(rule);
            }
        }
    }

    internal static bool IsIgnored(string rootRelativePath, bool isDirectory, IReadOnlyList<GitIgnoreRule> rules)
    {
        var ignored = false;
        foreach (var rule in rules)
        {
            if (rule.Matches(rootRelativePath, isDirectory))
            {
                ignored = !rule.Negated;
            }
        }

        return ignored;
    }

    private string ToRootRelativePath(string path)
    {
        var relativePath = NormalizeSeparators(System.IO.Path.GetRelativePath(root.Path, path));
        return relativePath == "." ? string.Empty : relativePath;
    }

    internal static IEnumerable<string> SplitPath(string path) => NormalizeSeparators(path)
        .Split('/', StringSplitOptions.RemoveEmptyEntries);

    internal static string CombineRelativePath(string directory, string child) => string.IsNullOrEmpty(directory)
        ? child
        : $"{directory}/{child}";

    private static string NormalizeSeparators(string path) => path.Replace('\\', '/');

    internal static GlobPattern ParseGlobPattern(string pattern, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            throw new FileSystemOperationException("invalid_pattern", $"{parameterName} must contain a relative glob pattern.");
        }

        var normalized = NormalizeSeparators(pattern);
        if (System.IO.Path.IsPathRooted(pattern) || normalized.StartsWith('/') || Regex.IsMatch(normalized, "^[A-Za-z]:"))
        {
            throw new FileSystemOperationException("invalid_pattern", $"{parameterName} must not be rooted or absolute.");
        }

        var directoryOnly = normalized.EndsWith('/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment == ".."))
        {
            throw new FileSystemOperationException("path_outside_root", $"{parameterName} must not traverse outside the selected root.");
        }

        normalized = string.Join('/', segments.Where(segment => segment != "."));
        if (normalized.Length == 0)
        {
            throw new FileSystemOperationException("invalid_pattern", $"{parameterName} must contain a relative glob pattern.");
        }

        try
        {
            return new GlobPattern(normalized, directoryOnly, OperatingSystem.IsWindows());
        }
        catch (ArgumentException exception)
        {
            throw new FileSystemOperationException("invalid_pattern", $"{parameterName} is not a valid glob pattern: {exception.Message}");
        }
    }

    internal sealed class GlobPattern
    {
        private readonly Regex _regex;
        private readonly bool _directoryOnly;

        public GlobPattern(string pattern, bool directoryOnly, bool ignoreCase)
        {
            _regex = CreateRegex(pattern, ignoreCase);
            _directoryOnly = directoryOnly;
        }

        public bool Matches(string path, bool isDirectory, bool matchDirectoryDescendants)
        {
            var normalizedPath = NormalizeSeparators(path);
            if (!_directoryOnly || isDirectory)
            {
                if (_regex.IsMatch(normalizedPath))
                {
                    return true;
                }
            }

            if (!matchDirectoryDescendants)
            {
                return false;
            }

            var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var segmentCount = isDirectory ? segments.Length : segments.Length - 1;
            for (var index = 1; index <= segmentCount; index++)
            {
                if (_directoryOnly && _regex.IsMatch(string.Join('/', segments.Take(index))))
                {
                    return true;
                }
            }

            return false;
        }

        public static Regex CreateRegex(string pattern, bool ignoreCase)
        {
            var expression = new StringBuilder("^");
            for (var index = 0; index < pattern.Length; index++)
            {
                var character = pattern[index];
                if (character == '*')
                {
                    if (index + 1 < pattern.Length && pattern[index + 1] == '*')
                    {
                        if (index + 2 < pattern.Length && pattern[index + 2] == '/')
                        {
                            expression.Append("(?:.*/)?");
                            index += 2;
                        }
                        else
                        {
                            expression.Append(".*");
                            index++;
                        }
                    }
                    else
                    {
                        expression.Append("[^/]*");
                    }

                    continue;
                }

                if (character == '?')
                {
                    expression.Append("[^/]");
                    continue;
                }

                if (character == '[')
                {
                    var end = pattern.IndexOf(']', index + 1);
                    if (end > index + 1)
                    {
                        var characterClass = pattern[(index + 1)..end];
                        if (characterClass[0] == '!')
                        {
                            characterClass = "^" + characterClass[1..];
                        }

                        expression.Append('[').Append(characterClass).Append(']');
                        index = end;
                        continue;
                    }
                }

                expression.Append(Regex.Escape(character.ToString()));
            }

            expression.Append('$');
            var options = RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
            return new Regex(expression.ToString(), options);
        }
    }

    internal sealed class GitIgnoreRule
    {
        private readonly string _baseDirectory;
        private readonly Regex _regex;
        private readonly bool _hasSlash;
        private readonly bool _directoryOnly;
        private readonly StringComparison _pathComparison;

        private GitIgnoreRule(
            string baseDirectory,
            Regex regex,
            bool hasSlash,
            bool directoryOnly,
            bool negated,
            StringComparison pathComparison)
        {
            _baseDirectory = baseDirectory;
            _regex = regex;
            _hasSlash = hasSlash;
            _directoryOnly = directoryOnly;
            Negated = negated;
            _pathComparison = pathComparison;
        }

        public bool Negated { get; }
        public string BaseDirectory => _baseDirectory;

        public static GitIgnoreRule? Parse(string source, string baseDirectory, StringComparison pathComparison)
        {
            var line = source.TrimEnd();
            if (line.Length == 0 || line[0] == '#')
            {
                return null;
            }

            var negated = line[0] == '!';
            if (negated)
            {
                line = line[1..];
            }
            else if (line.StartsWith("\\!", StringComparison.Ordinal) || line.StartsWith("\\#", StringComparison.Ordinal))
            {
                line = line[1..];
            }

            var normalized = NormalizeSeparators(line);
            var directoryOnly = normalized.EndsWith('/');
            var anchored = normalized.StartsWith('/');
            normalized = normalized.Trim('/');
            if (normalized.Length == 0)
            {
                return null;
            }

            var hasSlash = anchored || normalized.Contains('/');
            try
            {
                return new GitIgnoreRule(
                    NormalizeSeparators(baseDirectory).Trim('/'),
                    GlobPattern.CreateRegex(normalized, OperatingSystem.IsWindows()),
                    hasSlash,
                    directoryOnly,
                    negated,
                    pathComparison);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        public bool Matches(string rootRelativePath, bool isDirectory)
        {
            var normalizedPath = NormalizeSeparators(rootRelativePath).Trim('/');
            if (!string.IsNullOrEmpty(_baseDirectory))
            {
                var prefix = _baseDirectory + "/";
                if (!normalizedPath.StartsWith(prefix, _pathComparison))
                {
                    return false;
                }

                normalizedPath = normalizedPath[prefix.Length..];
            }

            if (normalizedPath.Length == 0)
            {
                return false;
            }

            if (_hasSlash)
            {
                if (!_directoryOnly)
                {
                    return _regex.IsMatch(normalizedPath);
                }

                var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var segmentCount = isDirectory ? segments.Length : segments.Length - 1;
                for (var index = 1; index <= segmentCount; index++)
                {
                    if (_regex.IsMatch(string.Join('/', segments.Take(index))))
                    {
                        return true;
                    }
                }

                return false;
            }

            var pathSegments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var index = 0; index < pathSegments.Length; index++)
            {
                if (_regex.IsMatch(pathSegments[index]) &&
                    (!_directoryOnly || index < pathSegments.Length - 1 || isDirectory))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
