using System.Text;
using PclIO.Formats.Ply;
using Xunit;

namespace PclIO.Tests;

public sealed class PlyPrecisionTests
{
    [Theory]
    [InlineData("float")]
    [InlineData("float32")]
    public void AsciiVertexUsesTheDeclaredFloatingPointPrecision(string singleType)
    {
        string header = $"""
            ply
            format ascii 1.0
            element vertex 1
            property {singleType} x
            property {singleType} y
            property double z
            property {singleType} nx
            property {singleType} ny
            property float64 nz
            end_header

            """;
        byte[] bytes = Encoding.ASCII.GetBytes(header + "16777217 0.1 16777217.125 0.1 -0.2 0.3\n");
        using var dir = new TempDirectory();
        using var doc = PlyDocument.Open(dir.Write("typed.ply", bytes));

        var point = Assert.Single(doc.ReadAllPoints());
        Assert.Equal(new PclVector3(16777216, (double)0.1f, 16777217.125), point.Position);
        Assert.Equal(new PclVector3((double)0.1f, (double)-0.2f, 0.3), point.Normal);
    }
}
