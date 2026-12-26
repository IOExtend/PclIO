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

        // Windows drops the spaces and dots that end a name, so such a name would open another entry, or none; it is
        // refused rather than read from the entry it would become
        if (names != Names.Legacy && OperatingSystem.IsWindows())
        {
            foreach (string part in relative.Split(Path.DirectorySeparatorChar))
            {
                if (part.Length > 0 && part is not ("." or "..") && (part[^1] == ' ' || part[^1] == '.'))
                    throw FormatError.Corrupted("referenced path has a name that ends in a space or a dot, which Windows does not keep.");
            }
        }

        string baseFull;
        string full;
        try
        {
            baseFull = Path.GetFullPath(rootDirectory);
            full = Path.GetFullPath(Path.Combine(Path.GetFullPath(baseDirectory), relative));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw FormatError.Corrupted("referenced path is not a valid path.");
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (allowRoot && Path.TrimEndingDirectorySeparator(full).Equals(Path.TrimEndingDirectorySeparator(baseFull), comparison))
            return full;

        if (!Path.EndsInDirectorySeparator(baseFull)) baseFull += Path.DirectorySeparatorChar;
        if (!full.StartsWith(baseFull, comparison))
            throw FormatError.Corrupted("referenced path resolves outside the project directory.");

        return full;
    }
}
