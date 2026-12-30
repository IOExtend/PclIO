using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using PclIO.Internal;

namespace PclIO.Formats.E57;

/// <summary>
/// An ASTM E57 3D Imaging Data File (.e57).
/// Supported: the file header, the checksummed page layout, the XML section, the declared file-level coordinate system,
/// scan names, ids, Cartesian bounds,
/// index bounds, acquisition times and poses (translation and rotation quaternion), and points stored with the
/// bit-pack codec of the standard (an empty codecs vector). Every numeric field is decoded as the codec stores it:
/// floats in 32 or 64 bits, Integer and ScaledInteger values as the value minus the field minimum in the fewest bits
/// that hold the field's range, continuing across data packets. Coordinates are Cartesian X/Y/Z or spherical range,
/// azimuth and elevation (converted to Cartesian points); colour, intensity, validity flags, row and column index,
/// return index and count and time stamps are read when present (see <see cref="E57Scan.ReadRecords"/> and
/// <see cref="E57Scan.ReadGrid"/>). Images are listed in <see cref="Images"/> with their pinhole, spherical, cylindrical or
/// visual reference parameters, and read with <see cref="ReadImage(E57Image)"/>.
/// Not supported (reported with <see cref="NotSupportedException"/> when points are read): other codecs, and fields
/// whose data packets drift so far apart that more than 64 MiB would have to be held to match them up.
/// Fields outside the standard's names, such as extension normals, are not interpreted.
/// </summary>
public sealed class E57Document : PclDocument
{
    private const int MaxXmlBytes = 32 * 1024 * 1024;
    private const int MaxXmlDepth = 64;
    private const int MaxXmlElements = 1_000_000;
    private const long MaxRecordCount = 1L << 40;
    private const double UnitQuaternionTolerance = 1e-6;

    /// <inheritdoc />
    public override PclFileKind Kind => PclFileKind.E57;

    /// <summary>Major version of the E57 file format from the file header.</summary>
    public uint MajorVersion { get; }

    /// <summary>Minor version of the E57 file format from the file header.</summary>
    public uint MinorVersion { get; }

    /// <summary>Physical page size in bytes from the file header (always 1024).</summary>
    public ulong PageSize { get; }

    /// <summary>Identifier stored in the XML section, or an empty string when the file has none.</summary>
    public string ProjectGuid { get; }

    /// <summary>The XML section of the file as text.</summary>
    public string XmlContent { get; }

    /// <inheritdoc />
    public override IReadOnlyList<PclScan> Scans => _scans;
    private readonly List<PclScan> _scans = [];

    /// <summary>
    /// The images of the file (images2D), in file order, with their projection, parameters and pose. Pictures taken from a
    /// scan's station name it in <see cref="E57Image.AssociatedScanId"/>.
    /// </summary>
    public IReadOnlyList<E57Image> Images => _images;

    private readonly List<E57Image> _images = [];

    private E57Document(string path, long fileSize, uint major, uint minor, ulong pageSize, string guid, string xmlContent)
        : base(path, fileSize)
    {
        MajorVersion = major;
        MinorVersion = minor;
        PageSize = pageSize;
        ProjectGuid = guid;
        XmlContent = xmlContent;
    }

