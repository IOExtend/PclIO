<p align="center">
  <img src="docs/images/pclio-banner.png" alt="PclIO" width="640">
</p>

[![NuGet downloads for all PclIO packages](https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fraw.githubusercontent.com%2FIOExtend%2F.github%2Fnuget-stats%2Fdownloads.json&query=%24.totals.PclIO&label=NuGet%20downloads&style=flat-square&color=2DD4BF&logo=nuget)](https://github.com/IOExtend/.github/blob/nuget-stats/README.md#pclio)

PclIO is a .NET library and command line tool that reads point cloud files from several scanner and project formats and exports the points to LAS, LAZ, XYZ, PTS, PLY, PCD, E57 and JSON, without the software that wrote the files. The `PclIO.Scene` adapter turns a cloud into an [IOScene](https://github.com/IOExtend/IOScene) scene for viewers and coordination tools.

## What it does

- Detects the format of a file or folder from its content, extension or layout (`PclFile.DetectKind`).
- Opens a file as a `PclDocument` with its scans, bounds, transforms, metadata and warnings, and streams the points (`ReadAllPoints`, `PclScan.ReadPoints`) with a point limit, a subsampling step and an optional scan transform. Leica scans additionally read a block range with opt-in parallel decoding.
- Exports to ASPRS LAS 1.2 (point format 2) and 1.4 (point formats 6 to 8), the same records LASzip compressed as LAZ, ASCII XYZ, ASCII PTS, PLY, PCD, E57 and JSON.
- Converts a document into an IOScene `SceneDocument` in metres (`PclIO.Scene`, see [scene adapter](docs/scene.md)).
- Ships the command line tool `pclio` with `info`, `scans`, `points` and `export`.

## Install

PclIO is a preview (0.x). The packages are published on nuget.org, not on GitHub Packages, so the Packages box of this repository stays empty.

[![PclIO on NuGet](https://img.shields.io/nuget/v/PclIO?label=PclIO)](https://www.nuget.org/packages/PclIO) [![PclIO.Cli on NuGet](https://img.shields.io/nuget/v/PclIO.Cli?label=PclIO.Cli)](https://www.nuget.org/packages/PclIO.Cli) [![PclIO.Scene on NuGet](https://img.shields.io/nuget/v/PclIO.Scene?label=PclIO.Scene)](https://www.nuget.org/packages/PclIO.Scene)

Install the command line tool:

```sh
dotnet tool install --global PclIO.Cli
```

Add the library to a .NET project:

```sh
dotnet add package PclIO
```

Add the scene adapter (depends on `PclIO` and `IOScene`):

```sh
dotnet add package PclIO.Scene
```

The library targets .NET 8 and .NET 10. It is managed code with no dependencies on other packages (see [third-party notices](THIRD-PARTY-NOTICES.md)), has no native dependencies or Windows-only APIs, and is tested on Windows, Linux and macOS. It does not contact the network and writes nothing to the console. The engine stays a leaf: only the `PclIO.Scene` adapter references IOScene, and only the command line tool combines the two.

## Supported formats

See the [format support matrix](docs/format-support.md) for channels, placement and reader limitations at a glance.

| Format | Extensions | Support level |
| --- | --- | --- |
| ASTM E57 | `.e57` | Points decoded from plain bit-packed streams as the standard lays them out: each Integer and ScaledInteger field is stored as its distance from the field minimum in just enough bits for its range, and Float fields in 32 or 64 bits. Cartesian coordinates, or spherical range, azimuth and elevation converted to Cartesian points; colour scaled between the scan's colour limits or the field limits; intensity as an Integer brought to 0..1, a Float or a scaled integer. Pose translation and rotation are applied. Per-point validity flags skip invalid points and clear invalid channels. `E57Scan.ReadRecords` adds the row, column and return indices and the time stamp of each point; `E57Scan.ReadGrid` returns a structured scan as a grid with depth, intensity and colour maps where cells without a point stay empty. Acquisition and creation times are converted from GPS time to UTC. Only plain bit-packing is decoded: a scan whose codecs vector names another codec lists normally and fails when its points are read, and the message names it. `E57Document.Images` lists the images2D section: projection (pinhole, spherical, cylindrical or visual reference) with its pixel size, focal length, principal point or radius and field of view, the camera pose, the linked scan and the acquisition time; An image may include a visual reference alongside its geometric representation. `ReadImage` and `ReadImageMask` select the projection and return its encoded bytes. Page checksums are verified. |
| ReCap scan | `.rcs` | Experimental support for container version 3.2. The reader validates section and leaf ranges before returning points. Stored positions use a millimetre grid, with RGB, intensity and normals according to the header flags. `PointCount` reports stored points. The header count is available as `DeclaredPointCount`. When `ApplyTransform` is enabled, the reader applies scale and translation. Rotation values are metadata. |
| ReCap project | `.rcp` | Lists scan nodes and opens referenced `.rcs` files next to the project. Channel availability comes from the referenced scan header. With transforms enabled, the reader uses the node translation and scale when stated, and otherwise uses the scan file's transform. Rotation values are metadata. |
| Leica scan container | `.lgsx` | Experimental. Version 22 point blocks decode differential Morton coordinates, RGB and intensity. Normals are unavailable for that block version. When the container assigns its points to its setups, there is one scan per setup, named after the setup, with the pose and the bounds of the setup when its record holds them; the pose is applied unless `ApplyTransform` is false. When the container does not assign its points, all points of the container form one scan and a warning says so. The point count is taken from the container when it states one; otherwise it is found by decoding the data, which is slow on large files. `PclReadOptions.Blocks` reads only the blocks of the scan in that file-order range (per scan, so a setup scan ranges over its own blocks); `PclReadOptions.MaxDegreeOfParallelism` above 1 decodes those blocks in parallel and still yields the points in file order with consecutive `Index` values. |
| Leica legacy container | `.lgs` | Streams position, RGB and intensity from the supported octree layout as one scan in project coordinates. Convert unsupported variants to LGSx. |
| FARO scan | `.fls`, or a FARO scan folder | Experimental. Single-file containers with distance mode 26 decode both halves of the range grid and their optional RGB and intensity planes. The scan grid and angles are read from the stored parameters and points are projected from the range grid; a file without them fails to open. The point count is the number of valid returns, which is counted on the first access; `FaroScan.GridSize` is the size of the scan grid. For a scan folder the layout of the samples is derived from the size of the data stream and the size of the grid, and the scale of the intensity from the values that are stored; when the sizes do not fit, the layout is assumed and a warning says so. |
| PinPoint project | `.srf`, `.smf`, or a folder with `ScanProject.json` or `.smf`/`.srf` files | Experimental. The manifest (scan names, ids, poses, counts) is read. Points come from the referenced `.bin` files, in either of two layouts: a table of named channels, or numbered sections with a property table and Snappy-compressed channels, which PclIO decodes itself. Colour, intensity and normals are reported only when the file has that channel; in the second layout positions, colours, intensities, normals (`Normals`, three float32 components per point) and the per-point flags (`FilterBits`, one byte per point) are read, while the grid indices stored beside them are not interpreted, so by default every stored point that passes the plausibility rule below is returned. With `PclReadOptions.ExcludeFilteredPoints` the points with a non-zero flag are not returned. A manifest with a scan position list takes the point count from the manifest, else from the data file; a manifest with a data object list takes it from the data file the object refers to, and every location that shares one file reports its full count, because the shares are not recorded. A project shell whose data files are absent lists no scans, and a manifest whose referenced data files are missing reads no points; neither is a readable fixture. |
| EdgeWise | `.c3db`, `.c3ptx` | Experimental. A `.c3db` point database lists the scan clusters and a `.c3ptx` is one cluster file; the cluster files give positions only, as three 16-bit offsets from the cluster centre per point. The scale of the offsets is not stored in the files, so the reader assumes 32768 units = 0.128 m unless the caller states it with `PclReadOptions.EdgeWiseCoordinateScale`. |
| LAS | `.las` | Points decoded from versions 1.0 to 1.5 with point formats 0 to 10 (6 to 10 in 1.5): XYZ with scale and offset, intensity, classification and RGB for the colour formats (2, 3, 5, 7, 8, 10). GPS time, return numbers, scan angles, point source ids, near infrared and waveform packet descriptors are not interpreted; extra bytes past a format's base size are skipped. The extended point counts of 1.4 and 1.5 are used when stated. LAS 1.5 reads the coordinate system from WKT. Older versions use a GeoTIFF `EPSG:` code when present and WKT otherwise. In 1.4 and 1.5, WKT can also be read from extended records after the point data. For 1.5 the GPS time encoding, time offset and minimum and maximum GPS time of the header are reported in the metadata. |
| PCD | `.pcd` | Points decoded from the 0.7 header in ASCII, binary and binary compressed (LZF) form: XYZ from x, y and z, colour from packed rgb or rgba (including alpha for rgba), intensity, and normals from normal_x, normal_y and normal_z. Points with non-finite coordinates are not returned. The viewpoint is kept as metadata and not applied. |
| PLY | `.ply` | Vertices decoded from ASCII and binary little and big endian files: XYZ from x, y and z, 8-bit colour from red, green and blue (with alpha when present), intensity, and normals from nx, ny and nz. Faces and other elements are ignored. Points with non-finite coordinates are not returned. |
| PTS | `.pts` | Leica Cyclone ASCII exchange point clouds: XYZ coordinates with or without point count header, intensity, 8-bit RGB colour, or unit normals across 3, 4, 6, 7, 8, 9 and 10 column layouts. Points with non-finite coordinates are not returned. |
| PTX | `.ptx` | Leica Cyclone gridded ASCII exchange point clouds: one or more gridded scans per file, each with a 10-line header defining grid dimensions (columns and rows), scanner position and axes, and a 4x4 transformation matrix. XYZ coordinates across 3, 4, 6 and 7 column layouts (with intensity and 8-bit RGB colour). Empty grid cells (coordinates 0, 0, 0) and non-finite coordinates are skipped. Transform matrices are applied to point positions unless `ApplyTransform` is false. |
| XYZ / text | `.xyz`, `.asc`, `.txt`, `.csv` | Delimited text point clouds: comma, semicolon, tab or whitespace delimiters; column layouts determined from a header line (e.g. `x,y,z,nx,ny,nz`), explicit `PclReadOptions.TextColumns`, or column count heuristics (3, 4, 6, 7, 8, 9, 10 columns for XYZ, intensity, 8-bit RGB colour or unit normals, and alpha). Comment lines (`#`, `//` or `TextCommentPrefix`) and points with non-finite coordinates are skipped. Coordinate scale applied via `PclReadOptions.TextCoordinateScale`. |
| SBF | `.sbf`, `.sbf.data` | Simple Binary Format point clouds: single-precision floating point XYZ coordinates and optional scalar fields (intensity, 8-bit RGB colour, unit normals) with an INI-style companion `.sbf` header file declaring point count, global shift and scale, and scalar field names. Big-endian and little-endian byte orders supported. Points with non-finite coordinates are not returned. Global shift and scale are applied via `ApplyTransform`. |
| 3D Tiles | `.pnts`, `.glb`, `tileset.json` | OGC 3D Tiles point cloud tiles (.pnts, version 1) with float32 or quantised 16-bit positions (POSITION_QUANTIZED), RGB, RGBA, RGB565, or constant RGBA colour, float32 or octahedral oct16p normals (NORMAL_OCT16P), relative-to-center offsets (RTC_CENTER), and batch table scalar properties (Intensity, Classification), read per batch through `BATCH_ID` in a batched tile; global values may also be stored in the feature table binary, and a vector batch property is left out with a warning. glTF 2.0 binary point clouds (.glb) with mesh primitive mode 0 (POINTS), reading POSITION, COLOR_0, NORMAL, and INTENSITY accessors and node matrices or local translation, quaternion rotation and scale. Hierarchical 3D Tiles tilesets (tileset.json) or folders containing them, accumulating 4x4 transform matrices for referenced point tiles. When placements are applied, normals use the inverse-transpose linear transform; singular or numerically singular placements leave normals unknown. |
| Potree | `cloud.js`, `metadata.json`, `.hrc`, `.bin` | Potree octree point cloud datasets: Potree 1.x (`cloud.js` manifest) with Cartesian scaled integer or float coordinates (node-local integer origins in 1.4+), 8-bit or 16-bit RGB/RGBA colours, float32, spheremapped or oct16p normals, intensities and classifications across node files (`.bin`) and hierarchy (`.hrc`). Potree 2.x (`metadata.json`, `hierarchy.bin`, `octree.bin`) with schema-defined uncompressed records read by node. Brotli-compressed nodes are supported for int32 XYZ, optional uint16 RGB (high bytes), and scalar attributes, including uint8, uint16 or float32 intensity. A non-empty manifest projection is reported as the stored coordinate system without reprojecting points. Opening supported from manifest, hierarchy, individual node files, or dataset folders. |
| LAZ | `.laz` | LASzip compressed ASPRS LAS (versions 1.0 to 1.5, point formats 0 to 3 and 6 to 10): XYZ with scale and offset, intensity, classification and 8-bit RGB colour. Formats 0 to 3 use compressors 1 and 2. Formats 6 to 10 use layered compressor 3 (item version 3), with fixed or adaptive chunks. Only layers needed for the returned attributes are decoded. LAZ with a LAS 1.5 header reads its CRS from WKT in a VLR or EVLR. Older versions also accept GeoTIFF VLRs. Point formats 4 and 5, layered item version 4 and waveform data are unsupported. |
| COPC | `.copc.laz`, `.laz` | Cloud Optimized Point Cloud (COPC octree in LAS 1.4 / LAZ): reads the octree hierarchy (root and sub-hierarchy pages) and voxel bounding boxes, center, halfsize and spacing metadata, streaming points by octree node, bounding box or across the whole dataset. LAS formats 0 to 3 and 6 to 8 are fully decompressed via LASzip arithmetic decoding, formats 6 to 8 with the layered chunked compressor, one chunk per octree node. |
| EPT | `ept.json`, `.laz`, `.bin`, `.zst` | Entwine Point Tile (EPT octree datasets): reads dataset manifest (`ept.json`), octree hierarchy (`ept-hierarchy/`), and point data tiles (`ept-data/`) across `"laszip"` (read by the LAZ decoder), `"binary"`, and `"zstandard"` storage types. Supports schema dimension extraction (XYZ, intensity, classification, RGB colour, normals), spatial querying by bounding box (`FindNodes`, `ReadPoints`), depth filtering, and single-node streaming. |
| Leica PTG | `.ptg` | Leica Cyclone gridded binary exchange point clouds: binary scan files (`.ptg`) with 8-byte signature and magic (`0x928FA3C7`), a binary TLV metadata header (`%%version`, `%%cols`, `%%rows`, `%%properties`, `%%transform` and name records), a uint64 column offset array, and column validity bitmasks (most significant bit first) with single or double precision Cartesian XYZ coordinates, intensity [0..1] and 8-bit RGB colour. The scanner pose matrix is stored in the PTG row-vector convention (translation in the last row) and is transposed on load. Top-level ASCII index files (`.ptg`) referencing binary scan files are aggregated into multi-scan documents. Coordinate transforms applied unless `ApplyTransform` is false. Header version 1 and the described record keys are read; other versions or keys are rejected. |
| CC BIN | `.bin` | CC BIN binary entity files (`*.bin`, signature `CCB2`): single or multi-cloud datasets with 32-bit floating point Cartesian XYZ coordinates, global shift and scale vectors, 8-bit RGB colour arrays, 4x4 coordinate transform matrices, and scalar fields (including intensity). The reader applies the stored matrix, divides by the global scale and subtracts the global shift unless `ApplyTransform` is false. Points with non-finite coordinates are skipped. Scalar values beyond the declared field length are absent. Packed normals are supported in file versions 41, 42 and 50. |

### Format detection

`PclFile.DetectKind` finds the kind from the content of the file, its extension or the layout of a folder, and returns
`PclFileKind.Unknown` for anything else; `PclFile.Open` then throws `NotSupportedException`. Extensions are compared without
regard to case.

- E57, ReCap scan and Leica files are recognised by content with any extension. The Leica footer distinguishes LGS from LGSx,
  with the extension as a fallback when no recognised footer is present. EdgeWise can also be recognised by content.
  A LAS file is recognised by the `LASF` signature with any extension except `.laz` and `.copc.laz`. A LAZ file is recognised by the `LASF` signature, a valid LASzip VLR and the `.laz` extension. A COPC file is recognised by the LAS 1.4 header and the `copc` info variable length record with `.copc.laz` or any extension. A PCD file is recognised by its header structure with any extension. A PLY file is recognised by its magic word and header structure with any extension. A PTS file is recognised by an integer point count header line followed by coordinate lines with any extension, or coordinate lines with the `.pts` extension. A PTX file is recognised by its 10-line header structure (grid dimensions, scanner pose, 4x4 matrix) with any extension. An XYZ / delimited text file is recognised by an explicit column header containing X, Y, Z in any extension, or by numeric coordinate lines with a recognised extension (`.xyz`, `.asc`, `.txt`, `.csv`). An SBF file is recognised by its companion `[SBF]` header structure with any extension, or by the binary signature `0x2A, 0x2A` (`**`) and record size formula (`.sbf`, `.sbf.data`, `.data`). A 3D Tiles `.pnts` tile is recognised by the `pnts` signature, version 1, and matching byte lengths. A glTF `.glb` point cloud is recognised by the `glTF` signature, version 2, and mesh primitive mode 0 (POINTS). A 3D Tiles tileset is recognised by JSON containing `asset` and `root` objects (`tileset.json`). A Potree dataset is recognised by `cloud.js` (with `octreeDir` and attribute descriptors) or `metadata.json` (version 2.x and point attributes) in `.js` or `.json`, by `.hrc` hierarchy files with 5-byte node records, or by ancestor `cloud.js`/`metadata.json` next to a `.bin` file. An EPT dataset is recognised by `ept.json` manifest structure (bounds, dataType, schema) or by companion `ept.json` next to octree tiles. A Leica PTG binary scan file is recognised by the `PTG\0` tag and magic number `0x928FA3C7` with any extension; a top-level ASCII index file is recognised by the `PTG index` header and the `.ptg` extension. A CC BIN file is recognised by the `CCB2` signature and entity header structure with any extension; a recognised Potree manifest in an ancestor directory takes precedence for `.bin` files.
- A FARO file must be an OLE2 compound file with the extension `.fls`. A ReCap project must be a ZIP archive with the extension
  `.rcp`. A PinPoint file must be a JSON text file with the extension `.smf` or `.srf`.
- The extensions `.c3db` and `.c3ptx` select EdgeWise without a content check. A `.c3ptx` file is read as one cluster file and any
  other EdgeWise file as a point database.
- A folder is a FARO scan folder, a PinPoint project folder (it holds `ScanProject.json`, or a `.smf` or `.srf` file), a 3D Tiles dataset (it holds `tileset.json`), a Potree dataset (it holds `cloud.js` or `metadata.json`), or an EPT dataset (it holds `ept.json`) by its layout.

So a wrong or damaged file with a recognised extension is reported as unknown, except `.c3db` and `.c3ptx`: those are reported as
EdgeWise and fail with `InvalidDataException` when they are opened. A path that is neither a file nor a folder throws
`FileNotFoundException`. The exact rules and their order are covered by the tests.

### Referenced files and path containment

Reading never executes code from a file. File names stored inside project files and dataset manifests (ReCap, PinPoint,
EdgeWise, Leica PTG indexes, 3D Tiles tilesets and Potree 1.x `cloud.js`) are joined to a base folder and rejected when they
are empty, rooted, contain invalid characters, or resolve outside that folder. This check is lexical: the path is normalised and compared with the base folder, and symbolic links and junctions are not resolved, so a link
inside the project folder counts as part of it. A rejected name is reported as `InvalidDataException`, or as a warning where the
reader can carry on without the file. The FARO folder reader searches the folder it was given and does not use names from the data.

Where the readers look for the files a project refers to:

- ReCap project: for each scan node, the stored path relative to the project's folder, then the project's support folder, then
  the project's folder, and last a file named after the scan in the support folder. A scan whose file is not found stays listed,
  yields no points and adds a warning.
- PinPoint: the data folder that belongs to the project file, then the folder of the opened project file or folder. Where several
  data files match a scan, the first one in ordinal path order is used.
- EdgeWise database: each cluster file is named relative to the database's folder; a missing one is skipped with a warning.
- SBF: when opening a `.sbf` header file, the reader looks for a companion `.sbf.data` or `.data` binary file in the same directory. When opening a `.sbf.data` or `.data` file, it looks for a companion `.sbf` header file.
- 3D Tiles tileset: referenced tile contents (`.pnts`, `.glb`, or external `.json` tilesets) are resolved relative to the tileset file that names them; missing content files are reported with a warning. Only files in the folder of the opened tileset and below it are read: a content path that is absolute or leaves that folder with `..` is skipped with a warning.
- Potree 1.x: the octree folder (`octreeDir`) must be the folder of `cloud.js` (`.`) or lie inside it; one that is absolute or leaves it with `..` is rejected. Under a `cloud.js` opened by a verbatim Windows path (`\\?\`), `.` and `..` are not resolved, so `.` or `./` finds no octree there.
- Leica PTG index: relative scan paths referenced by an index file are resolved inside the index file's directory; path traversal outside the directory is rejected.

### Data filters

These readers drop data without an error or a warning, so a scan can yield fewer points than `PointCount`.

- Every exporter, and the `points` command with `--format xyz` or `pts`, skips a point with a NaN or infinite coordinate; the count is reported (see Exporters).
- FARO: a grid cell without a valid return, or with a distance outside 0.1 m to 350 m, is not read. The point count of the
  scan is the number of the cells that are read, so it matches what a full read returns. A scan folder whose data stream does
  not hold a whole number of samples for the grid is read with the assumed layout of eight bytes per sample, and a warning
  says so.
- PinPoint: a point with a NaN or infinite coordinate is never returned, and neither is a point with a coordinate whose
  magnitude exceeds `PclReadOptions.MaxCoordinateMagnitude` in the file's own unit (5000 by default, null for no limit).
  This is a plausibility rule of the reader, so coordinates in a projected system with large offsets are dropped by default.
  A full read reports how many points it dropped in the warnings of the document, and fails instead with `PclReadOptions.Strict`. A
  data file in neither layout, or in the sectioned layout with an element type or header value the reader does not support, cannot
  be read: the project lists it with a warning and reading its points throws `NotSupportedException`. A compressed stream whose
  copies reach back more than 8 MiB is not decoded: reading its points throws `NotSupportedException`, without an earlier warning.
- Leica: the legacy block layout drops padding and points that coincide with a block's origin, a compressed stream above its size limit is
  skipped, and a block that is not recognised ends the scan. The reader counts what it dropped or skipped and reports it in the
  warnings of the document, so that an incomplete result is visible. With `PclReadOptions.Strict` the read fails instead.
- EdgeWise: a database node whose point count is 0 is skipped.
- PCD: a point with a NaN or infinite coordinate is not returned; a colour, intensity or normal field whose shape the reader does not convert stays unread, so the points come without that channel.
- PLY: a vertex with a NaN or infinite coordinate is not returned; colour that is not stored as 8-bit integers is left unread, with a warning.
- PTS: a point with a NaN or infinite coordinate is not returned.
- PTX: empty grid cells (0, 0, 0) and points with a NaN or infinite coordinate are not returned.
- Leica PTG: invalid grid cells (flagged 0 in the column bitmask) and points with a NaN or infinite coordinate are not returned.
- XYZ / text: a point with a NaN or infinite coordinate is not returned; comment lines are skipped.
### Limits

A file that exceeds one of these limits, or whose declared sizes and counts do not fit the file, is rejected with
`InvalidDataException`, with the exceptions below. A FARO scan grid above its limit gives `NotSupportedException` when the file is
opened. An E57 point prototype with more than 65535 fields gives `NotSupportedException` when the points are read; the scan still
lists. A scan whose codecs vector names another codec than plain bit-packing is rejected the same way, and the message names it. `E57Scan.ReadGrid` gives `NotSupportedException` before reading when the grid would hold more cells than its limit (16,777,216 by default); a larger decimation reads it. A compressed Leica stream above its size limit is not rejected: its data is skipped and the skip is reported in the warnings
of the document, which is one of the Leica data filters above. An unsupported PinPoint feature (see the data filters) gives
`NotSupportedException` when the points are read. Point data is streamed and there is no limit on the file size, except for FARO container files: each compressed data stream is
read into memory as a whole, so its size must fit a .NET array (about 2 GB), otherwise reading fails with
`NotSupportedException`. The XML of E57 and ReCap project files is read with DTDs prohibited, so no entity is expanded and nothing
outside the file is fetched.

| Format | Limits |
| --- | --- |
| E57 | XML section 32 MiB, nesting depth 64, 1,000,000 elements; declared record counts up to 2^40; at most 65535 fields in a point prototype; at most 4096 consecutive packets without points. |
| ReCap project | Manifest 64 MiB (declared and real size), nesting depth 64, 1,000,000 elements, 65,536 scan nodes. |
| ReCap scan | Up to 64 section entries and 500,000 leaves, with all point blocks inside the declared points section. |
| Leica | 10,000 container entries; per point block at most 64 compressed streams, 10,000,000 compressed bytes per stream, 16 MiB per decompressed stream (checked before allocation) and 128 MiB decompressed in all; over all blocks of one read 1 GiB plus 64 times the file size decompressed. |
| FARO | Parameters 1 MiB; scan grid of at most 2^27 cells (134,217,728); a distance stream too small for the declared grid is refused; each compressed data stream is held in memory (see above) and is inflated in chunks, and must not inflate beyond its grid size plus 64 KiB. Compound file: 65,536 directory entries, depth 16. |
| PinPoint | Manifest 64 MiB and the default nesting depth of `System.Text.Json` (64); 100,000 scans. The parsed manifest needs memory of about 15 times its size, so a manifest at the limit needs about 1 GB. Sectioned data file: at most 16 sections, a property table of at most 1 MiB nested at most 8 levels, copies in a compressed stream at most 8 MiB back with a decoder window of at most 8 MiB per stream; the sections must be contiguous and fill the file, and the `Points`, `RGB8`, `Intensities8`, `Normals` and `FilterBits` streams must decode to exactly 12, 3, 1, 12 and 1 bytes per stored point. |
| EdgeWise | 1,048,576 characters per database line; 1,000,000 nodes. Patterns that parse a line have a time limit. |
| LAS | Header of at least 227 bytes (375 for 1.4, 393 for 1.5); at most 4096 variable length records of at most 1 MiB each; point records at most 1 MiB. |
| PCD | 4096 header lines of at most 1 MiB each; at most 1024 fields with an element count of at most 65536; decompressed binary data at most 1 GiB. |
| PLY | 4096 header lines of at most 1 MiB each; at most 1024 elements with at most 1024 properties each; vertex records at most 1 MiB. |
| PTS | Lines of at most 1 MiB each; declared point count cannot exceed the physical capacity of the file. |
| PTX | Lines of at most 1 MiB each; declared grid counts cannot exceed the physical capacity of the file. |
| Leica PTG | Metadata header up to 1 MiB with record names up to 256 bytes; header version 1 and described keys only; dimensions up to 100,000 rows and columns; grid cells up to 1,000,000,000; column offset table within file bounds; bitmask and point record byte counts checked against file size. |
| XYZ / text | Lines of at most 1 MiB each; point count cannot exceed the physical capacity of the file. |
| 3D Tiles | Binary chunk length and feature/batch table lengths checked against file size; glTF accessor bounds and byte strides checked against buffer view sizes. |
| Potree | Manifest 16 MiB; point record size up to 1 MiB; hierarchy limited to 1,000,000 node records. Uncompressed node lengths must match point counts and record sizes. Brotli nodes are limited to 64 MiB each before and after decompression. |
| LAZ | Chunk count and chunk byte sizes checked against file size; chunk size up to 100,000,000 points. |

## Exporters

| Output | Class | Notes |
| --- | --- | --- |
| LAS 1.2, point format 2<br>LAS 1.4, point formats 6 to 8 | `PclLasExporter` (`PclLasOptions` selects version, format, scale, offset and coordinate system record) | Position, intensity, classification and its flags, RGB (formats 2 and 7/8; format 8 adds a zero near infrared). Scale 0.001 coordinate units (1 mm for metre-based input) and offset from the data by default. Use `--las14` to write format 7 from the CLI; LAS 1.2 rejects classification codes above 31 and the Overlap flag. A projected `EPSG:NNNN` coordinate system of the source is written as a GeoTIFF record for LAS 1.2 only when asked. LAS 1.4 requires a complete OGC WKT1 coordinate system, writes it with the WKT global encoding bit set, and rejects WKT2. Legacy classes 8 (Model Key-Point) and 12 (Overlap) become class 0 and add the corresponding flag in formats 6 to 8. |
| LAZ (LAS 1.2, point format 2<br>LAS 1.4, point formats 6 to 8) | `PclLazExporter` (same `PclLasOptions`) | The records of `PclLasExporter`, compressed with an own LASzip encoder in chunks of 50,000 points: the pointwise chunked compressor with POINT10 and RGB12 items for format 2, the layered chunked compressor with Point14, RGB14 and RGBNIR14 items (version 3) for formats 6 to 8. A layer whose field is the same in every point of a chunk is left empty. Written to a stream that cannot seek, the chunk table offset is stored in the last 8 bytes, as LASzip does. Use `--las14` to write format 7 from the CLI. |
| XYZ | `PclXyzExporter` | `X Y Z R G B` when the point has a colour, else `X Y Z I` when it has an intensity, else `X Y Z`. |
| PTS | `PclPtsExporter` | A line with the point count, then `X Y Z Intensity R G B` per point. Default intensity maps [0, 1] to [0, 2047]; `--pts-signed-intensity` preserves source integers in [-2048, 2047]. |
| PLY | `PclPlyExporter` | Binary little endian by default, or ASCII with `--ply-ascii`; double XYZ and normals, optional RGBA and raw intensity. |
| PCD | `PclPcdExporter` | PCD 0.7 binary little endian by default or ASCII with `--pcd-ascii`. XYZ and normals use float32, or float64 with `--pcd-double`. Optional packed unsigned RGB and raw intensity. Use `--pcd-rgba` to retain alpha for readers supporting packed `rgba`; many viewers only read `rgb`. Classification and scan boundaries are not preserved. VIEWPOINT is identity. |
| ASTM E57 | `PclE57Exporter` | One unstructured scan per source scan, double-precision Cartesian coordinates, optional 8-bit RGB and raw float intensity (or 256 scaled levels with `--e57-byte-intensity`). Preserves native E57 poses and declared coordinate metadata when transforms are enabled. See [E57 export limitations](docs/format-support.md#e57-export). |
| JSON | `PclJsonExporter` | Metadata and scans; sample points only when a point limit above zero is given. |

XYZ, PTS and ASCII PLY/PCD output is culture independent (`.` decimal separator) and ends lines with `\n`. JSON output is culture independent; its line ends are those of the platform. Points with a NaN or infinite coordinate are skipped; the overloads with `out long skippedPoints` report how many, and the command line prints `warning: skipped N points with a NaN or infinite coordinate` on standard error when N is not zero. The exception is `pclio points --format json`, which skips nothing and writes such a coordinate as the string `"NaN"`, `"Infinity"` or `"-Infinity"`. Text files written by `export` are UTF-8 without a BOM; `info`, `scans` and `points` write to the console with the platform's own line ends and encoding, and control characters in names and messages are printed as `\uXXXX`.

## Scene adapter

`PclIO.Scene` converts a point cloud document into an IOScene `SceneDocument`: one model, one element per scan, non-indexed `Points` geometry in metres, and the scan properties as text. It follows the [IOScene contract](https://github.com/IOExtend/IOScene/blob/main/docs/contract.md); large clouds are outside that model, so the reader caps the scene at 1,000,000 points by default and reports what it left out. Per-point colour, intensity and classification are not part of IOScene 0.1.0 and are reported as dropped; normals are kept when every point of a scan has one. See [docs/scene.md](docs/scene.md) for the mapping, diagnostics and limits.

```csharp
using IOScene;
using PclIO.Scene;

PclSceneResult result = PclSceneReader.Read("site.e57");
SceneJson.Save(result.Document, "site.scene.json");
```

The command line writes the same scene: `pclio export site.e57 site.scene.json`.

## Command line

```text
pclio info <file> [--json]
pclio scans <file> [--json]
pclio points <file> [--scan <id>] [--limit <n> | --sample <n> [--seed <n>]] [--step <s>] [--bounds <box>] [--class <n>] [--format <xyz|pts|json>] [--no-transform] [--pts-signed-intensity]
pclio export <input> <output> [--format <las|laz|xyz|pts|ply|pcd|e57|json|scene>] [--limit <n>] [--step <s>] [--bounds <box>] [--class <n>] [--no-transform] [--pts-signed-intensity] [--las14] [--las-scale <s>] [--las-offset <x,y,z>] [--las-rounding <historical|exact>] [--ply-ascii] [--pcd-ascii] [--pcd-double] [--pcd-rgba] [--e57-byte-intensity] [--force]
pclio <input> [--json]               same as 'info'
pclio <input> <output> [options]     same as 'export'
```

- `info` prints the format, file size, scans, point count, bounds, coordinate system, metadata and warnings.
- `scans` lists the scans with their point counts, channels, bounds and translation.
- `points` prints points to standard output, at most 1000 unless `--limit` or `--sample` is given. `--scan` selects one scan by 0-based index, id or name. `--format xyz` and `--format pts` print the same lines as the exporters (PTS starts with its count line); `--format json` prints one JSON object per line.
- `points --sample <n>` selects up to 1,000,000 points uniformly without replacement in one pass over the points that match the scan, bounds, class and step options. It keeps at most `n` points in memory and prints them in their source order after the pass. The default seed is 0. Use `--seed <n>` for a repeatable sample with the same input and runtime. Seeds of opposite sign with the same magnitude, such as 23 and -23, select the same sample. `--sample` and `--limit` cannot be combined.
- `export` writes a file. The format comes from `--format` or from the output extension (`.las`, `.laz`, `.xyz`, `.pts`, `.ply`, `.pcd`, `.e57`, `.json`, `.scene.json`); any other extension needs `--format`. The output is written to a temporary file next to the target and moved into place when complete. Export refuses to write to the input (compared after following links and junctions, and on Windows by file identity, so the verbatim and device prefixes and administrative shares are caught too; hard links are not detected elsewhere), to a path inside an input folder, to a missing folder or to a directory, and refuses to replace an existing file unless `--force` is given.
- For LAS and LAZ, `--las-scale` sets the grid spacing and `--las-offset` sets its origin, both in the units of the exported coordinates (the CLI does not convert units). `--las-rounding exact` rounds each coordinate by the exact quotient of its stored values instead of the default double quotient; the default `historical` keeps the indices earlier releases wrote. For metre-based input, `pclio export survey.xyz survey.laz --las-offset 1500000,0,0` fits X coordinates from 0 to 3,000,000 m at the default 0.001 m (1 mm) scale. For a cloud in feet, the same command fits 0 to 3,000,000 ft at a 0.001 ft scale. The offset does not translate the cloud.
- `--limit` and `--step` take integers of at least 1. `--no-transform` returns coordinates as stored. A JSON export rejects `--step` and `--no-transform`, and `--limit` for it is the number of sample points. A scene export rejects `--no-transform`, keeps at most 1,000,000 points unless `--limit` is given, and prints the conversion diagnostics on standard error.
- `--help`, `-h` and `help`, and `--version`, `-v` and `version`, print and exit with code 0.

Errors are one line on standard error, with no stack trace for any exit code.

### Exit codes

| Code | Meaning |
| --- | --- |
| 0 | The command succeeded. |
| 1 | The command line is wrong: unknown option, missing or extra argument, invalid value, output refused. |
| 2 | The input cannot be read: it is missing, empty or unreadable. A failed write of the output also exits with 2, and the message names the file. |
| 3 | The input is corrupt, truncated or unsupported. |
| 4 | Unexpected internal failure. |

## Library

```csharp
using System;
using System.IO;
using PclIO;
using PclIO.Export;

using PclDocument doc = PclFile.Open("scan.e57");
Console.WriteLine($"{doc.Kind}: {doc.Scans.Count} scans, {doc.TotalPointCount} points");

foreach (string warning in doc.Warnings)
{
    Console.Error.WriteLine(warning);
}

foreach (PclPoint point in doc.ReadAllPoints(new PclReadOptions { MaxPoints = 1000 }))
{
    Console.WriteLine($"{point.X} {point.Y} {point.Z}");
}

using FileStream output = File.Create("scan.las");
long written = PclLasExporter.Export(doc, output);
```

`PclFile.Open` throws `FileNotFoundException` for a missing path, `DirectoryNotFoundException` when a directory it needs disappears while reading, `NotSupportedException` for an unrecognised format or an unsupported feature, and `InvalidDataException` for a malformed or truncated file. The library is silent: problems that do not stop reading are collected in `PclDocument.Warnings`.

See the [public API](docs/public-api.md) for the supported surface and [dependencies](docs/dependencies.md) for package details.

## Documentation

[Getting started](docs/getting-started.md), the [public API](docs/public-api.md), the [scene adapter](docs/scene.md), [dependencies](docs/dependencies.md) and [private test fixtures](docs/test-fixtures.md) are in `docs/`. The documentation site with the API reference is at <https://ioextend.github.io/PclIO/>, built from them with DocFX (`docfx.json`). [![Ask DeepWiki](https://deepwiki.com/badge.svg)](https://deepwiki.com/IOExtend/PclIO) offers an automatically generated overview of the repository.

## Limitations

- Version 0.1.0 is a preview. The API can change before 1.0.
- Only the subsets listed under Supported formats are read. Anything else fails with exit code 3 (`InvalidDataException` or `NotSupportedException` in the library) instead of being guessed, apart from the assumptions named under Supported formats (the FARO folder record layout and the EdgeWise position scale unless the caller states it with `PclReadOptions.EdgeWiseCoordinateScale`).
- The decoders other than E57 cover only the file layouts they were written for. Files written by other software versions can be rejected.
- Readers limit the sizes and counts that a file declares; the numbers are listed under Limits. A file that exceeds a limit is rejected, with the exceptions described there. Some readers drop points that fail a plausibility rule; see Data filters.
- `SubsampleStep` is applied inside each format's internal blocks, so the spacing is approximate. `MaxPoints` limits one read call.
- `Bounds` crops to an inclusive box in the returned coordinate system (`ApplyTransform` selects local versus placed points). `Classification` selects one byte class code; points with no class are excluded. With either filter, the limit counts matching points after the existing subsampling, and output indices are consecutive. Readers stream and discard decoded non-matches; COPC and EPT (binary and Zstandard tiles with scaled integer XYZ fields of up to 32 bits) prune nonintersecting nodes for bounds reads at step 1 in the stored coordinate space. EPT strict reads, unknown or inconsistent hierarchy counts, floating-point schemas, and LASzip tiles keep the full traversal. Potree 2.x hierarchy-backed raw and Brotli reads with explicit int32 XYZ and finite root bounds also prune at step 1 in stored coordinates, while strict, stepped, transformed and unsupported layouts retain full traversal. Other reads do not prune nodes or blocks. The separate COPC and EPT node queries can restrict node reads.
- CLI example: `pclio points scan.las --bounds 0,0,0,10,10,10 --class 2 --limit 100`. Filters also work with LAS, LAZ, XYZ, PTS, PLY, PCD, E57 and IOScene export; only the JSON metadata export rejects these options. Scene output keeps each scan’s identity even when no points match.
- `Blocks` selects the blocks of a scan in file order and is honoured only by the Leica reader; other readers read the whole scan and ignore it. `MaxDegreeOfParallelism` above 1 decodes the selected Leica blocks in parallel and still yields the points in file order; other readers read sequentially and ignore it. Sequential Leica decoding holds one block at a time, while the parallel read holds the decoded points of the selected blocks. The default is 1: sequential streaming.
- A scan transform is scale and translation, or a 4x4 matrix when the format gives one. Rotation values of a `PclTransform` are stored for information and are not applied by `TransformPoint`.
- LAS, LAZ, PTS, PLY, PCD and E57 export read the source twice (the header needs the count), so the source must be re-enumerable; memory does not depend on the number of points, except for LAZ: it holds one compressed chunk of 50,000 points at a time, and its chunk table grows by a few bytes for each chunk, so that part grows with the number of chunks. LAS, LAZ and PTS write a point without intensity with full intensity and one without colour as white, because these formats have no "missing" value. LAS and LAZ use a default scale of 0.001 coordinate units (1 mm for metre-based input). On each axis, the rounded index `(coordinate - offset) / scale` must fit a signed 32-bit integer. The offset defaults to the minimum on that axis. Choosing an offset near the centre lets the grid use both negative and positive indices.
- PLY exports normals when present. Its shared vertex schema fills missing colour with opaque white, intensity with zero, and normals with a zero vector; absent channels are omitted. XYZ and normals use double precision, and intensity is not normalised. Classification and scan placement metadata are not written separately.
- PCD follows the same missing-channel defaults, but writes packed unsigned 32-bit RGB by default (RGBA with `--pcd-rgba`) and merges scans into a single unorganised cloud with identity VIEWPOINT. Binary compressed PCD is read-only.
- To preserve signed PTS intensity, use `pclio export input.pts output.pts --pts-signed-intensity` (also available with `points --format pts`). Values must already be integers from -2048 to 2047; values outside this representation are rejected rather than clipped or rounded. Missing intensity stays 2047.
- PCD defaults to float32 XYZ and normals for compatibility with viewers that expect 4-byte fields. If a finite component exceeds the float32 range, export fails before writing the header. Use `--pcd-double` with readers that support float64 fields when you need the original double precision.
- The exporter creates a new file; it does not modify source scan containers.

## Build from source and tests

Use the .NET SDK selected by `global.json`, which specifies 10.0.100 with `latestFeature` roll-forward.

From the repository root:

```sh
dotnet build PclIO.slnx -c Release
dotnet test
```

Tests that need real scan files are skipped with a message unless `PCLIO_TEST_FILES` points to a folder with private fixtures (or an uncommitted `test_files` folder exists). The repository contains no scans. See [private test fixtures](docs/test-fixtures.md).

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) and the [Code of Conduct](CODE_OF_CONDUCT.md). Release changes are recorded in [CHANGELOG.md](CHANGELOG.md).

## Security

Report vulnerabilities through GitHub private vulnerability reporting in the repository's Security tab. Do not open public issues for security vulnerabilities. See [SECURITY.md](SECURITY.md).

## License and trademarks

PclIO is licensed under the [MIT License](LICENSE). Copyright holder: mahach666.

PclIO is not affiliated with, endorsed by or sponsored by Autodesk, Leica Geosystems, FARO, ClearEdge3D, PointCab or any other vendor named in this repository. Autodesk and ReCap are trademarks of Autodesk, Inc.; Leica and Leica Geosystems, FARO, EdgeWise, PointCab and PinPoint are trademarks of their respective holders. These names are used only to say which file formats PclIO reads. LAS is a format of the American Society for Photogrammetry and Remote Sensing (ASPRS), and E57 is an ASTM standard. No vendor code or binaries are included.
