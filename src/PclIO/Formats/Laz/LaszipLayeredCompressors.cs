using System.Buffers.Binary;

namespace PclIO.Formats.Laz;

// Encoders for the layered chunked compressor (compressor 3) of LAS point formats 6 to 10, item version 3, written from
// the LAZ specification 1.4 (clauses 10 to 13) as the inverse of the decoders in LaszipLayeredDecompressors.cs. They
// reuse the decoders' adaptive models and mirror every decoding step with the matching encoding step.

/// <summary>Encoder of the Point14 item, version 3 (specification 13.1).</summary>
internal sealed class LaszipPoint14Compressor
{
    private sealed class Context
    {
        public bool Used;
        public LaszipPoint14 Last;
        public LaszipDataModel[] ChangedValues = null!;
        public LaszipDataModel ScannerChannel = null!;
        public LaszipDataModel?[] NumberOfReturns = null!;
        public LaszipDataModel ReturnNumberSameTime = null!;
        public LaszipDataModel?[] ReturnNumber = null!;
        public LaszipIntegerEncoder Dx = null!, Dy = null!, Z = null!, Intensity = null!, ScanAngle = null!, PointSource = null!, Gps = null!;
        public LaszipDataModel?[] Classification = null!, Flags = null!, UserData = null!;
        public LaszipDataModel GpsZeroDelta = null!, GpsCase = null!;
        public readonly StreamingMedian5[] MedianX = new StreamingMedian5[12];
        public readonly StreamingMedian5[] MedianY = new StreamingMedian5[12];
        public readonly int[] LastZ = new int[8];
        public readonly ushort[] LastIntensity = new ushort[8];
        public readonly long[] GpsTime = new long[4];
        public readonly int[] GpsDelta = new int[4];
        public readonly int[] GpsMisses = new int[4];
        public int GpsFrame, GpsNextFrame;
    }

    private readonly LaszipArithmeticEncoder[] _layers;
    private readonly Context[] _contexts = [new(), new(), new(), new()];
    private int _current;

    public LaszipPoint14Compressor(LaszipArithmeticEncoder[] layers, ReadOnlySpan<byte> first)
    {
        _layers = layers;
        var point = LaszipPoint14.Read(first);
        _current = point.ScannerChannel;
        InitContext(_contexts[_current], point);
    }

