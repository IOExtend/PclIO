using System.Buffers.Binary;
using PclIO.Internal;

namespace PclIO.Formats.Laz;

// Decoders for the layered chunked compressor (compressor 3) of LAS point formats 6 to 10, item version 3, written from
// the LAZ specification 1.4 (rapidlasso GmbH; published by the OGC as Community Standard 24-070r1), clauses 10.7 and 13.
// Each item keeps four contexts, one per scanner channel; each layer is an arithmetic coded stream of its own.

/// <summary>Layers that a layered chunk read decodes. A layer that is not selected keeps the value of the first point.</summary>
[Flags]
internal enum LaszipLayers
{
    /// <summary>Only the first layer (changed values, scanner channel, returns, X and Y), which is always decoded.</summary>
    None = 0,
    Z = 1 << 0,
    Classification = 1 << 1,
    Flags = 1 << 2,
    Intensity = 1 << 3,
    ScanAngle = 1 << 4,
    UserData = 1 << 5,
    PointSource = 1 << 6,
    GpsTime = 1 << 7,
    Rgb = 1 << 8,
    Nir = 1 << 9,
    Wavepacket = 1 << 10,
    ExtraBytes = 1 << 11,

    /// <summary>The layers the point readers use: positions, classification, intensity and colour.</summary>
    Points = Z | Classification | Intensity | Rgb,

    All = Z | Classification | Flags | Intensity | ScanAngle | UserData | PointSource | GpsTime | Rgb | Nir | Wavepacket | ExtraBytes,
}

/// <summary>The fields of a Point14 item (LAS point format 6 core record, 30 bytes).</summary>
internal struct LaszipPoint14
{
    public int X, Y, Z;
    public ushort Intensity;
    public int ReturnNumber, NumberOfReturns;
    public int ClassificationFlags, ScannerChannel, ScanDirection, EdgeOfFlightLine;
    public byte Classification, UserData;
    public short ScanAngle;
    public ushort PointSourceId;

    /// <summary>The GPS time as the bit pattern of the double; the compressor works on these 64 bits.</summary>
    public long GpsTime;

    /// <summary>Whether the GPS time differs from the previous point; not part of the record.</summary>
    public bool GpsTimeChanged;

    public static LaszipPoint14 Read(ReadOnlySpan<byte> raw)
    {
        byte returns = raw[14], flags = raw[15];
        return new LaszipPoint14
        {
            X = BinaryPrimitives.ReadInt32LittleEndian(raw),
            Y = BinaryPrimitives.ReadInt32LittleEndian(raw[4..]),
            Z = BinaryPrimitives.ReadInt32LittleEndian(raw[8..]),
            Intensity = BinaryPrimitives.ReadUInt16LittleEndian(raw[12..]),
            ReturnNumber = returns & 0x0F,
            NumberOfReturns = returns >> 4,
            ClassificationFlags = flags & 0x0F,
            ScannerChannel = (flags >> 4) & 0x03,
            ScanDirection = (flags >> 6) & 1,
            EdgeOfFlightLine = flags >> 7,
            Classification = raw[16],
            UserData = raw[17],
            ScanAngle = BinaryPrimitives.ReadInt16LittleEndian(raw[18..]),
            PointSourceId = BinaryPrimitives.ReadUInt16LittleEndian(raw[20..]),
            GpsTime = BinaryPrimitives.ReadInt64LittleEndian(raw[22..]),
        };
    }

    public readonly void Write(Span<byte> raw)
    {
        BinaryPrimitives.WriteInt32LittleEndian(raw, X);
        BinaryPrimitives.WriteInt32LittleEndian(raw[4..], Y);
        BinaryPrimitives.WriteInt32LittleEndian(raw[8..], Z);
        BinaryPrimitives.WriteUInt16LittleEndian(raw[12..], Intensity);
        raw[14] = (byte)((NumberOfReturns << 4) | ReturnNumber);
        raw[15] = (byte)((EdgeOfFlightLine << 7) | (ScanDirection << 6) | (ScannerChannel << 4) | ClassificationFlags);
        raw[16] = Classification;
        raw[17] = UserData;
        BinaryPrimitives.WriteInt16LittleEndian(raw[18..], ScanAngle);
        BinaryPrimitives.WriteUInt16LittleEndian(raw[20..], PointSourceId);
        BinaryPrimitives.WriteInt64LittleEndian(raw[22..], GpsTime);
    }
}

/// <summary>Constants and small helpers shared by the layered encoders and decoders.</summary>
internal static class Laszip14
{
    /// <summary>Number of layers of the Point14 item.</summary>
    public const int Point14Layers = 9;

    /// <summary>Largest GPS time multiple of the delta that is coded as a case.</summary>
    public const int GpsMulti = 500;

    /// <summary>Smallest negative multiple of the delta that is coded as a case.</summary>
    public const int GpsMultiMinus = -10;

    /// <summary>Case that stores a full GPS time and starts a new reference frame.</summary>
    public const int GpsCodeFull = GpsMulti - GpsMultiMinus + 1;

    /// <summary>Symbols of the GPS case model: the multiples, the full time and three reference frame switches.</summary>
    public const int GpsCaseSymbols = GpsCodeFull + 4;

