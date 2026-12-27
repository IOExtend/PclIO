namespace PclIO.Formats.Laz;

/// <summary>
/// LASzip arithmetic entropy encoder (LAZ specification 1.4, clauses 8 and 9), the inverse of
/// <see cref="LaszipArithmeticDecoder"/>. It shares the decoder's adaptive models and keeps the whole stream in memory,
/// so that a carry can always reach the bytes already written.
/// </summary>
internal sealed class LaszipArithmeticEncoder
{
    private const uint MinLength = 0x01000000u;

    private byte[] _buffer = new byte[4096];
    private int _count;
    private uint _base;
    private uint _length = 0xFFFFFFFFu;
    private bool _done;

    /// <summary>Number of bytes of the stream; final once <see cref="Done"/> has been called.</summary>
    public int Length => _count;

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
        // The last symbol takes the rest of the interval, so the rounding of the step is never lost.
        _length = symbol == m.LastSymbol ? _length - x : (m.Distribution[symbol + 1] * step) - x;
        if (_length < MinLength) Renorm();
        m.SymbolCount[symbol]++;
        if (--m.SymbolsUntilUpdate == 0) m.Update();
    }

    public void WriteBits(int bits, uint value)
    {
        if (bits is <= 0 or > 32) throw new ArgumentOutOfRangeException(nameof(bits));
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

    /// <summary>
    /// Ends the stream (specification 8.5.2): moves the base so that the decoder resolves the last symbol, writes it out
    /// and pads with the zero bytes the decoder reads ahead.
    /// </summary>
    public void Done()
    {
        if (_done) return;
        _done = true;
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
        Append(0);
        Append(0);
        if (!twoBytes) Append(0);
    }

    /// <summary>The bytes of the stream; call <see cref="Done"/> first.</summary>
    public ReadOnlySpan<byte> Bytes => _buffer.AsSpan(0, _count);

    private void AddToBase(uint x)
    {
        uint initial = _base;
        _base += x;
        if (initial > _base) PropagateCarry();
    }

    private void PropagateCarry()
    {
        int i = _count - 1;
        while (_buffer[i] == 0xFF)
        {
            _buffer[i] = 0;
            i--;
        }

        _buffer[i]++;
    }

    private void Renorm()
    {
        do
        {
            Append((byte)(_base >> 24));
            _base <<= 8;
        } while ((_length <<= 8) < MinLength);
    }

    private void Append(byte value)
    {
        if (_count == _buffer.Length) Array.Resize(ref _buffer, _buffer.Length * 2);
        _buffer[_count++] = value;
    }
}

/// <summary>
/// Integer compressor of LASzip (specification 9.5), the inverse of <see cref="LaszipIntegerCompressor"/>: codes the
/// difference between a value and its prediction as a number of significant bits and the bits themselves.
/// </summary>
internal sealed class LaszipIntegerEncoder
{
    private readonly LaszipArithmeticEncoder _enc;
    private readonly int _bitsHigh;
    private readonly int _corrRange;
    private readonly int _corrMin;
    private readonly int _corrMax;
    private readonly LaszipDataModel[] _bitsModels;
    private readonly LaszipDataModel[] _corrector;
    private readonly LaszipBitModel _corrector0 = new();

    public LaszipIntegerEncoder(LaszipArithmeticEncoder enc, int bits, int contexts = 1, int bitsHigh = 8)
    {
        _enc = enc;
        _bitsHigh = bitsHigh;
        int corrBits = 32;
        if (bits is > 0 and < 32)
        {
            corrBits = bits;
            _corrRange = 1 << bits;
            _corrMin = -(_corrRange / 2);
            _corrMax = _corrMin + _corrRange - 1;
        }

        _bitsModels = new LaszipDataModel[contexts];
        for (int i = 0; i < contexts; i++) _bitsModels[i] = new LaszipDataModel(corrBits + 1);
        _corrector = new LaszipDataModel[corrBits + 1];
        for (int i = 1; i <= corrBits; i++) _corrector[i] = new LaszipDataModel(i <= bitsHigh ? 1 << i : 1 << bitsHigh);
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

        // Only int.MinValue needs all 32 bits; the decoder returns the smallest corrector for it.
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
