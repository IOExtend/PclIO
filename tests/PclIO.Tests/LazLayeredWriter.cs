using System.Buffers.Binary;
using System.Text;
using PclIO.Formats.Laz;

namespace PclIO.Tests;

// A small encoder for the layered chunked LAZ compressor (compressor 3, item version 3), written from the LAZ
// specification 1.4 (clauses 8 to 13), so that tests can build LAZ and COPC point data of formats 6 to 10 from records of
// their own and check that the reader returns them unchanged. It reuses the reader's adaptive models, which hold no
// decoding logic, and mirrors every decoding step with the matching encoding step.

/// <summary>Arithmetic encoder of the LAZ data streams (specification clause 8 and 9).</summary>
internal sealed class LazArithmeticEncoder
{
    private const uint MinLength = 0x01000000u;
    private readonly List<byte> _out = [];
    private uint _base;
    private uint _length = 0xFFFFFFFFu;

    public void EncodeBit(LaszipBitModel m, int bit)
    {
        uint x = m.Bit0Prob * (_length >> 13);
        if (bit == 0)
        {
            _length = x;
            m.IncrementBit0();
        }
        else
        {
            AddToBase(x);
            _length -= x;
        }

        if (_length < MinLength) Renorm();
        if (--m.BitsUntilUpdate == 0) m.Update();
    }

    public void EncodeSymbol(LaszipDataModel m, int symbol)
    {
        if ((uint)symbol >= (uint)m.Symbols) throw new ArgumentOutOfRangeException(nameof(symbol));
        uint step = _length >> 15;
        uint x = m.Distribution[symbol] * step;
        AddToBase(x);
        _length = symbol == m.LastSymbol ? _length - x : (m.Distribution[symbol + 1] * step) - x;
        if (_length < MinLength) Renorm();
        m.SymbolCount[symbol]++;
        if (--m.SymbolsUntilUpdate == 0) m.Update();
    }

    public void WriteBits(int bits, uint value)
    {
        if (bits > 19)
        {
            WriteShort((ushort)value);
            value >>= 16;
            bits -= 16;
        }

        _length >>= bits;
        AddToBase(value * _length);
        if (_length < MinLength) Renorm();
    }

    public void WriteShort(ushort value)
    {
        _length >>= 16;
        AddToBase(value * _length);
        if (_length < MinLength) Renorm();
    }

    public void WriteInt(uint value)
    {
        WriteShort((ushort)value);
        WriteShort((ushort)(value >> 16));
    }

    /// <summary>Finishes the stream (specification 8.5.2) and returns its bytes.</summary>
    public byte[] Done()
    {
        bool twoBytes;
        uint initial = _base;
        if (_length > 1u << 25)
        {
            _base += 1u << 24;
            _length = 1u << 23;
            twoBytes = false;
        }
        else
        {
            _base += 1u << 23;
            _length = 1u << 15;
            twoBytes = true;
        }

        if (initial > _base) PropagateCarry();
        Renorm();
        _out.Add(0);
        _out.Add(0);
        if (!twoBytes) _out.Add(0);
        return [.. _out];
    }

    private void AddToBase(uint x)
    {
        uint initial = _base;
        _base += x;
        if (initial > _base) PropagateCarry();
    }

    private void PropagateCarry()
    {
        int i = _out.Count - 1;
        while (_out[i] == 0xFF)
        {
            _out[i] = 0;
            i--;
        }

        _out[i]++;
    }

    private void Renorm()
    {
        do
        {
            _out.Add((byte)(_base >> 24));
            _base <<= 8;
        } while ((_length <<= 8) < MinLength);
    }
}

/// <summary>Integer compressor (specification 9.5): codes the difference between a value and its prediction.</summary>
internal sealed class LazIntegerEncoder
{
    private readonly LazArithmeticEncoder _enc;
    private readonly int _bitsHigh;
    private readonly int _corrBits;
    private readonly int _corrRange;
    private readonly int _corrMin;
    private readonly int _corrMax;
    private readonly LaszipDataModel[] _bitsModels;
    private readonly LaszipDataModel[] _corrector;
    private readonly LaszipBitModel _corrector0 = new();

