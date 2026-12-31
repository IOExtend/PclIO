---
title: Getting started
---

# Getting started

PclIO is a preview (0.x). To build from source, run `dotnet build PclIO.slnx -c Release` from the repository root.

## Command line tool

```sh
dotnet tool install --global PclIO.Cli
pclio info scan.e57
pclio export scan.e57 scan.las
```

Common commands:

```sh
pclio info scan.e57 --json
pclio scans scan.e57
pclio points scan.e57 --limit 20 --format xyz
pclio export scan.e57 scan.xyz --step 10
pclio export scan.e57 scan.ply --ply-ascii
pclio export scan.e57 scan.pcd --pcd-ascii
pclio export scan.e57 scan.json --limit 100 --force
pclio export scan.e57 scan.scene.json --limit 100000
```

The output format of `export` comes from `--format` or from the extension of the output file (`.las`, `.xyz`, `.pts`, `.ply`, `.pcd`, `.json`,
`.scene.json`); any other extension needs `--format`. The output is written to a temporary file next to the target and moved into place when
it is complete. Export refuses to write to the input (compared after following links and junctions; hard links are not detected),
to a path inside an input folder, to a missing folder or to a directory, and refuses to replace an existing file unless `--force`
is given. `points --format xyz` and `--format pts` print the same lines as the exporters. When points with a NaN or infinite
coordinate are skipped, one `warning: skipped N points ...` line goes to standard error. A scene export (`--format scene`) writes
an IOScene scene JSON, keeps at most 1,000,000 points unless `--limit` is given, rejects `--no-transform` and prints the
conversion diagnostics on standard error; see [Scene adapter](scene.md). Run `pclio --help` for all options.

### Exit codes

| Code | Meaning |
| --- | --- |
| 0 | The command succeeded. |
| 1 | The command line is wrong: unknown option, missing or extra argument, invalid value, output refused. |
| 2 | The input cannot be read: it is missing, empty or unreadable. A failed write of the output also exits with 2. |
| 3 | The input is corrupt, truncated or unsupported. |
| 4 | Unexpected internal failure. |

Every failure prints one `error: ...` line on standard error, with no stack trace for any exit code.

## Library

```sh
dotnet add package PclIO
```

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

The library is silent: it never writes to the console. Problems that do not stop reading are collected in
`PclDocument.Warnings`. `PclFile.Open` throws `FileNotFoundException`, `DirectoryNotFoundException` (a directory the reader needs disappears while
reading), `NotSupportedException` (unrecognised format or unsupported feature) or `InvalidDataException` (malformed or truncated file).

## Supported formats

| Format | Extensions | Support level |
| --- | --- | --- |
| ASTM E57 | `.e57` | Points decoded for a defined subset (uncompressed bit-packed streams, single or double precision Cartesian coordinates, 8-bit colour and intensity). The format API also reads image blobs with checksum verification. |
| ReCap scan | `.rcs` | Experimental support for container version 3.2. Reads positions, intensity, colour and normals. Rotation values are metadata. |
| ReCap project | `.rcp` | Opens referenced `.rcs` files next to the project. With transforms enabled, uses the node's translation and scale when stated, and otherwise uses the scan file's transform. Rotation values are metadata. |
| Leica scan container | `.lgsx` | Experimental. Version 22 blocks provide geometry, RGB and intensity. Containers without setup assignments open as one scan in container coordinates. |
| Leica legacy container | `.lgs` | Reads the supported octree layout as one scan with source RGB and intensity. Convert unrecognized variants to LGSx. |
| FARO scan | `.fls`, or a FARO scan folder | Experimental. Single-file distance mode 26 reconstructs both halves of the scan grid. A folder scan is read with an assumed layout and carries a warning. |
| PinPoint project | `.srf`, `.smf`, or a folder with `ScanProject.json` or `.smf`/`.srf` files | Experimental; manifest plus point data files in one of two layouts (named channels, or sections with Snappy-compressed channels); a data file in neither layout is not read. |
| EdgeWise | `.c3db`, `.c3ptx` | Experimental; positions only, with a coordinate scale that is an assumption of the reader. |
| LAS | `.las` | Versions 1.0 to 1.5 with point formats 0 to 10 (6 to 10 in 1.5); positions, intensity, classification and RGB for the colour formats. |
| PCD | `.pcd` | ASCII, binary and binary compressed (LZF) data; positions, colour, intensity and normals from the declared fields. |
| PLY | `.ply` | ASCII and binary little and big endian; vertices with positions, 8-bit colour, intensity and normals by conventional names. Faces are ignored. |