    // Return number map and return level for Point14 (LAZ specification 1.4, figure 20), indexed by [returns][return].
    public static readonly byte[,] ReturnMap =
    {
        { 0, 1, 2, 3, 4, 5, 3, 4, 4, 5, 5, 5, 5, 5, 5, 5 },
        { 1, 0, 1, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3 },
        { 2, 1, 2, 4, 4, 4, 4, 4, 4, 4, 4, 3, 3, 3, 3, 3 },
        { 3, 3, 4, 5, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4 },
        { 4, 3, 4, 4, 5, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4 },
        { 5, 3, 4, 4, 4, 5, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4 },
        { 3, 3, 4, 4, 4, 4, 5, 4, 4, 4, 4, 4, 4, 4, 4, 4 },
        { 4, 3, 4, 4, 4, 4, 4, 5, 4, 4, 4, 4, 4, 4, 4, 4 },
        { 4, 3, 4, 4, 4, 4, 4, 4, 5, 4, 4, 4, 4, 4, 4, 4 },
        { 5, 3, 4, 4, 4, 4, 4, 4, 4, 5, 4, 4, 4, 4, 4, 4 },
        { 5, 3, 4, 4, 4, 4, 4, 4, 4, 4, 5, 4, 4, 4, 4, 4 },
        { 5, 3, 3, 4, 4, 4, 4, 4, 4, 4, 4, 5, 5, 4, 4, 4 },
        { 5, 3, 3, 4, 4, 4, 4, 4, 4, 4, 4, 5, 5, 5, 4, 4 },
        { 5, 3, 3, 4, 4, 4, 4, 4, 4, 4, 4, 4, 5, 5, 5, 4 },
        { 5, 3, 3, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 5, 5, 5 },
        { 5, 3, 3, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 5, 5 },
    };

    public static readonly byte[,] ReturnLevel =
    {
        { 0, 1, 2, 3, 4, 5, 6, 7, 7, 7, 7, 7, 7, 7, 7, 7 },
        { 1, 0, 1, 2, 3, 4, 5, 6, 7, 7, 7, 7, 7, 7, 7, 7 },
        { 2, 1, 0, 1, 2, 3, 4, 5, 6, 7, 7, 7, 7, 7, 7, 7 },
        { 3, 2, 1, 0, 1, 2, 3, 4, 5, 6, 7, 7, 7, 7, 7, 7 },
        { 4, 3, 2, 1, 0, 1, 2, 3, 4, 5, 6, 7, 7, 7, 7, 7 },
        { 5, 4, 3, 2, 1, 0, 1, 2, 3, 4, 5, 6, 7, 7, 7, 7 },
        { 6, 5, 4, 3, 2, 1, 0, 1, 2, 3, 4, 5, 6, 7, 7, 7 },
        { 7, 6, 5, 4, 3, 2, 1, 0, 1, 2, 3, 4, 5, 6, 7, 7 },
        { 7, 7, 6, 5, 4, 3, 2, 1, 0, 1, 2, 3, 4, 5, 6, 7 },
        { 7, 7, 7, 6, 5, 4, 3, 2, 1, 0, 1, 2, 3, 4, 5, 6 },
        { 7, 7, 7, 7, 6, 5, 4, 3, 2, 1, 0, 1, 2, 3, 4, 5 },
        { 7, 7, 7, 7, 7, 6, 5, 4, 3, 2, 1, 0, 1, 2, 3, 4 },
        { 7, 7, 7, 7, 7, 7, 6, 5, 4, 3, 2, 1, 0, 1, 2, 3 },
        { 7, 7, 7, 7, 7, 7, 7, 6, 5, 4, 3, 2, 1, 0, 1, 2 },
        { 7, 7, 7, 7, 7, 7, 7, 7, 6, 5, 4, 3, 2, 1, 0, 1 },
        { 7, 7, 7, 7, 7, 7, 7, 7, 7, 6, 5, 4, 3, 2, 1, 0 },
    };

    /// <summary>
    /// Return class of a point: 3 single return, 2 first of several, 1 last, 0 intermediate (the value the specification
    /// calls cpr).
    /// </summary>
    public static int ReturnClass(int returnNumber, int numberOfReturns) =>
        (returnNumber == 1 ? 2 : 0) + (returnNumber >= numberOfReturns ? 1 : 0);

    /// <summary>Instance of the dY and dZ compressors chosen by a number of significant bits and the single-return flag.</summary>
    public static int BitsInstance(int k, int limit, int numberOfReturns) =>
        (k < limit ? k & ~1 : limit) + (numberOfReturns == 1 ? 1 : 0);

    public static byte ClampByte(int value) => value < 0 ? (byte)0 : value > 255 ? (byte)255 : (byte)value;
}

/// <summary>Decoder of the Point14 item (version 3): nine layers and four scanner channel contexts.</summary>
internal sealed class LaszipPoint14Decompressor
{
    private const int XyLayer = 0, ZLayer = 1, ClassLayer = 2, FlagsLayer = 3, IntensityLayer = 4, ScanAngleLayer = 5,
        UserDataLayer = 6, PointSourceLayer = 7, GpsLayer = 8;