    /// <summary>Codes a point and returns the context the other items of the record use.</summary>
    public int Compress(ReadOnlySpan<byte> record)
    {
        var point = LaszipPoint14.Read(record);
        var xy = _layers[0];
        var context = _contexts[_current];
        var last = context.Last;
        int target = point.ScannerChannel;
        bool channelChanged = target != _current;
        var targetLast = channelChanged && _contexts[target].Used ? _contexts[target].Last : last;

        bool gpsChanged = point.GpsTime != targetLast.GpsTime;
        int lastR = targetLast.ReturnNumber, lastN = targetLast.NumberOfReturns;
        int r = point.ReturnNumber, n = point.NumberOfReturns;
        int rCase = r == lastR ? 0 : r == ((lastR + 1) & 15) ? 1 : r == ((lastR + 15) & 15) ? 2 : 3;
        int changed = rCase | (n != lastN ? 4 : 0) | (point.ScanAngle != targetLast.ScanAngle ? 8 : 0)
            | (gpsChanged ? 16 : 0) | (point.PointSourceId != targetLast.PointSourceId ? 32 : 0) | (channelChanged ? 64 : 0);

        int lastClass = (Laszip14.ReturnClass(last.ReturnNumber, last.NumberOfReturns) << 1) | (last.GpsTimeChanged ? 1 : 0);
        xy.EncodeSymbol(context.ChangedValues[lastClass], changed);
        if (channelChanged)
        {
            xy.EncodeSymbol(context.ScannerChannel, (target - _current - 1) & 3);
            if (!_contexts[target].Used) InitContext(_contexts[target], last);
            _current = target;
            context = _contexts[target];
            last = context.Last;
        }

        if ((changed & 4) != 0) xy.EncodeSymbol(context.NumberOfReturns[lastN] ??= new LaszipDataModel(16), n);
        if (rCase == 3)
        {
            if (gpsChanged) xy.EncodeSymbol(context.ReturnNumber[lastR] ??= new LaszipDataModel(16), r);
            else xy.EncodeSymbol(context.ReturnNumberSameTime, (r - lastR - 2) & 15);
        }

        int m = Laszip14.ReturnMap[n, r];
        int l = Laszip14.ReturnLevel[n, r];
        int cpr = Laszip14.ReturnClass(r, n);
        int mGps = (m << 1) | (gpsChanged ? 1 : 0);

        int dx = unchecked(point.X - last.X);
        context.Dx.Compress(context.MedianX[mGps].Get(), dx, n == 1 ? 1 : 0);
        context.MedianX[mGps].Add(dx);
        int kx = context.Dx.K;
        int dy = unchecked(point.Y - last.Y);
        context.Dy.Compress(context.MedianY[mGps].Get(), dy, Laszip14.BitsInstance(kx, 20, n));
        context.MedianY[mGps].Add(dy);

        int kxy = (kx + context.Dy.K) / 2;
        context.Z.Compress(context.LastZ[l], point.Z, Laszip14.BitsInstance(kxy, 18, n));
        context.LastZ[l] = point.Z;

        int classInstance = ((last.Classification & 0x1F) << 1) | (cpr == 3 ? 1 : 0);
        _layers[2].EncodeSymbol(context.Classification[classInstance] ??= new LaszipDataModel(256), point.Classification);

        int lastFlags = (last.EdgeOfFlightLine << 5) | (last.ScanDirection << 4) | last.ClassificationFlags;
        int flags = (point.EdgeOfFlightLine << 5) | (point.ScanDirection << 4) | point.ClassificationFlags;
        _layers[3].EncodeSymbol(context.Flags[lastFlags] ??= new LaszipDataModel(64), flags);

        int slot = (cpr << 1) | (gpsChanged ? 1 : 0);
        context.Intensity.Compress(context.LastIntensity[slot], point.Intensity, cpr);
        context.LastIntensity[slot] = point.Intensity;

        if ((changed & 8) != 0) context.ScanAngle.Compress(last.ScanAngle, point.ScanAngle, gpsChanged ? 1 : 0);
        _layers[6].EncodeSymbol(context.UserData[last.UserData / 4] ??= new LaszipDataModel(256), point.UserData);
        if ((changed & 32) != 0) context.PointSource.Compress(last.PointSourceId, point.PointSourceId);
        if (gpsChanged) EncodeGpsTime(context, point.GpsTime);

        point.GpsTimeChanged = gpsChanged;
        context.Last = point;
        return channelChanged ? _current : 0;
    }

    private void InitContext(Context c, in LaszipPoint14 initial)
    {
        c.ChangedValues = new LaszipDataModel[8];
        for (int i = 0; i < 8; i++) c.ChangedValues[i] = new LaszipDataModel(128);
        c.ScannerChannel = new LaszipDataModel(3);
        c.NumberOfReturns = new LaszipDataModel?[16];
        c.ReturnNumberSameTime = new LaszipDataModel(13);
        c.ReturnNumber = new LaszipDataModel?[16];
        c.Dx = new LaszipIntegerEncoder(_layers[0], 32, 2);
        c.Dy = new LaszipIntegerEncoder(_layers[0], 32, 22);
        c.Z = new LaszipIntegerEncoder(_layers[1], 32, 20);
        c.Classification = new LaszipDataModel?[64];
        c.Flags = new LaszipDataModel?[64];
        c.Intensity = new LaszipIntegerEncoder(_layers[4], 16, 4);
        c.ScanAngle = new LaszipIntegerEncoder(_layers[5], 16, 2);
        c.UserData = new LaszipDataModel?[64];
        c.PointSource = new LaszipIntegerEncoder(_layers[7], 16);
        c.Gps = new LaszipIntegerEncoder(_layers[8], 32, 9);
        c.GpsZeroDelta = new LaszipDataModel(5);
        c.GpsCase = new LaszipDataModel(Laszip14.GpsCaseSymbols);
        for (int i = 0; i < 12; i++)
        {
            c.MedianX[i].Init();
            c.MedianY[i].Init();
        }
        Array.Fill(c.LastZ, initial.Z);
        Array.Fill(c.LastIntensity, initial.Intensity);
        Array.Clear(c.GpsTime);
        Array.Clear(c.GpsDelta);
        Array.Clear(c.GpsMisses);
        c.GpsTime[0] = initial.GpsTime;
        c.GpsFrame = 0;
        c.GpsNextFrame = 0;
        c.Last = initial;
        c.Used = true;
    }

