using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using PclIO.Export;

namespace PclIO.CommandLine;

/// <summary>
/// Command line interface of PclIO: inspect, sample and export point cloud files.
/// </summary>
public static class Program
{
    /// <summary>Exit code: the command succeeded.</summary>
    public const int ExitOk = 0;

    /// <summary>Exit code: wrong command line (unknown option, missing or extra argument, invalid value, output refused).</summary>
    public const int ExitUsage = 1;

    /// <summary>Exit code: the input is missing, empty or cannot be read, or the output file cannot be written.</summary>
    public const int ExitFileNotFound = 2;

    /// <summary>Exit code: the input is corrupt, truncated or not supported.</summary>
    public const int ExitFormatError = 3;

    /// <summary>Exit code: unexpected internal failure.</summary>
    public const int ExitUnexpected = 4;

    private const long DefaultPointsLimit = 1000;
    private const int MaxPointSample = 1_000_000;

    private static readonly string[] PointsFormats = ["xyz", "pts", "json"];
    private static readonly string[] ExportFormats = ["las", "laz", "xyz", "pts", "ply", "pcd", "e57", "json", "scene"];

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // JSON has no NaN/Infinity literals; named literals keep the output valid instead of throwing.
    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private const string UsageText = """
        pclio - read, inspect and convert point cloud files

        Usage:
          pclio info <file> [--json]
          pclio scans <file> [--json]
          pclio points <file> [--scan <id>] [--limit <n> | --sample <n> [--seed <n>]] [--step <s>] [--bounds <box>] [--class <n>] [--format <xyz|pts|json>] [--no-transform] [--pts-signed-intensity]
          pclio export <input> <output> [--format <las|laz|xyz|pts|ply|pcd|e57|json|scene>] [--limit <n>] [--step <s>] [--bounds <box>] [--class <n>] [--no-transform] [--pts-signed-intensity] [--las14] [--las-scale <s>] [--las-offset <x,y,z>] [--las-rounding <historical|exact>] [--ply-ascii] [--pcd-ascii] [--pcd-double] [--pcd-rgba] [--e57-byte-intensity] [--force]
          pclio <input> [--json]               same as 'info'
          pclio <input> <output> [options]     same as 'export'
          pclio --help | -h
          pclio --version | -v

        Commands:
          info        Print format, file size, scan count, point count, bounds, coordinate system, metadata and warnings.
          scans       List the scans with point counts, available channels, bounds and translation.
          points      Print points to standard output. At most 1000 points unless --limit or --sample is given.
                      With --format xyz or pts the lines are the same as in the exported file.
          export      Write points to a file. The output is written to a temporary file next to the
                      target and moved into place when complete. Export refuses to write to the input
                      path and refuses to replace an existing file unless --force is given.

        Input formats (detected from the file signature, the extension or the folder layout):
          ASTM E57      by signature, any extension
          ReCap scan    by signature (.rcs)
          ReCap project a ZIP archive with the extension .rcp
          Leica scan    by signature and footer; extension used when the footer is unrecognised
          FARO scan     an OLE2 compound file with the extension .fls, or a folder with a FARO scan layout
          PinPoint      a JSON text file with the extension .smf or .srf, or a folder that holds
                        ScanProject.json, a .smf file or a .srf file
          EdgeWise      the extension .c3db or .c3ptx, or a text or tree signature in another file
          LAS           by signature (.las)
          PCD           by header structure (.pcd)
          PLY           by header structure (.ply)
          PTS           a line with the point count followed by point lines, or point lines with the extension .pts
          PTX           by header structure: grid dimensions, scanner pose and transformation matrix (.ptx)
          XYZ / text    delimited text point clouds with numeric coordinate lines or a column header (.xyz, .asc, .txt, .csv)
          SBF           Simple Binary Format with a companion header (.sbf, .sbf.data)
          3D Tiles      OGC 3D Tiles point clouds and glTF point primitives (.pnts, .glb, tileset.json)
          Potree        Potree octree point clouds (cloud.js, metadata.json, .hrc, .bin)
          LAZ           LASzip compressed LAS by signature and a valid LASzip record (.laz)
          COPC          Cloud Optimized Point Cloud, a LAS 1.4 copc record (.copc.laz)
          EPT           Entwine Point Tile datasets (ept.json, ept-hierarchy/, ept-data/)
          Leica PTG     by the PTG signature and magic, or a 'PTG index' header with the extension .ptg
          CC BIN        binary point cloud entities by the CCB2 signature (.bin)

        Output formats (--format, or the output extension; any other extension needs --format):
          las    ASPRS LAS 1.2, point data record format 2 (XYZ, intensity, RGB)
          xyz    ASCII lines "X Y Z", followed by "R G B" when the point has a colour, otherwise by the intensity when it has one
          pts    ASCII: a line with the point count, then "X Y Z intensity R G B" per point
          ply    PLY 1.0 vertices (binary little endian, or ASCII with --ply-ascii); optional RGBA, intensity, normals
          e57    ASTM E57 Cartesian scans (float64 XYZ, optional RGB and intensity)
          pcd    PCD 0.7 points (binary little endian, or ASCII with --pcd-ascii); optional colour, intensity, normals
          json   export: metadata and scans; with --limit also the first n points (--step and --no-transform are rejected)
                 points: one JSON object per line with x, y, z, intensity, r, g, b (null when the point lacks a value)
          scene  IOScene scene JSON (also inferred from the extension .scene.json): one element per scan, point geometry
                 in metres, scan properties as text. Per-point colour, intensity and classification are not part of
                 IOScene 0.1.0 and are reported on standard error. At most 1,000,000 points unless --limit is given;
                 --no-transform is rejected. Conversion notes and warnings go to standard error.
          las, xyz, pts, ply, pcd and the json export skip points with a NaN or infinite coordinate; the count is reported on
          standard error. 'points --format json' writes every point; such coordinates appear as the strings "NaN",
          "Infinity" and "-Infinity".
          PLY and PCD store normals when present; scene keeps them when every point of a scan has one.

        Options:
          --scan <id>       points only: read one scan by 0-based index, id or name (default: all scans)
          --limit <n>       Maximum number of points, an integer >= 1 (points: default 1000; export: default all)
          --step <s>        Subsampling step, an integer >= 1 (default 1)
          --bounds <box>    Inclusive minX,minY,minZ,maxX,maxY,maxZ in output coordinates
          --sample <n>      points only: choose up to n points uniformly after filters (1-1000000); scans the input
          --seed <n>        Signed integer seed for --sample (default: 0); opposite signs give the same sample
                            --sample cannot be combined with --limit
          --class <n>       Classification code 0-255 (unclassified points do not match)
                            Filters: points and LAS/LAZ/XYZ/PTS/PLY/PCD/E57 export
          --no-transform    Return coordinates as stored, without the scan transform
          --pts-signed-intensity  preserve source integers in -2048..2047 (PTS only)
          --las14           export LAS 1.4 point format 7 instead of LAS 1.2 (LAS and LAZ)
          --las-scale <s>   positive grid spacing in the units of the exported coordinates (LAS and LAZ, default 0.001)
          --las-offset <x,y,z>  coordinate origin in the units of the exported coordinates (LAS and LAZ, default axis minima)
          --las-rounding <historical|exact>  grid rounding of LAS and LAZ coordinates (default historical; exact rounds the stored scale and offset exactly)
          --ply-ascii       export PLY as ASCII instead of binary little endian
          --pcd-ascii       export PCD as ASCII instead of binary little endian
          --pcd-double      export PCD XYZ and normals as float64 (default float32)
          --pcd-rgba        retain alpha in a packed rgba field (default rgb)
          --e57-byte-intensity  quantize intensity to 256 levels per E57 scan
          --force           export only: replace an existing output file
          --json            info and scans: print JSON
          -h, --help        Show this help and exit
          -v, --version     Show the version and exit

        Exit codes (one line on standard error, no stack trace):
          0  success
          1  wrong command line: unknown option, missing or extra argument, invalid value, output refused
          2  input cannot be read (missing, empty or unreadable) or the output file cannot be written
          3  input is corrupt, truncated or unsupported
          4  unexpected internal failure
        """;

