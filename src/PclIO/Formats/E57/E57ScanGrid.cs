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
        // The return index only orders records that share a cell, so no rank is kept when the scan has none or
        // the field is constant.
        ReturnRanks? ranks = scan.ReturnIndexEncoding is { Bits: > 0 } returnIndex
            ? new ReturnRanks((int)cells, returnIndex.Minimum)
            : null;
        foreach (var record in scan.ReadRecords(PclReadOptions.Default with { ApplyTransform = false }))
            grid.Add(record, rowMax, columnMax, ranks);
        return grid;
    }

    private void Add(E57PointRecord record, long rowMax, long columnMax, ReturnRanks? ranks)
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
        ulong rank = ranks?.Of(record) ?? 0;
        if ((_flags[cell] & Filled) != 0)
        {
            OverlappingRecords++;
            if (rank >= (ranks?[cell] ?? 0)) return;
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
        if (ranks is not null) ranks[cell] = rank;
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

    // The return rank (return index minus the field minimum) of the point each cell holds, needed only while the
    // records are read. A rank below 255 takes the cell's byte. A larger one is kept in full in a page shared by
    // neighbouring cells, so that one large return index does not widen the ranks of the whole grid.
    private sealed class ReturnRanks(int cells, long minimum)
    {
        private const byte Paged = byte.MaxValue;
        private const int PageCells = 64;

        private readonly byte[] _ranks = new byte[cells];
        private readonly Dictionary<int, RankPage> _pages = [];
        private RankPage? _sparePage;

        public ulong Of(E57PointRecord record) => unchecked((ulong)(record.ReturnIndex ?? 0) - (ulong)minimum);

        public ulong this[int cell]
        {
            get => _ranks[cell] != Paged ? _ranks[cell] : _pages[cell / PageCells].Ranks[cell % PageCells];
            set
            {
                int pageIndex = cell / PageCells;
                bool wasWide = _ranks[cell] == Paged;
                if (value < Paged)
                {
                    _ranks[cell] = (byte)value;
                    if (wasWide)
                    {
                        RankPage oldPage = _pages[pageIndex];
                        if (--oldPage.Count == 0)
                        {
                            _pages.Remove(pageIndex);
                            // Keep at most one empty page to reuse for short-lived wide ranks.
                            _sparePage ??= oldPage;
                        }
                    }
                    return;
                }

                if (!_pages.TryGetValue(pageIndex, out RankPage? page))
                {
                    page = _sparePage ?? new RankPage();
                    _sparePage = null;
                    _pages.Add(pageIndex, page);
                }
                if (!wasWide) page.Count++;
                page.Ranks[cell % PageCells] = value;
                _ranks[cell] = Paged;
            }
        }

        private sealed class RankPage
        {
            public readonly ulong[] Ranks = new ulong[PageCells];
            public int Count;
        }
    }
}
