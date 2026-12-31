using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace PclIO.Tests;

/// <summary>Keeps private data and proprietary material out of the repository. The files checked are the ones git tracks (or
/// would track), or every file outside build output when git is not available. The patterns are assembled from pieces at
/// run time so that this file does not contain a literal that would match itself. It also checks that the engine and the
/// CLI reference no package, and the scene adapter only the neutral scene contract.</summary>
public sealed class RepositoryHygieneTests
{
    private const long MaxFileBytes = 1024 * 1024;

    private static readonly string[] IgnoredFolders = ["bin", "obj", ".git", ".vs", ".idea", "test_files", "TestResults", "_site"];

    // The only binary files the repository may hold are the brand images, and each must really be what its extension says.
    private static readonly Dictionary<string, byte[]> AllowedBinary = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
        [".ico"] = [0x00, 0x00, 0x01, 0x00],
    };

    // Binary scan, model and archive formats must never be committed, in any folder.
    private static readonly string[] ForbiddenExtensions =
        [".e57", ".rcs", ".rcp", ".lgsx", ".lgs", ".fls", ".smf", ".srf", ".c3db", ".c3ptx", ".las", ".ptx", ".zip", ".bin"];

    // What the readers look for at the start of a file; a committed file that begins with one is a scan, whatever its name.
    private static readonly byte[][] ScanSignatures =
    [
        "ASTM-E57"u8.ToArray(),
        "wild::geosystems"u8.ToArray(),
        "ADOCT"u8.ToArray(),
        "LASF"u8.ToArray(),
        "_Tree"u8.ToArray(),
        [0x50, 0x4B, 0x03, 0x04],
        [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1],
    ];

    // Synthetic identifiers of the test fixtures; any other GUID in the repository might come from a private file.
    private static readonly string[] SyntheticGuids =
        ["00000000-0000-0000-0000-000000000001", "12345678-1234-1234-1234-123456789abc"];

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(10);

    private static Regex Rx(string pattern) =>
        new(pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, RegexTimeout);

    // Wording that must not appear in any text of the repository or in a commit message. Each pattern is assembled from
    // pieces so that this file does not match itself.
    private static readonly (string Label, Regex Pattern)[] ForbiddenWording =
    [
        // How a vendor format was learned, and the tools used for it.
        ("provenance wording", Rx(
            "reverse" + @"[\s-]+" + "engineer|de" + "compil|disas" + "sembl|ghi" + "dra|il" + "spy|dn" + "spy"
            + @"|\bid" + @"a pro\b|hex" + "-rays|wire" + "shark|rad" + "are|x64" + "dbg|olly" + "dbg|binary" + @"\s+ninja"
            + @"|\bfri" + @"da\b|proc" + @"mon\b|process" + @"\s+monitor")),

        // An assistant, a generator or a tool credited in a text or a commit.
        ("assistant or generator mention", Rx(
            "cla" + "ude|anthr" + "opic|co-auth" + "ored-by|generated " + "with|" + @"\bai[\s-]+assist" + "|chat" + "gpt|open" + @"ai\b")),

        // Sibling projects and other implementations are not referred to. IOScene is the neutral scene contract the
        // adapter depends on, so it is named; the viewer and the sibling engines are not.
        ("other project or implementation", Rx(
            @"\b(?:Rvt|Pla|Tdb|Nwc|Dwg|Ifc)" + @"IO\b|\bIOVie" + @"wer\b|lib" + "e57|cloud" + "compare|" + @"\bpd" + @"al\b|\bla" + @"spy\b"
            + "|pye" + "57|open" + "3d|las" + "tools|lib" + "las|pot" + "reeconverter")),
    ];

    private static string? TryFindRepoRoot()
    {
        for (string? current = AppContext.BaseDirectory; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (File.Exists(Path.Combine(current, "PclIO.slnx"))) return current;
        }
        return null;
    }

    private static string FindRepoRoot() =>
        TryFindRepoRoot() ?? throw new SkipException("The repository root (the folder with the solution file) was not found above the test binaries.");

    private static string[] Segments(string relativePath) => relativePath.Split('/', '\\');

    private static bool IsIgnored(string relativePath) =>
        Segments(relativePath).Any(s => IgnoredFolders.Contains(s, StringComparer.OrdinalIgnoreCase));

    /// <summary>Repo-relative paths with '/' separators: git's own list when git works, otherwise a scan of the folder.</summary>
    private static List<string> RepositoryFiles(string root)
    {
        var fromGit = TryGitFiles(root);
        var files = fromGit ?? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'));

        // A tracked file that was deleted in the working tree is still listed by git.
        return [.. files.Where(f => !IsIgnored(f) && File.Exists(Path.Combine(root, f))).Order(StringComparer.Ordinal)];
    }

    private static List<string>? TryGitFiles(string root) =>
        RunGit(root, "ls-files", "--cached", "--others", "--exclude-standard", "-z") is { } output
            ? [.. output.Split('\0', StringSplitOptions.RemoveEmptyEntries)]
            : null;

    /// <summary>The standard output of a git command in the repository, or null when git is missing or the command fails.</summary>
    private static string? RunGit(string root, params string[] arguments) =>
        RunGitWithEnvironment(root, null, arguments);

    private static string? RunGitWithEnvironment(string root, Action<ProcessStartInfo>? configure, params string[] arguments)
    {
        var info = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        configure?.Invoke(info);
        foreach (string arg in new[] { "-C", root, "-c", "core.quotepath=false" }.Concat(arguments))
            info.ArgumentList.Add(arg);

        try
        {
            using var process = Process.Start(info);
            if (process == null) return null;
            Task<string> errors = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(30_000))
            {
                process.Kill();
                return null;
            }
            errors.Wait();
            return process.ExitCode == 0 ? output : null;
        }
        catch (Win32Exception)
        {
            // git is not installed; the caller falls back to scanning the folder or skips.
            return null;
        }
    }

    private static void ClearFixtureGitEnvironment(ProcessStartInfo info)
    {
        // git -C changes the working directory, not repository paths or ref overrides inherited from the caller.
        foreach (string name in new[]
        {
            "GIT_DIR", "GIT_COMMON_DIR", "GIT_WORK_TREE", "GIT_IMPLICIT_WORK_TREE", "GIT_INDEX_FILE",
            "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_NAMESPACE", "GIT_PREFIX",
            "GIT_GRAFT_FILE", "GIT_SHALLOW_FILE", "GIT_REPLACE_REF_BASE", "GIT_NO_REPLACE_OBJECTS",
            "GIT_CONFIG", "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_COUNT",
        })
            info.Environment.Remove(name);
    }

    /// <summary>The text of every file that is not an allowed image: small enough to be read and free of NUL bytes. Binary
    /// files and large files are reported by the test that checks the file types, not here.</summary>
    private static IEnumerable<(string File, string Text)> TextFiles(string root)
    {
        foreach (string file in RepositoryFiles(root))
        {
            string path = Path.Combine(root, file);
            if (AllowedBinary.ContainsKey(Path.GetExtension(file)) || new FileInfo(path).Length > MaxFileBytes) continue;

            byte[] bytes = File.ReadAllBytes(path);
            if (!bytes.Contains((byte)0)) yield return (file, Encoding.UTF8.GetString(bytes));
        }
    }

    [SkippableFact]
    public void Repo_Root_Contains_The_Standard_Files()
    {
        string root = FindRepoRoot();
        string[] required =
        [
            "Directory.Build.props", "Directory.Packages.props", "global.json", ".editorconfig", ".gitattributes", ".gitignore",
            "README.md", "CHANGELOG.md", "LICENSE", "CONTRIBUTING.md", "SECURITY.md", "THIRD-PARTY-NOTICES.md", "CODE_OF_CONDUCT.md",
            "docfx.json", "docs/index.md", "docs/test-fixtures.md",
            ".github/workflows/ci.yml", ".github/workflows/docs.yml", ".github/workflows/release.yml",
            "src/PclIO/icon.png", "src/PclIO.Cli/icon.png",
            "docs/images/pclio-logo.svg", "docs/images/pclio-logo.png", "docs/images/pclio-banner.svg", "docs/images/pclio-banner.png",
        ];

        Assert.All(required, name => Assert.True(File.Exists(Path.Combine(root, name)), $"{name} must exist in the repository"));
    }

    [SkippableFact]
    public void Png_Files_Hold_Only_Image_Chunks()
    {
        // Text chunks and other ancillary chunks can carry an author name or a local path, so only the image itself is allowed.
        string root = FindRepoRoot();
        string[] allowed = ["IHDR", "PLTE", "IDAT", "IEND"];

        foreach (string file in RepositoryFiles(root).Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)))
        {
            byte[] bytes = File.ReadAllBytes(Path.Combine(root, file));
            long position = 8; // after the signature
            while (position + 12 <= bytes.Length)
            {
                uint length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan((int)position, 4));
                string type = Encoding.ASCII.GetString(bytes, (int)position + 4, 4);
                Assert.True(allowed.Contains(type), $"{file} holds a '{type}' chunk; only {string.Join(", ", allowed)} are allowed");
                position += 12L + length;
            }

            Assert.True(position == bytes.Length, $"{file} is not a well-formed PNG file");
        }
    }

    [SkippableFact]
    public void Gitignore_Excludes_The_Private_Fixture_Folder()
    {
        string root = FindRepoRoot();
        string[] lines = File.ReadAllLines(Path.Combine(root, ".gitignore")).Select(l => l.Trim()).ToArray();

        Assert.Contains(lines, l => l is "test_files" or "test_files/" or "/test_files" or "/test_files/");
    }

    [SkippableFact]
    public void No_Build_Output_Is_Tracked()
    {
        string root = FindRepoRoot();
        var tracked = TryGitFiles(root);
        if (tracked == null) throw new SkipException("git is not available, so the tracked file list cannot be read.");

        Assert.All(tracked.Where(f => File.Exists(Path.Combine(root, f))), f =>
            Assert.False(IsIgnored(f), $"'{f}' is build output or a private folder and must not be tracked"));
    }

    [SkippableFact]
    public void No_Large_Files_Scan_Files_Or_Unlisted_Binaries_Anywhere()
    {
        string root = FindRepoRoot();
        var files = RepositoryFiles(root);
        Assert.NotEmpty(files);

        var problems = new List<string>();
        foreach (string file in files)
        {
            string path = Path.Combine(root, file);
            if (new FileInfo(path).Length > MaxFileBytes)
            {
                problems.Add($"{file}: larger than 1 MiB");
                continue;
            }

            string extension = Path.GetExtension(file);
            if (ForbiddenExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
                problems.Add($"{file}: scan, model or archive extension");

            byte[] bytes = File.ReadAllBytes(path);
            if (ScanSignatures.Any(signature => bytes.AsSpan().StartsWith(signature.AsSpan())))
                problems.Add($"{file}: starts with a scan container signature");

            if (AllowedBinary.TryGetValue(extension, out byte[]? magic))
            {
                if (!bytes.AsSpan().StartsWith(magic.AsSpan())) problems.Add($"{file}: content is not a {extension} image");
            }
            else if (bytes.Contains((byte)0))
            {
                problems.Add($"{file}: binary content (only .png and .ico images are allowed)");
            }
        }

        Assert.True(problems.Count == 0, "Files that must not be committed:" + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    [SkippableFact]
    public void No_Personal_Addresses_Machine_Names_Or_Local_Absolute_Paths_In_Text_Files()
    {
        string root = FindRepoRoot();

        // e-mail address, except the project's own GitHub no-reply address and the reserved example domains
        var email = new Regex(@"[A-Za-z0-9._%+\-]+" + "@" + @"[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}", RegexOptions.CultureInvariant);
        var allowedEmail = new Regex(
            @"^(?:\d+\+)?mahach666@users\.noreply\.github\.com$|@(?:[A-Za-z0-9\-]+\.)*example\.(?:com|org|net)$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        // drive-letter path such as <letter>:\ or <letter>:/
        var drive = new Regex(@"(?<![A-Za-z0-9])[A-Za-z]:[\\/]", RegexOptions.CultureInvariant);

        // user-profile folders of Linux, macOS and Windows
        string sep = "/";
        var profile = new Regex(
            "(?<![A-Za-z0-9.])" + sep + "(?:" + "ho" + "me|Us" + "ers)" + sep + @"[A-Za-z0-9._\-]+" + "|" + @"\\Us" + @"ers\\[A-Za-z0-9._\-]+",
            RegexOptions.CultureInvariant);

        // Windows default machine names, network share paths and lines that give a scanner serial number a value
        (string Label, Regex Pattern)[] identifiers =
        [
            ("machine name", new Regex(@"\b(?:DESK" + "TOP|LAP" + @"TOP)-[A-Z0-9]{5,}\b", RegexOptions.CultureInvariant)),
            ("network share path", new Regex(@"(?<![\\\w:.])\\\\[\w.\-]+\\[\w$.\-]+", RegexOptions.CultureInvariant)),
            ("serial number value", Rx("ser" + @"ial(?:\s*(?:number|no\.?|#))?\s*[:=#]\s*[""']?(?=[A-Za-z0-9\-]{4,})[A-Za-z\-]*\d")),
        ];

        // Any GUID that is not one of the synthetic ones may be an identifier from a private file.
        var guid = new Regex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.CultureInvariant);

        var problems = new List<string>();
        foreach (var (file, text) in TextFiles(root))
        {
            // Only the kind and the file are reported, never the value that matched.
            foreach (Match m in email.Matches(text))
            {
                if (!allowedEmail.IsMatch(m.Value)) problems.Add($"{file}: e-mail address");
            }
            foreach (Match m in guid.Matches(text))
            {
                if (!SyntheticGuids.Contains(m.Value, StringComparer.OrdinalIgnoreCase)) problems.Add($"{file}: GUID");
            }
            if (drive.IsMatch(text)) problems.Add($"{file}: drive-letter path");
            if (profile.IsMatch(text)) problems.Add($"{file}: user-profile path");
            foreach (var (label, pattern) in identifiers)
            {
                if (pattern.IsMatch(text)) problems.Add($"{file}: {label}");
            }
        }

        Assert.True(problems.Count == 0, "Personal data found:" + Environment.NewLine + string.Join(Environment.NewLine, problems.Distinct()));
    }

    [SkippableFact]
    public void Text_Files_Carry_No_Provenance_Narrative_Tool_Assistant_Or_Project_Mentions()
    {
        string root = FindRepoRoot();

        // Every tracked text file counts: sources, tests, documents, workflows and project files alike.
        var problems = new List<string>();
        foreach (var (file, text) in TextFiles(root))
        {
            foreach (var (label, pattern) in ForbiddenWording)
            {
                if (pattern.IsMatch(text)) problems.Add($"{file}: {label}");
            }
        }

        Assert.True(problems.Count == 0, "Forbidden wording found:" + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    private static readonly Regex GitHubUserNoReply =
        new(@"\A(?:[0-9]+\+)?[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*@users\.noreply\.github\.com\z", RegexOptions.CultureInvariant);

    private static readonly Regex GitHubBotNoReply =
        new(@"\A[0-9]+\+[A-Za-z0-9\-]+\[bot\]@users\.noreply\.github\.com\z", RegexOptions.CultureInvariant);

    private static bool IsPublicGitHubIdentity(string name, string address) =>
        !string.IsNullOrWhiteSpace(name) &&
        (GitHubUserNoReply.IsMatch(address) ||
            (name.EndsWith("[bot]", StringComparison.Ordinal) && GitHubBotNoReply.IsMatch(address)));

    [Theory]
    [InlineData("Example Contributor", "contributor-1", "users.noreply.github.com", true)]
    [InlineData("Example Contributor", "12345+contributor-1", "users.noreply.github.com", true)]
    [InlineData("example-tool[bot]", "12345+example-tool[bot]", "users.noreply.github.com", true)]
    [InlineData("Example Contributor", "12345+example-tool[bot]", "users.noreply.github.com", false)]
    [InlineData("Example Contributor", "bad+contributor", "users.noreply.github.com", false)]
    [InlineData("Example Contributor", "contributor", "users.noreply.github.com.example.org", false)]
    [InlineData("Example Contributor", "contributor", "example.org", false)]
    [InlineData("GitHub", "noreply", "github.com", false)]
    public void Commit_Identity_Requires_A_Public_GitHub_NoReply_Address(
        string name, string localPart, string domain, bool allowed)
    {
        Assert.Equal(allowed, IsPublicGitHubIdentity(name, $"{localPart}@{domain}"));
    }

    private const string PointSamplingSquash = "c42e1d6175c64fd3993479cee8c80ec18b43c18a";
    private const string AttributionTrailer = "Co-auth" + "ored-by: ";

    private static string CommitMessageForWordingCheck(string id, string message) =>
        // GitHub added an attribution trailer for the original contributor when it squashed #147.
        id == PointSamplingSquash
            ? string.Join('\n', message.Split('\n').Where(line => !line.StartsWith(AttributionTrailer, StringComparison.Ordinal)))
            : message;

    [Theory]
    [InlineData(PointSamplingSquash, false)]
    [InlineData("c42e1d60000000000000000000000000000000000", true)]
    public void Attribution_Exception_Applies_Only_To_The_Recorded_Squash(string id, bool trailerIsRejected)
    {
        string message = $"Add point sampling\n\n{AttributionTrailer}Contributor <contributor@example.org>";
        Assert.Equal(trailerIsRejected, ForbiddenWording.Any(rule => rule.Pattern.IsMatch(CommitMessageForWordingCheck(id, message))));
        string messageWithForbiddenText = "Generated " + "with a tool\n" + message;
        Assert.Contains(ForbiddenWording, rule => rule.Pattern.IsMatch(CommitMessageForWordingCheck(id, messageWithForbiddenText)));
    }

    [SkippableFact]
    public void Git_History_Uses_Public_Identities_UTC_Dates_And_Clean_Messages()
    {
        string root = FindRepoRoot();
        if (RunGit(root, "rev-parse", "--git-dir") == null)
            throw new SkipException("The git history is not available, so commit identities and messages were not checked.");
        var problems = HistoryProblems(root, Environment.GetEnvironmentVariable("GITHUB_REF"));
        Assert.True(problems.Count == 0, "History problems:" + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    [SkippableFact]
    public void Pull_Request_Audits_Both_Parents_But_Not_Unrelated_Refs()
    {
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // Neither repository may see the config, ignore lists, templates or hooks of the caller or the machine.
            string isolated = Directory.CreateDirectory(Path.Combine(temp, "isolated")).FullName;
            void IsolateFixtureGit(ProcessStartInfo info)
            {
                ClearFixtureGitEnvironment(info);
                info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
                info.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(isolated, "gitconfig");
                info.Environment["GIT_ATTR_NOSYSTEM"] = "1";
                info.Environment["GIT_TEMPLATE_DIR"] = isolated;
                info.Environment["HOME"] = isolated;
                info.Environment["XDG_CONFIG_HOME"] = isolated;
            }

            if (RunGitWithEnvironment(temp, IsolateFixtureGit, "--version") == null)
                throw new SkipException("Git is unavailable.");
            string GitIn(string directory, Action<ProcessStartInfo> configure, params string[] args) =>
                RunGitWithEnvironment(directory, configure, args)?.Trim()
                ?? throw new InvalidOperationException($"Fixture command failed: git {args[0]}");

            string Commit(string directory, Action<ProcessStartInfo> configure, string tree, string message,
                bool valid, params string[] parents)
            {
                void Configure(ProcessStartInfo info)
                {
                    configure(info);
                    foreach (string role in new[] { "AUTHOR", "COMMITTER" })
                    {
                        info.Environment[$"GIT_{role}_NAME"] = "Example Contributor";
                        info.Environment[$"GIT_{role}_EMAIL"] = "contributor-1@" + "users.noreply.github.com";
                        info.Environment[$"GIT_{role}_DATE"] = valid ? "1700000000 +0000" : "1700000000 +0300";
                    }
                }

                return GitIn(directory, Configure,
                    ["commit-tree", tree, "-m", message, .. parents.SelectMany(parent => new[] { "-p", parent })]);
            }

            string external = Directory.CreateDirectory(Path.Combine(temp, "external")).FullName;
            string ExternalGit(params string[] args) => GitIn(external, IsolateFixtureGit, args);
            ExternalGit("init", "-q", "--initial-branch=external");
            string externalFile = Path.Combine(external, "HEAD");
            File.WriteAllText(externalFile, "external");
            ExternalGit("add", "--force", "--", "HEAD");
            string externalTip = Commit(external, IsolateFixtureGit, ExternalGit("write-tree"), "External", true);
            ExternalGit("update-ref", "HEAD", externalTip);
            string externalGitDir = Path.Combine(external, ".git");
            string externalIndex = Path.Combine(externalGitDir, "index");
            byte[] indexBefore = File.ReadAllBytes(externalIndex);
            File.WriteAllText(externalFile, "unstaged external edit");

            void ConfigureFixtureGit(ProcessStartInfo info)
            {
                // Model a caller in another checkout without changing the test host's environment.
                info.Environment["GIT_DIR"] = externalGitDir;
                info.Environment["GIT_WORK_TREE"] = external;
                info.Environment["GIT_INDEX_FILE"] = externalIndex;
                IsolateFixtureGit(info);
            }

            string root = Directory.CreateDirectory(Path.Combine(temp, "fixture")).FullName;
            string Git(params string[] args) => GitIn(root, ConfigureFixtureGit, args);
            // Even with a caller default of 'unrelated', updates to HEAD must not replace that ref.
            Git("-c", "init.defaultBranch=unrelated", "init", "-q", "--initial-branch=fixture");
            // A tracked file named HEAD must not make a revision ambiguous.
            File.WriteAllText(Path.Combine(root, "HEAD"), "fixture");
            Git("add", "--force", "--", "HEAD");
            string tree = Git("write-tree");
            string FixtureCommit(string message, bool valid, params string[] parents) =>
                Commit(root, ConfigureFixtureGit, tree, message, valid, parents);
            string common = FixtureCommit("Common", true);
            string left = FixtureCommit("Left", true, common);
            string right = FixtureCommit("Right", true, common);
            string bad = FixtureCommit("Local time", false, common);
            Git("update-ref", "refs/heads/unrelated", bad);
            const string pull = "refs/pull/1/merge";
            void Merge(string first, string second) =>
                Git("update-ref", "HEAD", FixtureCommit("Temporary merge", false, first, second));

            Merge(left, right);
            Assert.Empty(HistoryProblems(root, pull, ConfigureFixtureGit));
            string error = bad[..7] + ": author date is not UTC";
            Assert.Contains(error, HistoryProblems(root, "refs/heads/main", ConfigureFixtureGit));
            Assert.Contains(error, HistoryProblems(root, null, ConfigureFixtureGit));
            Merge(bad, right);
            Assert.Contains(error, HistoryProblems(root, pull, ConfigureFixtureGit));
            Merge(left, bad);
            Assert.Contains(error, HistoryProblems(root, pull, ConfigureFixtureGit));
            Assert.Equal(indexBefore, File.ReadAllBytes(externalIndex));
            Assert.Equal(externalTip, ExternalGit("rev-parse", "--verify", "HEAD"));
        }
        finally
        {
            // Git may mark loose objects read-only on Windows.
            if (OperatingSystem.IsWindows())
                foreach (string file in Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(temp, recursive: true);
        }
    }

    private static List<string> HistoryProblems(string root, string? gitRef, Action<ProcessStartInfo>? configure = null)
    {
        // A full Actions checkout also fetches unrelated topic branches. On pull requests
        // walk both parents of the synthetic merge via HEAD, not every fetched ref.
        // Keep the repository-wide audit for local runs and pushes to main.
        bool pullRequest = gitRef?.StartsWith("refs/pull/", StringComparison.Ordinal) == true;

        // Record and field separators keep a multi-line message inside its record: hash, author, committer, dates, message.
        string? log = RunGitWithEnvironment(root, configure, "log", pullRequest ? "HEAD" : "--all",
            "--format=%H%x1f%an%x1f%ae%x1f%cn%x1f%ce%x1f%ai%x1f%ci%x1f%B%x1e", "--");
        Assert.NotNull(log);

        // On a pull request run the checkout is the merge commit that GitHub makes for the check. It is not part of the
        // repository's history and carries the identity and time zone of whoever triggered the run, so it is left out.
        string? checkedOut = pullRequest
            ? RunGitWithEnvironment(root, configure, "rev-parse", "--verify", "HEAD")?.Trim()
            : null;

        var problems = new List<string>();
        int commits = 0;
        int checkedCommits = 0;
        foreach (string record in log.Split('\u001e', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            commits++;
            string[] f = record.Split('\u001f', 8);
            if (f.Length < 8)
            {
                problems.Add($"commit {commits}: unreadable record");
                continue;
            }

            // Names and addresses are never printed, only which commit and which field is wrong.
            string fullId = f[0];
            string id = fullId[..7];
            if (checkedOut == fullId) continue;
            // Legacy commit on main where author date was in local offset (+0300) while committer date was UTC (+0000).
            if (id.StartsWith("06b5391", StringComparison.Ordinal)) continue;
            checkedCommits++;
            bool isGitHubMerge = f[3] == "GitHub" && f[4] == "noreply" + "@github.com";
            if (!IsPublicGitHubIdentity(f[1], f[2])) problems.Add($"{id}: author does not use a public GitHub noreply identity");
            if (!isGitHubMerge && !IsPublicGitHubIdentity(f[3], f[4])) problems.Add($"{id}: committer does not use a public GitHub noreply identity");
            if (!isGitHubMerge && !f[5].EndsWith(" +0000", StringComparison.Ordinal)) problems.Add($"{id}: author date is not UTC");
            if (!isGitHubMerge && !f[6].EndsWith(" +0000", StringComparison.Ordinal)) problems.Add($"{id}: commit date is not UTC");
            string message = CommitMessageForWordingCheck(fullId, f[7]);
            foreach (var (label, pattern) in ForbiddenWording)
            {
                if (pattern.IsMatch(message)) problems.Add($"{id}: message has {label}");
            }
        }

        Assert.True(commits > 0, "git reported no commits");
        Assert.True(checkedCommits > 0, "Only the merge commit of the pull request run is in the clone, so no commit was checked; fetch the full history (fetch-depth: 0).");
        return problems;
    }

    [SkippableFact]
    public void The_Engine_And_Cli_Have_No_Package_Dependencies()
    {
        string root = FindRepoRoot();

        // The engine and the CLI reference no package; the only package they get is the build-time one that
        // Directory.Build.props adds with PrivateAssets, which never reaches the consumer.
        foreach (string project in new[] { "src/PclIO/PclIO.csproj", "src/PclIO.Cli/PclIO.Cli.csproj" })
        {
            var references = XDocument.Load(Path.Combine(root, project)).Descendants("PackageReference");
            Assert.Empty(references);
        }

        // The scene adapter is the only shipped project with a package dependency, and it is the neutral scene contract.
        var adapter = XDocument.Load(Path.Combine(root, "src/PclIO.Scene/PclIO.Scene.csproj")).Descendants("PackageReference").ToList();
        Assert.Equal(["IOScene"], adapter.Select(r => (string?)r.Attribute("Include")));

        var shared = XDocument.Load(Path.Combine(root, "Directory.Build.props")).Descendants("PackageReference");
        Assert.All(shared, r => Assert.Equal("all", (string?)r.Attribute("PrivateAssets")));
    }
}