    public LazIntegerEncoder(LazArithmeticEncoder enc, int bits, int contexts = 1, int bitsHigh = 8)
    {
        _enc = enc;
        _bitsHigh = bitsHigh;
        if (bits is > 0 and < 32)
        {
            _corrBits = bits;
            _corrRange = 1 << bits;
            _corrMin = -(_corrRange / 2);
            _corrMax = _corrMin + _corrRange - 1;
        }
        else
        {
            _corrBits = 32;
        }

        _bitsModels = new LaszipDataModel[contexts];
        for (int i = 0; i < contexts; i++) _bitsModels[i] = new LaszipDataModel(_corrBits + 1);
        _corrector = new LaszipDataModel[_corrBits + 1];
        for (int i = 1; i <= _corrBits; i++) _corrector[i] = new LaszipDataModel(i <= bitsHigh ? 1 << i : 1 << bitsHigh);
    }

    /// <summary>Number of significant bits of the last coded difference.</summary>
    public int K { get; private set; }

    public void Compress(int pred, int real, int context = 0)
    {
        int corr = unchecked(real - pred);
        if (_corrRange != 0)
        {
            if (corr < _corrMin) corr += _corrRange;
            else if (corr > _corrMax) corr -= _corrRange;
        }

        long c1 = corr <= 0 ? -(long)corr : corr - 1L;
        int k = 0;
        while (c1 != 0)
        {
            c1 >>= 1;
            k++;
        }

        K = k;
        _enc.EncodeSymbol(_bitsModels[context], k);
        if (k == 0)
        {
            _enc.EncodeBit(_corrector0, corr);
            return;
        }

        if (k == 32) return;
        uint c = corr < 0 ? (uint)(corr + ((1 << k) - 1)) : (uint)(corr - 1);
        if (k <= _bitsHigh)
        {
            _enc.EncodeSymbol(_corrector[k], (int)c);
        }
        else
        {
            int low = k - _bitsHigh;
            _enc.EncodeSymbol(_corrector[k], (int)(c >> low));
            _enc.WriteBits(low, c & ((1u << low) - 1));
        }
    }
}

/// <summary>Encoder of the Point14 item, version 3 (specification 13.1).</summary>
internal sealed class LazPoint14Encoder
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
        public LazIntegerEncoder Dx = null!, Dy = null!, Z = null!, Intensity = null!, ScanAngle = null!, PointSource = null!, Gps = null!;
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

    private readonly LazArithmeticEncoder[] _layers;
    private readonly Context[] _contexts = [new(), new(), new(), new()];
    private int _current;

    public LazPoint14Encoder(LazArithmeticEncoder[] layers, ReadOnlySpan<byte> first)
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
        c.Dx = new LazIntegerEncoder(_layers[0], 32, 2);
        c.Dy = new LazIntegerEncoder(_layers[0], 32, 22);
        c.Z = new LazIntegerEncoder(_layers[1], 32, 20);
        c.Classification = new LaszipDataModel?[64];
        c.Flags = new LaszipDataModel?[64];
        c.Intensity = new LazIntegerEncoder(_layers[4], 16, 4);
        c.ScanAngle = new LazIntegerEncoder(_layers[5], 16, 2);
        c.UserData = new LaszipDataModel?[64];
        c.PointSource = new LazIntegerEncoder(_layers[7], 16);
        c.Gps = new LazIntegerEncoder(_layers[8], 32, 9);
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
internal abstract class LazFollowerEncoder
{
    private readonly bool[] _used = new bool[4];
    private readonly byte[][] _last;
    private int _current;