    private sealed class Context
    {
        public bool Used;
        public LaszipPoint14 Last;

        public readonly LaszipDataModel[] ChangedValues = new LaszipDataModel[8];
        public LaszipDataModel ScannerChannel = null!;
        public readonly LaszipDataModel?[] NumberOfReturns = new LaszipDataModel?[16];
        public LaszipDataModel ReturnNumberSameTime = null!;
        public readonly LaszipDataModel?[] ReturnNumber = new LaszipDataModel?[16];
        public LaszipIntegerCompressor Dx = null!, Dy = null!;
        public LaszipIntegerCompressor? Z, Intensity, ScanAngle, PointSource, Gps;
        public readonly LaszipDataModel?[] Classification = new LaszipDataModel?[64];
        public readonly LaszipDataModel?[] Flags = new LaszipDataModel?[64];
        public readonly LaszipDataModel?[] UserData = new LaszipDataModel?[64];
        public LaszipDataModel? GpsZeroDelta, GpsCase;

        public readonly StreamingMedian5[] MedianX = new StreamingMedian5[12];
        public readonly StreamingMedian5[] MedianY = new StreamingMedian5[12];
        public readonly int[] LastZ = new int[8];
        public readonly ushort[] LastIntensity = new ushort[8];

        // GPS time reference frames: previous time, delta and the count of predictions that missed the delta.
        public readonly long[] GpsTime = new long[4];
        public readonly int[] GpsDelta = new int[4];
        public readonly int[] GpsMisses = new int[4];
        public int GpsFrame, GpsNextFrame;
    }

    private readonly LaszipArithmeticDecoder?[] _layers = new LaszipArithmeticDecoder?[Laszip14.Point14Layers];
    private readonly Context[] _contexts = [new(), new(), new(), new()];
    private int _current;

    /// <summary>Starts a chunk: the first point is stored raw and becomes the previous point of its scanner channel.</summary>
    /// <param name="first">The raw first point of the chunk.</param>
    /// <param name="layers">The decoder of each of the nine layers, or null for an empty or skipped layer.</param>
    /// <returns>The scanner channel context of the first point.</returns>
    public int Init(ReadOnlySpan<byte> first, ReadOnlySpan<LaszipArithmeticDecoder?> layers)
    {
        if (layers[XyLayer] == null)
            throw FormatError.Corrupted("LAZ layered chunk has an empty first layer.");
        layers.CopyTo(_layers);
        foreach (var context in _contexts) context.Used = false;

        var point = LaszipPoint14.Read(first);
        point.GpsTimeChanged = false;
        _current = point.ScannerChannel;
        InitContext(_contexts[_current], point);
        return _current;
    }

