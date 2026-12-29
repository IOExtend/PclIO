using PclIO.Internal;

namespace PclIO.Formats.E57;

/// <summary>One filled cell of an <see cref="E57ScanGrid"/>.</summary>
/// <param name="Position">The point in the scan's own coordinate system, kept in single precision.</param>
/// <param name="Depth">Distance from the origin of the scan's coordinate system (the scanner) to the point.</param>
/// <param name="Color">Colour of the point, or null.</param>
/// <param name="Intensity">Intensity of the point as <see cref="E57Scan.ReadPoints"/> returns it, or null.</param>
public readonly record struct E57GridCell(PclVector3 Position, double Depth, PclColor? Color, float? Intensity);

/// <summary>
/// A structured E57 scan laid out by its rowIndex and columnIndex: the image the scanner recorded, in which every
/// cell holds a point with its depth, colour and intensity. Row and column 0 of the grid are the smallest indices of
/// the scan (from its indexBounds, or the limits of the index fields). A scanner usually steps the columns in azimuth
/// and the rows in elevation, which makes the grid a panorama; the file does not state the directions, so they are
/// not assumed here.
/// Records flagged invalid are left out, so their cells stay empty, as do cells that no record fills. When several
/// records fall in one cell (several returns, or <see cref="Decimation"/> above 1), the one with the lowest
/// returnIndex is kept, and the first of those. Positions and depths are kept in single precision to bound memory;
/// <see cref="E57Scan.ReadRecords"/> gives them in full precision.
/// </summary>
public sealed class E57ScanGrid
{
    /// <summary>Default largest grid, in cells, that <see cref="E57Scan.ReadGrid"/> allocates (4096 by 4096).</summary>
    public const long DefaultMaxCells = 4096L * 4096L;

    private const byte Filled = 1;
    private const byte Colored = 2;

    private readonly float[] _x;
    private readonly float[] _y;
    private readonly float[] _z;
    private readonly float[] _depth;
    private readonly float[] _intensity;
    private readonly byte[] _rgb;
    private readonly byte[] _flags;
    private byte[] _returnRank8 = [];
    private ushort[] _returnRank16 = [];
    private uint[] _returnRank32 = [];
    private ulong[] _returnRank64 = [];
    private readonly long _returnRankMinimum;

    /// <summary>Number of rows.</summary>
    public int Rows { get; }

    /// <summary>Number of columns.</summary>
    public int Columns { get; }

    /// <summary>The rowIndex of grid row 0.</summary>
    public long FirstRow { get; }

    /// <summary>The columnIndex of grid column 0.</summary>
    public long FirstColumn { get; }

    /// <summary>Rows and columns of the scan merged into one cell of the grid.</summary>
    public int Decimation { get; }

    /// <summary>True when the scan has colour.</summary>
    public bool HasColors { get; }

    /// <summary>True when the scan has intensity.</summary>
    public bool HasIntensities { get; }

    /// <summary>Transform from the scan's coordinate system, in which the cells are given, to the project.</summary>
    public PclTransform Transform { get; }

    /// <summary>Number of cells that hold a point.</summary>
    public long FilledCells { get; private set; }

    /// <summary>Valid records whose row or column lies outside the grid.</summary>
    public long OutsideRecords { get; private set; }

    /// <summary>Valid records that fell in a cell already filled and were not kept.</summary>
    public long OverlappingRecords { get; private set; }

    private E57ScanGrid(int rows, int columns, long firstRow, long firstColumn, int decimation, E57Scan scan)
    {
        Rows = rows;
        Columns = columns;
        FirstRow = firstRow;
        FirstColumn = firstColumn;
        Decimation = decimation;
        HasColors = scan.HasColors;
        HasIntensities = scan.HasIntensities;
        Transform = scan.Transform;

        int cells = rows * columns;
        _x = new float[cells];
        _y = new float[cells];
        _z = new float[cells];
        _depth = new float[cells];
        _intensity = HasIntensities ? new float[cells] : [];
        _rgb = new byte[HasColors ? cells * 3 : 0];
        _flags = new byte[cells];
        // The return index only orders records that share a cell, so no rank is kept when the scan has none or
        // the field is constant. A variable field stores the offset from the field minimum, starting in a byte
        // per cell and widening to a larger unsigned type only when a stored rank does not fit.
        if (scan.ReturnIndexEncoding is { Bits: > 0 } returnIndex)
        {
            _returnRankMinimum = returnIndex.Minimum;
            _returnRank8 = new byte[cells];
        }
    }