A file is detected from its content, its extension or, for a folder, its layout. E57, ReCap scan and Leica files are recognised
by content, `.fls` needs an OLE2 compound file, `.rcp` a ZIP archive, `.srf` and `.smf` a JSON text file, `.las` the `LASF`
signature (a `.laz` file shares it and stays unknown), and `.c3db` and `.c3ptx`
are decided by extension alone, without a content check. A `.pcd` file is recognised by its header structure,
and a `.ply` file by its magic word and header structure. Anything else is `PclFileKind.Unknown`. The rules are in
[Public API](public-api.md#format-detection).
Anything a decoder does not support fails instead of being guessed, apart from the assumptions named in the README (the FARO folder
record layout and the EdgeWise position scale). The sizes and counts a reader accepts are limited; a
file that exceeds a limit is rejected with `InvalidDataException`, with the exceptions listed in the README.

## Limitations

- The API can change before 1.0.
- Some readers drop points that fail a plausibility rule: FARO cells outside 0.1 m to 350 m, PinPoint points with a
  non-finite coordinate or a coordinate beyond `PclReadOptions.MaxCoordinateMagnitude` in the file's own unit (5000 by default),
  and Leica padding entries. A scan can therefore yield fewer points than `PointCount`. The rules and the limits on file sizes
  and counts are listed in the repository README.
- `SubsampleStep` is applied inside each format's internal blocks, so the spacing is approximate; `MaxPoints` limits one read call. Leica scans additionally accept `Blocks` (a file-order range of the scan's blocks) and `MaxDegreeOfParallelism` (above 1 decodes the selected blocks in parallel, keeping file order with consecutive `Index` values).
- LAS, PTS, PLY and PCD export read the source twice; memory does not depend on the number of points. LAS and PTS write a point without intensity with full
  intensity and one without colour as white. LAS and LAZ use a default scale of 0.001 coordinate units (1 mm for metre-based input).
  For a cloud in feet, the default grid spacing is 0.001 ft.
  Each rounded grid index `(coordinate - offset) / scale` must fit a signed 32-bit integer.
  For example, X values from 0 to 3,000,000 exceed the default grid with its origin at 0.
  With `--las-offset 1500000,0,0` they fit: the X indices range from -1,500,000,000 to 1,500,000,000.
- PLY writes optional normals and raw float intensity; default binary little endian, or ASCII with `--ply-ascii`. A channel present on some vertices gets white colour, zero intensity or a zero vector for missing entries.
- PTS defaults to scaling intensity from [0, 1] to [0, 2047]. For an input with native signed PTS intensity, use
  `pclio export input.pts output.pts --pts-signed-intensity` to preserve integers from -2048 to 2047 without rescaling.
- PCD writes float32 XYZ and normals by default for viewer compatibility, plus packed unsigned RGB and raw float intensity when present. Use `--pcd-ascii` for text output and `--pcd-double` for float64 XYZ and normals. Use `--pcd-rgba` to emit packed unsigned RGBA instead of RGB when the destination supports it. The output is unorganised with identity VIEWPOINT. Binary compressed output is not supported.
- Rotation values of a `PclTransform` are stored for information and are not applied by `TransformPoint`.

The supported surface is listed in [Public API](public-api.md); every type is in the [API reference](api/PclIO.yml).
