using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using PclIO.Formats.E57;

namespace PclIO.Export;

/// <summary>Exports unstructured Cartesian scans to ASTM E57.</summary>
/// <remarks>
/// Enumerates each scan twice without buffering the cloud. Saves double-precision coordinates (in metres),
/// optional byte RGB and single-precision intensity. Native E57 poses are preserved unless transforms are
/// disabled; native E57 coordinate metadata is retained in project coordinates only. Transforms for other formats
/// are baked into the returned positions. Grids, images, and other point channels are not exported.
/// </remarks>
public static class PclE57Exporter
{
    private const int PacketPoints = 1024;
    private const int SectionHeaderSize = 32;
    private const int IndexPacketSize = 32;
    private const int FileHeaderSize = 48;
    private const int MaxXmlBytes = 32 * 1024 * 1024;
    private static readonly XNamespace Ns = "http://www.astm.org/COMMIT/E57/2010-e57-v1.0";
    private static readonly int NamespaceDeclarationBytes = Encoding.UTF8.GetByteCount($" xmlns=\"{Ns.NamespaceName}\"");

    /// <summary>Writes the scans to an empty caller-owned stream and returns the number of written points.</summary>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options = null) =>
        Export(doc, output, options, out _);

    /// <summary>Writes an E57 file and reports the number of non-finite positions skipped.</summary>
    /// <param name="doc">Source scans.</param>
    /// <param name="output">Empty caller-owned destination; seeking is not required.</param>
    /// <param name="options">Point-reading options.</param>
    /// <param name="skippedPoints">Number of non-finite positions not written.</param>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, out long skippedPoints) =>
        Export(doc, output, options, byteIntensity: false, out skippedPoints);

    /// <summary>Writes E57 with an option to quantize the intensity of each scan to 256 values.</summary>
    /// <param name="doc">Source scans.</param>
    /// <param name="output">Empty caller-owned destination; seeking is not required.</param>
    /// <param name="options">Point-reading options.</param>
    /// <param name="byteIntensity">Use scaled 8-bit intensity instead of the default float32.</param>
    /// <param name="skippedPoints">Number of non-finite positions not written.</param>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, bool byteIntensity, out long skippedPoints)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite || output.CanSeek && (output.Length != 0 || output.Position != 0))
            throw new ArgumentException("E57 requires an empty writable destination.", nameof(output));

        options ??= PclReadOptions.Default;
        var scans = new List<Scan>();
        long offset = FileHeaderSize, count = 0;
        long? remaining = options.MaxPoints;
        skippedPoints = 0;
        using var fileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var data = new XElement(Ns + "data3D", new XAttribute("type", "Vector"),
            new XAttribute("allowHeterogeneousChildren", "1"));
        int xmlElements = 7;
        long entryBytes = 0;
        // Only a native E57 source guarantees that its metadata describes the same file-level coordinates.
        // With transforms disabled, its points are instead in their individual scanner frames.
        XElement? coordinateMetadata = options.ApplyTransform && doc is E57Document && doc.CoordinateSystem is { } crs
            ? CDataString("coordinateMetadata", crs) : null;
        if (coordinateMetadata is not null)
        {
            // Include the CRS in the deterministic file GUID, and charge its serialized size to the XML budget.
            using var sink = new XmlSink(MaxXmlBytes + NamespaceDeclarationBytes, fileHash);
            WriteXml(coordinateMetadata, includeDeclaration: false, sink);
            entryBytes = sink.Written - NamespaceDeclarationBytes;
            xmlElements++;
        }
        foreach (var source in doc.Scans)
        {
            var pose = options.ApplyTransform ? (source as E57Scan)?.Pose : null;
            var scan = new Scan(source, options with { MaxPoints = remaining }, pose, offset, byteIntensity);
            Measure(scan);
            // The entries so far are a lower bound of the XML, so the export stops when they alone cannot fit.
            XElement entry = ScanXml(scan, scans.Count, MaxXmlBytes - entryBytes, out long bytes);
            entryBytes += bytes;
            xmlElements += entry.DescendantsAndSelf().Count();
            if (xmlElements > 1_000_000) throw new NotSupportedException("E57 scan metadata exceeds the XML element limit.");
            data.Add(entry);
            fileHash.AppendData(scan.Id.ToByteArray());
            offset = checked(offset + scan.SectionLength);
            count = checked(count + scan.Count);
            skippedPoints = checked(skippedPoints + scan.Seen - scan.Count);
            remaining -= scan.Seen;
            scans.Add(scan);
        }

