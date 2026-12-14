using System.Globalization;
using System.Xml.Linq;
using PclIO.Internal;

namespace PclIO.Formats.E57;

/// <summary>How the pixels of an E57 image map to directions in space.</summary>
public enum E57ImageProjection
{
    /// <summary>A picture for people to look at, with no geometry: it cannot be projected onto points.</summary>
    VisualReference,

    /// <summary>A central perspective camera with a focal length, pixel size and principal point. A cube map is six of these.</summary>
    Pinhole,

    /// <summary>An equirectangular panorama: each column is an azimuth step and each row an elevation step.</summary>
    Spherical,

    /// <summary>A cylinder of a given radius around the camera: columns are azimuth steps, rows are heights along its axis.</summary>
    Cylindrical,
}

/// <summary>The encoding of an E57 image blob.</summary>
public enum E57ImageFormat
{
    /// <summary>A JPEG file.</summary>
    Jpeg,

    /// <summary>A PNG file.</summary>
    Png,
}

/// <summary>Where an image or mask blob lies in the file, as the XML gives it.</summary>
/// <param name="FileOffset">Physical offset of the blob section.</param>
/// <param name="Length">Number of image bytes.</param>
public readonly record struct E57BlobReference(ulong FileOffset, long Length);

/// <summary>
/// One representation of an E57 image: the projection, the encoded picture, an
/// optional PNG mask and the projection parameters. Lengths are in metres and angles in radians, as the standard defines.
/// </summary>
public sealed class E57ImageRepresentation
{
    internal E57ImageRepresentation(E57ImageProjection projection, E57ImageFormat format, E57BlobReference image, E57BlobReference? mask,
        long width, long height, double? pixelWidth, double? pixelHeight, double? focalLength, double? principalPointX,
        double? principalPointY, double? radius)
    {
        Projection = projection;
        Format = format;
        Image = image;
        Mask = mask;
        Width = width;
        Height = height;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        FocalLength = focalLength;
        PrincipalPointX = principalPointX;
        PrincipalPointY = principalPointY;
        Radius = radius;
    }

    /// <summary>The projection the parameters describe.</summary>
    public E57ImageProjection Projection { get; }

    /// <summary>JPEG or PNG.</summary>
    public E57ImageFormat Format { get; }

    /// <summary>The encoded picture.</summary>
    public E57BlobReference Image { get; }

    /// <summary>A PNG mask of the same size, where non-zero pixels are valid; null when the file has none.</summary>
    public E57BlobReference? Mask { get; }

    /// <summary>Width of the picture in pixels.</summary>
    public long Width { get; }

    /// <summary>Height of the picture in pixels.</summary>
    public long Height { get; }

    /// <summary>
    /// Width of one pixel: metres on the sensor for a pinhole image, radians of azimuth for a spherical or cylindrical
    /// one. Null for a visual reference.
    /// </summary>
    public double? PixelWidth { get; }

    /// <summary>
    /// Height of one pixel: metres on the sensor for a pinhole image, metres along the axis for a cylindrical one,
    /// radians of elevation for a spherical one. Null for a visual reference.
    /// </summary>
    public double? PixelHeight { get; }

    /// <summary>Focal length of a pinhole camera in metres; null for other projections.</summary>
    public double? FocalLength { get; }

    /// <summary>Column of the principal point in pixels, for a pinhole image; null for other projections.</summary>
    public double? PrincipalPointX { get; }

    /// <summary>Row of the principal point in pixels, for a pinhole or cylindrical image; null for other projections.</summary>
    public double? PrincipalPointY { get; }

    /// <summary>Radius of the cylinder in metres, for a cylindrical image; null for other projections.</summary>
    public double? Radius { get; }

    /// <summary>
    /// The angle the picture covers across its width in radians: from the focal length for a pinhole image (π/2 for a
    /// cube face) and the width times the pixel angle for a spherical or cylindrical one (2π for a full panorama). Null
    /// when the parameters do not give it.
    /// </summary>
    public double? HorizontalFieldOfView => Projection switch
    {
        E57ImageProjection.Pinhole => PinholeFieldOfView(Width, PixelWidth, PrincipalPointX),
        E57ImageProjection.Spherical or E57ImageProjection.Cylindrical when PixelWidth > 0 => Width * PixelWidth,
        _ => null,
    };