    // Picks a case for the GPS time: a multiple of the delta of the current reference frame when the difference fits 32
    // bits, a switch to another frame whose time is that close, or a full time that opens the next frame.
    private void EncodeGpsTime(Context c, long time)
    {
        var enc = _layers[8];
        if (!FitsInt(time - c.GpsTime[c.GpsFrame]))
        {
            for (int step = 1; step < 4; step++)
            {
                int frame = (c.GpsFrame + step) & 3;
                if (!FitsInt(time - c.GpsTime[frame])) continue;
                if (c.GpsDelta[c.GpsFrame] == 0) enc.EncodeSymbol(c.GpsZeroDelta, step + 1);
                else enc.EncodeSymbol(c.GpsCase, Laszip14.GpsCodeFull + step);
                c.GpsFrame = frame;
                EncodeDifference(c, time);
                return;
            }

            if (c.GpsDelta[c.GpsFrame] == 0) enc.EncodeSymbol(c.GpsZeroDelta, 1);
            else enc.EncodeSymbol(c.GpsCase, Laszip14.GpsCodeFull);
            c.Gps.Compress((int)(c.GpsTime[c.GpsFrame] >> 32), (int)(time >> 32), 8);
            enc.WriteInt((uint)time);
            c.GpsNextFrame = (c.GpsNextFrame + 1) & 3;
            c.GpsFrame = c.GpsNextFrame;
            c.GpsTime[c.GpsFrame] = time;
            c.GpsDelta[c.GpsFrame] = 0;
            c.GpsMisses[c.GpsFrame] = 0;
            return;
        }

        EncodeDifference(c, time);
    }

    private void EncodeDifference(Context c, long time)
    {
        var enc = _layers[8];
        int frame = c.GpsFrame;
        int diff = (int)(time - c.GpsTime[frame]);
        int delta = c.GpsDelta[frame];
        if (delta == 0)
        {
            enc.EncodeSymbol(c.GpsZeroDelta, 0);
            c.Gps.Compress(0, diff, 0);
            c.GpsDelta[frame] = diff;
            c.GpsMisses[frame] = 0;
        }
        else
        {
            // Nearest multiple of the delta, from a single-precision quotient rounded half away from zero; any
            // rounding gives a valid stream, this one gives the bytes widely used writers produce.
            double quotient = (float)diff / (float)delta;
            long multi = quotient >= 0 ? (long)(quotient + 0.5) : (long)(quotient - 0.5);
            if (multi == 1)
            {
                enc.EncodeSymbol(c.GpsCase, 1);
                c.Gps.Compress(delta, diff, 1);
                c.GpsMisses[frame] = 0;
            }
            else if (multi > 1 && multi < Laszip14.GpsMulti)
            {
                enc.EncodeSymbol(c.GpsCase, (int)multi);
                c.Gps.Compress(unchecked((int)multi * delta), diff, multi < 10 ? 2 : 3);
            }
            else if (multi >= Laszip14.GpsMulti)
            {
                enc.EncodeSymbol(c.GpsCase, Laszip14.GpsMulti);
                c.Gps.Compress(unchecked(Laszip14.GpsMulti * delta), diff, 4);
                CountMiss(c, frame, diff);
            }
            else if (multi < 0 && multi > Laszip14.GpsMultiMinus)
            {
                enc.EncodeSymbol(c.GpsCase, Laszip14.GpsMulti - (int)multi);
                c.Gps.Compress(unchecked((int)multi * delta), diff, 5);
            }
            else if (multi <= Laszip14.GpsMultiMinus)
            {
                enc.EncodeSymbol(c.GpsCase, Laszip14.GpsMulti - Laszip14.GpsMultiMinus);
                c.Gps.Compress(unchecked(Laszip14.GpsMultiMinus * delta), diff, 6);
                CountMiss(c, frame, diff);
            }
            else
            {
                enc.EncodeSymbol(c.GpsCase, 0);
                c.Gps.Compress(0, diff, 7);
                CountMiss(c, frame, diff);
            }
        }

        c.GpsTime[frame] = time;
    }

    private static void CountMiss(Context c, int frame, int diff)
    {
        if (++c.GpsMisses[frame] > 3)
        {
            c.GpsDelta[frame] = diff;
            c.GpsMisses[frame] = 0;
        }
    }

    private static bool FitsInt(long value) => value is >= int.MinValue and <= int.MaxValue;
}

/// <summary>
/// Encoder side of the items after Point14, with the same context bookkeeping as the reader (specification 11.2).
/// </summary>
internal abstract class LaszipFollowerCompressor
{
    private readonly bool[] _used = new bool[4];
    private readonly byte[][] _last;
    private int _current;

