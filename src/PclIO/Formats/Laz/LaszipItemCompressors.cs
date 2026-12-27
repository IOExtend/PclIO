using System.Buffers.Binary;

namespace PclIO.Formats.Laz;

/// <summary>
/// Compressor for LASzip POINT10 v2 records, the inverse of <see cref="LaszipPoint10Decompressor"/>: every model and
/// prediction the decoder uses is updated here in the same order.
/// </summary>
internal sealed class LaszipPoint10Compressor
{
    private readonly LaszipArithmeticEncoder _enc;
    private readonly LaszipDataModel _mChangedValues = new(64);
    private readonly LaszipIntegerEncoder _icIntensity;
    private readonly LaszipDataModel[] _mScanAngleRank = [new(256), new(256)];
    private readonly LaszipIntegerEncoder _icPointSourceId;
    private readonly LaszipDataModel?[] _mBitByte = new LaszipDataModel?[256];
    private readonly LaszipDataModel?[] _mClassification = new LaszipDataModel?[256];
    private readonly LaszipDataModel?[] _mUserData = new LaszipDataModel?[256];
    private readonly LaszipIntegerEncoder _icDx;
    private readonly LaszipIntegerEncoder _icDy;
    private readonly LaszipIntegerEncoder _icZ;

    private readonly StreamingMedian5[] _lastXDiffMedian5 = new StreamingMedian5[16];
    private readonly StreamingMedian5[] _lastYDiffMedian5 = new StreamingMedian5[16];
    private readonly ushort[] _lastIntensity = new ushort[16];
    private readonly int[] _lastHeight = new int[8];
    private readonly byte[] _last = new byte[20];

    /// <summary>Starts a chunk whose first record, stored raw before the stream, is <paramref name="first"/>.</summary>
    public LaszipPoint10Compressor(LaszipArithmeticEncoder enc, ReadOnlySpan<byte> first)
    {
        _enc = enc;
        _icIntensity = new LaszipIntegerEncoder(enc, 16, 4);
        _icPointSourceId = new LaszipIntegerEncoder(enc, 16);
        _icDx = new LaszipIntegerEncoder(enc, 32, 2);
        _icDy = new LaszipIntegerEncoder(enc, 32, 22);
        _icZ = new LaszipIntegerEncoder(enc, 32, 20);
        for (int i = 0; i < 16; i++)
        {
            _lastXDiffMedian5[i].Init();
            _lastYDiffMedian5[i].Init();
        }

        first[..20].CopyTo(_last);
    }

    public void Compress(ReadOnlySpan<byte> item)
    {
        int r = item[14] & 7;
        int n = (item[14] >> 3) & 7;
        int m = LaszipLookupTables.ReturnMap[n, r];
        int l = LaszipLookupTables.ReturnLevel[n, r];
        ushort intensity = BinaryPrimitives.ReadUInt16LittleEndian(item[12..]);
        ushort pointSource = BinaryPrimitives.ReadUInt16LittleEndian(item[18..]);
        ushort lastPointSource = BinaryPrimitives.ReadUInt16LittleEndian(_last.AsSpan(18));

        int changed = (_last[14] != item[14] ? 32 : 0)
            | (_lastIntensity[m] != intensity ? 16 : 0)
            | (_last[15] != item[15] ? 8 : 0)
            | (_last[16] != item[16] ? 4 : 0)
            | (_last[17] != item[17] ? 2 : 0)
            | (lastPointSource != pointSource ? 1 : 0);
        _enc.EncodeSymbol(_mChangedValues, changed);

        if ((changed & 32) != 0) _enc.EncodeSymbol(_mBitByte[_last[14]] ??= new LaszipDataModel(256), item[14]);
        if ((changed & 16) != 0)
        {
            _icIntensity.Compress(_lastIntensity[m], intensity, m < 3 ? m : 3);
            _lastIntensity[m] = intensity;
        }

        if ((changed & 8) != 0) _enc.EncodeSymbol(_mClassification[_last[15]] ??= new LaszipDataModel(256), item[15]);
        if ((changed & 4) != 0) _enc.EncodeSymbol(_mScanAngleRank[(item[14] >> 6) & 1], (item[16] - _last[16]) & 0xFF);
        if ((changed & 2) != 0) _enc.EncodeSymbol(_mUserData[_last[17]] ??= new LaszipDataModel(256), item[17]);
        if ((changed & 1) != 0) _icPointSourceId.Compress(lastPointSource, pointSource);

        int single = n == 1 ? 1 : 0;
        int diffX = unchecked(BinaryPrimitives.ReadInt32LittleEndian(item) - BinaryPrimitives.ReadInt32LittleEndian(_last));
        _icDx.Compress(_lastXDiffMedian5[m].Get(), diffX, single);
        _lastXDiffMedian5[m].Add(diffX);

        int kBits = _icDx.K;
        int diffY = unchecked(BinaryPrimitives.ReadInt32LittleEndian(item[4..]) - BinaryPrimitives.ReadInt32LittleEndian(_last.AsSpan(4)));
        _icDy.Compress(_lastYDiffMedian5[m].Get(), diffY, single + (kBits < 20 ? kBits & ~1 : 20));
        _lastYDiffMedian5[m].Add(diffY);

        kBits = (_icDx.K + _icDy.K) / 2;
        int z = BinaryPrimitives.ReadInt32LittleEndian(item[8..]);
        _icZ.Compress(_lastHeight[l], z, single + (kBits < 18 ? kBits & ~1 : 18));
        _lastHeight[l] = z;

        item[..20].CopyTo(_last);
    }
}

