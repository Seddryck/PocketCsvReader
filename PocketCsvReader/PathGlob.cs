using System.IO.Enumeration;

namespace PocketCsvReader;

internal sealed class PathGlob
{
    private readonly string[] _segments;

    public PathGlob(string pattern)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        _segments = pattern.Split('/', '\\');
        if (pattern.Contains('\0') || _segments[0].Contains(':')
            || _segments.Any(segment => segment is "" or "." or ".."))
            throw new ArgumentException("The glob must contain only root-relative path segments.", nameof(pattern));
    }

    public bool Matches(string relativePath) => Match(relativePath, descendant: false);
    public bool CanMatchDescendant(string relativePath) => Match(relativePath, descendant: true);

    private bool Match(string relativePath, bool descendant)
    {
        var path = relativePath.Split('/');
        if (path[0].Contains(':') || path.Any(segment => segment is "" or "." or ".."))
            return false;

        var patternIndex = 0;
        var pathIndex = 0;
        var recursivePattern = -1;
        var recursivePath = 0;

        while (pathIndex < path.Length)
        {
            if (patternIndex < _segments.Length && _segments[patternIndex] == "**")
            {
                recursivePattern = patternIndex++;
                recursivePath = pathIndex;
            }
            else if (patternIndex < _segments.Length
                && FileSystemName.MatchesSimpleExpression(_segments[patternIndex], path[pathIndex], ignoreCase: false))
            {
                patternIndex++;
                pathIndex++;
            }
            else if (recursivePattern >= 0)
            {
                // Retry the suffix after letting the last ** consume one more segment.
                patternIndex = recursivePattern + 1;
                pathIndex = ++recursivePath;
            }
            else
            {
                return false;
            }
        }

        if (descendant)
            return patternIndex < _segments.Length || recursivePattern >= 0;

        while (patternIndex < _segments.Length && _segments[patternIndex] == "**")
            patternIndex++;
        return patternIndex == _segments.Length;
    }
}