    /// <summary>Decodes the next point of the chunk into <paramref name="record"/>.</summary>
    /// <returns>
    /// The context the other items of the record use: the new scanner channel when this point changed it, otherwise 0.
    /// Compressors in use hand the channel to the other items only on a change and 0 for every other point, and the
    /// data they wrote can only be decoded the same way.
    /// </returns>
    public int Decompress(Span<byte> record)
    {
        var xy = _layers[XyLayer]!;
        var context = _contexts[_current];
        LaszipPoint14 last = context.Last;

        // The changed values and the channel are coded in the context of the previous point (of any channel).
        int lastClass = (Laszip14.ReturnClass(last.ReturnNumber, last.NumberOfReturns) << 1) | (last.GpsTimeChanged ? 1 : 0);
        int changed = (int)xy.DecodeSymbol(context.ChangedValues[lastClass]);

        if ((changed & (1 << 6)) != 0)
        {
            int delta = (int)xy.DecodeSymbol(context.ScannerChannel);
            int channel = (_current + delta + 1) & 3;
            if (!_contexts[channel].Used) InitContext(_contexts[channel], last);
            _current = channel;
            context = _contexts[channel];
            last = context.Last;
        }

        bool channelChanged = (changed & (1 << 6)) != 0;
        bool gpsChanged = (changed & (1 << 4)) != 0;
        var point = last;
        point.ScannerChannel = _current;
        point.GpsTimeChanged = gpsChanged;

        int n = last.NumberOfReturns;
        if ((changed & (1 << 2)) != 0)
            n = (int)xy.DecodeSymbol(context.NumberOfReturns[n] ??= new LaszipDataModel(16));

        int r = last.ReturnNumber;
        switch (changed & 3)
        {
            case 1: r = (r + 1) & 15; break;
            case 2: r = (r + 15) & 15; break;
            case 3:
                r = gpsChanged
                    ? (int)xy.DecodeSymbol(context.ReturnNumber[r] ??= new LaszipDataModel(16))
                    : (r + (int)xy.DecodeSymbol(context.ReturnNumberSameTime) + 2) & 15;
                break;
        }
        point.NumberOfReturns = n;
        point.ReturnNumber = r;

        int m = Laszip14.ReturnMap[n, r];
        int l = Laszip14.ReturnLevel[n, r];
        int cpr = Laszip14.ReturnClass(r, n);
        int mGps = (m << 1) | (gpsChanged ? 1 : 0);

        int dx = context.Dx.Decompress(context.MedianX[mGps].Get(), n == 1 ? 1 : 0);
        point.X = unchecked(last.X + dx);
        context.MedianX[mGps].Add(dx);

        int kx = context.Dx.GetK();
        int dy = context.Dy.Decompress(context.MedianY[mGps].Get(), Laszip14.BitsInstance(kx, 20, n));
        point.Y = unchecked(last.Y + dy);
        context.MedianY[mGps].Add(dy);

        if (context.Z != null)
        {
            int kxy = (kx + context.Dy.GetK()) / 2;
            point.Z = context.Z.Decompress(context.LastZ[l], Laszip14.BitsInstance(kxy, 18, n));
            context.LastZ[l] = point.Z;
        }

        if (_layers[ClassLayer] is { } classLayer)
        {
            int instance = ((last.Classification & 0x1F) << 1) | (cpr == 3 ? 1 : 0);
            point.Classification = (byte)classLayer.DecodeSymbol(context.Classification[instance] ??= new LaszipDataModel(256));
        }

        if (_layers[FlagsLayer] is { } flagsLayer)
        {
            int lastFlags = (last.EdgeOfFlightLine << 5) | (last.ScanDirection << 4) | last.ClassificationFlags;
            int flags = (int)flagsLayer.DecodeSymbol(context.Flags[lastFlags] ??= new LaszipDataModel(64));
            point.EdgeOfFlightLine = (flags >> 5) & 1;
            point.ScanDirection = (flags >> 4) & 1;
            point.ClassificationFlags = flags & 0x0F;
        }

        if (context.Intensity != null)
        {
            int slot = (cpr << 1) | (gpsChanged ? 1 : 0);
            point.Intensity = (ushort)context.Intensity.Decompress(context.LastIntensity[slot], cpr);
            context.LastIntensity[slot] = point.Intensity;
        }

        if (context.ScanAngle != null && (changed & (1 << 3)) != 0)
            point.ScanAngle = (short)context.ScanAngle.Decompress(last.ScanAngle, gpsChanged ? 1 : 0);

        if (_layers[UserDataLayer] is { } userLayer)
            point.UserData = (byte)userLayer.DecodeSymbol(context.UserData[last.UserData / 4] ??= new LaszipDataModel(256));

        if (context.PointSource != null && (changed & (1 << 5)) != 0)
            point.PointSourceId = (ushort)context.PointSource.Decompress(last.PointSourceId);

        if (context.Gps != null && gpsChanged)
        {
            DecodeGpsTime(context, _layers[GpsLayer]!);
            point.GpsTime = context.GpsTime[context.GpsFrame];
        }

        context.Last = point;
        point.Write(record);
        return channelChanged ? _current : 0;
    }

    private void InitContext(Context context, in LaszipPoint14 initial)
    {
        var xy = _layers[XyLayer]!;
        for (int i = 0; i < context.ChangedValues.Length; i++) context.ChangedValues[i] = new LaszipDataModel(128);
        context.ScannerChannel = new LaszipDataModel(3);
        context.ReturnNumberSameTime = new LaszipDataModel(13);
        Array.Clear(context.NumberOfReturns);
        Array.Clear(context.ReturnNumber);
        Array.Clear(context.Classification);
        Array.Clear(context.Flags);
        Array.Clear(context.UserData);
        context.Dx = new LaszipIntegerCompressor(xy, 32, 2);
        context.Dy = new LaszipIntegerCompressor(xy, 32, 22);
        context.Z = _layers[ZLayer] is { } z ? new LaszipIntegerCompressor(z, 32, 20) : null;
        context.Intensity = _layers[IntensityLayer] is { } intensity ? new LaszipIntegerCompressor(intensity, 16, 4) : null;
        context.ScanAngle = _layers[ScanAngleLayer] is { } angle ? new LaszipIntegerCompressor(angle, 16, 2) : null;
        context.PointSource = _layers[PointSourceLayer] is { } source ? new LaszipIntegerCompressor(source, 16, 1) : null;
        if (_layers[GpsLayer] is { } gps)
        {
            context.Gps = new LaszipIntegerCompressor(gps, 32, 9);
            context.GpsZeroDelta = new LaszipDataModel(5);
            context.GpsCase = new LaszipDataModel(Laszip14.GpsCaseSymbols);
        }
        else
        {
            context.Gps = null;
        }

        for (int i = 0; i < 12; i++)
        {
            context.MedianX[i].Init();
            context.MedianY[i].Init();
        }
        Array.Fill(context.LastZ, initial.Z);
        Array.Fill(context.LastIntensity, initial.Intensity);
        Array.Clear(context.GpsTime);
        Array.Clear(context.GpsDelta);
        Array.Clear(context.GpsMisses);
        context.GpsTime[0] = initial.GpsTime;
        context.GpsFrame = 0;
        context.GpsNextFrame = 0;
        context.Last = initial;
        context.Used = true;
    }

