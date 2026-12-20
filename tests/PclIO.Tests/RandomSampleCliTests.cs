using System.Text.Json;
using PclIO.CommandLine;
using Xunit;

namespace PclIO.Tests;

public sealed class RandomSampleCliTests
{
    [Fact]
    public void Points_Samples_All_Matching_Points_And_Preserves_Source_Order()
    {
        using var dir = new TempDirectory();
        string scan = dir.Write("sample.las", SyntheticFixtures.CreateSyntheticLas(
            Enumerable.Range(0, 5000).Select(i => new LasSamplePoint(i, 0, 0, Classification: (byte)(i % 2))).ToArray()));
        int[] Sample(string seed)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            int exit = Program.Run(["points", scan, "--sample", "24", "--seed", seed,
                "--bounds", "250,0,0,4500,0,0", "--class", "1", "--format", "json"], output, error);
            Assert.True(exit == Program.ExitOk, error.ToString());
            return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line).GetProperty("x").GetInt32()).ToArray();
        }

        var first = Sample("23");
        Assert.Equal(24, first.Length);
        Assert.Equal(first, first.Distinct().Order().ToArray());
        Assert.All(first, x => { Assert.InRange(x, 251, 4499); Assert.Equal(1, x % 2); });
        Assert.Contains(first, x => x > 2500);
        Assert.Equal(first, Sample("23"));
        Assert.False(first.SequenceEqual(Sample("41")));
    }

    [Theory]
    [InlineData(4, 2)]
    [InlineData(10, 0)]
    public void Points_Sampling_Writes_An_Exact_Pts_Count_When_Underfilled(int lowerX, int count)
    {
        using var dir = new TempDirectory();
        string scan = dir.Write("short.xyz", System.Text.Encoding.UTF8.GetBytes("1 0 0\n4 0 0\n7 0 0\n"));
        using var output = new StringWriter();
        using var error = new StringWriter();
        int exit = Program.Run(["points", scan, "--sample", "12", "--bounds", $"{lowerX},0,0,20,0,0",
            "--format", "pts"], output, error);
        Assert.True(exit == Program.ExitOk, error.ToString());
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(count.ToString(System.Globalization.CultureInfo.InvariantCulture), lines[0]);
        Assert.Equal(count + 1, lines.Length);
    }

    [Fact]
    public void Points_Samples_PinPoint_Points_Beyond_The_Manifest_Count_With_And_Without_Bounds()
    {
        using var dir = new TempDirectory();
        byte[] bin = SyntheticFixtures.CreateSyntheticPinPointBin(
            Enumerable.Range(0, 10).Select(i => ((float)i, 0f, 0f)).ToArray());
        string manifest = SyntheticFixtures.PinPointManifest("Pos1", "h1", 3);
        string project = SyntheticFixtures.WritePinPointProject(dir, bin, manifest);

        int[] Sample(params string[] extra)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            int exit = Program.Run(["points", project, "--sample", "5", "--seed", "7", "--no-transform",
                "--format", "json", .. extra], output, error);
            Assert.True(exit == Program.ExitOk, error.ToString());
            return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line).GetProperty("x").GetInt32()).ToArray();
        }

        var all = Sample();
        Assert.Equal(5, all.Length);
        Assert.Equal(all, all.Distinct().Order().ToArray());
        Assert.All(all, x => Assert.InRange(x, 0, 9));

        // The filter wrapper clears the explicit limit, so the crop read must also run to the end of the channel.
        var cropped = Sample("--bounds", "5,0,0,9,0,0");
        Assert.Equal([5, 6, 7, 8, 9], cropped);
    }

    [Theory]
    [InlineData("--limit", "2", "--sample", "3")]
    [InlineData("--sample", "1000001", "--seed", "0")]
    [InlineData("--sample", "5", "--seed", "x")]
    [InlineData("--seed", "0", "--step", "2")]
    public void Points_Rejects_Ambiguous_Or_Unbounded_Sampling(string flag1, string value1, string flag2, string value2)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int exit = Program.Run(["points", "not-opened.xyz", flag1, value1, flag2, value2], output, error);
        Assert.Equal(Program.ExitUsage, exit);
        Assert.Empty(output.ToString());
    }
}