    protected LazFollowerEncoder(ReadOnlySpan<byte> first, int context)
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
internal sealed class LazRgbNir14Encoder : LazFollowerEncoder
{
    private readonly LazArithmeticEncoder _rgb;
    private readonly LazArithmeticEncoder? _nir;
    private readonly LaszipDataModel[][] _rgbModels = new LaszipDataModel[4][];
    private readonly LaszipDataModel[][] _nirModels = new LaszipDataModel[4][];

    public LazRgbNir14Encoder(LazArithmeticEncoder rgb, LazArithmeticEncoder? nir, ReadOnlySpan<byte> first, int context)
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

/// <summary>Encoder of Byte14 (specification 13.4).</summary>
internal sealed class LazByte14Encoder : LazFollowerEncoder
{
    private readonly LazArithmeticEncoder[] _layers;
    private readonly LaszipDataModel[][] _models = new LaszipDataModel[4][];

    public LazByte14Encoder(LazArithmeticEncoder[] layers, ReadOnlySpan<byte> first, int context) : base(first, context)
    {
        _layers = layers;
        CreateModels(context);
    }

    protected override void CreateModels(int context)
    {
        _models[context] = new LaszipDataModel[_layers.Length];
        for (int i = 0; i < _layers.Length; i++) _models[context][i] = new LaszipDataModel(256);
    }

    protected override void CompressItem(ReadOnlySpan<byte> item, ReadOnlySpan<byte> last, int context)
    {
        for (int i = 0; i < _layers.Length; i++) _layers[i].EncodeSymbol(_models[context][i], (item[i] - last[i]) & 0xFF);
    }
}

/// <summary>Encoder of Wavepacket14 (specification 13.5).</summary>
internal sealed class LazWavepacket14Encoder : LazFollowerEncoder
{
    private sealed class Models
    {
        public LaszipDataModel PacketIndex = null!;
        public readonly LaszipDataModel[] OffsetKind = new LaszipDataModel[4];
        public LazIntegerEncoder OffsetDiff = null!, PacketSize = null!, ReturnPoint = null!, Xyz = null!;
        public int LastOffsetKind, LastOffsetDiff;
    }

    private readonly LazArithmeticEncoder _layer;
    private readonly Models[] _models = new Models[4];

    public LazWavepacket14Encoder(LazArithmeticEncoder layer, ReadOnlySpan<byte> first, int context) : base(first, context)
    {
        _layer = layer;
        CreateModels(context);
    }

    protected override void CreateModels(int context)
    {
        var m = new Models { PacketIndex = new LaszipDataModel(256) };
        for (int i = 0; i < 4; i++) m.OffsetKind[i] = new LaszipDataModel(4);
        m.OffsetDiff = new LazIntegerEncoder(_layer, 32);
        m.PacketSize = new LazIntegerEncoder(_layer, 32);
        m.ReturnPoint = new LazIntegerEncoder(_layer, 32);
        m.Xyz = new LazIntegerEncoder(_layer, 32, 3);
        _models[context] = m;
    }

    protected override void CompressItem(ReadOnlySpan<byte> item, ReadOnlySpan<byte> last, int context)
    {
        var m = _models[context];
        _layer.EncodeSymbol(m.PacketIndex, item[0]);

        ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(item[1..]);
        ulong lastOffset = BinaryPrimitives.ReadUInt64LittleEndian(last[1..]);
        uint lastSize = BinaryPrimitives.ReadUInt32LittleEndian(last[9..]);
        long diff = unchecked((long)(offset - lastOffset));
        int kind = offset == lastOffset ? 0 : offset == lastOffset + lastSize ? 1 : diff is >= int.MinValue and <= int.MaxValue ? 2 : 3;
        _layer.EncodeSymbol(m.OffsetKind[m.LastOffsetKind], kind);
        m.LastOffsetKind = kind;
        if (kind == 2)
        {
            m.OffsetDiff.Compress(m.LastOffsetDiff, (int)diff);
            m.LastOffsetDiff = (int)diff;
        }
        else if (kind == 3)
        {
            _layer.WriteInt((uint)offset);
            _layer.WriteInt((uint)(offset >> 32));
        }

        m.PacketSize.Compress((int)lastSize, BinaryPrimitives.ReadInt32LittleEndian(item[9..]));
        m.ReturnPoint.Compress(BinaryPrimitives.ReadInt32LittleEndian(last[13..]), BinaryPrimitives.ReadInt32LittleEndian(item[13..]));
        for (int i = 0; i < 3; i++)
        {
            int at = 17 + (i * 4);
            m.Xyz.Compress(BinaryPrimitives.ReadInt32LittleEndian(last[at..]), BinaryPrimitives.ReadInt32LittleEndian(item[at..]), i);
        }
    }
}

/// <summary>Builds layered chunks, chunk tables and whole LAZ files of point formats 6 to 10 for tests.</summary>
internal static class LazLayeredWriter
{
    /// <summary>LAS record length of a point format without extra bytes.</summary>
    public static int BaseRecordLength(int pointFormat) => pointFormat switch
    {
        6 => 30,
        7 => 36,
        8 => 38,
        9 => 59,
        10 => 67,
        _ => throw new ArgumentOutOfRangeException(nameof(pointFormat)),
    };