    internal static E57ScanGrid Read(E57Scan scan, int decimation, long maxCells)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(decimation, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCells, 1);
        if (!scan.HasGridIndices) throw FormatError.Unsupported("an E57 scan without rowIndex and columnIndex cannot be read as a grid.");

        (long rowMin, long rowMax, long columnMin, long columnMax) = scan.IndexBounds is { } b &&
            b.RowMaximum >= b.RowMinimum && b.ColumnMaximum >= b.ColumnMinimum
            ? (b.RowMinimum, b.RowMaximum, b.ColumnMinimum, b.ColumnMaximum)
            : scan.PrototypeIndexLimits!.Value;

        UInt128 rows = (UInt128)unchecked((ulong)rowMax - (ulong)rowMin) / (ulong)decimation + 1;
        UInt128 columns = (UInt128)unchecked((ulong)columnMax - (ulong)columnMin) / (ulong)decimation + 1;
        UInt128 cells = rows * columns;
        if (cells > (UInt128)maxCells || cells > int.MaxValue / 3)
        {
            throw FormatError.Unsupported(
                $"an E57 grid of {rows} by {columns} cells exceeds the limit of {maxCells} cells; read it with a larger decimation.");
        }

        var grid = new E57ScanGrid((int)rows, (int)columns, rowMin, columnMin, decimation, scan);
        foreach (var record in scan.ReadRecords(PclReadOptions.Default with { ApplyTransform = false }))
            grid.Add(record, rowMax, columnMax);
        return grid;
    }

    private void Add(E57PointRecord record, long rowMax, long columnMax)
    {
        long row = record.Row!.Value;
        long column = record.Column!.Value;
        if (row < FirstRow || row > rowMax || column < FirstColumn || column > columnMax)
        {
            OutsideRecords++;
            return;
        }

        int cell = (int)(unchecked((ulong)row - (ulong)FirstRow) / (ulong)Decimation) * Columns +
            (int)(unchecked((ulong)column - (ulong)FirstColumn) / (ulong)Decimation);
        ulong rank = unchecked((ulong)(record.ReturnIndex ?? 0) - (ulong)_returnRankMinimum);
        if ((_flags[cell] & Filled) != 0)
        {
            OverlappingRecords++;
            if (rank >= StoredReturnRank(cell)) return;
        }
        else
        {
            FilledCells++;
        }

        var point = record.Point;
        _x[cell] = (float)point.X;
        _y[cell] = (float)point.Y;
        _z[cell] = (float)point.Z;
        _depth[cell] = (float)record.Range;
        if (_intensity.Length != 0) _intensity[cell] = point.Intensity ?? float.NaN;
        StoreReturnRank(cell, rank);
        _flags[cell] = Filled;
        if (point.Color is { } color && _rgb.Length > 0)
        {
            _flags[cell] |= Colored;
            _rgb[cell * 3] = color.R;
            _rgb[cell * 3 + 1] = color.G;
            _rgb[cell * 3 + 2] = color.B;
        }
    }

    /// <summary>Reads one cell.</summary>
    /// <param name="row">Grid row, from 0 to <see cref="Rows"/> - 1.</param>
    /// <param name="column">Grid column, from 0 to <see cref="Columns"/> - 1.</param>
    /// <param name="cell">The cell, when it holds a point.</param>
    /// <returns>True when the cell holds a point.</returns>
    public bool TryGetCell(int row, int column, out E57GridCell cell)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, Rows);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(column, Columns);

        int i = row * Columns + column;
        if ((_flags[i] & Filled) == 0)
        {
            cell = default;
            return false;
        }

        var position = new PclVector3(_x[i], _y[i], _z[i]);
        PclColor? color = (_flags[i] & Colored) != 0 ? new PclColor(_rgb[i * 3], _rgb[i * 3 + 1], _rgb[i * 3 + 2]) : null;
        float? intensity = _intensity.Length == 0 || float.IsNaN(_intensity[i]) ? null : _intensity[i];
        cell = new E57GridCell(position, Depth(i), color, intensity);
        return true;
    }

    /// <summary>The depth of every cell, row by row, with NaN for empty cells.</summary>
    public float[] CreateDepthMap()
    {
        var depth = new float[_flags.Length];
        for (int i = 0; i < depth.Length; i++) depth[i] = (_flags[i] & Filled) != 0 ? (float)Depth(i) : float.NaN;
        return depth;
    }

    /// <summary>The intensity of every cell, row by row, with NaN for empty cells and cells without intensity.</summary>
    public float[] CreateIntensityMap()
    {
        var intensity = new float[_flags.Length];
        if (_intensity.Length == 0)
        {
            Array.Fill(intensity, float.NaN);
            return intensity;
        }
        for (int i = 0; i < intensity.Length; i++) intensity[i] = (_flags[i] & Filled) != 0 ? _intensity[i] : float.NaN;
        return intensity;
    }

    /// <summary>The colour of every cell as 8-bit RGB, row by row, black where a cell is empty or has no colour.</summary>
    public byte[] CreateColorImage()
    {
        var rgb = new byte[_flags.Length * 3];
        if (_rgb.Length == 0) return rgb;
        for (int i = 0; i < _flags.Length; i++)
        {
            if ((_flags[i] & Colored) == 0) continue;
            rgb[i * 3] = _rgb[i * 3];
            rgb[i * 3 + 1] = _rgb[i * 3 + 1];
            rgb[i * 3 + 2] = _rgb[i * 3 + 2];
        }

        return rgb;
    }

    private double Depth(int i) => _depth[i];

    private ulong StoredReturnRank(int cell)
    {
        if (_returnRank8.Length != 0) return _returnRank8[cell];
        if (_returnRank16.Length != 0) return _returnRank16[cell];
        if (_returnRank32.Length != 0) return _returnRank32[cell];
        return _returnRank64.Length != 0 ? _returnRank64[cell] : 0;
    }

    private void StoreReturnRank(int cell, ulong rank)
    {
        if (_returnRank8.Length != 0)
        {
            if (rank <= byte.MaxValue)
            {
                _returnRank8[cell] = (byte)rank;
                return;
            }

            WidenReturnRank(rank);
        }

        if (_returnRank16.Length != 0)
        {
            if (rank <= ushort.MaxValue)
            {
                _returnRank16[cell] = (ushort)rank;
                return;
            }

            WidenReturnRank(rank);
        }

        if (_returnRank32.Length != 0)
        {
            if (rank <= uint.MaxValue)
            {
                _returnRank32[cell] = (uint)rank;
                return;
            }

            WidenReturnRank(rank);
        }

        if (_returnRank64.Length != 0) _returnRank64[cell] = rank;
    }

    private void WidenReturnRank(ulong rank)
    {
        int cells = _flags.Length;
        if (rank <= ushort.MaxValue)
        {
            _returnRank16 = new ushort[cells];
            for (int i = 0; i < cells; i++) _returnRank16[i] = _returnRank8[i];
            _returnRank8 = [];
        }
        else if (rank <= uint.MaxValue)
        {
            _returnRank32 = new uint[cells];
            if (_returnRank8.Length != 0)
            {
                for (int i = 0; i < cells; i++) _returnRank32[i] = _returnRank8[i];
                _returnRank8 = [];
            }
            else
            {
                for (int i = 0; i < cells; i++) _returnRank32[i] = _returnRank16[i];
                _returnRank16 = [];
            }
        }
        else
        {
            _returnRank64 = new ulong[cells];
            if (_returnRank8.Length != 0)
            {
                for (int i = 0; i < cells; i++) _returnRank64[i] = _returnRank8[i];
                _returnRank8 = [];
            }
            else if (_returnRank16.Length != 0)
            {
                for (int i = 0; i < cells; i++) _returnRank64[i] = _returnRank16[i];
                _returnRank16 = [];
            }
            else
            {
                for (int i = 0; i < cells; i++) _returnRank64[i] = _returnRank32[i];
                _returnRank32 = [];
            }
        }
    }
}