    // GPS time (specification 13.1, fields GPS cases, dGPS Time (low) and GPS Time (extra)): a case selects a multiple of
    // the delta of the current reference frame, a full time that opens the next frame, or a switch to another frame.
    private static void DecodeGpsTime(Context c, LaszipArithmeticDecoder dec)
    {
        var ic = c.Gps!;
        for (int switches = 0; ; switches++)
        {
            if (switches > 1) throw FormatError.Corrupted("LAZ GPS time switches reference frames twice for one point.");
            int frame = c.GpsFrame;
            int delta = c.GpsDelta[frame];

            if (delta == 0)
            {
                int kind = (int)dec.DecodeSymbol(c.GpsZeroDelta!);
                if (kind == 0)
                {
                    int diff = ic.Decompress(0, 0);
                    c.GpsDelta[frame] = diff;
                    c.GpsTime[frame] += diff;
                    c.GpsMisses[frame] = 0;
                    return;
                }
                if (kind == 1)
                {
                    DecodeFullGpsTime(c, dec);
                    return;
                }
                c.GpsFrame = (frame + kind - 1) & 3;
                continue;
            }

            int multi = (int)dec.DecodeSymbol(c.GpsCase!);
            if (multi == 1)
            {
                c.GpsTime[frame] += ic.Decompress(delta, 1);
                c.GpsMisses[frame] = 0;
                return;
            }
            if (multi < Laszip14.GpsCodeFull)
            {
                int diff;
                if (multi == 0)
                {
                    diff = ic.Decompress(0, 7);
                    CountMiss(c, frame, diff);
                }
                else if (multi < Laszip14.GpsMulti)
                {
                    diff = ic.Decompress(unchecked(multi * delta), multi < 10 ? 2 : 3);
                }
                else if (multi == Laszip14.GpsMulti)
                {
                    diff = ic.Decompress(unchecked(Laszip14.GpsMulti * delta), 4);
                    CountMiss(c, frame, diff);
                }
                else
                {
                    int negative = Laszip14.GpsMulti - multi;
                    if (negative > Laszip14.GpsMultiMinus)
                    {
                        diff = ic.Decompress(unchecked(negative * delta), 5);
                    }
                    else
                    {
                        diff = ic.Decompress(unchecked(Laszip14.GpsMultiMinus * delta), 6);
                        CountMiss(c, frame, diff);
                    }
                }
                c.GpsTime[frame] += diff;
                return;
            }
            if (multi == Laszip14.GpsCodeFull)
            {
                DecodeFullGpsTime(c, dec);
                return;
            }
            c.GpsFrame = (frame + multi - Laszip14.GpsCodeFull) & 3;
        }
    }

    // A difference far from the delta counts as a miss; after more than three misses it becomes the new delta.
    private static void CountMiss(Context c, int frame, int diff)
    {
        if (++c.GpsMisses[frame] > 3)
        {
            c.GpsDelta[frame] = diff;
            c.GpsMisses[frame] = 0;
        }
    }

    private static void DecodeFullGpsTime(Context c, LaszipArithmeticDecoder dec)
    {
        int high = c.Gps!.Decompress((int)(c.GpsTime[c.GpsFrame] >> 32), 8);
        uint low = dec.ReadInt();
        c.GpsNextFrame = (c.GpsNextFrame + 1) & 3;
        c.GpsFrame = c.GpsNextFrame;
        c.GpsTime[c.GpsFrame] = (long)(((ulong)(uint)high << 32) | low);
        c.GpsDelta[c.GpsFrame] = 0;
        c.GpsMisses[c.GpsFrame] = 0;
    }
}

/// <summary>
/// Context bookkeeping of the items that follow Point14 (RGB14, RGBNIR14, Byte14, Wavepacket14), item version 3. Each
/// item keeps its own current context and four previous items. On a switch to a context the item has not used yet, the
/// previous item of the old context becomes the first previous item of the new one; on a switch to a context the item
/// has already used, the specification (clause 11.2) keeps the previous item of the old context for that one point and
/// stores the result there, while the models come from the new context.
/// </summary>
internal abstract class LaszipFollowerDecompressor
{
    private readonly bool[] _used = new bool[4];
    private int _current;

    /// <summary>The previous item of each context.</summary>
    protected byte[][] LastItems { get; }

    protected LaszipFollowerDecompressor(int itemSize)
    {
        LastItems = [new byte[itemSize], new byte[itemSize], new byte[itemSize], new byte[itemSize]];
    }

    /// <summary>Starts a chunk with the raw first item in the context of the first point.</summary>
    public void Init(ReadOnlySpan<byte> first, int context)
    {
        Array.Clear(_used);
        _current = context;
        InitContext(context, first);
    }

    /// <summary>Decodes the next item in the context the Point14 item handed on.</summary>
    public void Decompress(Span<byte> item, int context)
    {
        int lastContext = _current;
        if (context != _current)
        {
            _current = context;
            if (!_used[context])
            {
                InitContext(context, LastItems[lastContext]);
                lastContext = context;
            }
        }

        byte[] last = LastItems[lastContext];
        DecompressItem(item, last, _current);
        item.CopyTo(last);
    }

    private void InitContext(int context, ReadOnlySpan<byte> initial)
    {
        initial.CopyTo(LastItems[context]);
        CreateModels(context);
        _used[context] = true;
    }

    /// <summary>Creates the models of a context that is used for the first time in the chunk.</summary>
    protected abstract void CreateModels(int context);