    /// <summary>
    /// The angle the picture covers across its height in radians, for a pinhole or spherical image (π for a full
    /// panorama). Null for other projections or when the parameters do not give it.
    /// </summary>
    public double? VerticalFieldOfView => Projection switch
    {
        E57ImageProjection.Pinhole => PinholeFieldOfView(Height, PixelHeight, PrincipalPointY),
        E57ImageProjection.Spherical when PixelHeight > 0 => Height * PixelHeight,
        _ => null,
    };

    private double? PinholeFieldOfView(long size, double? pixelSize, double? principalPoint)
    {
        if (size <= 0 || pixelSize is not double pixel || pixel <= 0 ||
            FocalLength is not double focal || focal <= 0 || principalPoint is not double center)
            return null;

        return Math.Atan2((size - center) * pixel, focal) - Math.Atan2(-center * pixel, focal);
    }
}

/// <summary>
/// An image of an E57 file (an entry of images2D): its identity, the scan it belongs to, the camera pose and its
/// representations. The pixels are read with <see cref="E57Document.ReadImage(E57Image)"/>.
/// </summary>
public sealed class E57Image
{
    internal E57Image(string id, string name, string? description, string? associatedScanId, E57DateTime? acquisitionTime,
        string? sensorVendor, string? sensorModel, string? sensorSerialNumber, PclTransform transform,
        E57ImageRepresentation? geometricRepresentation, E57ImageRepresentation? visualReferenceRepresentation)
    {
        Id = id;
        Name = name;
        Description = description;
        AssociatedScanId = associatedScanId;
        AcquisitionTime = acquisitionTime;
        SensorVendor = sensorVendor;
        SensorModel = sensorModel;
        SensorSerialNumber = sensorSerialNumber;
        Transform = transform;
        Representation = geometricRepresentation ?? visualReferenceRepresentation;
        VisualReferenceRepresentation = visualReferenceRepresentation;
    }

    /// <summary>The image GUID, or "image-N" when the file gives none.</summary>
    public string Id { get; }

    /// <summary>The image name, or "Image N" when the file gives none.</summary>
    public string Name { get; }

    /// <summary>Free text from the file, if any.</summary>
    public string? Description { get; }

    /// <summary>The GUID of the scan taken from the same station (<see cref="E57Scan.Id"/>), if the file links one.</summary>
    public string? AssociatedScanId { get; }

    /// <summary>When the picture was taken, if the file says.</summary>
    public E57DateTime? AcquisitionTime { get; }

    /// <summary>Camera maker, if given.</summary>
    public string? SensorVendor { get; }

    /// <summary>Camera model, if given.</summary>
    public string? SensorModel { get; }

    /// <summary>Camera serial number, if given.</summary>
    public string? SensorSerialNumber { get; }

    /// <summary>The camera pose, from the camera's own coordinates to the file's coordinates. Identity when the file gives none.</summary>
    public PclTransform Transform { get; }

    /// <summary>The geometric representation if present, otherwise the visual reference, or null when neither is available.</summary>
    public E57ImageRepresentation? Representation { get; }

    /// <summary>The visual reference picture, if present, including when the image also has a geometric representation.</summary>
    public E57ImageRepresentation? VisualReferenceRepresentation { get; }
}

/// <summary>Reads the images2D section of the E57 XML.</summary>
internal static class E57ImageParser
{
    private static readonly (string Element, E57ImageProjection Projection)[] Kinds =
    [
        ("pinholeRepresentation", E57ImageProjection.Pinhole),
        ("sphericalRepresentation", E57ImageProjection.Spherical),
        ("cylindricalRepresentation", E57ImageProjection.Cylindrical),
    ];

