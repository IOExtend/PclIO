---
title: Format support
---

# Format support

Detection identifies a file kind, not a guarantee that its version or every point record can be read. The table covers every supported `PclFileKind` (the value `Unknown` has no reader). **Optional** means the reader can return that channel when the supported layout contains it; individual points can still lack values. A dash means the channel is not read. XYZ is available for every supported point layout.

The placement column describes positions returned with `ApplyTransform = true` (the default). Intrinsic coordinate decoding, such as converting a range grid or reconstructing integer coordinates, is distinct from applying a scan pose. An explicit matrix can include rotation; a standalone `PclTransform.Rotation` is metadata only. These are reader capabilities, not a claim of complete coverage of every vendor version.

| Kind | Detected files / layout | XYZ | Colour | Intensity | Normals | Classification | Placement | Supported subset / what is not read |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `E57` | .e57 | Yes | Optional | Optional | — | — | Pose rotation and translation | Plain bit-packed Cartesian or spherical fields of any declared bit width; validity flags honoured. Row, column and return indices, point time stamps and acquisition times read through `E57Scan.ReadRecords`; a structured scan reads as a depth, intensity and colour grid through `E57Scan.ReadGrid`. Other codecs are not decoded. Images listed in `E57Document.Images` with their pinhole, spherical, cylindrical or visual reference parameters, mask and pose. A visual reference may accompany a geometric representation. Select the projection with `ReadImage` or `ReadImageMask`, or stream the encoded bytes with `CopyImageTo` and `TryCopyImageMaskTo`. Camera distortion extensions are not interpreted. |
| `RecapProject` | .rcp | Yes | Optional | Optional | Optional | — | Node scale + translation, or referenced scan transform | Referenced RCS 3.2 scan data required; rotation metadata only. Applied normals use inverse signed scale; a singular project placement omits the normal. |
| `RecapScan` | .rcs | Yes | Optional | Optional | Optional | — | Scale + translation | Container 3.2; rotation metadata only. Applied normals use inverse signed scale. |
| `LeicaLgsx` | .lgsx | Yes | Optional | Optional | Optional | — | Setup translation when assigned | Normals are read from older plane-based blocks. Morton blocks of version 22 provide XYZ, RGB and intensity. Unassigned setups remain one scan with a warning. |
| `LeicaLgs` | .lgs | Yes | Optional | Optional | Optional | — | Legacy octree in project coordinates; no registered setup pose promised | Supports the legacy octree and shared Leica point blocks, including version 22. Normals are available only in the older plane-based blocks. |
| `FaroFls` | .fls or scan folder | Yes | Optional | Optional | — | — | Range grid projection; no separate registered project pose promised | Single-file distance mode 26; folder sample layout inferred if necessary; valid returns only. |
| `PinPoint` | .srf, .smf, project folder | Yes | Optional | Optional | Optional | — | Manifest matrix (inverse-transpose for normals; singular or numerically singular placement omits normals) | Named channels or supported numbered Snappy sections; grid indices not interpreted. Optional filter flags; default coordinate magnitude limit 5000 in file units. |
| `EdgeWise` | .c3db, .c3ptx | Yes | — | — | — | — | Cluster centre + scaled offsets | Positions only; default offset scale 0.128 / 32768 m per unit (configurable). |
| `Las` | .las | Yes | Optional | Yes | — | Yes | Header scale + offset | Versions 1.0–1.5, point formats 0–10 (6–10 in 1.5). LAS 1.5 uses WKT for the coordinate system and exposes header GPS time fields. WKT can be read from extended records in 1.4 and 1.5. Per-point GPS time, returns, NIR, waveforms and extra bytes are not decoded. |
| `Pcd` | .pcd | Yes | Optional | Optional | Optional | — | VIEWPOINT metadata only | PCD 0.7 ASCII, binary and binary compressed (LZF); packed rgba retains alpha. Only supported field shapes converted. |
| `Ply` | .ply | Yes | Optional | Optional | Optional | — | No scan pose | ASCII and binary in both byte orders; faces and other elements are ignored. Scalar-only ASCII prefixes are skipped line by line. Lists before vertices require nonnegative integer counts. With a leading list, the reader checks all ASCII record widths (including trailing lists) and numeric types before the vertex block (4096 characters per leading scalar or list item), or verifies at open that the declared binary records, including trailing list payloads, consume all bytes through end of file. This check precedes the first point even with a point limit. Trailing payload values are not decoded. Vertex lists are unsupported; colour must be 8-bit. |
| `Pts` | .pts | Yes | Optional | Optional | Optional | — | No scan pose | ASCII layouts with 3, 4, 6, 7, 8, 9 or 10 columns; optional count; one scan per counted section, at most 10,000 sections. |
| `Ptx` | .ptx | Yes | Optional | Optional | — | — | Stored 4x4 matrix | Gridded ASCII; empty cells and non-finite coordinates skipped. |
| `Xyz` | .xyz, .asc, .txt, .csv | Yes | Optional | Optional | Optional | — | Configured text coordinate scale | Recognized headings, explicit columns or column-count heuristics; no arbitrary field mapping. With an explicit `TextColumns` layout a row may be wider than 64 fields; the 64-column bound then applies to the fields the reader reads (X, Y, Z, intensity, and colour or normals when read in full). Without one, a heading or row is read only up to 64 fields. `XyzDocument.Open` skips a comment line longer than 64 fields unless it names x, y and z anywhere, which makes it a heading too wide to read and is refused with `NotSupportedException`; under `TextColumns` such a heading is skipped. Format detection reads a comment line of up to 4,096 bytes in full (a longer line in its 64 KiB probe makes it give up) and, when it names x, y and z, takes it as the heading and checks the first row against its width, so `PclFile.Open` may not recognise an `.xyz` whose first comment is longer than 4,096 bytes, or one that `XyzDocument.Open` reads. |
| `Sbf` | .sbf, .sbf.data | Yes | Optional | Optional | Optional | — | Global shift and scale | Float32 positions and supported scalar fields; companion header needed. |
| `Tiles3d` | .pnts, .glb, tileset.json, dataset folder | Yes | Optional | Optional | Optional | Optional (PNTS) | RTC centre, node matrices or local TRS (including quaternion rotation), accumulated tile matrices | PNTS version 1 and glTF 2.0 binary POINTS primitives; not a triangle mesh reader. PNTS: `POINTS_LENGTH`, `BATCH_LENGTH`, `RTC_CENTER`, `CONSTANT_RGBA`, `QUANTIZED_VOLUME_OFFSET` and `QUANTIZED_VOLUME_SCALE` are read inline or from the feature table binary. In a batched tile (`BATCH_ID`) the batch table holds a value per batch, and each point takes the intensity and classification of the batch its ID names. A batch table `Intensity` or `Classification` of type `VEC2`, `VEC3` or `VEC4`, or a JSON one whose entries are all arrays, is left out with a document warning; a null or NaN value is a missing value. Not supported: point primitives with `indices`, point primitives whose morph targets have weights other than zero (a node's `weights` take the place of its mesh's, and only nodes a scene reaches count where the file has scenes), sparse accessors, any buffer other than the binary chunk's buffer 0 (including a buffer 0 with a `uri`), COLOR_0 other than VEC3/VEC4 of FLOAT, UNSIGNED_BYTE or UNSIGNED_SHORT, and intensity other than a SCALAR of those types. A mesh without primitives or a primitive mode outside 0 to 6 is corrupt. So is a vertex attribute not aligned to four bytes, such as a tightly packed `UNSIGNED_BYTE` RGB colour without a `byteStride` of 4. So is an `UNSIGNED_BYTE` or `UNSIGNED_SHORT` `COLOR_0` without `normalized: true`, which glTF requires (such a file was read before), and a `FLOAT` accessor with it, which glTF forbids. A view that two vertex accessors read must state its `byteStride`, and a file must end at its declared length. Applied normals use inverse-transpose placement; undefined normals are omitted. |
| `Potree` | cloud.js, metadata.json, .hrc, .bin, dataset folder | Yes | Optional | Optional | Optional | Optional | Stored coordinate scale and offset, including octree node origins for Potree 1.4+ integer positions | Potree 1.x attribute layouts and uncompressed 2.x point nodes from `hierarchy.bin`; 2.x Brotli supports int32 XYZ, optional uint16 RGB, and scalar attributes. A non-empty manifest projection is preserved as coordinate system metadata; no reprojection is performed. At step 1, exact bounds reads can skip unrelated raw and Brotli 2.x hierarchy nodes for explicit int32 XYZ (non-strict, stored coordinates, finite root voxel and positive scale). |
| `Laz` | .laz | Yes | Optional | Yes | — | Yes | Header scale + offset | LAS versions 1.0–1.5; formats 0–3 (compressors 1 and 2) and 6–10 (layered compressor 3, item version 3). LAS 1.5 uses WKT from a VLR or EVLR for the CRS. Layered item version 4, formats 4 and 5, and waveform data are unsupported. |
| `Copc` | .copc.laz, COPC .laz | Yes | Optional | Yes | — | Yes | Header scale + offset | LAS 1.4; formats 0–3 and 6–8 decompressed, every point of each octree node. The CRS comes from WKT in a VLR or EVLR, with a GeoTIFF EPSG code as a fallback. |
| `Ept` | ept.json, tiles in EPT dataset | Yes | Optional | Optional | Optional | Optional | Schema scale + offset | Binary tiles read in record batches; Zstandard tiles decoded as a whole. At step 1, an exact bounds filter can skip nonintersecting binary and Zstandard tiles with supported integer XYZ schemas (non-strict, stored coordinates, consistent hierarchy point counts). LASzip tiles read by the LAZ decoder (formats 0–3 and 6–10) and subject to its limits. The manifest SRS, including `srs.wkt` when present, is exposed as the coordinate system. |
| `LeicaPtg` | binary .ptg or ASCII scan index | Yes | Optional | Optional | — | — | Stored matrix (row-vector convention converted) | Header version 1 and known keys only; invalid grid cells skipped. |
| `CcBin` | .bin (CCB2) | Yes | Optional | Optional | Optional | — | Matrix, global scale and shift | Supported point cloud entities and scalar intensity; packed normals in versions 41, 42 and 50. |

