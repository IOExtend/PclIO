using System.Text;
using PclIO.Formats.Pcd;
using Xunit;

namespace PclIO.Tests;

public sealed class PcdPrecisionTests
{
    [Theory]
    [InlineData("16777217", 16777216f)]
    [InlineData("1.0000000596046448", 1.00000011920928955078125f)]
    [InlineData("3.4028235e38", float.MaxValue)]
    public void AsciiUsesDeclaredFloatingPointPrecision(string x, float expected)
    {
        using var dir = new TempDirectory();
        using var doc = OpenAscii(dir, $"{x} 0.1 16777217.125 0.1 -0.2 0.3\n");

        var point = Assert.Single(doc.ReadAllPoints());
        Assert.Equal(new PclVector3(expected, (double)0.1f, 16777217.125), point.Position);
        Assert.Equal(new PclVector3((double)0.1f, (double)-0.2f, 0.3), point.Normal);
    }

    [Theory]
    [InlineData("4e38")]
    [InlineData("-4e38")]
    public void AsciiRejectsFloatOverflow(string x)
    {
        using var dir = new TempDirectory();
        using var doc = OpenAscii(dir, $"{x} 0 0 0 0 1\n");

        Assert.Throws<InvalidDataException>(() => doc.ReadAllPoints().ToArray());
    }

    [Theory]
    [InlineData("nan")]
    [InlineData("+inf")]
    [InlineData("-Infinity")]
    public void AsciiSkipsNonFinitePositions(string x)
    {
        using var dir = new TempDirectory();
        using var doc = OpenAscii(dir, $"{x} 0 0 0 0 1\n");

        Assert.Empty(doc.ReadAllPoints());
    }

    [Theory]
    [InlineData("ascii", 'U')]
    [InlineData("ascii", 'F')]
    [InlineData("binary", 'U')]
    [InlineData("binary", 'F')]
    [InlineData("binary_compressed", 'U')]
    [InlineData("binary_compressed", 'F')]
    public void ReadPcdPreservesPackedRgbaAlpha(string encoding, char colorType)
    {
        using var dir = new TempDirectory();
        var colors = new List<PclColor> { new(17, 29, 43, 0), new(70, 80, 90, 64) };
        // FF A3 12 34 viewed as float32 is a signalling NaN. Binary colour must not quiet it.
        if (encoding != "ascii" || colorType == 'U')
            colors.Add(new PclColor(0xA3, 0x12, 0x34, 0xFF));
        var points = colors.Select((color, i) => new PcdSamplePoint(i + 1, 2, 3, Color: color)).ToArray();
        using var doc = PcdDocument.Open(dir.Write("alpha.pcd", SyntheticFixtures.CreateSyntheticPcd(points,
            fields: [("x", 4, 'F', 1), ("y", 4, 'F', 1), ("z", 4, 'F', 1), ("rgba", 4, colorType, 1)],
            data: encoding)));

        Assert.Equal(colors.Select(c => (PclColor?)c), doc.ReadAllPoints().Select(p => p.Color));
    }

    private static PcdDocument OpenAscii(TempDirectory dir, string body)
    {
        const string header = """
            VERSION .7
            FIELDS x y z normal_x normal_y normal_z
            SIZE 4 4 8 4 4 8
            TYPE F F F F F F
            COUNT 1 1 1 1 1 1
            WIDTH 1
            HEIGHT 1
            VIEWPOINT 0 0 0 1 0 0 0
            POINTS 1
            DATA ascii

            """;
        return PcdDocument.Open(dir.Write("precision.pcd", Encoding.ASCII.GetBytes(header + body)));
    }
}
