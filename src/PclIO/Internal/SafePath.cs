namespace PclIO.Internal;

/// <summary>
/// Resolves paths that come from file contents and rejects those that lexically leave their base directory.
/// Symbolic links and junctions inside the base directory are not resolved.
/// </summary>
internal static class SafePath
{
    private static readonly char[] ExtraInvalid = ['*', '?', ':'];

    /// <summary>
    /// Joins an untrusted relative path to <paramref name="baseDirectory"/> and returns the full path.
    /// Throws <see cref="InvalidDataException"/> when the input is empty, rooted, a UNC or device path,
    /// contains invalid characters, or resolves outside the base directory. The check is lexical; symbolic links are not followed.
    /// </summary>
    public static string Combine(string baseDirectory, string untrustedRelativePath) =>
        Combine(baseDirectory, baseDirectory, untrustedRelativePath, allowRoot: false);

    /// <summary>
    /// Joins an untrusted relative path that names a directory to <paramref name="baseDirectory"/>, and throws as
    /// <see cref="Combine(string, string)"/> does; the base directory itself, as <c>.</c> names it, is accepted too.
    /// Names follow the host's rules, as in <see cref="Combine(string, string, string)"/>, and as a local directory name it
    /// may hold a colon in any part off Windows.
    /// </summary>
    public static string CombineDirectory(string baseDirectory, string untrustedRelativePath) =>
        Combine(baseDirectory, baseDirectory, untrustedRelativePath, allowRoot: true, Names.LocalDirectory);

    /// <summary>
    /// Joins an untrusted relative path to <paramref name="baseDirectory"/>, which lies inside
    /// <paramref name="rootDirectory"/>, and throws as <see cref="Combine(string, string)"/> does when the result
    /// resolves outside <paramref name="rootDirectory"/>. A file in a subfolder may so refer to a sibling folder of the
    /// same dataset with <c>..</c>. Names follow the host's rules: on Windows <c>*</c>, <c>?</c> and <c>:</c> are refused
    /// as before, while elsewhere they are legal in a file name, as are a backslash and a name of spaces, and only a colon
    /// in the first part of the path, as a URI scheme or a drive letter has, is refused.
    /// </summary>
    public static string Combine(string rootDirectory, string baseDirectory, string untrustedRelativePath) =>
        Combine(rootDirectory, baseDirectory, untrustedRelativePath, allowRoot: false, Names.Reference);

    // Legacy: the rules of every OS at once. Reference: the host's rules, for a reference that may be a URI. LocalDirectory:
    // the host's rules, for a name that is only ever a local directory.
    private enum Names { Legacy, Reference, LocalDirectory }