    /// <summary>Decodes one item from the previous item using the models of <paramref name="context"/>.</summary>
    protected abstract void DecompressItem(Span<byte> item, ReadOnlySpan<byte> last, int context);
}

/// <summary>Decoder of the RGB14 (6 bytes) and RGBNIR14 (8 bytes) items, version 3.</summary>
internal sealed class LaszipRgbNir14Decompressor : LaszipFollowerDecompressor
{
    private readonly LaszipArithmeticDecoder? _rgb;
    private readonly LaszipArithmeticDecoder? _nir;
    private readonly bool _hasNir;
    private readonly LaszipDataModel[][] _rgbModels = new LaszipDataModel[4][];
    private readonly LaszipDataModel[][] _nirModels = new LaszipDataModel[4][];

    /// <param name="hasNir">Whether the item is RGBNIR14.</param>
    /// <param name="rgb">Decoder of the colour layer, or null when it is empty or skipped.</param>
    /// <param name="nir">Decoder of the NIR layer, or null when it is empty, skipped or absent.</param>
    public LaszipRgbNir14Decompressor(bool hasNir, LaszipArithmeticDecoder? rgb, LaszipArithmeticDecoder? nir)
        : base(hasNir ? 8 : 6)
    {
        _hasNir = hasNir;
        _rgb = rgb;
        _nir = nir;
    }

    protected override void CreateModels(int context)
    {
        // Models: changed bytes (128 symbols), then the differences of red, green and blue, low and high bytes.
        var rgb = new LaszipDataModel[7];
        rgb[0] = new LaszipDataModel(128);
        for (int i = 1; i < 7; i++) rgb[i] = new LaszipDataModel(256);
        _rgbModels[context] = rgb;
        if (_hasNir) _nirModels[context] = [new LaszipDataModel(4), new LaszipDataModel(256), new LaszipDataModel(256)];
    }

    protected override void DecompressItem(Span<byte> item, ReadOnlySpan<byte> last, int context)
    {
        if (_rgb != null) DecodeRgb(_rgb, _rgbModels[context], item, last);
        else last[..6].CopyTo(item);

        if (!_hasNir) return;
        if (_nir != null)
        {
            var models = _nirModels[context];
            int changed = (int)_nir.DecodeSymbol(models[0]);
            item[6] = (changed & 1) != 0 ? (byte)(last[6] + _nir.DecodeSymbol(models[1])) : last[6];
            item[7] = (changed & 2) != 0 ? (byte)(last[7] + _nir.DecodeSymbol(models[2])) : last[7];
        }
        else
        {
            item[6] = last[6];
            item[7] = last[7];
        }
    }

    // Bytes 0-5 hold red, green and blue little-endian: low bytes at 0, 2, 4 and high bytes at 1, 3, 5. Bit 6 of the
    // changed bytes says that green and blue differ from red and are coded; without it both equal red.
    private static void DecodeRgb(LaszipArithmeticDecoder dec, LaszipDataModel[] models, Span<byte> item, ReadOnlySpan<byte> last)
    {
        int changed = (int)dec.DecodeSymbol(models[0]);
        item[0] = (changed & 1) != 0 ? (byte)(last[0] + dec.DecodeSymbol(models[1])) : last[0];
        item[1] = (changed & 2) != 0 ? (byte)(last[1] + dec.DecodeSymbol(models[2])) : last[1];

        if ((changed & 64) == 0)
        {
            item[2] = item[4] = item[0];
            item[3] = item[5] = item[1];
            return;
        }

        int diff = item[0] - last[0];
        item[2] = (changed & 4) != 0 ? (byte)(dec.DecodeSymbol(models[3]) + Laszip14.ClampByte(diff + last[2])) : last[2];
        if ((changed & 16) != 0)
        {
            diff = (diff + (item[2] - last[2])) / 2;
            item[4] = (byte)(dec.DecodeSymbol(models[5]) + Laszip14.ClampByte(diff + last[4]));
        }
        else
        {
            item[4] = last[4];
        }

        diff = item[1] - last[1];
        item[3] = (changed & 8) != 0 ? (byte)(dec.DecodeSymbol(models[4]) + Laszip14.ClampByte(diff + last[3])) : last[3];
        if ((changed & 32) != 0)
        {
            diff = (diff + (item[3] - last[3])) / 2;
            item[5] = (byte)(dec.DecodeSymbol(models[6]) + Laszip14.ClampByte(diff + last[5]));
        }
        else
        {
            item[5] = last[5];
        }
    }
}

/// <summary>Decoder of the Byte14 item (extra bytes), version 3: one layer and one model per byte.</summary>
internal sealed class LaszipByte14Decompressor : LaszipFollowerDecompressor
{
    private readonly LaszipArithmeticDecoder?[] _layers;
    private readonly LaszipDataModel?[][] _models = new LaszipDataModel?[4][];

    /// <param name="layers">Decoder of each byte's layer, or null when that layer is empty or skipped.</param>
    public LaszipByte14Decompressor(LaszipArithmeticDecoder?[] layers) : base(layers.Length)
    {
        _layers = layers;
    }

    protected override void CreateModels(int context)
    {
        var models = new LaszipDataModel?[_layers.Length];
        for (int i = 0; i < models.Length; i++)
            if (_layers[i] != null) models[i] = new LaszipDataModel(256);
        _models[context] = models;
    }

