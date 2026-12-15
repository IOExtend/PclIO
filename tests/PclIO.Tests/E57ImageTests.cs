using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using PclIO.Formats.E57;
using Xunit;

namespace PclIO.Tests;

/// <summary>The images2D section of synthetic E57 files: representations, parameters, poses and blobs.</summary>
public sealed class E57ImageTests
{
    // The blob sections sit where E57Spec writes raw packets: physical offset 80 onwards, in the first page.
    private const int FirstBlob = 80;

    private static readonly byte[] Picture = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 5, 0xFF, 0xD9];
    private static readonly byte[] MaskPng = [0x89, (byte)'P', (byte)'N', (byte)'G', 9, 8, 7];

    private static byte[] BlobSection(byte[] content)
    {
        int length = (16 + content.Length + 3) & ~3;
        byte[] section = new byte[length];
        BinaryPrimitives.WriteUInt64LittleEndian(section.AsSpan(8), (ulong)length);
        content.CopyTo(section, 16);
        return section;
    }

    private static string Blob(string name, int offset, int length) =>
        $"""<{name} type="Blob" fileOffset="{offset.ToString(CultureInfo.InvariantCulture)}" length="{length.ToString(CultureInfo.InvariantCulture)}"/>""";

    private static E57Document Open(TempDirectory dir, string images, byte[]? blobs = null)
    {
        var spec = new E57Spec
        {
            Points = [],
            RecordCount = 0,
            RawPackets = blobs ?? [],
            RootXml = $"""<images2D type="Vector" allowHeterogeneousChildren="1">{images}</images2D>""",
        };
        return E57Document.Open(dir.Write("images.e57", spec.Build()));
    }

    [Fact]
    public void Each_Representation_Is_Read_With_Its_Parameters()
    {
        byte[] picture = BlobSection(Picture);
        byte[] mask = BlobSection(MaskPng);
        int maskOffset = FirstBlob + picture.Length;
        string images = $"""
            <vectorChild type="Structure">
              <guid type="String">image-guid-1</guid><name type="String">front</name>
              <description type="String">cube face</description>
              <associatedData3DGuid type="String">scan-guid-001</associatedData3DGuid>
              <sensorVendor type="String">maker</sensorVendor><sensorModel type="String">model</sensorModel>
              <acquisitionDateTime type="Structure"><dateTimeValue type="Float">100</dateTimeValue></acquisitionDateTime>
              {E57Spec.DefaultPose}
              <pinholeRepresentation type="Structure">
                {Blob("jpegImage", FirstBlob, Picture.Length)}
                {Blob("imageMask", maskOffset, MaskPng.Length)}
                <imageWidth type="Integer">2000</imageWidth><imageHeight type="Integer">1000</imageHeight>
                <pixelWidth type="Float">1e-5</pixelWidth><pixelHeight type="Float">1e-5</pixelHeight>
                <focalLength type="Float">0.01</focalLength>
                <principalPointX type="Float">1000</principalPointX><principalPointY type="Float">500</principalPointY>
              </pinholeRepresentation>
            </vectorChild>
            <vectorChild type="Structure">
              <guid type="String">image-guid-2</guid>
              <sphericalRepresentation type="Structure">
                {Blob("pngImage", FirstBlob, Picture.Length)}
                <imageWidth type="Integer">360</imageWidth><imageHeight type="Integer">180</imageHeight>
                <pixelWidth type="Float">0.017453292519943295</pixelWidth><pixelHeight type="Float">0.017453292519943295</pixelHeight>
              </sphericalRepresentation>
            </vectorChild>
            <vectorChild type="Structure">
              <cylindricalRepresentation type="Structure">
                {Blob("jpegImage", FirstBlob, Picture.Length)}
                <imageWidth type="Integer">100</imageWidth><imageHeight type="Integer">50</imageHeight>
                <pixelWidth type="Float">0.01</pixelWidth><pixelHeight type="Float">0.02</pixelHeight>
                <principalPointY type="Float">25</principalPointY><radius type="Float">2</radius>
              </cylindricalRepresentation>
            </vectorChild>
            <vectorChild type="Structure">
              <guid type="String">image-guid-4</guid>
              <visualReferenceRepresentation type="Structure">
                {Blob("jpegImage", FirstBlob, Picture.Length)}
                <imageWidth type="Integer">64</imageWidth><imageHeight type="Integer">48</imageHeight>
              </visualReferenceRepresentation>
            </vectorChild>
            """;
        using var dir = new TempDirectory();
        using var doc = Open(dir, images, [.. picture, .. mask]);

        Assert.Equal(4, doc.Images.Count);
        Assert.Equal("4", doc.Metadata["ImageCount"]);

        var pinhole = doc.Images[0];
        Assert.Equal("image-guid-1", pinhole.Id);
        Assert.Equal("front", pinhole.Name);
        Assert.Equal("cube face", pinhole.Description);
        Assert.Equal("scan-guid-001", pinhole.AssociatedScanId);
        Assert.Equal(doc.Scans[0].Id, pinhole.AssociatedScanId);
        Assert.Equal("maker", pinhole.SensorVendor);
        Assert.Equal("model", pinhole.SensorModel);
        Assert.Null(pinhole.SensorSerialNumber);
        Assert.Equal(new E57DateTime(100), pinhole.AcquisitionTime);
        Assert.Equal(new PclVector3(1.5, 2.5, 3.5), pinhole.Transform.Translation);

        var p = pinhole.Representation!;
        Assert.Equal(E57ImageProjection.Pinhole, p.Projection);
        Assert.Equal(E57ImageFormat.Jpeg, p.Format);
        Assert.Equal(new E57BlobReference(FirstBlob, Picture.Length), p.Image);
        Assert.Equal(new E57BlobReference((ulong)maskOffset, MaskPng.Length), p.Mask);
        Assert.Equal((2000L, 1000L), (p.Width, p.Height));
        Assert.Equal(0.01, p.FocalLength);
        Assert.Equal((1000.0, 500.0), (p.PrincipalPointX!.Value, p.PrincipalPointY!.Value));
        Assert.Null(p.Radius);
        // A 20 mm wide sensor behind a 10 mm lens sees 90 degrees across.
        Assert.Equal(Math.PI / 2, p.HorizontalFieldOfView!.Value, 9);
        Assert.Equal(2 * Math.Atan(0.5), p.VerticalFieldOfView!.Value, 9);
        Assert.Equal(Picture, doc.ReadImage(pinhole));
        Assert.Equal(MaskPng, doc.ReadImageMask(pinhole));
        using var maskOutput = new MemoryStream();
        Assert.True(doc.TryCopyImageMaskTo(pinhole, maskOutput));
        Assert.Equal(MaskPng, maskOutput.ToArray());

        var spherical = doc.Images[1];
        var s = spherical.Representation!;
        Assert.Equal(E57ImageProjection.Spherical, s.Projection);
        Assert.Equal(E57ImageFormat.Png, s.Format);
        Assert.Null(s.FocalLength);
        Assert.Null(s.Mask);
        Assert.Equal(2 * Math.PI, s.HorizontalFieldOfView!.Value, 9);
        Assert.Equal(Math.PI, s.VerticalFieldOfView!.Value, 9);
        Assert.Null(doc.ReadImageMask(spherical));
        Assert.Equal(PclTransform.Identity, spherical.Transform);
        Assert.Null(spherical.AssociatedScanId);

        var cylindrical = doc.Images[2];
        Assert.Equal("image-3", cylindrical.Id);
        Assert.Equal("Image 3", cylindrical.Name);
        var c = cylindrical.Representation!;
        Assert.Equal(E57ImageProjection.Cylindrical, c.Projection);
        Assert.Equal(2.0, c.Radius);
        Assert.Equal(25.0, c.PrincipalPointY);
        Assert.Null(c.PrincipalPointX);
        Assert.Equal(1.0, c.HorizontalFieldOfView!.Value, 9);
        Assert.Null(c.VerticalFieldOfView);

        var visual = doc.Images[3].Representation!;
        Assert.Equal(E57ImageProjection.VisualReference, visual.Projection);
        Assert.Same(visual, doc.Images[3].VisualReferenceRepresentation);
        Assert.Equal((64L, 48L), (visual.Width, visual.Height));
        Assert.Null(visual.PixelWidth);
        Assert.Null(visual.HorizontalFieldOfView);
        Assert.Equal(Picture, doc.ReadImage(doc.Images[3]));
    }

    [Fact]
    public void Pinhole_Field_Of_View_Uses_Both_Sides_Of_The_Principal_Point()
    {
        string images = $"""
            <vectorChild type="Structure">
              <pinholeRepresentation type="Structure">
                {Blob("jpegImage", FirstBlob, Picture.Length)}
                <imageWidth type="Integer">2000</imageWidth><imageHeight type="Integer">1000</imageHeight>
                <pixelWidth type="Float">1e-5</pixelWidth><pixelHeight type="Float">1e-5</pixelHeight>
                <focalLength type="Float">0.01</focalLength>
                <principalPointX type="Float">500</principalPointX><principalPointY type="Float">250</principalPointY>
              </pinholeRepresentation>
            </vectorChild>
            """;
        using var dir = new TempDirectory();
        using var doc = Open(dir, images, BlobSection(Picture));

        var representation = Assert.IsType<E57ImageRepresentation>(Assert.Single(doc.Images).Representation);
        Assert.Equal(Math.Atan(0.5) + Math.Atan(1.5), representation.HorizontalFieldOfView!.Value, 9);
        Assert.Equal(Math.Atan(0.25) + Math.Atan(0.75), representation.VerticalFieldOfView!.Value, 9);
    }

    [Fact]
    public void A_Visual_Reference_And_Its_Mask_Are_Read_Alongside_The_Geometric_Picture()
    {
        byte[] preview = [.. MaskPng, 42];
        byte[] geometricBlob = BlobSection(Picture);
        byte[] previewBlob = BlobSection(preview);
        int previewOffset = FirstBlob + geometricBlob.Length;
        int maskOffset = previewOffset + previewBlob.Length;
        string images = $"""
            <vectorChild type="Structure">
              <visualReferenceRepresentation type="Structure">
                {Blob("pngImage", previewOffset, preview.Length)}
                {Blob("imageMask", maskOffset, MaskPng.Length)}
                <imageWidth type="Integer">1</imageWidth><imageHeight type="Integer">1</imageHeight>
              </visualReferenceRepresentation>
              <pinholeRepresentation type="Structure">
                {Blob("jpegImage", FirstBlob, Picture.Length)}
                <imageWidth type="Integer">1</imageWidth><imageHeight type="Integer">1</imageHeight>
                <pixelWidth type="Float">1e-5</pixelWidth><pixelHeight type="Float">1e-5</pixelHeight>
                <focalLength type="Float">0.01</focalLength>
                <principalPointX type="Float">0.5</principalPointX><principalPointY type="Float">0.5</principalPointY>
              </pinholeRepresentation>
            </vectorChild>
            """;
        using var dir = new TempDirectory();
        using var doc = Open(dir, images, [.. geometricBlob, .. previewBlob, .. BlobSection(MaskPng)]);

        var image = Assert.Single(doc.Images);
        Assert.Equal(E57ImageProjection.Pinhole, image.Representation?.Projection);
        Assert.Equal(E57ImageProjection.VisualReference, image.VisualReferenceRepresentation?.Projection);
        Assert.Equal(Picture, doc.ReadImage(image));
        Assert.Null(doc.ReadImageMask(image));
        Assert.Equal(preview, doc.ReadImage(image, E57ImageProjection.VisualReference));
        Assert.Equal(MaskPng, doc.ReadImageMask(image, E57ImageProjection.VisualReference));

        using var output = new MemoryStream();
        doc.CopyImageTo(image, output);
        Assert.Equal(Picture, output.ToArray());
        output.SetLength(0);
        doc.CopyImageTo(image, output, E57ImageProjection.VisualReference);
        Assert.Equal(preview, output.ToArray());
        output.SetLength(0);

        Assert.False(doc.TryCopyImageMaskTo(image, output));
        Assert.False(doc.TryCopyImageMaskTo(image, output, E57ImageProjection.Spherical));
        Assert.Throws<NotSupportedException>(() => doc.CopyImageTo(image, output, E57ImageProjection.Spherical));
        Assert.Empty(output.ToArray());
        Assert.True(doc.TryCopyImageMaskTo(image, output, E57ImageProjection.VisualReference));
        Assert.Equal(MaskPng, output.ToArray());
    }

    [Fact]
    public void A_Picture_Larger_Than_The_Array_Limit_Copies_To_A_NonSeekable_Stream()
    {
        byte[] picture = new byte[16 * 1024 * 1024 + 1];
        new Random(570).NextBytes(picture);
        string images = $"""
            <vectorChild type="Structure">
              <visualReferenceRepresentation type="Structure">
                {Blob("pngImage", FirstBlob, picture.Length)}
                <imageWidth type="Integer">1</imageWidth><imageHeight type="Integer">1</imageHeight>
              </visualReferenceRepresentation>
            </vectorChild>
            """;
        using var dir = new TempDirectory();
        using var doc = Open(dir, images, BlobSection(picture));
        using var hash = SHA256.Create();
        using var output = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        Assert.False(output.CanSeek);

        var image = Assert.Single(doc.Images);
        Assert.Throws<InvalidDataException>(() => doc.ReadImage(image));

        doc.CopyImageTo(image, output);
        output.FlushFinalBlock();
        Assert.Equal(SHA256.HashData(picture), hash.Hash);
    }

    [Fact]
    public void A_File_Without_Images_Lists_None()
    {
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("plain.e57", new E57Spec().Build()));

        Assert.Empty(doc.Images);
        Assert.False(doc.Metadata.ContainsKey("ImageCount"));
    }

    [Fact]
    public void An_Image_Without_A_Known_Representation_Lists_Without_One()
    {
        const string images = """
            <vectorChild type="Structure">
              <guid type="String">odd</guid>
              <panoramaOfTheFuture type="Structure"/>
            </vectorChild>
            """;
        using var dir = new TempDirectory();
        using var doc = Open(dir, images);

        var image = Assert.Single(doc.Images);
        Assert.Null(image.Representation);
        Assert.Null(doc.ReadImageMask(image));
        Assert.Throws<NotSupportedException>(() => doc.ReadImage(image));
    }

    [Theory]
    [InlineData("""fileOffset="abc" length="10" """)]
    [InlineData("""fileOffset="80" """)]
    [InlineData("""fileOffset="999999999" length="10" """)]
    public void An_Image_Blob_Without_A_Valid_Place_Is_Rejected(string attributes)
    {
        string images = $"""
            <vectorChild type="Structure">
              <visualReferenceRepresentation type="Structure"><jpegImage type="Blob" {attributes}/></visualReferenceRepresentation>
            </vectorChild>
            """;
        using var dir = new TempDirectory();

        Assert.Throws<InvalidDataException>(() => Open(dir, images));
    }

    [Fact]
    public void An_Image_Blob_Whose_Length_Disagrees_With_Its_Section_Is_Rejected_When_Read()
    {
        string images = $"""
            <vectorChild type="Structure">
              <visualReferenceRepresentation type="Structure">{Blob("jpegImage", FirstBlob, Picture.Length + 8)}</visualReferenceRepresentation>
            </vectorChild>
            """;
        using var dir = new TempDirectory();
        using var doc = Open(dir, images, [.. BlobSection(Picture), .. new byte[64]]);

        Assert.Throws<InvalidDataException>(() => doc.ReadImage(doc.Images[0]));
    }
}