/// <summary>Compressor for LASzip RGB12 v2 records, the inverse of <see cref="LaszipRgb12Decompressor"/>.</summary>
internal sealed class LaszipRgb12Compressor
{
    private readonly LaszipArithmeticEncoder _enc;
    private readonly LaszipDataModel _mByteUsed = new(128);
    private readonly LaszipDataModel[] _mRgbDiff = [new(256), new(256), new(256), new(256), new(256), new(256)];
    private readonly byte[] _last = new byte[6];

    public LaszipRgb12Compressor(LaszipArithmeticEncoder enc, ReadOnlySpan<byte> first)
    {
        _enc = enc;
        first[..6].CopyTo(_last);
    }

    /// <summary>Codes one colour, six bytes: red, green and blue as little-endian 16-bit values.</summary>
    public void Compress(ReadOnlySpan<byte> item)
    {
        // Bytes 0, 2 and 4 are the low bytes of red, green and blue; 1, 3 and 5 the high bytes.
        bool colour = item[0] != item[2] || item[0] != item[4] || item[1] != item[3] || item[1] != item[5];
        int sym = (item[0] != _last[0] ? 1 : 0) | (item[1] != _last[1] ? 2 : 0)
            | (item[2] != _last[2] ? 4 : 0) | (item[3] != _last[3] ? 8 : 0)
            | (item[4] != _last[4] ? 16 : 0) | (item[5] != _last[5] ? 32 : 0) | (colour ? 64 : 0);
        _enc.EncodeSymbol(_mByteUsed, sym);

        int diffLow = 0, diffHigh = 0;
        if ((sym & 1) != 0)
        {
            diffLow = item[0] - _last[0];
            _enc.EncodeSymbol(_mRgbDiff[0], diffLow & 0xFF);
        }

        if ((sym & 2) != 0)
        {
            diffHigh = item[1] - _last[1];
            _enc.EncodeSymbol(_mRgbDiff[1], diffHigh & 0xFF);
        }

        // A grey colour copies red into green and blue, so their bits are not coded
        if ((sym & 64) != 0)
        {
            if ((sym & 4) != 0) _enc.EncodeSymbol(_mRgbDiff[2], (item[2] - Laszip14.ClampByte(diffLow + _last[2])) & 0xFF);
            if ((sym & 16) != 0)
            {
                int blue = (diffLow + (item[2] - _last[2])) / 2;
                _enc.EncodeSymbol(_mRgbDiff[4], (item[4] - Laszip14.ClampByte(blue + _last[4])) & 0xFF);
            }

            if ((sym & 8) != 0) _enc.EncodeSymbol(_mRgbDiff[3], (item[3] - Laszip14.ClampByte(diffHigh + _last[3])) & 0xFF);
            if ((sym & 32) != 0)
            {
                int blue = (diffHigh + (item[3] - _last[3])) / 2;
                _enc.EncodeSymbol(_mRgbDiff[5], (item[5] - Laszip14.ClampByte(blue + _last[5])) & 0xFF);
            }
        }

        item[..6].CopyTo(_last);
    }
}