    protected override void DecompressItem(Span<byte> item, ReadOnlySpan<byte> last, int context)
    {
        var models = _models[context];
        for (int i = 0; i < _layers.Length; i++)
            item[i] = _layers[i] is { } layer ? (byte)(last[i] + layer.DecodeSymbol(models[i]!)) : last[i];
    }
}

/// <summary>Decoder of the Wavepacket14 item, version 3 (29 bytes; the fields of the LAS waveform packet).</summary>
internal sealed class LaszipWavepacket14Decompressor : LaszipFollowerDecompressor
{
    private sealed class Models
    {
        public LaszipDataModel PacketIndex = null!;
        public readonly LaszipDataModel[] OffsetKind = new LaszipDataModel[4];
        public LaszipIntegerCompressor OffsetDiff = null!, PacketSize = null!, ReturnPoint = null!, Xyz = null!;
        public int LastOffsetKind;
        public int LastOffsetDiff;
    }

    private readonly LaszipArithmeticDecoder? _layer;
    private readonly Models?[] _models = new Models?[4];

    /// <param name="layer">Decoder of the wavepacket layer, or null when it is empty or skipped.</param>
    public LaszipWavepacket14Decompressor(LaszipArithmeticDecoder? layer) : base(LaszipLayeredItems.WavepacketSize)
    {
        _layer = layer;
    }

    protected override void CreateModels(int context)
    {
        if (_layer == null) return;
        var m = new Models { PacketIndex = new LaszipDataModel(256) };
        for (int i = 0; i < 4; i++) m.OffsetKind[i] = new LaszipDataModel(4);
        m.OffsetDiff = new LaszipIntegerCompressor(_layer, 32, 1);
        m.PacketSize = new LaszipIntegerCompressor(_layer, 32, 1);
        m.ReturnPoint = new LaszipIntegerCompressor(_layer, 32, 1);
        m.Xyz = new LaszipIntegerCompressor(_layer, 32, 3);
        _models[context] = m;
    }

    protected override void DecompressItem(Span<byte> item, ReadOnlySpan<byte> last, int context)
    {
        if (_layer == null)
        {
            last.CopyTo(item);
            return;
        }

        var m = _models[context]!;
        item[0] = (byte)_layer.DecodeSymbol(m.PacketIndex);

        // Offset of the waveform data: unchanged, previous plus previous packet size, a 32-bit difference or the full value.
        ulong lastOffset = BinaryPrimitives.ReadUInt64LittleEndian(last[1..]);
        uint lastPacketSize = BinaryPrimitives.ReadUInt32LittleEndian(last[9..]);
        m.LastOffsetKind = (int)_layer.DecodeSymbol(m.OffsetKind[m.LastOffsetKind]);
        ulong offset;
        switch (m.LastOffsetKind)
        {
            case 0: offset = lastOffset; break;
            case 1: offset = lastOffset + lastPacketSize; break;
            case 2:
                m.LastOffsetDiff = m.OffsetDiff.Decompress(m.LastOffsetDiff);
                offset = unchecked(lastOffset + (ulong)(long)m.LastOffsetDiff);
                break;
            default:
                offset = _layer.ReadInt() | ((ulong)_layer.ReadInt() << 32);
                break;
        }
        BinaryPrimitives.WriteUInt64LittleEndian(item[1..], offset);
        BinaryPrimitives.WriteInt32LittleEndian(item[9..], m.PacketSize.Decompress((int)lastPacketSize));

        // The return point location and X(t), Y(t), Z(t) are floats coded as the differences of their 32-bit patterns.
        BinaryPrimitives.WriteInt32LittleEndian(item[13..], m.ReturnPoint.Decompress(BinaryPrimitives.ReadInt32LittleEndian(last[13..])));
        for (int i = 0; i < 3; i++)
        {
            int at = 17 + (i * 4);
            BinaryPrimitives.WriteInt32LittleEndian(item[at..], m.Xyz.Decompress(BinaryPrimitives.ReadInt32LittleEndian(last[at..]), i));
        }
    }
}

/// <summary>
/// Reads the points of one chunk of the layered compressor: the raw first record, the point count and layer sizes, then
/// the layers (specification 10.7). Records are produced in the LAS layout of point formats 6 to 10.
/// </summary>
internal sealed class LaszipLayeredChunkReader
{
    private readonly LaszipLayeredItems _items;
    private readonly byte[] _chunk;
    private readonly int _chunkLength;
    private readonly long _pointCount;
    private readonly LaszipPoint14Decompressor _point = new();
    private readonly LaszipRgbNir14Decompressor? _rgb;
    private readonly LaszipWavepacket14Decompressor? _wave;
    private readonly LaszipByte14Decompressor? _bytes;
    private long _read;