    protected LaszipFollowerCompressor(ReadOnlySpan<byte> first, int context)
    {
        _last = [new byte[first.Length], new byte[first.Length], new byte[first.Length], new byte[first.Length]];
        _current = context;
        first.CopyTo(_last[context]);
        _used[context] = true;
    }

    public void Compress(ReadOnlySpan<byte> item, int context)
    {
        int lastContext = _current;
        if (context != _current)
        {
            _current = context;
            if (!_used[context])
            {
                _last[lastContext].CopyTo(_last[context], 0);
                _used[context] = true;
                CreateModels(context);
                lastContext = context;
            }
        }

        CompressItem(item, _last[lastContext], _current);
        item.CopyTo(_last[lastContext]);
    }

    protected abstract void CreateModels(int context);

    protected abstract void CompressItem(ReadOnlySpan<byte> item, ReadOnlySpan<byte> last, int context);
}

/// <summary>Encoder of RGB14 and RGBNIR14 (specification 13.2 and 13.3).</summary>
internal sealed class LaszipRgbNir14Compressor : LaszipFollowerCompressor
{
    private readonly LaszipArithmeticEncoder _rgb;
    private readonly LaszipArithmeticEncoder? _nir;
    private readonly LaszipDataModel[][] _rgbModels = new LaszipDataModel[4][];
    private readonly LaszipDataModel[][] _nirModels = new LaszipDataModel[4][];

    public LaszipRgbNir14Compressor(LaszipArithmeticEncoder rgb, LaszipArithmeticEncoder? nir, ReadOnlySpan<byte> first, int context)
        : base(first, context)
    {
        _rgb = rgb;
        _nir = nir;
        CreateModels(context);
    }

    protected override void CreateModels(int context)
    {
        var rgb = new LaszipDataModel[7];
        rgb[0] = new LaszipDataModel(128);
        for (int i = 1; i < 7; i++) rgb[i] = new LaszipDataModel(256);
        _rgbModels[context] = rgb;
        _nirModels[context] = [new LaszipDataModel(4), new LaszipDataModel(256), new LaszipDataModel(256)];
    }

    protected override void CompressItem(ReadOnlySpan<byte> item, ReadOnlySpan<byte> last, int context)
    {
        var m = _rgbModels[context];
        bool grey = item[2] == item[0] && item[4] == item[0] && item[3] == item[1] && item[5] == item[1];
        // Bits 2 to 5 say which green and blue bytes changed; they are written for grey colours too, though the
        // reader then ignores them and copies red (bit 6 clear).
        int changed = (item[0] != last[0] ? 1 : 0) | (item[1] != last[1] ? 2 : 0)
            | (item[2] != last[2] ? 4 : 0) | (item[3] != last[3] ? 8 : 0)
            | (item[4] != last[4] ? 16 : 0) | (item[5] != last[5] ? 32 : 0) | (grey ? 0 : 64);

        _rgb.EncodeSymbol(m[0], changed);
        if ((changed & 1) != 0) _rgb.EncodeSymbol(m[1], (item[0] - last[0]) & 0xFF);
        if ((changed & 2) != 0) _rgb.EncodeSymbol(m[2], (item[1] - last[1]) & 0xFF);
        if (!grey)
        {
            int diff = item[0] - last[0];
            if ((changed & 4) != 0) _rgb.EncodeSymbol(m[3], (item[2] - Laszip14.ClampByte(diff + last[2])) & 0xFF);
            if ((changed & 16) != 0)
            {
                int blue = (diff + (item[2] - last[2])) / 2;
                _rgb.EncodeSymbol(m[5], (item[4] - Laszip14.ClampByte(blue + last[4])) & 0xFF);
            }

            diff = item[1] - last[1];
            if ((changed & 8) != 0) _rgb.EncodeSymbol(m[4], (item[3] - Laszip14.ClampByte(diff + last[3])) & 0xFF);
            if ((changed & 32) != 0)
            {
                int blue = (diff + (item[3] - last[3])) / 2;
                _rgb.EncodeSymbol(m[6], (item[5] - Laszip14.ClampByte(blue + last[5])) & 0xFF);
            }
        }

        if (_nir == null) return;
        var n = _nirModels[context];
        int nirChanged = (item[6] != last[6] ? 1 : 0) | (item[7] != last[7] ? 2 : 0);
        _nir.EncodeSymbol(n[0], nirChanged);
        if ((nirChanged & 1) != 0) _nir.EncodeSymbol(n[1], (item[6] - last[6]) & 0xFF);
        if ((nirChanged & 2) != 0) _nir.EncodeSymbol(n[2], (item[7] - last[7]) & 0xFF);
    }
}
