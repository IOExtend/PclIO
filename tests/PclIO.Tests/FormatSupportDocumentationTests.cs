using System.Globalization;
using PclIO.Formats.Leica;
using PclIO.Formats.Recap;
using Xunit;

namespace PclIO.Tests;

/// <summary>Keep the quick-reference table in step with the public format enumeration and selected reader limits.
/// FormatTests independently exercises point decoding, channel presence and placement for synthetic files.</summary>
public sealed class FormatSupportDocumentationTests
{
    private static string FindRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "PclIO.slnx")))
                return dir.FullName;
        throw new InvalidOperationException("Could not find the PclIO repository above the test binaries.");
    }

    private static Dictionary<PclFileKind, string[]> ReadMatrix()
    {
        string path = Path.Combine(FindRoot(), "docs", "format-support.md");
        return File.ReadLines(path)
            .Where(line => line.StartsWith("| `", StringComparison.Ordinal))
            .Select(line => line.Trim('|').Split('|').Select(cell => cell.Trim()).ToArray())
            .ToDictionary(cells => Enum.Parse<PclFileKind>(cells[0].Trim('`')));
    }

    [Fact]
    public void EveryReaderKindHasExactlyOneCompleteSupportRow()
    {
        var rows = ReadMatrix();
        Assert.Equal(Enum.GetValues<PclFileKind>().Where(kind => kind != PclFileKind.Unknown).Order(),
            rows.Keys.Order());

        foreach (string[] row in rows.Values)
        {
            Assert.Equal(9, row.Length);
            Assert.All(row, cell => Assert.False(string.IsNullOrWhiteSpace(cell)));
            Assert.Equal("Yes", row[2]);
            foreach (string channel in row[3..7])
                Assert.Contains(channel, new[] { "Yes", "Optional", "Optional (PNTS)", "—" });
        }
        string root = FindRoot();
        Assert.Contains("docs/format-support.md", File.ReadAllText(Path.Combine(root, "README.md")));
        Assert.Contains("href: format-support.md", File.ReadAllText(Path.Combine(root, "docs", "toc.yml")));
    }

    [Fact]
    public void DocumentedLimitsMatchReaderConstantsAndDefaults()
    {
        var rows = ReadMatrix();
        // Compare with the actual decoder's version and the options used by the reader.
        uint version = Assert.Single(RcsScanDocument.DecodedNodeLayoutVersions);
        Assert.Contains($"Container {version}.2;", rows[PclFileKind.RecapScan][8]);
        Assert.Contains($"RCS {version}.2", rows[PclFileKind.RecapProject][8]);
        Assert.Contains($"version {LgsxScan.Morton96Version}", rows[PclFileKind.LeicaLgsx][8]);
        Assert.Contains($"version {LgsxScan.Morton96Version}", rows[PclFileKind.LeicaLgs][8]);
        Assert.True(PclReadOptions.Default.ApplyTransform);

        double magnitude = PclReadOptions.Default.MaxCoordinateMagnitude!.Value;
        Assert.Contains($"limit {magnitude.ToString(CultureInfo.InvariantCulture)} ", rows[PclFileKind.PinPoint][8]);
        Assert.Equal(0.128 / 32768, PclReadOptions.Default.EdgeWiseCoordinateScale);
        Assert.Contains("0.128 / 32768", rows[PclFileKind.EdgeWise][8]);

        // These constraints are verified by the reader tests; keep the partial-support caveats explicit.
        Assert.Contains("point formats 0–10", rows[PclFileKind.Las][8]);
        Assert.Contains("formats 0–3", rows[PclFileKind.Laz][8]);
        Assert.Contains("6–10 (layered compressor 3, item version 3)", rows[PclFileKind.Laz][8]);
        Assert.Contains("item version 4", rows[PclFileKind.Laz][8]);
        Assert.Contains("formats 0–3 and 6–8 decompressed", rows[PclFileKind.Copc][8]);
        Assert.Contains("VIEWPOINT metadata only", rows[PclFileKind.Pcd][7]);
    }

    [Theory]
    [InlineData((byte)'X', PclFileKind.LeicaLgsx)]
    [InlineData((byte)'*', PclFileKind.LeicaLgs)]
    public void Leica_Container_Rows_Include_Optional_Normals(byte marker, PclFileKind kind)
    {
        using var directory = new TempDirectory();
        byte[] data = SyntheticFixtures.CreateSyntheticLgsx(
            withColorAndIntensity: true, extraPlanes: [[127], [0], [0]], containerMarker: marker);
        using var doc = LgsxDocument.Open(directory.Write("normals.lgs", data));
        Assert.Equal(kind, doc.Kind);
        Assert.True(Assert.Single(doc.Scans).HasNormals);
        Assert.Equal(new PclVector3(1, 0, 0), doc.ReadAllPoints().First().Normal);

        Assert.Equal("Optional", ReadMatrix()[kind][5]);
    }
}