        var xml = Structure("e57Root", String("formatName", "ASTM E57 3D Imaging Data File"),
            String("guid", HashGuid(fileHash.GetHashAndReset()).ToString("B")),
            Integer("versionMajor", 1), Integer("versionMinor", 0),
            String("e57LibraryVersion", "PclIO"), data,
            new XElement(Ns + "images2D", new XAttribute("type", "Vector"),
                new XAttribute("allowHeterogeneousChildren", "1")));
        if (coordinateMetadata is not null) xml.Add(coordinateMetadata);
        byte[] xmlBytes = SerializeDocument(xml);

        var pages = new E57PageWriter(output);
        Span<byte> header = stackalloc byte[FileHeaderSize];
        "ASTM-E57"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..], 0);
        Put(header[16..], E57PageWriter.Length(checked(offset + xmlBytes.Length)));
        Put(header[24..], E57PageWriter.Physical(offset));
        Put(header[32..], xmlBytes.Length);
        Put(header[40..], E57PageWriter.PageSize);
        pages.Write(header);
        foreach (var scan in scans) WriteScan(pages, scan);
        pages.Write(xmlBytes);
        pages.Finish();
        return count;
    }

    private static void Measure(Scan scan)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (point, finite) in Read(scan))
        {
            scan.Seen++;
            if (!finite) continue;
            if (++scan.Count > 1L << 40) throw new NotSupportedException("E57 scan exceeds the point count limit.");
            scan.Bounds = scan.Bounds.Encapsulate(point.Position);
            if (point.Color.HasValue) scan.Color = true;
            else scan.MissingColor = true;
            if (ValidIntensity(point))
            {
                scan.Intensity = true;
                scan.IntensityMin = Math.Min(scan.IntensityMin, point.Intensity!.Value);
                scan.IntensityMax = Math.Max(scan.IntensityMax, point.Intensity!.Value);
            }
            else scan.MissingIntensity = true;
            HashPoint(hash, point);
        }
        scan.PointHash = hash.GetHashAndReset();
    }

    private static IEnumerable<(PclPoint Point, bool Finite)> Read(Scan scan)
    {
        var options = scan.Options;
        if (options.MaxPoints == 0 || options.Bounds is { IsEmpty: true }) yield break;
        // Reading the saved quaternion normalizes it again, which can tip a finite coordinate into overflow.
        var savedTransform = scan.Pose is { } pose ? E57Document.CreateTransform(pose, out _) : null;
        var raw = scan.Pose.HasValue ? options with { ApplyTransform = false, Bounds = null } : options;
        if (options.Bounds.HasValue || options.Classification.HasValue) raw = raw with { MaxPoints = null };
        long seen = 0;
        foreach (var point in scan.Source.ReadPoints(raw))
        {
            if (options.Classification is { } code && point.Classification != code) continue;
            var position = scan.Pose.HasValue ? scan.Source.Transform.TransformPoint(point.Position) : point.Position;
            if (options.Bounds is { } bounds && !bounds.Contains(position)) continue;
            yield return (point, ExportValues.IsFinite(position) && (savedTransform is null ||
                ExportValues.IsFinite(point.Position) && ExportValues.IsFinite(savedTransform.TransformPoint(point.Position))));
            if (++seen == options.MaxPoints) yield break;
        }
    }

    private static void WriteScan(E57PageWriter pages, Scan scan)
    {
        long dataOffset = E57PageWriter.Physical(scan.Offset + SectionHeaderSize);
        long indexOffset = E57PageWriter.Physical(scan.Offset + scan.SectionLength - IndexPacketSize);
        Span<byte> section = stackalloc byte[SectionHeaderSize];
        section.Clear();
        section[0] = 1;
        Put(section[8..], scan.SectionLength);
        Put(section[16..], dataOffset);
        Put(section[24..], indexOffset);
        pages.Write(section);

        var points = new PclPoint[PacketPoints];
        var packet = new byte[scan.PacketSize(PacketPoints)];
        int used = 0;
        long count = 0, seen = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (point, finite) in Read(scan))
        {
            seen++;
            if (!finite) continue;
            if (++count > scan.Count || !scan.Color && point.Color.HasValue || !scan.Intensity && ValidIntensity(point))
                throw ChangedSource();
            HashPoint(hash, point);
            points[used++] = point;
            if (used == PacketPoints)
            {
                WritePacket(pages, scan, points.AsSpan(0, used), packet);
                used = 0;
            }
        }
        if (count != scan.Count || seen != scan.Seen || !hash.GetHashAndReset().AsSpan().SequenceEqual(scan.PointHash))
            throw ChangedSource();
        if (used > 0 || count == 0) WritePacket(pages, scan, points.AsSpan(0, used), packet);

        // A single level-zero entry marks the start of the only restart interval.
        Span<byte> index = stackalloc byte[IndexPacketSize];
        index.Clear();
        WriteShort(index[2..], IndexPacketSize - 1);
        WriteShort(index[4..], 1);
        Put(index[24..], dataOffset);
        pages.Write(index);
    }

    private static void WritePacket(E57PageWriter pages, Scan scan, ReadOnlySpan<PclPoint> points, Span<byte> buffer)
    {
        int n = points.Length;
        var packet = buffer[..scan.PacketSize(n)];
        packet.Clear();
        packet[0] = 1;
        WriteShort(packet[2..], packet.Length - 1);
        if (n == 0)
        {
            pages.Write(packet);
            return;
        }
        WriteShort(packet[4..], scan.StreamCount);
        int table = 6, pos = 6 + 2 * scan.StreamCount;
        for (int dim = 0; dim < 3; dim++)
        {
            WriteShort(packet[table..], n * sizeof(double));
            table += 2;
            foreach (var p in points)
            {
                BinaryPrimitives.WriteDoubleLittleEndian(packet[pos..], dim == 0 ? p.X : dim == 1 ? p.Y : p.Z);
                pos += sizeof(double);
            }
        }
        if (scan.Color)
        {
            for (int dim = 0; dim < 3; dim++)
            {
                WriteShort(packet[table..], n);
                table += 2;
                foreach (var p in points)
                    packet[pos++] = (dim == 0 ? p.Color?.R : dim == 1 ? p.Color?.G : p.Color?.B) ?? 0;
            }
            if (scan.MissingColor)
            {
                WriteShort(packet[table..], (n + 7) / 8);
                table += 2;
                for (int i = 0; i < n; i++)
                    if (!points[i].Color.HasValue) packet[pos + i / 8] |= (byte)(1 << (i % 8));
                pos += (n + 7) / 8;
            }
        }
        if (scan.Intensity)
        {
            WriteShort(packet[table..], n * scan.IntensityBytes);
            table += 2;
            foreach (var p in points)
            {
                if (scan.ByteIntensity)
                    packet[pos] = ValidIntensity(p)
                        ? (byte)Math.Clamp(Math.Round((p.Intensity!.Value - scan.IntensityMin) / scan.IntensityScale), 0, 255)
                        : (byte)0;
                else
                    BinaryPrimitives.WriteSingleLittleEndian(packet[pos..], ValidIntensity(p) ? p.Intensity!.Value : 0);
                pos += scan.IntensityBytes;
            }
            if (scan.MissingIntensity)
            {
                WriteShort(packet[table..], (n + 7) / 8);
                for (int i = 0; i < n; i++)
                    if (!ValidIntensity(points[i])) packet[pos + i / 8] |= (byte)(1 << (i % 8));
            }
        }
        pages.Write(packet);
    }

    private static XElement ScanXml(Scan scan, int ordinal, long budget, out long bytes)
    {
        string name = scan.Source.Name;
        try
        {
            XmlConvert.VerifyXmlChars(name);
        }
        catch (XmlException ex)
        {
            throw new NotSupportedException("E57 scan name contains characters not allowed in XML 1.0.", ex);
        }
        var entry = Structure("vectorChild", String("name", name));
        if (!scan.Bounds.IsEmpty)
        {
            var b = scan.Bounds;
            entry.Add(Structure("cartesianBounds", Float("xMinimum", b.Min.X), Float("xMaximum", b.Max.X),
                Float("yMinimum", b.Min.Y), Float("yMaximum", b.Max.Y), Float("zMinimum", b.Min.Z), Float("zMaximum", b.Max.Z)));
        }
        if (scan.Pose is { } p)
        {
            entry.Add(Structure("pose",
                Structure("rotation", Float("w", p.W), Float("x", p.X), Float("y", p.Y), Float("z", p.Z)),
                Structure("translation", Float("x", p.Translation.X), Float("y", p.Translation.Y), Float("z", p.Translation.Z))));
        }
        var prototype = Structure("prototype", Float("cartesianX", 0), Float("cartesianY", 0), Float("cartesianZ", 0));
        if (scan.Color)
        {
            entry.Add(Structure("colorLimits", Integer("colorRedMinimum", 0), Integer("colorRedMaximum", 255),
                Integer("colorGreenMinimum", 0), Integer("colorGreenMaximum", 255),
                Integer("colorBlueMinimum", 0), Integer("colorBlueMaximum", 255)));
            prototype.Add(Integer("colorRed", 0, 255), Integer("colorGreen", 0, 255), Integer("colorBlue", 0, 255));
            if (scan.MissingColor) prototype.Add(Integer("isColorInvalid", 0, 1));
        }
        if (scan.Intensity)
        {
            entry.Add(Structure("intensityLimits", Float("intensityMinimum", scan.IntensityMin),
                Float("intensityMaximum", scan.IntensityMax)));
            XElement intensity = scan.ByteIntensity
                ? new XElement(Ns + "intensity", new XAttribute("type", "ScaledInteger"),
                    new XAttribute("minimum", 0), new XAttribute("maximum", 255),
                    new XAttribute("scale", scan.IntensityScale), new XAttribute("offset", scan.IntensityMin), 0)
                : Float("intensity", 0, single: true);
            prototype.Add(intensity);
            if (scan.MissingIntensity) prototype.Add(Integer("isIntensityInvalid", 0, 1));
        }
        entry.Add(new XElement(Ns + "points", new XAttribute("type", "CompressedVector"),
            new XAttribute("fileOffset", E57PageWriter.Physical(scan.Offset)), new XAttribute("recordCount", scan.Count),
            prototype, new XElement(Ns + "codecs", new XAttribute("type", "Vector"),
                new XAttribute("allowHeterogeneousChildren", "1"))));

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> order = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(order, ordinal);
        hash.AppendData(order);
        hash.AppendData(scan.PointHash);
        // The entry goes straight into the hash, so a long name is never held a second time, and writing stops at the
        // budget. Serialized alone, the entry repeats the namespace declaration that the root carries once.
        using (var sink = new XmlSink(budget + NamespaceDeclarationBytes, hash))
        {
            WriteXml(entry, includeDeclaration: false, sink);
            bytes = sink.Written - NamespaceDeclarationBytes;
        }
        scan.Id = HashGuid(hash.GetHashAndReset());
        entry.AddFirst(String("guid", scan.Id.ToString("B")));
        return entry;
    }

    // The document is measured first, so that it is written once into an array of exactly its size.
    private static byte[] SerializeDocument(XElement root)
    {
        using var counter = new XmlSink(MaxXmlBytes);
        WriteXml(root, includeDeclaration: true, counter);
        byte[] bytes = new byte[counter.Written];
        using var sink = new XmlSink(bytes.Length, target: bytes);
        WriteXml(root, includeDeclaration: true, sink);
        return bytes;
    }

    private static void WriteXml(XElement element, bool includeDeclaration, XmlSink sink)
    {
        if (includeDeclaration) sink.Write("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n"u8);
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = true,
            NewLineHandling = NewLineHandling.Entitize
        };
        using var writer = XmlWriter.Create(sink, settings);
        element.WriteTo(writer);
    }

    private static void HashPoint(IncrementalHash hash, PclPoint point)
    {
        Span<byte> bytes = stackalloc byte[33];
        BinaryPrimitives.WriteDoubleLittleEndian(bytes, point.X);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes[8..], point.Y);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes[16..], point.Z);
        bytes[24] = point.Color.HasValue ? (byte)1 : (byte)0;
        bytes[25] = point.Color?.R ?? 0;
        bytes[26] = point.Color?.G ?? 0;
        bytes[27] = point.Color?.B ?? 0;
        bytes[28] = ValidIntensity(point) ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteSingleLittleEndian(bytes[29..], bytes[28] == 1 ? point.Intensity!.Value : 0);
        hash.AppendData(bytes);
    }

    private static Guid HashGuid(byte[] bytes)
    {
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return new Guid(bytes.AsSpan(0, 16), bigEndian: true);
    }

    private static XElement Structure(string name, params object[] children) =>
        new(Ns + name, new XAttribute("type", "Structure"), children);
    private static XElement String(string name, string value) => new(Ns + name, new XAttribute("type", "String"), value);
    // E57 String values are XML CDATA; a literal "]]>" is split across adjacent sections.
    private static XElement CDataString(string name, string value)
    {
        var element = new XElement(Ns + name, new XAttribute("type", "String"));
        int start = 0;
        while (true)
        {
            int split = value.IndexOf("]]>", start, StringComparison.Ordinal);
            if (split < 0)
            {
                element.Add(new XCData(value[start..]));
                return element;
            }
            element.Add(new XCData(value[start..(split + 2)]));
            start = split + 2;
        }
    }
    private static XElement Float(string name, double value, bool single = false) =>
        new(Ns + name, new XAttribute("type", "Float"), new XAttribute("precision", single ? "single" : "double"), value);
    private static XElement Integer(string name, int value, int? maximum = null) =>
        new(Ns + name, new XAttribute("type", "Integer"), maximum is { } max ?
            new object[] { new XAttribute("minimum", 0), new XAttribute("maximum", max), value } : value);

    private static bool ValidIntensity(PclPoint p) => p.Intensity is float f && float.IsFinite(f);
    private static void Put(Span<byte> bytes, long value) => BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
    private static void WriteShort(Span<byte> bytes, int value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, checked((ushort)value));
    private static InvalidOperationException ChangedSource() => new("The point source changed between E57 export passes.");

    // Write-only sink for the XML. It counts the bytes as the writer produces them and refuses any beyond its limit,
    // so a document that cannot fit is rejected before it is buffered. Bytes can also feed a hash or fill an array.
    private sealed class XmlSink(long limit, IncrementalHash? hash = null, byte[]? target = null) : Stream
    {
        public long Written { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > limit - Written) throw new NotSupportedException("E57 scan metadata exceeds the XML size limit.");
            hash?.AppendData(buffer);
            if (target is not null) buffer.CopyTo(target.AsSpan(checked((int)Written)));
            Written += buffer.Length;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class Scan(PclScan source, PclReadOptions options, E57RigidPose? pose, long offset, bool byteIntensity)
    {
        public PclScan Source { get; } = source;
        public PclReadOptions Options { get; } = options;
        public E57RigidPose? Pose { get; } = pose;
        public long Offset { get; } = offset;
        public long Seen, Count;
        public bool Color, Intensity, MissingColor, MissingIntensity;
        public bool ByteIntensity { get; } = byteIntensity;
        public double IntensityMin = double.PositiveInfinity, IntensityMax = double.NegativeInfinity;
        public double IntensityScale => IntensityMin == IntensityMax ? 1 : (IntensityMax - IntensityMin) / 255;
        public int IntensityBytes => ByteIntensity ? 1 : sizeof(float);
        public Guid Id;
        public byte[] PointHash = [];
        public PclBounds Bounds = PclBounds.Empty;
        private int ValidityStreams => (Color && MissingColor ? 1 : 0) + (Intensity && MissingIntensity ? 1 : 0);
        public int StreamCount => 3 + (Color ? 3 : 0) + (Intensity ? 1 : 0) + ValidityStreams;
        public int PacketSize(int n) => n == 0 ? 8 : (6 + 2 * StreamCount + n * (24 + (Color ? 3 : 0) + (Intensity ? IntensityBytes : 0)) +
            (n + 7) / 8 * ValidityStreams + 3) & ~3;
        public long SectionLength => SectionHeaderSize + IndexPacketSize + Count / PacketPoints * PacketSize(PacketPoints) +
            (Count == 0 || Count % PacketPoints != 0 ? PacketSize((int)(Count % PacketPoints)) : 0);
    }
}