    private static string Combine(string rootDirectory, string baseDirectory, string untrustedRelativePath, bool allowRoot, Names names = Names.Legacy)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootDirectory);
        ArgumentException.ThrowIfNullOrEmpty(baseDirectory);

        // Off Windows a host name is spelled as it will be opened: a backslash is a character of a name, and a name of
        // spaces is a name; on Windows both separators are alike. The legacy rules take any blank value for empty, and the
        // host's only an empty one, so a name of other spaces, such as a no-break space, is a name on Windows too
        bool posix = names != Names.Legacy && !OperatingSystem.IsWindows();
        if (names == Names.Legacy ? string.IsNullOrWhiteSpace(untrustedRelativePath) : string.IsNullOrEmpty(untrustedRelativePath))
            throw FormatError.Corrupted("referenced path is empty.");

        if (untrustedRelativePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw FormatError.Corrupted("referenced path contains invalid characters.");
        if (posix)
        {
            int separator = untrustedRelativePath.IndexOf('/');
            string first = separator < 0 ? untrustedRelativePath : untrustedRelativePath[..separator];
            if (names == Names.Reference && first.Contains(':'))
                throw FormatError.Corrupted("referenced path must be relative, not a URI or a drive path.");
        }
        else if (untrustedRelativePath.IndexOfAny(ExtraInvalid) >= 0)
        {
            throw FormatError.Corrupted("referenced path contains invalid characters.");
        }

        // A leading separator means rooted, UNC or device.
        string relative = posix
            ? untrustedRelativePath
            : untrustedRelativePath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

        if (relative[0] == Path.DirectorySeparatorChar || Path.IsPathRooted(relative))
            throw FormatError.Corrupted("referenced path must be relative.");

        bool windowsNames = names != Names.Legacy && OperatingSystem.IsWindows();
        string baseFull;
        string full;
        string from;
        try
        {
            baseFull = FullDirectory(rootDirectory);
            from = FullDirectory(baseDirectory);
            // On Windows a directory is resolved, and returned, with a separator after it, so its own last name keeps a
            // space or dot that ends it, as it does when a file inside it is opened
            string joined = Path.Combine(from, relative);
            if (windowsNames && names == Names.LocalDirectory && !Path.EndsInDirectorySeparator(joined)) joined += Path.DirectorySeparatorChar;
            full = Path.GetFullPath(joined);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw FormatError.Corrupted("referenced path is not a valid path.");
        }

        // Windows drops the spaces and dots that end the last name of a path it resolves, so a file whose name ends in
        // one would be read from another entry, or none: a path whose resolution drops them from any of its names is
        // refused, while a folder name inside the path, and any name under a verbatim folder, is kept as spelled and read
        // so. A name resolved to another spelling of the same entry, such as an 8.3 short name to its long name, is read
        if (windowsNames && !IsVerbatim(from) && DropsAnEndingSpaceOrDot(full, from, relative))
            throw FormatError.Corrupted("referenced path has a name that ends in a space or a dot, which Windows does not keep.");

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (allowRoot && Path.TrimEndingDirectorySeparator(full).Equals(Path.TrimEndingDirectorySeparator(baseFull), comparison))
            return full;

        if (!Path.EndsInDirectorySeparator(baseFull)) baseFull += Path.DirectorySeparatorChar;
        if (!full.StartsWith(baseFull, comparison))
            throw FormatError.Corrupted("referenced path resolves outside the project directory.");

        return full;
    }

    // A folder resolved with a separator after it, so its own last name keeps a space that ends it on Windows, as it does
    // when a file inside it is opened
    private static string FullDirectory(string directory) =>
        Path.GetFullPath(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar);

    // Only a \\?\ path keeps its names as spelled; Windows still drops an ending space or dot under a \\.\ device path
    private static bool IsVerbatim(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal);

    // Whether resolving a path changed one of its names that ends in a space or a dot, which is what Windows drops; a
    // short name never ends in either, so its expansion to the long name it stands for is not taken for a change. Case
    // is ignored, since expanding a short name below a folder also gives that folder its spelling on disk. A path with
    // no such name, the usual case, is told so by one pass over its characters
    private static bool DropsAnEndingSpaceOrDot(string resolved, string fullDirectory, string relative)
    {
        if (!HasNameEndingInSpaceOrDot(fullDirectory) && !HasNameEndingInSpaceOrDot(relative)) return false;

        // The names as spelled: the folder's, then the relative path's with only its . and .. parts resolved, as
        // Path.GetFullPath gives them when it changes no name; a .. never leaves the root. Empty parts, such as the one
        // after a drive root that keeps its separator, are no names, and are left out on both sides
        char separator = Path.DirectorySeparatorChar;
        string root = Path.GetPathRoot(fullDirectory) ?? "";
        int rootNames = root.Split(separator, StringSplitOptions.RemoveEmptyEntries).Length;
        var spelled = new List<string>(fullDirectory.Split(separator, StringSplitOptions.RemoveEmptyEntries));
        foreach (string part in relative.Split(separator).Where(part => part is not ("" or ".")))
        {
            if (part == "..")
            {
                if (spelled.Count > rootNames) spelled.RemoveAt(spelled.Count - 1);
                continue;
            }

            spelled.Add(part);
        }

        string[] resolvedNames = resolved.Split(separator, StringSplitOptions.RemoveEmptyEntries);
        if (resolvedNames.Length != spelled.Count) return true;
        for (int i = 0; i < spelled.Count; i++)
        {
            string name = spelled[i];
            if ((name.EndsWith(' ') || name.EndsWith('.')) && !name.Equals(resolvedNames[i], StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    // Whether a name in the path, other than . and .., ends in a space or a dot
    private static bool HasNameEndingInSpaceOrDot(ReadOnlySpan<char> path)
    {
        char separator = Path.DirectorySeparatorChar;
        while (!path.IsEmpty)
        {
            int end = path.IndexOf(separator);
            ReadOnlySpan<char> name = end < 0 ? path : path[..end];
            if (name.Length > 0 && name[^1] is ' ' or '.' && !(name is "." or "..")) return true;
            if (end < 0) break;
            path = path[(end + 1)..];
        }

        return false;
    }
}
