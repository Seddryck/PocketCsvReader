namespace PocketCsvReader;

/// <summary>Discovers inputs for CSV batch readers.</summary>
public static partial class From
{
    private static readonly EnumerationOptions GlobEnumerationOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false
    };

    /// <summary>Returns lazy stream factories for files matching a glob under a local directory.</summary>
    /// <param name="root">The local directory from which to match paths.</param>
    /// <param name="pattern">A case-sensitive, root-relative pattern using * and ? within segments and ** across segments.</param>
    /// <returns>One factory per matching file, ordered by ordinal root-relative path. No matches yield an empty sequence.</returns>
    /// <remarks>
    /// Use / or \ between pattern segments. Directory links under the root are skipped.
    /// Enumeration discovers file names. Invoking a factory opens its file and transfers the stream to the caller.
    /// </remarks>
    public static IEnumerable<Func<Stream>> Glob(string root, string pattern)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var directory = new DirectoryInfo(Path.GetFullPath(root));
        var glob = new PathGlob(pattern);
        return new GlobFactories(FindFiles(directory, glob)
            .OrderBy(file => file.RelativePath, StringComparer.Ordinal)
            .Select(file => file.FullPath));
    }

    internal sealed class GlobFactories(IEnumerable<string> paths) : IEnumerable<Func<Stream>>
    {
        internal IEnumerable<string> Paths { get; } = paths;

        public IEnumerator<Func<Stream>> GetEnumerator()
            => Paths.Select<string, Func<Stream>>(path => () => File.OpenRead(path)).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static IEnumerable<(string RelativePath, string FullPath)> FindFiles(DirectoryInfo root, PathGlob glob)
    {
        var pending = new Stack<(DirectoryInfo Directory, string Prefix)>();
        pending.Push((root, ""));
        while (pending.TryPop(out var folder))
        {
            foreach (var entry in folder.Directory.EnumerateFileSystemInfos("*", GlobEnumerationOptions))
            {
                var path = folder.Prefix + entry.Name;
                if (entry is DirectoryInfo directory)
                {
                    if ((directory.Attributes & FileAttributes.ReparsePoint) == 0 && glob.CanMatchDescendant(path))
                        pending.Push((directory, path + "/"));
                }
                else if (glob.Matches(path))
                {
                    yield return (path, entry.FullName);
                }
            }
        }
    }
}