    /// <summary>Opens an E57 file and reads its header and XML section; point data is read lazily.</summary>
    /// <param name="path">Path of the .e57 file.</param>
    /// <param name="options">Not used when opening; accepted for symmetry with the other readers.</param>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The header, a page checksum or the XML section is malformed or truncated.</exception>
    /// <exception cref="NotSupportedException">The format version is not supported.</exception>
    public static E57Document Open(string path, PclReadOptions? options = null)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists) throw new FileNotFoundException("E57 file not found.", path);

        uint major, minor;
        ulong fileLen, xmlOffset, xmlLength, pageSize;
        using (var fs = File.OpenRead(path))
        {
            Span<byte> header = stackalloc byte[48];
            if (fs.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
                throw FormatError.Truncated("48-byte E57 header");

            if (!header[..8].SequenceEqual("ASTM-E57"u8))
                throw FormatError.Corrupted("Missing 'ASTM-E57' file signature.");

            major = Bytes.ReadUInt32LE(header[8..12]);
            minor = Bytes.ReadUInt32LE(header[12..16]);
            fileLen = Bytes.ReadUInt64LE(header[16..24]);
            xmlOffset = Bytes.ReadUInt64LE(header[24..32]);
            xmlLength = Bytes.ReadUInt64LE(header[32..40]);
            pageSize = Bytes.ReadUInt64LE(header[40..48]);
        }

        if (major != 1) throw FormatError.Unsupported($"E57 major version {major}.");
        if (fileLen > (ulong)fi.Length) throw FormatError.Truncated($"{fileLen} bytes as declared in the header");
        if (xmlLength == 0 || xmlLength > MaxXmlBytes) throw FormatError.Corrupted("E57 XML section has an invalid length.");

        string xmlText;
        using (var reader = new E57StreamReader(path, pageSize))
        {
            byte[] xmlBytes = reader.ReadLogicalBytes(xmlOffset, xmlLength);
            int nullIdx = Array.IndexOf(xmlBytes, (byte)0);
            xmlText = nullIdx >= 0
                ? Encoding.UTF8.GetString(xmlBytes, 0, nullIdx)
                : Encoding.UTF8.GetString(xmlBytes);
        }

        var doc = ParseXml(xmlText);
        if (doc.Root is not { Name.LocalName: "e57Root" } root)
            throw FormatError.Corrupted("E57 XML section has no e57Root element.");
        XNamespace ns = root.Name.Namespace;
        string guid = root.Element(ns + "guid")?.Value ?? "";

        var document = new E57Document(path, fi.Length, major, minor, pageSize, guid, xmlText);
        if (guid.Length > 0) document._metadata["ProjectGuid"] = guid;
        document._metadata["FormatVersion"] = $"{major}.{minor}";
        document._metadata["PageSize"] = pageSize.ToString(CultureInfo.InvariantCulture);
        // The optional root string describes the file-level coordinates, not individual scanner coordinates.
        if (root.Element(ns + "coordinateMetadata") is { HasElements: false } coordinateMetadata &&
            (string?)coordinateMetadata.Attribute("type") == "String" &&
            !string.IsNullOrWhiteSpace(coordinateMetadata.Value))
            document.CoordinateSystem = coordinateMetadata.Value;

        if (ParseDateTime(root.Element(ns + "creationDateTime"), ns) is { } created)
            document._metadata["CreationDateTime"] = FormatDateTime(created);

        var data3D = root.Element(ns + "data3D");
        if (data3D != null)
        {
            int index = 0;
            foreach (var elem in data3D.Elements())
            {
                index++;
                string scanGuid = elem.Element(ns + "guid")?.Value ?? $"scan-{index}";
                string scanName = elem.Element(ns + "name")?.Value ?? $"Scan {index}";

                long count = 0;
                ulong fileOffset = 0;
                E57PointLayout? layout = null;
                string? unsupportedReason = null;
                var pointsElem = elem.Element(ns + "points");
                if (pointsElem != null)
                {
                    count = ParseCount(pointsElem.Attribute("recordCount")?.Value, "recordCount");
                    fileOffset = ParseOffset(pointsElem.Attribute("fileOffset")?.Value);
                    layout = E57PointLayout.Create(pointsElem, ns, ParseColorLimits(elem, ns), out unsupportedReason);
                }
                else if (elem.Element(ns + "pointsRecordCount") != null)
                {
                    count = ParseCount(elem.Element(ns + "pointsRecordCount")?.Value, "pointsRecordCount");
                    fileOffset = ParseOffset(elem.Element(ns + "fileOffset")?.Value);
                    unsupportedReason = "the scan has no point prototype";
                }

                if (fileOffset != 0 && fileOffset >= (ulong)fi.Length)
                    throw FormatError.Corrupted("E57 point data offset lies outside the file.");

                var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var indexBounds = ParseIndexBounds(elem, ns, layout);
                if (indexBounds is { } ib)
                {
                    properties["IndexBounds"] = string.Create(CultureInfo.InvariantCulture,
                        $"rows {ib.RowMinimum}..{ib.RowMaximum}, columns {ib.ColumnMinimum}..{ib.ColumnMaximum}, returns {ib.ReturnMinimum}..{ib.ReturnMaximum}");
                }

                var start = ParseDateTime(elem.Element(ns + "acquisitionStart"), ns);
                var end = ParseDateTime(elem.Element(ns + "acquisitionEnd"), ns);
                if (start is { } s0) properties["AcquisitionStart"] = FormatDateTime(s0);
                if (end is { } e0) properties["AcquisitionEnd"] = FormatDateTime(e0);

                var info = new E57ScanInfo(scanGuid, scanName, count, fileOffset, ParseBounds(elem, ns), ParsePose(elem, ns, out var pose), pose,
                    indexBounds, start, end, properties);
                document._scans.Add(new E57Scan(info, path, pageSize, layout, unsupportedReason));
            }
        }

        document._images.AddRange(E57ImageParser.Parse(root, ns, fi.Length, elem => ParsePose(elem, ns), elem => ParseDateTime(elem, ns)));
        if (document._images.Count > 0)
            document._metadata["ImageCount"] = document._images.Count.ToString(CultureInfo.InvariantCulture);

        return document;
    }

    /// <summary>Reads the encoded picture of the image's default <see cref="E57Image.Representation"/>.</summary>
    /// <param name="image">An image of this document.</param>
    /// <exception cref="NotSupportedException">The image has no representation with a picture.</exception>
    /// <exception cref="InvalidDataException">The blob is damaged, or larger than 16 MiB.</exception>
    public byte[] ReadImage(E57Image image) => ReadImage(image, projection: null);

    /// <summary>Reads the JPEG or PNG bytes of the requested image representation.</summary>
    /// <param name="image">An image of this document.</param>
    /// <param name="projection">The requested projection, or null for the default representation.</param>
    /// <exception cref="NotSupportedException">The image has no picture with the requested projection.</exception>
    /// <exception cref="InvalidDataException">The blob is damaged, or larger than 16 MiB.</exception>
    public byte[] ReadImage(E57Image image, E57ImageProjection? projection)
    {
        return ReadBlob(FindPicture(image, projection));
    }

    /// <summary>Reads the PNG mask of an image, or null when it has none. Non-zero mask pixels mark valid picture pixels.</summary>
    /// <param name="image">An image of this document.</param>
    /// <exception cref="InvalidDataException">The blob is damaged, or larger than 16 MiB.</exception>
    public byte[]? ReadImageMask(E57Image image) => ReadImageMask(image, projection: null);

    /// <summary>Reads the PNG mask of the requested representation, or null when no mask is available.</summary>
    /// <param name="image">An image of this document.</param>
    /// <param name="projection">The requested projection, or null for the default representation.</param>
    /// <exception cref="InvalidDataException">The blob is damaged, or larger than 16 MiB.</exception>
    public byte[]? ReadImageMask(E57Image image, E57ImageProjection? projection) =>
        FindImageRepresentation(image, projection)?.Mask is { } mask ? ReadBlob(mask) : null;

    /// <summary>Copies the encoded picture of the selected representation to a writable stream.</summary>
    /// <param name="image">An image of this document.</param>
    /// <param name="destination">The destination, which is left open and is not repositioned.</param>
    /// <param name="projection">The requested projection, or null for the default representation.</param>
    /// <remarks>
    /// Each page is verified before its bytes are written. The byte-array size limit does not apply;
    /// callers should bound the size they are willing to write. A read or write failure may leave partial output.
    /// </remarks>
    /// <exception cref="NotSupportedException">The image has no picture with the requested projection.</exception>
    /// <exception cref="InvalidDataException">The blob section or a page checksum is invalid.</exception>
    public void CopyImageTo(E57Image image, Stream destination, E57ImageProjection? projection = null)
    {
        CheckImageDestination(destination);
        CopyBlobTo(FindPicture(image, projection), destination);
    }

    /// <summary>Copies the encoded PNG mask of the selected representation to a writable stream when present.</summary>
    /// <param name="image">An image of this document.</param>
    /// <param name="destination">The destination, which is left open and is not repositioned.</param>
    /// <param name="projection">The requested projection, or null for the default representation.</param>
    /// <returns>True if the mask was copied; false if it is absent, with no bytes written.</returns>
    /// <remarks>Uses the same bounded-memory copy and failure behaviour as <see cref="CopyImageTo"/>.</remarks>
    /// <exception cref="InvalidDataException">The blob section or a page checksum is invalid.</exception>
    public bool TryCopyImageMaskTo(E57Image image, Stream destination, E57ImageProjection? projection = null)
    {
        CheckImageDestination(destination);
        if (FindImageRepresentation(image, projection)?.Mask is not { } mask) return false;
        CopyBlobTo(mask, destination);
        return true;
    }

    private static void CheckImageDestination(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("The destination stream must be writable.", nameof(destination));
    }

    private static E57BlobReference FindPicture(E57Image image, E57ImageProjection? projection) =>
        FindImageRepresentation(image, projection)?.Image
        ?? throw FormatError.Unsupported($"E57 image '{image.Name}' has no picture for the requested representation.");

    private void CopyBlobTo(E57BlobReference blob, Stream destination)
    {
        if (blob.Length < 4) throw FormatError.Corrupted("E57 image blob size is outside the supported range.");
        const int headerSize = 16;
        ulong length = (ulong)blob.Length;
        using var reader = new E57StreamReader(FilePath, PageSize);
        ulong offset = reader.ToLogicalOffset(blob.FileOffset);
        byte[] header = reader.ReadLogical(offset, headerSize);
        ulong sectionLength = (headerSize + length + 3) & ~3UL;
        if (header[0] != 0 || Bytes.ReadUInt64LE(header.AsSpan(8, 8)) != sectionLength)
            throw FormatError.Corrupted("E57 image blob section header does not match its XML length.");
        reader.CopyLogicalBytes(offset + headerSize, length, destination);
    }

    private static E57ImageRepresentation? FindImageRepresentation(E57Image image, E57ImageProjection? projection)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (projection == E57ImageProjection.VisualReference) return image.VisualReferenceRepresentation;
        return projection is null || image.Representation?.Projection == projection ? image.Representation : null;
    }

    private byte[] ReadBlob(E57BlobReference blob)
    {
        if (blob.Length is < 4 or > 16 * 1024 * 1024)
            throw FormatError.Corrupted("E57 image blob size is outside the supported range.");
        return ReadImageBlob(blob.FileOffset, (int)blob.Length);
    }

    /// <summary>Reads a paged image blob referenced by the E57 XML and validates its section header.</summary>
    /// <param name="fileOffset">Physical byte offset of the blob section from the XML.</param>
    /// <param name="length">Number of image bytes declared by the XML.</param>
    public byte[] ReadImageBlob(ulong fileOffset, int length)
    {
        if (length is < 4 or > 16 * 1024 * 1024)
            throw FormatError.Corrupted("E57 image blob size is outside the supported range.");
        using var reader = new E57StreamReader(FilePath, PageSize);
        byte[] bytes = reader.ReadLogicalBytes(fileOffset, (ulong)(16 + length));
        if (bytes[0] != 0 || Bytes.ReadUInt64LE(bytes.AsSpan(8, 8)) != (ulong)((16 + length + 3) & ~3))
            throw FormatError.Corrupted("E57 image blob section header does not match its XML length.");
        return bytes.AsSpan(16).ToArray();
    }

    // DTDs are refused (no entity expansion, no external resolution) and the tree is bounded before it is built.
    private static XDocument ParseXml(string xmlText)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmlBytes,
        };

        try
        {
            using (var probe = XmlReader.Create(new StringReader(xmlText), settings))
            {
                int elements = 0;
                while (probe.Read())
                {
                    if (probe.Depth > MaxXmlDepth) throw FormatError.Corrupted("E57 XML section is nested too deeply.");
                    if (probe.NodeType == XmlNodeType.Element && ++elements > MaxXmlElements)
                        throw FormatError.Corrupted("E57 XML section has too many elements.");
                }
            }

            using var reader = XmlReader.Create(new StringReader(xmlText), settings);
            return XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw FormatError.Corrupted($"E57 XML section is not valid XML ({ex.Message}).");
        }
    }

    // E57 writes a zero Integer as an empty value, so empty text means 0.
    private static long ParseCount(string? text, string what)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) || value < 0 || value > MaxRecordCount)
            throw FormatError.Corrupted($"E57 {what} is not a valid count.");
        return value;
    }

    private static ulong ParseOffset(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        if (!ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong value))
            throw FormatError.Corrupted("E57 fileOffset is not a valid offset.");
        return value;
    }

    // Returns null when the element is absent; an empty Float element is 0 by the same convention as ParseCount.
    private static double? ParseDouble(XElement? parent, XName name)
    {
        var element = parent?.Element(name);
        if (element == null) return null;
        string text = element.Value;
        if (string.IsNullOrWhiteSpace(text)) return 0;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
            throw FormatError.Corrupted($"E57 element '{name.LocalName}' is not a finite number.");
        return value;
    }

    private static PclBounds ParseBounds(XElement scanElem, XNamespace ns)
    {
        var cartBounds = scanElem.Element(ns + "cartesianBounds");
        if (cartBounds == null) return PclBounds.Empty;

        double? xMin = ParseDouble(cartBounds, ns + "xMinimum");
        double? xMax = ParseDouble(cartBounds, ns + "xMaximum");
        double? yMin = ParseDouble(cartBounds, ns + "yMinimum");
        double? yMax = ParseDouble(cartBounds, ns + "yMaximum");
        double? zMin = ParseDouble(cartBounds, ns + "zMinimum");
        double? zMax = ParseDouble(cartBounds, ns + "zMaximum");

        // Bounds are optional metadata; a partial box is reported as unknown.
        if (xMin is null || xMax is null || yMin is null || yMax is null || zMin is null || zMax is null) return PclBounds.Empty;
        return new PclBounds(new PclVector3(xMin.Value, yMin.Value, zMin.Value), new PclVector3(xMax.Value, yMax.Value, zMax.Value));
    }

    // Missing row and column bounds come from the prototype. An explicitly empty Integer is zero.
    private static E57IndexBounds? ParseIndexBounds(XElement scanElem, XNamespace ns, E57PointLayout? layout)
    {
        var bounds = scanElem.Element(ns + "indexBounds");
        if (bounds == null) return null;

        long Get(string name, long fallback = 0)
        {
            if (bounds.Element(ns + name) is not { } element) return fallback;
            string text = element.Value;
            if (string.IsNullOrWhiteSpace(text)) return 0;
            if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
                throw FormatError.Corrupted($"E57 indexBounds element '{name}' is not a valid integer.");
            return value;
        }

        var row = layout?.Has(E57Slot.RowIndex) == true ? layout.Encoding(E57Slot.RowIndex) : null;
        var column = layout?.Has(E57Slot.ColumnIndex) == true ? layout.Encoding(E57Slot.ColumnIndex) : null;
        return new E57IndexBounds(Get("rowMinimum", row?.Minimum ?? 0), Get("rowMaximum", row?.Maximum ?? 0),
            Get("columnMinimum", column?.Minimum ?? 0), Get("columnMaximum", column?.Maximum ?? 0),
            Get("returnMinimum"), Get("returnMaximum"));
    }

    // colorLimits gives the range of each colour channel; null when it is absent or incomplete, so the field limits apply.
    private static (double Low, double High)[]? ParseColorLimits(XElement scanElem, XNamespace ns)
    {
        var limits = scanElem.Element(ns + "colorLimits");
        if (limits == null) return null;

        var result = new (double, double)[3];
        string[] names = ["Red", "Green", "Blue"];
        for (int c = 0; c < 3; c++)
        {
            double? low = ParseDouble(limits, ns + $"color{names[c]}Minimum");
            double? high = ParseDouble(limits, ns + $"color{names[c]}Maximum");
            if (low is null || high is null) return null;
            result[c] = (low.Value, high.Value);
        }

        return result;
    }

    // A DateTime structure: dateTimeValue in GPS seconds and isAtomicClockReferenced. Null when absent.
    private static E57DateTime? ParseDateTime(XElement? element, XNamespace ns)
    {
        if (element == null) return null;
        double? seconds = ParseDouble(element, ns + "dateTimeValue");
        if (seconds is null) return null;
        string? atomic = element.Element(ns + "isAtomicClockReferenced")?.Value;
        return new E57DateTime(seconds.Value, !string.IsNullOrWhiteSpace(atomic) && atomic.Trim() != "0");
    }

    // ISO 8601 in UTC, or the GPS seconds when the time cannot be shown as a date.
    private static string FormatDateTime(E57DateTime time)
    {
        try
        {
            return time.ToUtc().ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFZ", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return string.Create(CultureInfo.InvariantCulture, $"GPS {time.GpsSeconds:R} s");
        }
    }

    private static PclTransform ParsePose(XElement scanElem, XNamespace ns) => ParsePose(scanElem, ns, out _);

    private static PclTransform ParsePose(XElement scanElem, XNamespace ns, out E57RigidPose? rigidPose)
    {
        rigidPose = null;
        var pose = scanElem.Element(ns + "pose");
        if (pose == null) return PclTransform.Identity;

        var trans = pose.Element(ns + "translation");
        double tx = ParseDouble(trans, ns + "x") ?? 0;
        double ty = ParseDouble(trans, ns + "y") ?? 0;
        double tz = ParseDouble(trans, ns + "z") ?? 0;
        var translation = new PclVector3(tx, ty, tz);

        var rot = pose.Element(ns + "rotation");
        double w = ParseDouble(rot, ns + "w") ?? 1;
        double x = ParseDouble(rot, ns + "x") ?? 0;
        double y = ParseDouble(rot, ns + "y") ?? 0;
        double z = ParseDouble(rot, ns + "z") ?? 0;

        return CreateTransform(new E57RigidPose(w, x, y, z, translation), out rigidPose);
    }

    internal static PclTransform CreateTransform(E57RigidPose pose, out E57RigidPose? rigidPose)
    {
        var (w, x, y, z, translation) = pose;
        double tx = translation.X, ty = translation.Y, tz = translation.Z;
        double norm = Math.Sqrt(w * w + x * x + y * y + z * z);
        if (!double.IsFinite(norm) || norm <= 1e-9)
            throw FormatError.Corrupted("E57 pose rotation is not a valid quaternion.");
        // A quaternion that is already unit length (within what single-precision storage gives) is kept as read, so
        // that a copy of the pose in another file normalizes to the same matrix. Others are kept normalized.
        rigidPose = Math.Abs(norm - 1) <= UnitQuaternionTolerance
            ? pose
            : new E57RigidPose(w / norm, x / norm, y / norm, z / norm, translation);
        w /= norm; x /= norm; y /= norm; z /= norm;

        if (x == 0 && y == 0 && z == 0) return new PclTransform { Translation = translation };

        // Row-major 4x4: rotation block from the unit quaternion, then translation.
        double[] matrix =
        [
            1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w), tx,
            2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w), ty,
            2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y), tz,
            0, 0, 0, 1,
        ];
        return new PclTransform { Translation = translation, Matrix4x4 = matrix };
    }
}