    /// <summary>
    /// Compresses the records of one chunk. A layer whose field keeps the value of the first point in every record is
    /// written empty, as the specification allows. No records give an empty chunk, as some writers close a file with.
    /// </summary>
    public static byte[] CompressChunk(int pointFormat, int extraBytes, IReadOnlyList<byte[]> records)
    {
        int rgbSize = pointFormat == 7 ? 6 : pointFormat is 8 or 10 ? 8 : 0;
        bool wave = pointFormat is 9 or 10;
        int rgbOffset = 30, waveOffset = 30 + rgbSize, extraOffset = waveOffset + (wave ? 29 : 0);
        if (records.Count == 0) return [];
        byte[] first = records[0];
        var output = new List<byte>(first);

        var point = new LazArithmeticEncoder[9];
        for (int i = 0; i < point.Length; i++) point[i] = new LazArithmeticEncoder();
        var pointEncoder = new LazPoint14Encoder(point, first);
        int context = LaszipPoint14.Read(first).ScannerChannel;

        LazArithmeticEncoder? rgb = rgbSize != 0 ? new() : null;
        LazArithmeticEncoder? nir = rgbSize == 8 ? new() : null;
        LazArithmeticEncoder? wavepacket = wave ? new() : null;
        var bytes = new LazArithmeticEncoder[extraBytes];
        for (int i = 0; i < extraBytes; i++) bytes[i] = new LazArithmeticEncoder();

        var rgbEncoder = rgb != null ? new LazRgbNir14Encoder(rgb, nir, first.AsSpan(rgbOffset, rgbSize), context) : null;
        var waveEncoder = wavepacket != null ? new LazWavepacket14Encoder(wavepacket, first.AsSpan(waveOffset, 29), context) : null;
        var byteEncoder = extraBytes > 0 ? new LazByte14Encoder(bytes, first.AsSpan(extraOffset, extraBytes), context) : null;

        for (int p = 1; p < records.Count; p++)
        {
            byte[] record = records[p];
            int itemContext = pointEncoder.Compress(record);
            rgbEncoder?.Compress(record.AsSpan(rgbOffset, rgbSize), itemContext);
            waveEncoder?.Compress(record.AsSpan(waveOffset, 29), itemContext);
            byteEncoder?.Compress(record.AsSpan(extraOffset, extraBytes), itemContext);
        }

        // Ranges of the record each Point14 layer covers, to tell whether the layer changes in the chunk.
        (int Offset, int Length, int Mask)[] pointFields =
        [
            (0, 0, 0), (8, 4, 0xFF), (16, 1, 0xFF), (15, 1, 0xCF), (12, 2, 0xFF), (18, 2, 0xFF), (17, 1, 0xFF), (20, 2, 0xFF), (22, 8, 0xFF),
        ];
        var layers = new List<byte[]>();
        for (int i = 0; i < point.Length; i++)
            layers.Add(i == 0 || Changes(records, pointFields[i].Offset, pointFields[i].Length, pointFields[i].Mask) ? point[i].Done() : []);
        if (rgb != null) layers.Add(Changes(records, rgbOffset, 6, 0xFF) ? rgb.Done() : []);
        if (nir != null) layers.Add(Changes(records, rgbOffset + 6, 2, 0xFF) ? nir.Done() : []);
        if (wavepacket != null) layers.Add(Changes(records, waveOffset, 29, 0xFF) ? wavepacket.Done() : []);
        for (int i = 0; i < extraBytes; i++) layers.Add(Changes(records, extraOffset + i, 1, 0xFF) ? bytes[i].Done() : []);

        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)records.Count);
        output.AddRange(word.ToArray());
        foreach (var layer in layers)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)layer.Length);
            output.AddRange(word.ToArray());
        }
        foreach (var layer in layers) output.AddRange(layer);
        return [.. output];
    }

    /// <summary>Compresses a chunk table (specification 10.3): chunk point counts when chunks vary in size, and byte sizes.</summary>
    public static byte[] CompressChunkTable(IReadOnlyList<(int Points, int Bytes)> chunks, bool variable)
    {
        var enc = new LazArithmeticEncoder();
        var ic = new LazIntegerEncoder(enc, 32, 2);
        int lastPoints = 0, lastBytes = 0;
        foreach (var (points, bytes) in chunks)
        {
            if (variable)
            {
                ic.Compress(lastPoints, points, 0);
                lastPoints = points;
            }
            ic.Compress(lastBytes, bytes, 1);
            lastBytes = bytes;
        }

        byte[] data = enc.Done();
        byte[] table = new byte[8 + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(table, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(4), (uint)chunks.Count);
        data.CopyTo(table, 8);
        return table;
    }

    /// <summary>The LASzip record (specification clause 7) for the layered compressor and its item list.</summary>
    public static byte[] LaszipRecord(int pointFormat, int extraBytes, uint chunkSize, ushort itemVersion = 3)
    {
        var items = new List<(ushort Type, ushort Size)> { (10, 30) };
        if (pointFormat == 7) items.Add((11, 6));
        if (pointFormat is 8 or 10) items.Add((12, 8));
        if (pointFormat is 9 or 10) items.Add((13, 29));
        if (extraBytes > 0) items.Add((14, (ushort)extraBytes));

        byte[] vlr = new byte[34 + (items.Count * 6)];
        BinaryPrimitives.WriteUInt16LittleEndian(vlr, 3); // layered chunked compressor
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(2), 0); // arithmetic coder
        vlr[4] = 3; // version 3.4 release 3 of the format description
        vlr[5] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(6), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(vlr.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(vlr.AsSpan(12), chunkSize);
        BinaryPrimitives.WriteInt64LittleEndian(vlr.AsSpan(16), -1);
        BinaryPrimitives.WriteInt64LittleEndian(vlr.AsSpan(24), -1);
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(32), (ushort)items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(34 + (i * 6)), items[i].Type);
            BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(36 + (i * 6)), items[i].Size);
            BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(38 + (i * 6)), itemVersion);
        }
        return vlr;
    }

    /// <summary>
    /// Builds a LAZ file: LAS 1.4 or 1.5 header with scale 0.01 and offset 0, the LASzip record, the chunks and the chunk
    /// table. <paramref name="chunkSizes"/> splits the records into chunks; with <paramref name="variable"/> the chunk table
    /// lists the point count of each chunk, otherwise every chunk but the last holds <paramref name="fixedChunkSize"/>.
    /// </summary>
    public static byte[] BuildFile(int pointFormat, int extraBytes, IReadOnlyList<byte[]> records, IReadOnlyList<int> chunkSizes,
        bool variable, int minor = 4, uint fixedChunkSize = 50000, ushort itemVersion = 3, Func<byte[], byte[]>? editLaszipRecord = null,
        (string UserId, ushort RecordId, byte[] Data)? vlr = null, (string UserId, ushort RecordId, byte[] Data)? evlr = null)
    {
        int recordLength = BaseRecordLength(pointFormat) + extraBytes;
        int headerSize = minor >= 5 ? 393 : 375;
        byte[] vlrPayload = LaszipRecord(pointFormat, extraBytes, variable ? uint.MaxValue : fixedChunkSize, itemVersion);
        if (editLaszipRecord != null) vlrPayload = editLaszipRecord(vlrPayload);
        int pointDataOffset = headerSize + 54 + vlrPayload.Length;
        if (vlr is { } record) pointDataOffset += 54 + record.Data.Length;

        var chunks = new List<byte[]>();
        int index = 0;
        foreach (int size in chunkSizes)
        {
            chunks.Add(CompressChunk(pointFormat, extraBytes, records.Skip(index).Take(size).ToList()));
            index += size;
        }
        if (index != records.Count) throw new ArgumentException("Chunk sizes do not add up to the record count.", nameof(chunkSizes));

        byte[] table = CompressChunkTable(chunks.Select((c, i) => (chunkSizes[i], c.Length)).ToList(), variable);
        long tableOffset = pointDataOffset + 8L + chunks.Sum(c => (long)c.Length);

        var file = new List<byte>();
        byte[] header = new byte[headerSize];
        "LASF"u8.CopyTo(header);
        header[24] = 1;
        header[25] = (byte)minor;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(94), (ushort)headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(96), (uint)pointDataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(100), vlr.HasValue ? 2u : 1u);
        header[104] = (byte)(pointFormat | 0x80);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(105), (ushort)recordLength);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(131), 0.01);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(139), 0.01);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(147), 0.01);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(247), (ulong)records.Count);
        if (evlr.HasValue)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(235), (ulong)(tableOffset + table.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(243), 1);
        }
        file.AddRange(header);

        byte[] vlrHeader = new byte[54];
        Encoding.ASCII.GetBytes("laszip encoded").CopyTo(vlrHeader, 2);
        BinaryPrimitives.WriteUInt16LittleEndian(vlrHeader.AsSpan(18), 22204);
        BinaryPrimitives.WriteUInt16LittleEndian(vlrHeader.AsSpan(20), (ushort)vlrPayload.Length);
        file.AddRange(vlrHeader);
        file.AddRange(vlrPayload);
        if (vlr is { } extraVlr)
        {
            byte[] extraHeader = new byte[54];
            Encoding.ASCII.GetBytes(extraVlr.UserId).CopyTo(extraHeader, 2);
            BinaryPrimitives.WriteUInt16LittleEndian(extraHeader.AsSpan(18), extraVlr.RecordId);
            BinaryPrimitives.WriteUInt16LittleEndian(extraHeader.AsSpan(20), (ushort)extraVlr.Data.Length);
            file.AddRange(extraHeader);
            file.AddRange(extraVlr.Data);
        }

        byte[] offset = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(offset, tableOffset);
        file.AddRange(offset);
        foreach (var chunk in chunks) file.AddRange(chunk);
        file.AddRange(table);
        if (evlr is { } extended)
        {
            byte[] extendedHeader = new byte[60];
            Encoding.ASCII.GetBytes(extended.UserId).CopyTo(extendedHeader, 2);
            BinaryPrimitives.WriteUInt16LittleEndian(extendedHeader.AsSpan(18), extended.RecordId);
            BinaryPrimitives.WriteUInt64LittleEndian(extendedHeader.AsSpan(20), (ulong)extended.Data.Length);
            file.AddRange(extendedHeader);
            file.AddRange(extended.Data);
        }
        return [.. file];
    }

    private static bool Changes(IReadOnlyList<byte[]> records, int offset, int length, int mask)
    {
        for (int p = 1; p < records.Count; p++)
            for (int i = 0; i < length; i++)
                if (((records[p][offset + i] ^ records[0][offset + i]) & mask) != 0) return true;
        return false;
    }
}
