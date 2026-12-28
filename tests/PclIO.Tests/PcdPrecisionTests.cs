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

    [Theory]
    [InlineData("ascii")]
    [InlineData("binary")]
    [InlineData("binary_compressed")]
    public void CountFieldsKeepTheirFirstValueAndDoNotShiftLaterChannels(string encoding)
    {
        using var dir = new TempDirectory();
        var normal = new PclVector3(0.125, -0.5, 0.75);
        var color = new PclColor(17, 29, 43, 64);
        var points = new[] { new PcdSamplePoint(2.25, -3, 7, Intensity: -2.5f, Color: color, Normal: normal),
            new PcdSamplePoint(8, 9, 10, Intensity: 3f, Color: new PclColor(1, 2, 3, 4), Normal: new PclVector3(1, 0, 0)) };
        byte[] bytes = SyntheticFixtures.CreateSyntheticPcd(points,
            fields: [("descriptor", 4, 'F', 11), ("z", 8, 'F', 3), ("_", 1, 'U', 3), ("y", 4, 'I', 2),
                ("rgba", 4, 'U', 1), ("x", 8, 'F', 2), ("intensity", 4, 'F', 2),
                ("normal_x", 4, 'F', 3), ("normal_y", 8, 'F', 1), ("normal_z", 4, 'F', 2)], data: encoding);
        using var doc = PcdDocument.Open(dir.Write("counts.pcd", bytes));

        var result = doc.ReadAllPoints().ToArray();
        Assert.Equal(2, result.Length);
        Assert.Equal(new PclPoint(new(2.25, -3, 7), Color: color, Intensity: -2.5f, Normal: normal), result[0]);
        Assert.Equal(new PclPoint(new(8, 9, 10), Color: new PclColor(1, 2, 3, 4), Intensity: 3f,
            Normal: new PclVector3(1, 0, 0), Index: 1), result[1]);
    }

    [Theory]
    [InlineData(" 1\t2  3\t 4 5 6  7\t", null)]
    [InlineData("1 2 3 4 5 6 7 8", "wrong number of values")]
    [InlineData("1 2 3 4 5 6", "wrong number of values")]
    [InlineData("1 2 3 4 bad 6 7", "not an integer")]
    [InlineData("1 2 3 4 256 6 7", "does not fit its field")]
    public void AsciiValidatesEveryIgnoredDescriptorElement(string row, string? error)
    {
        using var dir = new TempDirectory();
        string[] header = ["VERSION .7", "FIELDS x y z descriptor intensity", "SIZE 4 4 4 1 4",
            "TYPE F F F U F", "COUNT 1 1 1 3 1", "WIDTH 1", "HEIGHT 1", "VIEWPOINT 0 0 0 1 0 0 0",
            "POINTS 1", "DATA ascii"];
        using var doc = PcdDocument.Open(dir.Write("descriptor.pcd",
            SyntheticFixtures.CreatePcdFile(header, Encoding.ASCII.GetBytes(row))));
        if (error is not null)
        {
            Assert.Contains(error, Assert.Throws<InvalidDataException>(() => doc.ReadAllPoints().ToArray()).Message);
            return;
        }
        var point = Assert.Single(doc.ReadAllPoints());
        Assert.Equal(new PclVector3(1, 2, 3), point.Position);
        Assert.Equal(7f, point.Intensity);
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