For detailed layouts, channel encoding, warnings, configured size limits and reference-file requirements, see the [README](https://github.com/IOExtend/PclIO#supported-formats). The [private test fixture guide](test-fixtures.md) explains which file tests require local samples; the synthetic test suite does not require them.


Paths read from a file, such as the scans of a ReCap project, the contents of a 3D Tiles tileset or the octree folder of a
Potree 1.x `cloud.js`, are resolved from the folder of the file that names them and only followed inside the folder of the
file that was opened: an absolute path, or one that leaves that folder with `..`, is rejected (a tileset skips the content
with a warning). So an external tileset in a subfolder may name a sibling folder of the same dataset, except under a tileset
opened by a verbatim Windows path (`\\?\`), where `.` and `..` are not resolved and such a sibling is reported as missing content; for the same reason a Potree 1.x
`octreeDir` of `.` or `./` finds no octree under a `cloud.js` opened that way. The check is lexical, so symbolic
links and junctions inside the folder are not resolved and count as part of it.

### LAS export

The CLI writes LAS 1.2 point format 2 by default. Use `--las14` to write LAS 1.4 point format 7 (including RGB).
`--format laz`, or an output ending in `.laz`, writes the same records LASzip compressed with `PclLazExporter`; everything
in this section holds for LAZ too. The CLI rejects `.copc.laz` output names because it writes ordinary LAZ, not COPC, and
requires a `.laz` file name for `--format laz`, since readers choose the LAZ decoder from the name.
Use `--las-scale <s>` (finite and positive, default 0.001) and/or `--las-offset <x,y,z>` (three finite
values separated by commas, default per-axis minima of retained points). Use a decimal point.
Both values are in the units of the coordinates being exported, which are the source's coordinate units
(after the scan transform unless `--no-transform` is given). The CLI does not convert units: for a cloud in
feet, the default scale is 0.001 ft, and `--las-scale 0.3048` stores 0.3048 ft steps (0.09290304 m).
For metre-based input, the default scale is 0.001 m (1 mm), and `--las-offset 1500000,0,0` fits X coordinates
from 0 to 3,000,000 m.
The stored integer on each axis is the rounded difference from its offset divided by the scale, in those units. It must fit
a signed 32-bit integer. A common origin aligns the grids of separate exports; a larger scale trades precision
for range.
`--las-rounding` selects one of two rules; the rule never depends on whether the scale or offset is the default.
`historical` (the default) rounds the double quotient `(value - offset) / scale` half to even, as earlier releases did.
`exact` rounds the exact quotient of the stored double values half to even, so a value just below a half step rounds
down even when its double quotient is exactly half. An explicit `--las-offset` equal to the inferred origin writes the
same indices as no offset under the same rule. With either rule, export fails if the rounded index
does not fit a signed 32-bit integer or if decoding it as `index * scale + offset` produces a non-finite double.
Even a small index can overflow when multiplied by a very large scale, before the offset is added.
The library exposes the same choice as `PclLasOptions.Rounding`. These options also work with `--las14` and do not change input units or scan transforms.

LAS 1.2 has a five-bit classification field; export rejects retained points with codes above 31 instead of
turning them into different classes. LAS 1.4 retains the full 0–255 code. It writes the source's OGC WKT1 coordinate
system (`LASF_Projection`, record 2112) and sets the WKT bit in Global Encoding. Export checks the WKT1 structure
and required fields, accepting either delimiter and writing square brackets for interoperability. It rejects missing or malformed WKT,
WKT2 (including dynamic CRS), and nonstandard extensions. A compound CRS must combine a two-axis geographic, projected
or local CRS with a one-axis vertical CRS, in that order. A standalone local CRS must have two or three explicit axes.
Explicit horizontal axes must point north, south, east or west;
an explicit vertical axis must point up or down. The two axes of a projected CRS must not share a line, except in a
projection centred on a pole, where both may point south around the north pole or north around the south pole.
The pole check recognizes `Polar_Stereographic`, `Stereographic_North_Pole`, `Stereographic_South_Pole`,
`Stereographic`, `Polar_Stereographic_Variant_A`, `Lambert_Azimuthal_Equal_Area` and `Azimuthal_Equidistant`.
Export does not resolve authority codes or projection methods.
Legacy classes 8 (Model Key-Point) and 12 (Overlap) from LAS-family point
formats 0 to 5 are written as class 0 with the Key-Point and Overlap flags in formats 6 to 8.
LAS 1.0 files use the full classification byte without flags, and their codes are not translated.
LAS, LAZ and COPC readers expose the per-point classification flags. LAS export preserves those flags and
adds any flag from a translated legacy class. LAS 1.2 rejects the Overlap flag, which it cannot store.

### PTS export

The default export maps intensity from [0, 1] to [0, 2047]. Use `--pts-signed-intensity` with PTS output to retain
signed integer samples from -2048 to 2047. The writer rejects values that cannot be represented exactly in this mode;
as in default mode, a point without intensity is written with 2047.

### E57 export

Run `pclio export input.e57 output.e57` or select `--format e57`. Export writes one unstructured Cartesian scan per
source scan, even if a filter leaves a scan empty. It writes float64 XYZ, optional byte RGB and float32 intensity
without rescaling, with per-channel validity flags only when some points in that channel have no value. The optional `--e57-byte-intensity` packs
intensity into 256 uniformly spaced levels over the valid intensity range of each scan; the stored scale and offset
restore the original unit to within half a step. It does not store images, grids, normals,
alpha, classification, or other source-specific metadata except native E57 coordinate metadata. Coordinates are stored as metres; the exporter does not
infer a different unit or reproject the source coordinates.

With transforms enabled, a native E57 scan keeps its rigid pose and local coordinates. The bounds filter still applies
in project coordinates. A rotation that is a unit quaternion to within 1e-6 is written as read, so the copy places points
exactly as the source does; any other rotation is written normalized, and placed coordinates can then differ in the last
digits. Other sources supply already-transformed coordinates and do not store a separate pose.
The reader exposes the nonempty root `coordinateMetadata` string as `PclDocument.CoordinateSystem` without parsing
or reprojecting it. Native E57 exports retain that string with transforms enabled; a CRS is not inferred from other
formats. With `--no-transform`, local positions are written without a pose or the file-level CRS.
LAS/LAZ 1.4 exports from E57 require a valid Cartesian WKT1 in metres from this metadata with transforms enabled;
angular and non-metre CRS definitions are refused rather than labelling the unchanged coordinates incorrectly. Projected CRS axes must be horizontal, and local CRS axes must not repeat a line (for example two Up axes or East with West).
LAS/LAZ 1.2 do not derive GeoTIFF keys from E57 coordinate metadata. Scan names must contain only characters allowed in XML 1.0.
The XML section, including escaping, is limited to 32 MiB, the limit the reader applies; a larger one is refused while it is
written.