    /// <summary>Parses the chunk header; the layers are decoded as points are read.</summary>
    /// <param name="items">Item layout of the records.</param>
    /// <param name="chunk">Buffer holding the chunk from its first byte.</param>
    /// <param name="chunkLength">Number of bytes of the chunk in <paramref name="chunk"/>.</param>
    /// <param name="pointCount">Number of points the chunk table assigns to the chunk.</param>
    /// <param name="selection">Layers to decode; the rest keep the values of the first point.</param>
    /// <exception cref="InvalidDataException">The chunk is truncated or its layer table does not fit.</exception>
    public LaszipLayeredChunkReader(LaszipLayeredItems items, byte[] chunk, int chunkLength, long pointCount, LaszipLayers selection)
    {
        _items = items;
        _chunk = chunk;
        _chunkLength = chunkLength;
        _pointCount = pointCount;

        int recordLength = items.RecordLength;
        if (chunkLength < recordLength) throw FormatError.Truncated("first point of a LAZ chunk");
        if (pointCount <= 1) return;

        int layerCount = Laszip14.Point14Layers + (items.RgbSize == 0 ? 0 : items.RgbSize == 8 ? 2 : 1)
            + (items.HasWavepacket ? 1 : 0) + items.ExtraBytes;
        int tableEnd = recordLength + 4 + (layerCount * 4);
        if (chunkLength < tableEnd) throw FormatError.Truncated("LAZ chunk layer table");

        uint declared = Bytes.ReadUInt32LE(chunk.AsSpan(recordLength, 4));
        if (declared != pointCount)
            throw FormatError.Corrupted($"LAZ chunk declares {declared} points; the chunk table gives {pointCount}.");

        // Layer bytes follow the table in the order of the table.
        var decoders = new LaszipArithmeticDecoder?[layerCount];
        long position = tableEnd;
        for (int i = 0; i < layerCount; i++)
        {
            uint size = Bytes.ReadUInt32LE(chunk.AsSpan(recordLength + 4 + (i * 4), 4));
            if (size > chunkLength - position) throw FormatError.Truncated("LAZ chunk layer data");
            if (size > 0 && IsSelected(i, items, selection))
                decoders[i] = new LaszipArithmeticDecoder(chunk, (int)position, (int)(position + size));
            position += size;
        }

        int next = Laszip14.Point14Layers;
        if (items.RgbSize != 0)
        {
            bool hasNir = items.RgbSize == 8;
            _rgb = new LaszipRgbNir14Decompressor(hasNir, decoders[next], hasNir ? decoders[next + 1] : null);
            next += hasNir ? 2 : 1;
        }
        if (items.HasWavepacket) _wave = new LaszipWavepacket14Decompressor(decoders[next++]);
        if (items.ExtraBytes > 0) _bytes = new LaszipByte14Decompressor(decoders.AsSpan(next, items.ExtraBytes).ToArray());

        var first = chunk.AsSpan(0, recordLength);
        int context = _point.Init(first, decoders.AsSpan(0, Laszip14.Point14Layers));
        _rgb?.Init(first.Slice(items.RgbOffset, items.RgbSize), context);
        _wave?.Init(first.Slice(items.WavepacketOffset, LaszipLayeredItems.WavepacketSize), context);
        _bytes?.Init(first.Slice(items.ExtraOffset, items.ExtraBytes), context);
    }

    /// <summary>Number of points of the chunk not yet read.</summary>
    public long Remaining => _pointCount - _read;

    /// <summary>Reads the next point record of the chunk.</summary>
    /// <param name="record">Receives <see cref="LaszipLayeredItems.RecordLength"/> bytes.</param>
    public void ReadPoint(Span<byte> record)
    {
        if (_read >= _pointCount) throw new InvalidOperationException("All points of the chunk were read.");
        if (_read++ == 0)
        {
            _chunk.AsSpan(0, _items.RecordLength).CopyTo(record);
            return;
        }

        int context = _point.Decompress(record);
        _rgb?.Decompress(record.Slice(_items.RgbOffset, _items.RgbSize), context);
        _wave?.Decompress(record.Slice(_items.WavepacketOffset, LaszipLayeredItems.WavepacketSize), context);
        _bytes?.Decompress(record.Slice(_items.ExtraOffset, _items.ExtraBytes), context);
    }

    private static bool IsSelected(int layer, LaszipLayeredItems items, LaszipLayers selection)
    {
        LaszipLayers needed = layer switch
        {
            0 => LaszipLayers.None,
            1 => LaszipLayers.Z,
            2 => LaszipLayers.Classification,
            3 => LaszipLayers.Flags,
            4 => LaszipLayers.Intensity,
            5 => LaszipLayers.ScanAngle,
            6 => LaszipLayers.UserData,
            7 => LaszipLayers.PointSource,
            8 => LaszipLayers.GpsTime,
            _ => FollowerLayer(layer - Laszip14.Point14Layers, items),
        };
        return needed == LaszipLayers.None || (selection & needed) != 0;
    }

    private static LaszipLayers FollowerLayer(int index, LaszipLayeredItems items)
    {
        if (items.RgbSize != 0)
        {
            if (index == 0) return LaszipLayers.Rgb;
            if (items.RgbSize == 8 && index == 1) return LaszipLayers.Nir;
            index -= items.RgbSize == 8 ? 2 : 1;
        }
        if (items.HasWavepacket)
        {
            if (index == 0) return LaszipLayers.Wavepacket;
            index--;
        }
        return LaszipLayers.ExtraBytes;
    }
}