    public static List<E57Image> Parse(XElement root, XNamespace ns, long fileLength, Func<XElement, PclTransform> parsePose,
        Func<XElement?, E57DateTime?> parseDateTime)
    {
        var images = new List<E57Image>();
        var section = root.Element(ns + "images2D");
        if (section == null) return images;

        int index = 0;
        foreach (var elem in section.Elements())
        {
            index++;
            string? Text(string name) => elem.Element(ns + name)?.Value is { Length: > 0 } text ? text : null;

            E57ImageRepresentation? representation = null;
            foreach (var (element, projection) in Kinds)
            {
                if (elem.Element(ns + element) is { } rep)
                {
                    representation = ParseRepresentation(rep, ns, projection, fileLength);
                    break;
                }
            }

            var visualReference = elem.Element(ns + "visualReferenceRepresentation") is { } visual
                ? ParseRepresentation(visual, ns, E57ImageProjection.VisualReference, fileLength)
                : null;

            images.Add(new E57Image(
                Text("guid") ?? $"image-{index}",
                Text("name") ?? $"Image {index}",
                Text("description"),
                Text("associatedData3DGuid"),
                parseDateTime(elem.Element(ns + "acquisitionDateTime")),
                Text("sensorVendor"),
                Text("sensorModel"),
                Text("sensorSerialNumber"),
                parsePose(elem),
                representation,
                visualReference));
        }

        return images;
    }

    // A representation without a JPEG or PNG blob carries no picture and is reported as absent.
    private static E57ImageRepresentation? ParseRepresentation(XElement rep, XNamespace ns, E57ImageProjection projection, long fileLength)
    {
        E57ImageFormat format;
        E57BlobReference image;
        if (ParseBlob(rep.Element(ns + "jpegImage"), fileLength) is { } jpeg)
        {
            format = E57ImageFormat.Jpeg;
            image = jpeg;
        }
        else if (ParseBlob(rep.Element(ns + "pngImage"), fileLength) is { } png)
        {
            format = E57ImageFormat.Png;
            image = png;
        }
        else
        {
            return null;
        }

        bool geometric = projection != E57ImageProjection.VisualReference;
        return new E57ImageRepresentation(
            projection,
            format,
            image,
            ParseBlob(rep.Element(ns + "imageMask"), fileLength),
            ParseInteger(rep, ns + "imageWidth"),
            ParseInteger(rep, ns + "imageHeight"),
            geometric ? ParseFloat(rep, ns + "pixelWidth") : null,
            geometric ? ParseFloat(rep, ns + "pixelHeight") : null,
            projection == E57ImageProjection.Pinhole ? ParseFloat(rep, ns + "focalLength") : null,
            projection == E57ImageProjection.Pinhole ? ParseFloat(rep, ns + "principalPointX") : null,
            projection is E57ImageProjection.Pinhole or E57ImageProjection.Cylindrical ? ParseFloat(rep, ns + "principalPointY") : null,
            projection == E57ImageProjection.Cylindrical ? ParseFloat(rep, ns + "radius") : null);
    }

    private static E57BlobReference? ParseBlob(XElement? blob, long fileLength)
    {
        if (blob == null) return null;
        string? offsetText = blob.Attribute("fileOffset")?.Value;
        string? lengthText = blob.Attribute("length")?.Value;
        if (!ulong.TryParse(offsetText, NumberStyles.None, CultureInfo.InvariantCulture, out ulong offset) ||
            !long.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out long length))
        {
            throw FormatError.Corrupted($"E57 image blob '{blob.Name.LocalName}' has no valid fileOffset and length.");
        }

        if (offset >= (ulong)fileLength) throw FormatError.Corrupted($"E57 image blob '{blob.Name.LocalName}' lies outside the file.");
        return new E57BlobReference(offset, length);
    }

    // An empty element counts as zero, as an empty element does elsewhere in the XML.
    private static long ParseInteger(XElement parent, XName name)
    {
        string? text = parent.Element(name)?.Value;
        if (string.IsNullOrWhiteSpace(text)) return 0;
        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) || value < 0)
            throw FormatError.Corrupted($"E57 image element '{name.LocalName}' is not a valid size.");
        return value;
    }

    private static double? ParseFloat(XElement parent, XName name)
    {
        var element = parent.Element(name);
        if (element == null) return null;
        if (string.IsNullOrWhiteSpace(element.Value)) return 0;
        if (!double.TryParse(element.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
            throw FormatError.Corrupted($"E57 image element '{name.LocalName}' is not a finite number.");
        return value;
    }
}