    /// <summary>Process entry point.</summary>
    /// <param name="args">Command line arguments.</param>
    /// <returns>The process exit code.</returns>
    public static int Main(string[] args)
    {
        return Run(args, Console.Out, Console.Error);
    }

    /// <summary>Runs the command line with the given arguments and writers.</summary>
    /// <param name="args">Command line arguments.</param>
    /// <param name="stdout">Receives normal output.</param>
    /// <param name="stderr">Receives error messages, one line each.</param>
    /// <returns>An exit code: <see cref="ExitOk"/>, <see cref="ExitUsage"/>, <see cref="ExitFileNotFound"/>, <see cref="ExitFormatError"/> or <see cref="ExitUnexpected"/>.</returns>
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        // The culture is only changed for the duration of the call, so callers such as tests keep theirs.
        var previousCulture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            return RunCommand(args, stdout, stderr);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    private static int RunCommand(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0)
        {
            stderr.WriteLine("error: no command given; run 'pclio --help'");
            return ExitUsage;
        }

        if (args.Contains("--help") || args.Contains("-h") || args[0].Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            stdout.WriteLine(UsageText);
            return ExitOk;
        }

        if (args.Contains("--version") || args.Contains("-v") || args[0].Equals("version", StringComparison.OrdinalIgnoreCase))
        {
            var version = typeof(Program).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(Program).Assembly.GetName().Version?.ToString()
                ?? "0.1.0";
            stdout.WriteLine($"pclio {version}");
            return ExitOk;
        }

        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "info" => RunInfo("info", args[1..], stdout),
                "scans" => RunScans(args[1..], stdout),
                "points" => RunPoints(args[1..], stdout, stderr),
                "export" => RunExport("export", args[1..], stdout, stderr),
                _ => RunDirect(args, stdout, stderr),
            };
        }
        catch (CliException ex)
        {
            return Fail(stderr, ex.ExitCode, ex.Message);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Fail(stderr, ExitFileNotFound, $"file or directory not found: {ex.Message}");
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or EndOfStreamException or JsonException or XmlException)
        {
            return Fail(stderr, ExitFormatError, $"input is corrupt, truncated or unsupported: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Also reached for a failed write of the output; the message names the file.
            return Fail(stderr, ExitFileNotFound, $"file cannot be read or written: {ex.Message}");
        }
        catch (Exception ex)
        {
            return Fail(stderr, ExitUnexpected, $"unexpected failure ({ex.GetType().Name}): {ex.Message}");
        }
    }

    // Names and messages come from file contents; control characters would reach the terminal as escape sequences.
    private static string Printable(string text)
    {
        if (!text.Any(char.IsControl)) return text;

        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsControl(c)) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static int Fail(TextWriter stderr, int exitCode, string message)
    {
        stderr.WriteLine($"error: {Printable(message.ReplaceLineEndings(" "))}");
        return exitCode;
    }

    private static int RunInfo(string command, string[] args, TextWriter stdout)
    {
        var parsed = Parse(command, args, [], ["--json"]);
        ExpectPositionals(command, parsed, 1, "<file>");
        string input = ResolveInput(parsed.Positionals[0]);

        using var doc = PclFile.Open(input);

        // Some formats count points on first access and can fail then; do it before any output is written.
        long totalPoints = doc.TotalPointCount;

        if (parsed.Flags.Contains("--json"))
        {
            var bounds = doc.OverallBounds;
            var payload = new
            {
                path = doc.FilePath,
                fileSize = doc.FileSize,
                kind = doc.Kind.ToString(),
                scanCount = doc.Scans.Count,
                totalPoints,
                bounds = bounds.IsEmpty ? null : new
                {
                    min = new[] { bounds.Min.X, bounds.Min.Y, bounds.Min.Z },
                    max = new[] { bounds.Max.X, bounds.Max.Y, bounds.Max.Z },
                    size = new[] { bounds.Size.X, bounds.Size.Y, bounds.Size.Z },
                },
                coordinateSystem = doc.CoordinateSystem,
                metadata = doc.Metadata,
                warnings = doc.Warnings,
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, IndentedJson));
            return ExitOk;
        }

        stdout.WriteLine($"File:       {doc.FilePath} ({doc.FileSize:N0} bytes)");
        stdout.WriteLine($"Format:     {doc.Kind}");
        stdout.WriteLine($"Scans:      {doc.Scans.Count:N0}");
        stdout.WriteLine($"Points:     {totalPoints:N0}");

        if (doc.OverallBounds.IsEmpty)
        {
            stdout.WriteLine("Bounds:     (empty)");
        }
        else
        {
            var b = doc.OverallBounds;
            stdout.WriteLine($"Bounds Min: [{b.Min.X:F3}, {b.Min.Y:F3}, {b.Min.Z:F3}]");
            stdout.WriteLine($"Bounds Max: [{b.Max.X:F3}, {b.Max.Y:F3}, {b.Max.Z:F3}]");
            stdout.WriteLine($"Extent:     dX={b.Size.X:F3} m, dY={b.Size.Y:F3} m, dZ={b.Size.Z:F3} m");
        }

        if (!string.IsNullOrWhiteSpace(doc.CoordinateSystem))
        {
            stdout.WriteLine($"CoordSys:   {Printable(doc.CoordinateSystem)}");
        }

        if (doc.Metadata.Count > 0)
        {
            stdout.WriteLine("Metadata:");
            foreach (var kvp in doc.Metadata)
            {
                stdout.WriteLine($"  {Printable(kvp.Key)}: {Printable(kvp.Value)}");
            }
        }

        if (doc.Warnings.Count > 0)
        {
            stdout.WriteLine($"Warnings ({doc.Warnings.Count}):");
            foreach (var w in doc.Warnings)
            {
                stdout.WriteLine($"  ! {Printable(w)}");
            }
        }

        return ExitOk;
    }

    private static int RunScans(string[] args, TextWriter stdout)
    {
        var parsed = Parse("scans", args, [], ["--json"]);
        ExpectPositionals("scans", parsed, 1, "<file>");
        string input = ResolveInput(parsed.Positionals[0]);

        using var doc = PclFile.Open(input);

        if (parsed.Flags.Contains("--json"))
        {
            var scansList = doc.Scans.Select((s, index) => new
            {
                index,
                id = s.Id,
                name = s.Name,
                pointCount = s.PointCount,
                hasColors = s.HasColors,
                hasIntensities = s.HasIntensities,
                hasNormals = s.HasNormals,
                bounds = s.Bounds.IsEmpty ? null : new
                {
                    min = new[] { s.Bounds.Min.X, s.Bounds.Min.Y, s.Bounds.Min.Z },
                    max = new[] { s.Bounds.Max.X, s.Bounds.Max.Y, s.Bounds.Max.Z },
                },
                properties = s.Properties,
            });
            stdout.WriteLine(JsonSerializer.Serialize(scansList, IndentedJson));
            return ExitOk;
        }

        // Counts that are decoded on first access can fail; take them before the first line is written.
        foreach (var scan in doc.Scans) _ = scan.PointCount;

        stdout.WriteLine($"Scans in {Printable(Path.GetFileName(doc.FilePath))} ({doc.Scans.Count}):");
        int idx = 0;
        foreach (var scan in doc.Scans)
        {
            stdout.WriteLine($"  [{idx}] \"{Printable(scan.Name)}\" (id: {Printable(scan.Id)})");
            stdout.WriteLine($"      Points:     {scan.PointCount:N0}");
            stdout.WriteLine($"      Channels:   color={scan.HasColors}, intensity={scan.HasIntensities}, normal={scan.HasNormals}");
            if (!scan.Bounds.IsEmpty)
            {
                stdout.WriteLine($"      Bounds:     min=[{scan.Bounds.Min.X:F2}, {scan.Bounds.Min.Y:F2}, {scan.Bounds.Min.Z:F2}], max=[{scan.Bounds.Max.X:F2}, {scan.Bounds.Max.Y:F2}, {scan.Bounds.Max.Z:F2}]");
            }
            if (!scan.Transform.IsIdentity)
            {
                var t = scan.Transform.Translation;
                stdout.WriteLine($"      Translation: [{t.X:F3}, {t.Y:F3}, {t.Z:F3}]");
            }
            idx++;
        }

        return ExitOk;
    }

    private static int RunPoints(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var parsed = Parse("points", args, ["--scan", "--limit", "--sample", "--seed", "--step", "--format", "--bounds", "--class"],
            ["--no-transform", "--pts-signed-intensity"]);
        ExpectPositionals("points", parsed, 1, "<file>");
        string format = ParseFormat(parsed, PointsFormats) ?? "xyz";
        bool signedPtsIntensity = SignedPtsIntensity(parsed, format);
        int? sampleSize = (int?)ParseCount(parsed, "--sample", MaxPointSample);
        if (sampleSize.HasValue && parsed.Values.ContainsKey("--limit"))
            throw Usage("--sample cannot be combined with --limit");
        int seed = 0;
        if (parsed.Values.TryGetValue("--seed", out string? seedText))
        {
            if (!sampleSize.HasValue)
                throw Usage("--seed requires --sample");
            if (!int.TryParse(seedText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out seed))
                throw Usage("--seed expects a signed 32-bit integer");
        }
        var options = BuildOptions(parsed, sampleSize.HasValue ? null : DefaultPointsLimit);
        string input = ResolveInput(parsed.Positionals[0]);

        using var doc = PclFile.Open(input, options);

        // The exporters take a document, so a single scan is presented as a one-scan view of it.
        PclDocument source = doc;
        if (parsed.Values.TryGetValue("--scan", out string? scanFilter))
        {
            var scan = FindScan(doc, scanFilter) ?? throw Usage($"scan '{scanFilter}' not found");
            source = new SingleScanDocument(doc, scan);
        }

        if (sampleSize is int count)
            source = new SampledDocument(source, SamplePoints(source.ReadAllPoints(options), count, seed));

        if (format == "json")
        {
            foreach (var pt in source.ReadAllPoints(options))
            {
                stdout.WriteLine(JsonSerializer.Serialize(new
                {
                    x = pt.X,
                    y = pt.Y,
                    z = pt.Z,
                    intensity = pt.Intensity,
                    r = pt.Color?.R,
                    g = pt.Color?.G,
                    b = pt.Color?.B,
                }, CompactJson));
            }
        }
        else
        {
            // The same writers as 'export', so both commands produce identical lines.
            long skipped;
            if (format == "pts")
                PclPtsExporter.Export(source, stdout, options, signedPtsIntensity, out skipped);
            else
                PclXyzExporter.Export(source, stdout, options, out skipped);

            ReportSkipped(stderr, skipped);
        }

        WriteDocumentWarnings(stderr, doc);
        return ExitOk;
    }

    private static List<(long Ordinal, PclPoint Point)> SamplePoints(IEnumerable<PclPoint> points, int count, int seed)
    {
        var random = new Random(seed);
        var selected = new List<(long Ordinal, PclPoint Point)>(Math.Min(count, 4096));
        long seen = 0;
        foreach (var point in points)
        {
            long slot = seen < count ? seen : random.NextInt64(seen + 1);
            if (slot < count)
            {
                if (seen < count) selected.Add((seen, point));
                else selected[(int)slot] = (seen, point);
            }
            seen++;
        }
        selected.Sort(static (a, b) => a.Ordinal.CompareTo(b.Ordinal));
        return selected;
    }

    private static bool SignedPtsIntensity(ParsedArgs parsed, string format)
    {
        bool enabled = parsed.Flags.Contains("--pts-signed-intensity");
        if (enabled && format != "pts")
            throw Usage("--pts-signed-intensity is only supported with PTS output");
        return enabled;
    }

    private static PclLasOptions ParseLasOptions(ParsedArgs parsed, string format)
    {
        var options = PclLasOptions.Default;
        bool las = format is "las" or "laz";
        if (parsed.Flags.Contains("--las14"))
        {
            if (!las) throw Usage("--las14 is only supported with --format las or laz");
            options = options with { Version = LasVersion.V14, PointFormat = 7 };
        }
        if (parsed.Values.TryGetValue("--las-scale", out string? scaleText))
        {
            if (!las) throw Usage("--las-scale is only supported with --format las or laz");
            if (!double.TryParse(scaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out double scale)
                || !double.IsFinite(scale) || scale <= 0)
                throw Usage("--las-scale expects a finite positive number");
            options = options with { Scale = scale };
        }
        if (parsed.Values.TryGetValue("--las-offset", out string? offsetText))
        {
            if (!las) throw Usage("--las-offset is only supported with --format las or laz");
            string[] fields = offsetText.Split(',');
            if (fields.Length != 3) throw Usage("--las-offset expects x,y,z");
            var values = new double[3];
            for (int i = 0; i < values.Length; i++)
                if (!double.TryParse(fields[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) || !double.IsFinite(values[i]))
                    throw Usage("--las-offset coordinates must be finite numbers");
            options = options with { Offset = new PclVector3(values[0], values[1], values[2]) };
        }
        if (parsed.Values.TryGetValue("--las-rounding", out string? roundingText))
        {
            if (!las) throw Usage("--las-rounding is only supported with --format las or laz");
            options = roundingText switch
            {
                "historical" => options with { Rounding = LasGridRounding.Historical },
                "exact" => options with { Rounding = LasGridRounding.Exact },
                _ => throw Usage("--las-rounding expects historical or exact"),
            };
        }
        return options;
    }

    private static int RunExport(string command, string[] args, TextWriter stdout, TextWriter stderr)
    {
        var parsed = Parse(command, args, ["--format", "--limit", "--step", "--bounds", "--class", "--las-scale", "--las-offset", "--las-rounding"],
            ["--no-transform", "--force", "--pts-signed-intensity", "--las14", "--ply-ascii", "--pcd-ascii", "--pcd-double", "--pcd-rgba", "--e57-byte-intensity"]);
        ExpectPositionals(command, parsed, 2, "<input> <output>");

        string outputArg = parsed.Positionals[1];
        string format = ParseFormat(parsed, ExportFormats) ?? FormatFromExtension(outputArg);
        bool signedPtsIntensity = SignedPtsIntensity(parsed, format);
        var options = BuildOptions(parsed, defaultLimit: null);

        var lasOptions = ParseLasOptions(parsed, format);

        if (parsed.Flags.Contains("--ply-ascii") && format != "ply")
            throw Usage("--ply-ascii is only supported with --format ply");

        if (parsed.Flags.Contains("--pcd-ascii") && format != "pcd")
            throw Usage("--pcd-ascii is only supported with --format pcd");

        if (parsed.Flags.Contains("--pcd-double") && format != "pcd")
            throw Usage("--pcd-double is only supported with --format pcd");

        if (parsed.Flags.Contains("--pcd-rgba") && format != "pcd")
            throw Usage("--pcd-rgba is only supported with --format pcd");

        if (parsed.Flags.Contains("--e57-byte-intensity") && format != "e57")
            throw Usage("--e57-byte-intensity is only supported with --format e57");

        if (format == "json")
        {
            // The JSON exporter builds its own read options and takes an int point limit.
            if (options.Bounds.HasValue || options.Classification.HasValue)
                throw Usage("--bounds and --class are not supported with --format json");
            if (parsed.Values.ContainsKey("--step") || parsed.Flags.Contains("--no-transform"))
                throw Usage("--step and --no-transform are not supported with --format json");
            if (options.MaxPoints > int.MaxValue)
                throw Usage($"--limit for --format json must not exceed {int.MaxValue}");
        }

        if (format == "scene" && parsed.Flags.Contains("--no-transform"))
            throw Usage("--no-transform is not supported with --format scene; the scene holds one transformed coordinate space");

        // A scene is keyed by its dataset folder, so check and open the folder PclSceneReader.Read(path) would.
        string inputArg = parsed.Positionals[0];
        string input = ResolveInput(format == "scene" ? PclIO.Scene.PclSceneReader.DatasetInput(inputArg) : inputArg);
        string output = FullPath(outputArg, "output");
        if (format == "laz" && output.EndsWith(".copc.laz", StringComparison.OrdinalIgnoreCase))
            throw Usage("this exporter writes LAZ, not COPC; use a .laz output name that does not end in .copc.laz");
        // Readers pick the LAZ decoder from the file name, so an explicit --format laz needs a .laz name to reopen.
        if (format == "laz" && !output.EndsWith(".laz", StringComparison.OrdinalIgnoreCase))
            throw Usage($"LAZ output must have a .laz file name so it can be read back: {outputArg}");

        // Compare where the paths really lead, so links and junctions cannot hide that the output is the input.
        string inputId = ResolveIdentity(input);
        string outputId = ResolveIdentity(output);
        if (string.Equals(inputId, outputId, PathComparison))
            throw Usage("output path is the same as the input path");
        if (Directory.Exists(input) && IsInside(outputId, inputId))
            throw Usage("output path is inside the input directory");
        if (Directory.Exists(output))
            throw Usage($"output path is a directory: {outputArg}");

        // An invalid name, or on Windows a ':' that would name a data stream, fails only at the write and may leave an entry behind.
        if (Path.GetFileName(output).AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw Usage($"output file name is not valid: {outputArg}");

        // A device name such as NUL has no containing folder, so it cannot be written through a temporary file.
        string? dir = Path.GetDirectoryName(output);
        if (string.IsNullOrEmpty(dir))
            throw Usage($"output must be a regular file path: {outputArg}");
        if (!Directory.Exists(dir))
            throw Usage($"output directory does not exist: {dir}");
        if (File.Exists(output) && !parsed.Flags.Contains("--force"))
            throw Usage($"output file already exists (use --force to replace it): {outputArg}");

        // Spellings that the path comparison above cannot resolve, such as the verbatim and device prefixes and administrative shares.
        if (File.Exists(input) && File.Exists(output) && FileIdentity.IsSameFile(input, output))
            throw Usage("output path is the same as the input path");

        using var doc = PclFile.Open(input, options);

        long count;
        long skipped = 0;
        string label;
        bool force = parsed.Flags.Contains("--force");
        switch (format)
        {
            case "las":
                label = "ASPRS LAS";
                count = WriteThroughTempFile(output, stderr, force,
                    fs => PclLasExporter.Export(doc, fs, options, lasOptions, out skipped));
                break;
            case "laz":
                label = "LASzip compressed LAS";
                count = WriteThroughTempFile(output, stderr, force,
                    fs => PclLazExporter.Export(doc, fs, options, lasOptions, out skipped));
                break;
            case "ply":
                label = "PLY";
                var encoding = parsed.Flags.Contains("--ply-ascii") ? PclPlyEncoding.Ascii : PclPlyEncoding.BinaryLittleEndian;
                count = WriteThroughTempFile(output, stderr, force, fs =>
                {
                    long n = PclPlyExporter.Export(doc, fs, options, encoding, out long s);
                    skipped = s;
                    return n;
                });
                break;
            case "pcd":
                label = "PCD";
                var pcdEncoding = parsed.Flags.Contains("--pcd-ascii") ? PclPcdEncoding.Ascii : PclPcdEncoding.BinaryLittleEndian;
                bool doublePrecision = parsed.Flags.Contains("--pcd-double");
                bool includeAlpha = parsed.Flags.Contains("--pcd-rgba");
                count = WriteThroughTempFile(output, stderr, force, fs =>
                {
                    long n = PclPcdExporter.Export(doc, fs, options, pcdEncoding, doublePrecision, includeAlpha, out long s);
                    skipped = s;
                    return n;
                });
                break;
            case "e57":
                label = "ASTM E57";
                count = WriteThroughTempFile(output, stderr, force, fs =>
                {
                    long n = PclE57Exporter.Export(doc, fs, options, parsed.Flags.Contains("--e57-byte-intensity"), out long s);
                    skipped = s;
                    return n;
                });
                break;
            case "json":
                label = "JSON";
                int? jsonLimit = options.MaxPoints.HasValue ? (int)options.MaxPoints.Value : null;
                count = WriteThroughTempFile(output, stderr, force, fs => WriteText(fs, sw =>
                {
                    long n = PclJsonExporter.Export(doc, sw, true, jsonLimit, out long s);
                    skipped = s;
                    return n;
                }));
                break;
            case "pts":
                label = "PTS";
                count = WriteThroughTempFile(output, stderr, force, fs => WriteText(fs, sw =>
                {
                    long n = PclPtsExporter.Export(doc, sw, options, signedPtsIntensity, out long s);
                    skipped = s;
                    return n;
                }));
                break;
            case "scene":
                label = "IOScene JSON";
                // Dataset readers can store a manifest path instead of the folder supplied by the caller.
                // Use the folder name as the scene key, as PclSceneReader.Read(path) does.
                string? folderKey = Directory.Exists(input) ? Path.GetFileName(Path.TrimEndingDirectorySeparator(input)) : null;
                var sceneOptions = new PclIO.Scene.PclSceneOptions
                {
                    ModelKey = string.IsNullOrEmpty(folderKey) ? null : folderKey,
                    // Without --limit the adapter's own cap applies, so a huge cloud cannot fill the disk by accident.
                    MaxPoints = options.MaxPoints ?? PclIO.Scene.PclSceneOptions.Default.MaxPoints,
                    SubsampleStep = options.SubsampleStep,
                    Bounds = options.Bounds,
                    Classification = options.Classification,
                };
                count = WriteThroughTempFile(output, stderr, force, fs =>
                {
                    PclIO.Scene.PclSceneResult result = PclIO.Scene.PclSceneReader.Read(doc, sceneOptions);
                    foreach (IOScene.SceneDiagnostic d in result.Diagnostics)
                        stderr.WriteLine($"{(d.Severity == IOScene.SceneSeverity.Warning ? "warning" : "note")}: {d.Code}: {d.Message}");
                    IOScene.SceneJson.Write(result.Document, fs);
                    return result.PointCount;
                });
                break;
            default:
                label = "XYZ";
                count = WriteThroughTempFile(output, stderr, force, fs => WriteText(fs, sw =>
                {
                    long n = PclXyzExporter.Export(doc, sw, options, out long s);
                    skipped = s;
                    return n;
                }));
                break;
        }

        ReportSkipped(stderr, skipped);
        // The scene adapter reports the document's warnings among its diagnostics
        if (format != "scene") WriteDocumentWarnings(stderr, doc);
        stdout.WriteLine($"Exported {count:N0} points to {label} file '{outputArg}'");
        return ExitOk;
    }

    private static int RunDirect(string[] args, TextWriter stdout, TextWriter stderr)
    {
        // 'pclio <input> [--json]' is info; anything else is 'pclio <input> <output> [options]'.
        if (args.Skip(1).All(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase)))
            return RunInfo("info", args, stdout);

        return RunExport("export", args, stdout, stderr);
    }

    // After the output is written, so that warnings a read adds are there and a command error stays one line
    private static void WriteDocumentWarnings(TextWriter stderr, PclDocument doc)
    {
        foreach (string warning in doc.Warnings)
            stderr.WriteLine($"warning: {Printable(warning.ReplaceLineEndings(" "))}");
    }

    private static void ReportSkipped(TextWriter stderr, long skipped)
    {
        if (skipped > 0)
            stderr.WriteLine($"warning: skipped {skipped:N0} points with a NaN or infinite coordinate");
    }

    /// <summary>Returns the path with every link and junction on it (including its parent folders) followed, so aliases compare equal.</summary>
    private static string ResolveIdentity(string fullPath)
    {
        string path = Path.TrimEndingDirectorySeparator(fullPath);
        string? parent = Path.GetDirectoryName(path);
        if (parent is null)
            return path; // a filesystem root is never a link

        path = Path.Combine(ResolveIdentity(parent), Path.GetFileName(path));

        FileSystemInfo? info = Directory.Exists(path) ? (FileSystemInfo)new DirectoryInfo(path)
            : File.Exists(path) ? new FileInfo(path)
            : null;
        var target = info?.ResolveLinkTarget(returnFinalTarget: true);

        // The target may sit below another link; resolving it again ends because a final target is not a link.
        return target is null ? path : ResolveIdentity(target.FullName);
    }

    private static bool IsInside(string path, string directory)
    {
        string prefix = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, PathComparison);
    }

    private static long WriteText(Stream stream, Func<TextWriter, long> write)
    {
        using var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 65536, leaveOpen: true) { NewLine = "\n" };
        long count = write(writer);
        writer.Flush();
        return count;
    }

    /// <summary>Writes to a temporary file in the target folder and moves it into place, so a failure never leaves a partial output.</summary>
    private static long WriteThroughTempFile(string output, TextWriter stderr, bool overwrite, Func<Stream, long> write)
    {
        string dir = Path.GetDirectoryName(output) ?? throw Usage($"output must be a regular file path: {output}");
        string temp = Path.Combine(dir, $".{Path.GetFileName(output)}.{Path.GetRandomFileName()}.tmp");
        bool moved = false;
        try
        {
            long count;
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                count = write(fs);
            }

            File.Move(temp, output, overwrite);
            moved = true;
            return count;
        }
        finally
        {
            if (!moved)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    stderr.WriteLine($"warning: could not remove temporary file '{temp}': {ex.Message.ReplaceLineEndings(" ")}");
                }
            }
        }
    }

    private static PclScan? FindScan(PclDocument doc, string query)
    {
        if (int.TryParse(query, NumberStyles.None, CultureInfo.InvariantCulture, out int idx) && idx < doc.Scans.Count)
            return doc.Scans[idx];

        return doc.Scans.FirstOrDefault(s => s.Id.Equals(query, StringComparison.OrdinalIgnoreCase)
                                          || s.Name.Equals(query, StringComparison.OrdinalIgnoreCase));
    }

    private static PclReadOptions BuildOptions(ParsedArgs parsed, long? defaultLimit) => new()
    {
        MaxPoints = ParseCount(parsed, "--limit", long.MaxValue) ?? defaultLimit,
        SubsampleStep = (int)(ParseCount(parsed, "--step", int.MaxValue) ?? 1),
        ApplyTransform = !parsed.Flags.Contains("--no-transform"),
        Bounds = ParseBounds(parsed),
        Classification = ParseClass(parsed),
    };

    private static PclBounds? ParseBounds(ParsedArgs parsed)
    {
        if (!parsed.Values.TryGetValue("--bounds", out string? text)) return null;
        var fields = text.Split(',');
        var values = new double[6];
        if (fields.Length != 6)
            throw Usage("--bounds expects minX,minY,minZ,maxX,maxY,maxZ");
        for (int i = 0; i < values.Length; i++)
            if (!double.TryParse(fields[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) || !double.IsFinite(values[i]))
                throw Usage("--bounds coordinates must be finite numbers");
        var box = new PclBounds(new(values[0], values[1], values[2]), new(values[3], values[4], values[5]));
        if (box.IsEmpty) throw Usage("--bounds minima must not exceed maxima");
        return box;
    }

    private static byte? ParseClass(ParsedArgs parsed)
    {
        if (!parsed.Values.TryGetValue("--class", out string? text)) return null;
        if (!byte.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out byte value))
            throw Usage("--class expects an integer from 0 to 255");
        return value;
    }

    private static long? ParseCount(ParsedArgs parsed, string option, long max)
    {
        if (!parsed.Values.TryGetValue(option, out string? text))
            return null;

        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value) || value < 1 || value > max)
            throw Usage($"invalid value '{text}' for {option}: expected an integer from 1 to {max}");

        return value;
    }

    private static string? ParseFormat(ParsedArgs parsed, string[] allowed)
    {
        if (!parsed.Values.TryGetValue("--format", out string? text))
            return null;

        string format = text.ToLowerInvariant();
        if (!allowed.Contains(format))
            throw Usage($"unknown format '{text}' for --format; expected one of: {string.Join(", ", allowed)}");

        return format;
    }

    private static string FormatFromExtension(string outputPath)
    {
        if (outputPath.EndsWith(".scene.json", StringComparison.OrdinalIgnoreCase))
            return "scene";

        string ext = Path.GetExtension(outputPath).TrimStart('.').ToLowerInvariant();
        if (!ExportFormats.Contains(ext))
            throw Usage($"cannot infer the output format from '{outputPath}'; use --format <{string.Join('|', ExportFormats)}>");

        return ext;
    }

    /// <summary>Returns the full path of an existing, non-empty input file or an existing input directory.</summary>
    private static string ResolveInput(string path)
    {
        string full = FullPath(path, "input");
        if (File.Exists(full))
        {
            // A link reports its own size on some systems, so the emptiness is judged on the file it leads to.
            var info = new FileInfo(full);
            var target = info.ResolveLinkTarget(returnFinalTarget: true) as FileInfo ?? info;
            if (target.Length == 0)
                throw new CliException(ExitFileNotFound, $"input file is empty: {path}");
        }
        else if (!Directory.Exists(full))
        {
            throw new CliException(ExitFileNotFound, $"input not found: {path}");
        }

        return full;
    }

    private static string FullPath(string path, string role)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw Usage($"invalid {role} path '{path}': {ex.Message}");
        }
    }

    private static CliException Usage(string message) => new(ExitUsage, message);

    private static void ExpectPositionals(string command, ParsedArgs parsed, int expected, string syntax)
    {
        if (parsed.Positionals.Count < expected)
            throw Usage($"'{command}' needs {syntax}");
        if (parsed.Positionals.Count > expected)
            throw Usage($"'{command}' got an unexpected argument: {parsed.Positionals[expected]}");
    }

    /// <summary>Splits arguments into positionals, flags and options with values; anything else that starts with '-' is rejected.</summary>
    private static ParsedArgs Parse(string command, string[] args, string[] valueOptions, string[] flagOptions)
    {
        var parsed = new ParsedArgs();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Length < 2 || arg[0] != '-')
            {
                parsed.Positionals.Add(arg);
                continue;
            }

            string? flag = flagOptions.FirstOrDefault(o => o.Equals(arg, StringComparison.OrdinalIgnoreCase));
            if (flag != null)
            {
                if (!parsed.Flags.Add(flag))
                    throw Usage($"option '{flag}' given more than once");
                continue;
            }

            string? option = valueOptions.FirstOrDefault(o => o.Equals(arg, StringComparison.OrdinalIgnoreCase));
            if (option == null)
                throw Usage($"unknown option '{arg}' for '{command}'");

            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw Usage($"option '{option}' needs a value");

            if (!parsed.Values.TryAdd(option, args[++i]))
                throw Usage($"option '{option}' given more than once");
        }

        return parsed;
    }

    private sealed class ParsedArgs
    {
        public List<string> Positionals { get; } = [];

        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A view of one scan of an open document; it owns nothing and is never disposed separately.</summary>
    private sealed class SingleScanDocument(PclDocument source, PclScan scan) : PclDocument(source.FilePath, source.FileSize)
    {
        public override PclFileKind Kind => source.Kind;

        public override IReadOnlyList<PclScan> Scans { get; } = [scan];
    }

    // PTS enumerates twice to write its count. Both passes must use the same sample without rescanning the source.
    private sealed class SampledDocument(PclDocument source, List<(long Ordinal, PclPoint Point)> points)
        : PclDocument(source.FilePath, source.FileSize)
    {
        public override PclFileKind Kind => source.Kind;
        public override IReadOnlyList<PclScan> Scans => source.Scans;
        public override IEnumerable<PclPoint> ReadAllPoints(PclReadOptions? options = null) =>
            points.Select(entry => entry.Point);
    }

    private sealed class CliException(int exitCode, string message) : Exception(message)
    {
        public int ExitCode { get; } = exitCode;
    }
}
