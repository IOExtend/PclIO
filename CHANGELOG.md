# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- Set the LAS and LAZ coordinate grid from the export CLI with `--las-scale` and `--las-offset`, including LAS 1.4. `--las-rounding exact` selects exact grid rounding; the default keeps the earlier rule.

### Fixed

- Detect and read a PLY file with spaces or tabs at the end of its header lines, such as `ply ` in the first one. It was reported as unrecognised.
- Read the native E57 file-level coordinate metadata and preserve it when re-exporting an E57 in project coordinates. A Cartesian WKT1 in metres can also be carried into LAS/LAZ 1.4. Raw scanner-local exports omit the project CRS (LAS/LAZ 1.4 still require a valid CRS); no coordinate conversion or CRS inference is added.
- Derive the scene model key from the dataset folder named on the CLI rather than its internal manifest (for example `north` and `south` instead of two `cloud.js` keys). The path overload of `PclSceneReader.Read` also accepts trailing separators and resolves final dot segments on dataset folders, preserving significant folder-name characters and using the document key for a filesystem root. It and the CLI scene export read the folder that gives the key, also when a Windows folder name ends in a space. Explicit manifest inputs, opened-document keys and model-key overrides retain their behavior.

## [0.1.5] - 2026-12-29

### Fixed

- Place PinPoint surface normals using the inverse-transpose of the manifest matrix, preserving perpendicularity under nonuniform scale, shear and reflection. Singular or numerically singular placements leave normals unknown; untransformed reads are unchanged.

- Transform RCS and RCP surface normals by inverse signed placement scale rather than the point scale, preserving perpendicularity under nonuniform scale and reflection. Singular project placements omit the undefined normal; raw reads are unchanged.

- Detect and read a PLY file whose `format`, `element` or `property` header line separates its keyword from the rest with a tab. The header parser split the words on spaces and tabs but required a space after the keyword, so such a file was reported as unrecognised.
- Read the colour of LAS point formats 3 and 5 from bytes 28 to 33, after the GPS time, instead of from bytes 20 to 25, where the GPS time is. Every point of such a file came out in colours made from its time stamp, and exports carried them. LAZ format 3 files were already read correctly, and the LAZ and COPC readers are unchanged. Formats 2, 7, 8 and 10 are unchanged.
- Read 3D Tiles content and the Potree 1.x octree only from the dataset's own folder. A tile content path that is absolute or leaves the folder of the opened tileset with `..` is skipped with a warning (an external tileset may still refer to a sibling folder inside it), and an `octreeDir` that leaves the folder of `cloud.js` is rejected with `InvalidDataException`. Before, such a path read a file elsewhere on the disk. A name the host allows is still read as spelled: off Windows that includes a colon, a literal backslash and a name of spaces, and only a tile path whose first part holds a colon, as a URI scheme or a drive letter does, is refused (an `octreeDir` is a local folder name, so a colon is allowed in any part of it). A name of other spaces, such as a no-break space, is a name on every host. On Windows a folder name that ends in a space is kept and read, as Windows keeps it for a file inside the folder, while a path whose resolution would drop a dot that ends a name or a space that ends the file's own name is refused (a tile with a warning, an `octreeDir` with `InvalidDataException`), since Windows would open another entry (an 8.3 short name, which Windows expands to the long name of the same entry, is read as before); under a manifest opened by a verbatim `\\?\` path every name is kept.
- Reject a damaged glTF binary point cloud (.glb) with `InvalidDataException` instead of other exceptions: a BIN chunk longer than the file is refused at open instead of allocating up to 2 GiB on read; a negative bufferView or accessor offset or count, a declared length shorter than the headers, an accessor whose data does not start on a multiple of its component size, an accessor that runs past its bufferView or a bufferView without a positive `byteLength`, a COLOR_0, NORMAL or intensity accessor whose element count differs from POSITION, an attribute, mesh or bufferView index of the wrong type or out of range, a node transform (also on a node with no mesh of its own) or accessor bound of the wrong shape or not finite, a node rotation that is not a unit quaternion or a node matrix that is not affine, a POSITION accessor without both `min` and `max` or with a `min` above its `max`, a vertex attribute the reader does not decode, or a morph target attribute, whose accessor does not have one element per point, and other JSON values of the wrong type (a string or fraction where an integer goes; a whole number written as `24.0` or `2.4e1` is read as before) no longer escape as `OutOfMemoryException`, `IndexOutOfRangeException`, `ArgumentOutOfRangeException`, `InvalidOperationException` or `FormatException`. A vertex `byteStride` that is not a multiple of 4 from 4 to 252 holding a whole element, or that is larger than its view, a chunk header or payload after JSON that does not fit the declared length, a chunk length that is not a multiple of 4, a second JSON chunk or a BIN chunk anywhere but second, an accessor without a `count` of at least 1, a point primitive without an `attributes` object, a name that is not valid UTF-8, a glTF entry that is no JSON object, a bufferView without a `buffer` or with a `buffer` the file does not declare, an accessor `componentType` that is no glTF component type, an accessor without a known `type`, a node with both a `matrix` and a translation, rotation or scale, a `nodes` value that is not an array, a JSON chunk that is not UTF-8 even in a field the reader ignores, an integer written with a fraction too small for a decimal to keep (such as `1.000000000000000000000000000001e0`), a view past buffer 0's declared `byteLength`, a binary chunk more than three bytes longer than that buffer or padded with anything but zeros, and a vertex attribute whose offset in its view or stride (given, or implied by tight packing) is not a multiple of four bytes, as glTF requires, an UNSIGNED_BYTE or UNSIGNED_SHORT COLOR_0 that is not normalized, a FLOAT accessor marked normalized, a bufferView that two vertex accessors read without a `byteStride` (morph target attributes and any integer spelling of the indices counted, a repeated attribute name by its last value), bytes after the declared length, and a property name that is not valid text anywhere in the JSON, are rejected the same way, and so is a point that its node transform places past the range of a coordinate, when it is read with the transform applied (a point GLB whose declared length is damaged is still detected, so `PclFile.Open` reports it as the typed opener does), and a COLOR_0 encoded as anything but FLOAT, UNSIGNED_BYTE or UNSIGNED_SHORT is refused as unsupported instead of read as white, and so is a sparse accessor, whose substituted values were left out, a point primitive with morph targets whose weights are not all zero, which would move the points (a node's weights take the place of its mesh's, and where the file has scenes only a node they reach counts, and places its mesh; weights of another length than the morph targets, weights on a node without a mesh, point-bearing mesh primitives with different numbers of targets, and scene or child node lists that are not arrays of node indices are corrupt), a point primitive with `indices`, which pick the points, and an intensity that is not a SCALAR of a decoded type. `meshes` or `primitives` of the wrong JSON kind, a mesh without primitives or with an empty `primitives` array, a primitive `mode` outside 0 to 6, and a property name that is not valid text, are corrupt instead of passed over. A primitive with `mode` 0 is detected as a point cloud whatever its attributes, and also when the file is cut short after its JSON chunk, so `PclFile.Open` reports a damaged one as the reader does. A COLOR_0 that is not VEC3 or VEC4, or a NORMAL that is not a FLOAT VEC3, is refused with `NotSupportedException`, and so is a bufferView of any buffer but the binary chunk's buffer 0, or a buffer 0 with a `uri` read by a point attribute; a triangle mesh with an external buffer is still skipped, and a point primitive is found behind a malformed one.
- Place a glTF binary point mesh (.glb, also inside 3D Tiles) by a node that one of the file's scenes reaches, where the file has scenes. The last node naming a mesh used to place it even when no scene reached that node, so a file with two nodes naming one mesh, the reached one untranslated and an unused one translated by 100, exported X = 101 and 104 instead of 1 and 4. This also changes files without morph targets that opened before. A node outside the scenes still places a mesh that no reached node names, and a file without scenes reads as before.
- Reject a 3D Tiles tileset, PNTS tile, Potree or EPT manifest whose JSON values have the wrong type with `InvalidDataException`; such files escaped as `InvalidOperationException` or `FormatException` (for example `"span": 1.5` or `"points": "3"` in `ept.json`, a number for `asset.version` or `content.uri`, a string in a PNTS `RTC_CENTER`), and broken JSON in an EPT hierarchy page escaped as a JSON reader exception. A PNTS `CONSTANT_RGBA` component outside 0 to 255 is now rejected instead of wrapping around. A present PNTS `CONSTANT_RGBA` that is not four integers, a present PNTS semantic such as `RGB` or `NORMAL` that is not an object, and a present Potree `boundingBox` or `tightBoundingBox` that is not an object (or, in Potree 2.x, whose `min` or `max` is not three numbers) are corrupt instead of passed over, since a skipped box moves the points. A file named `ept.json` is detected by its top-level members, `bounds`, `schema` and `dataType`, when at least two of them have their shape, so one damaged member, an unknown data type, a syntax error after the members or a property name that is not valid text is reported as the reader does (an EPT manifest with such a name is `InvalidDataException`), and the same words inside a value no longer make a file a manifest, also past 64 KiB. A present null where a value says how to read data (a Potree `version` or `octreeDir`, an attribute `name` or `type`, an EPT `version`, `hierarchyType` or dimension `name` or `type`, a PNTS batch `componentType`) is corrupt instead of taken for the default, and so is a tileset `content` that is not an object, `contents` or `children` that is not an array of objects, an EPT `schema` entry that is not an object, a Potree `pointAttributes` or `attributes` entry of another kind, a PNTS batch table `Intensity` or `Classification` that is neither an array nor an object, a PNTS batch table that is not an object, a binary batch property whose `type` is not text or not a batch table type (a valid binary vector type, or a JSON property whose entries are all arrays, is left out with a document warning, since only a scalar is read, so the points and other channels still open), a property name that is not valid text in a PNTS feature or batch table, a tileset or a Potree manifest (detection looks past such a name, so the reader reports it), a JSON batch array with another length than the point count, a `BATCH_ID` that is not an object with a `byteOffset`, an unsigned integer `componentType` and IDs that fit the feature table binary, or one without a `BATCH_LENGTH` of one or more for a tile with points (a tile without points may declare none), and a `POINTS_LENGTH` or `BATCH_LENGTH`, also a `BATCH_LENGTH` in a tile without `BATCH_ID`, that is not a whole number from 0 to 4,294,967,295 given as a number, an array of one number or a uint32 in the feature table binary (`POINTS_LENGTH` is read in all three forms too), and `QUANTIZED_VOLUME_OFFSET` and `QUANTIZED_VOLUME_SCALE` are read, like `RTC_CENTER`, as three numbers or three float32 values in the feature table binary, where a binary one was reported as missing (in a tile with a valid `BATCH_ID` the batch table holds a value per batch, and each point's intensity and classification are now read from the batch its ID names, JSON or binary, instead of from the value at the point's own index; an ID outside the batches is corrupt when the point is read, whether or not a channel uses it; a null in a JSON batch property, and a NaN in a binary one, is a missing value; a binary intensity that is infinite or outside the 32-bit float range, and a binary class that is infinite, is corrupt, and so is a binary scalar property with no valid byte offset or component type or one that runs past the batch table binary, which was dropped without a word; a class, binary or JSON, is rounded and clamped to 0 to 255 from the number itself before it is made an integer, so a large value gives 255 on every runtime), an EPT `srs.wkt` that is neither text nor null, a null tileset `asset.version`, and a tile `boundingVolume` that is not an object or whose `box` or `sphere` is not an array of 12 or 4 numbers (a volume of another form, such as a region, still gives no bounds), since a skipped entry shortens the record or drops a subtree or channel unnoticed. A Potree version that is not 2.x, an unsupported EPT `dataType` and an unsupported Potree 2.x `encoding` are named by their first characters only in the error. A Potree data file finds a recognized manifest at any of its ancestor levels before a nearer `metadata.json` whose version is malformed, as format detection does. A present tile `transform`, PNTS `RTC_CENTER`, PNTS batch table `byteOffset`, tileset `geometricError`, Potree 1.x `spacing` or `scale` or Potree 2.x `scale` or `offset` of the wrong kind or shape, a Potree 2.x `version` that is null, a JSON batch value too large for a 32-bit float, a Potree 2.x attribute name or type that is not valid text with either encoding, a number that overflows to infinity, a tileset `asset` or `root` that is not an object, and a string escape or EPT hierarchy key that is not valid text are rejected too, where they were ignored, gave infinite coordinates or escaped as `InvalidOperationException`. `PclFile.Open` and `PotreeDocument.Open`, given the manifest or its `octree.bin`, recognise a `metadata.json` with the Potree 2.x layout whose `version` is not a string, not valid text or not a 2.x version, so they report the bad version (a version such as `3.0` as unsupported) instead of an unrecognised file; from a binary this holds only for the dataset's own `octree.bin` or `hierarchy.bin` that no detector recognises, and a readable manifest of another format named `metadata.json`, a tileset or an EPT manifest of that name too large for the detector's probe included (an EPT manifest whose members come after the probe is told by its whole document, also as `ept.json` and from its folder), or another binary beside it, keeps its own kind. A null `content.uri` (or `url`) and a present EPT `boundsConforming` that is not six finite numbers are rejected too, and a PNTS `RTC_CENTER` or `CONSTANT_RGBA` stored in the feature table binary (`{"byteOffset": n}`) is read instead of ignored. The error names the JSON kind it found, not the value.
- Read every section of a PTS file that holds several count lines with their points, one scan per section, instead of only the first; lines after the declared points that start no section are reported as a document warning, which `points` and `export` print after their output (a scene export reports it among its diagnostics). A scan reads its own section from its byte offset and no further, in UTF-8 or in the UTF-16 or UTF-32 that a byte order mark names; bytes at the end that do not make a whole character fail to parse, as before. With `Strict`, lines after the declared points that start no section fail the open. A file has at most 10,000 sections, a count that does not fit or would exceed the file is rejected, and so is a lone integer inside a section whose count is not reached yet; another bad row there is left to the point reader, so a limited or subsampled read that does not reach it still works. Finding the sections weighs the rows as they pass through the read buffer without keeping or decoding them, so a row longer than the point reader takes is left to that reader too. A headerless `.pts` whose later row has an alpha the reader takes as opaque is detected as before. Format detection reads the probe in the encoding a byte order mark names, as the reader does, and takes any number of empty sections before the first point row within its 64 KiB, the reader's count spelling (such as `+1`) and LF, CRLF or CR line ends; the first point row decides, and the rows after it are left to the reader, as are, for `.pts`, a first point row too long for the probe and a tail after empty sections. A `.pts` file of counts alone opens; a column of zeros in another file is not taken for PTS.
- Read delimited text whose comment line has more than 64 words instead of failing with an index error, reject a `TextColumns` layout that reads a column past the 64th (ignored columns, and an alpha without colour, past it still read as before), and read a first line whose `TextColumns` X, Y and Z fields are numbers as data even when its ignored fields hold column names, unless it names x, y and z anywhere and is not a whole point of the layout (another width, or a field the points are read from that is not a number), which keeps it a heading; that first line is split before trimming, as point lines are, so an empty first field stays a field. Headings are chosen as before. `XyzDocument.Open` reads such a file. A comment longer than 64 fields that names x, y and z anywhere is a heading too wide to read and is refused with `NotSupportedException` rather than read with a guessed layout; under `TextColumns` such a heading is skipped. Format detection is unchanged: it reads a comment line of up to 4,096 bytes in full (a longer line makes it give up) and, when the comment names x, y and z, takes it as the heading and checks the first row against its width, so `PclFile.Open` may not recognise an `.xyz` whose first comment is longer than 4,096 bytes; open such a file with `XyzDocument.Open`.
- Apply local glTF point-node quaternion rotations in scale, rotation, translation order, including accumulated tile placements; zero-length quaternions are rejected instead of being ignored.
- Reject LAZ files whose chunk table disagrees with the LAS header, does not cover the compressed point data, or assigns zero points to a chunk containing a seed. A layered chunk's stored count must also match the table; reading the last point of a pointwise chunk checks its arithmetic termination. Valid empty files and trailing empty chunks remain supported.
- Transform GLB and PNTS normals with the inverse-transpose linear placement, retaining perpendicularity under nonuniform scale, shear and reflection. Singular or numerically singular placements leave the normal unknown.
- Restore the coordinate origins of Potree 1.4+ child nodes.
- Preserve the declared coordinate system from Potree 1.x and 2.x manifests in metadata and JSON output.

### Added

- `PclLazExporter` and the CLI format `laz` (or an output ending in `.laz`) write LASzip compressed LAS with an encoder of PclIO's own, no LASzip needed (#49). The records are those of `PclLasExporter` with the same `PclLasOptions`: LAS 1.2 point format 2 with the pointwise chunked compressor (POINT10 and RGB12 items), LAS 1.4 point formats 6 to 8 with the layered chunked compressor (Point14, RGB14 and RGBNIR14, version 3), in chunks of 50,000 points. `--las14` writes format 7 as for LAS. The output stream does not need to be seekable; then the chunk table offset is stored at the end of the file, as LASzip does for streams.
- Read supported Brotli-compressed point nodes in Potree 2.x datasets.
- `pclio points --sample <n>` prints a uniform random sample of up to 1,000,000 points, repeatable with `--seed`.

### Changed

- Keep the true lowest return index in structured E57 grids, including indices above 254, and omit per-cell intensity arrays and return-index rank arrays when the source has no such field or its return index is constant; variable return-index ranks take a byte per cell, with larger ranks stored sparsely, and are released once the grid is built.
- Reuse the E57 point packet buffer across a scan, retaining page checksums and packet-length validation without per-packet arrays.
- Reduce point-read allocations for ASCII and binary PCD without changing the declared channel values or ASCII descriptor validation.
- Reduce allocations when reading PLY vertices and projecting FARO FLS points.
- Skip unrelated Potree 2.x raw and Brotli hierarchy nodes during supported integer-coordinate bounds reads.
- Skip unrelated EPT binary and Zstandard tiles during supported integer-coordinate bounds reads.
- Format ASCII PLY vertices in a reusable buffer without per-point strings. Output bytes are unchanged.
- Reuse a bounded row buffer for PTS and XYZ export with standard text writers, avoiding per-point strings while preserving output bytes and custom writer behavior.
- LAS 1.4 export writes the source WKT coordinate system as an OGC WKT record with the WKT global encoding bit
  and fails when no usable WKT is available.
- LAS 1.4 export translates legacy Model Key-Point and Overlap classes to the Key-Point and Overlap flags.
- Format ASCII PCD points in a reusable row buffer, preserving the selected precision and output bytes.

## [0.1.4] - 2026-12-19

### Added

- Add opt-in packed RGBA to PCD export (`--pcd-rgba`); the default packed RGB output is unchanged.

- Preserve signed integer PTS intensity on export and in `points --format pts` with `--pts-signed-intensity`; default scaling is unchanged.
- Export unstructured Cartesian E57 scans through `PclE57Exporter` and `pclio export`; retain native E57 poses,
  double-precision positions, byte RGB and optional float or scaled byte intensity.

- Read ASPRS LAS 1.5 (R00, August 2025): point formats 6 to 10 with the 393-byte header; the GPS time encoding,
  time offset and minimum and maximum GPS time of the header are reported in the metadata. The coordinate system
  is read from WKT as 1.5 requires. Point formats 0 to 5, which 1.5 no longer defines, are rejected with a clear message.
- Read the coordinate system WKT from the extended variable length records after the point data in LAS 1.4 and 1.5;
  an extended record area that does not fit the file is ignored and the points still read.
- Decode the LAZ layered chunked compressor (compressor 3, item version 3) for point formats 6 to 10, with its
  colour, near infrared, wave packet and extra byte layers, and accept LAZ files with LAS 1.4 and 1.5 headers.
  Read fixed and adaptive chunks, including tables that end with an empty chunk. Item version 4 is unsupported.
- Read the LAZ coordinate system in LAS 1.5 from WKT stored in either a VLR or an EVLR.
- Read E57 row, column and return indices and point time stamps through `E57Scan.ReadRecords`, and read a structured
  E57 scan as a grid of depth, intensity and colour through `E57Scan.ReadGrid`, with optional decimation. Cells
  without a point stay empty.
- Read E57 index bounds, colour limits, acquisition start and end and the file creation time. `E57DateTime` converts
  E57 GPS time to UTC with the leap seconds since 1980.
- List E57 images through `E57Document.Images`: pinhole, spherical, cylindrical and visual reference
  representations with their parameters and field of view, the camera pose, the linked scan, sensor details and
  acquisition time. `ReadImage` and `ReadImageMask` return the JPEG or PNG bytes and the PNG mask.

### Changed

- E57 Integer and ScaledInteger fields are decoded as the bit-pack codec stores them: the distance from the field
  minimum in just enough bits for the range, continuing across packets. Files with 19, 21 or 24-bit coordinates,
  or with a minimum other than zero, used to give wrong positions; one and two-bit validity flags used to be ignored.
- COPC point formats 6 to 8 return every point of each octree node instead of the first point only, and EPT LASzip
  tiles of point formats 6 to 10 are decoded.

### Fixed

- Read Potree 2.x uncompressed points by hierarchy node and report unsupported point encodings instead of treating compressed bytes as raw coordinates.

- Preserve alpha from packed PCD rgba fields and read binary packed colours without floating-point conversion.

- Binary EPT tiles are read in bounded record batches, so a small point limit no longer loads an entire tile into memory.

- LAS, PLY and PCD reads with both `MaxPoints` and `SubsampleStep` return up to `MaxPoints` points, as the other
  readers do, instead of stopping after `MaxPoints` records; vertices skipped as not finite no longer use up the limit.

## [0.1.3] - 2026-11-26

### Added

- Read legacy Leica LGS octree points with source RGB and intensity.

### Changed

- Identify Leica LGS and LGSx from their container footer and report unsupported legacy point encoding explicitly.

## [0.1.2] - 2026-11-26

### Added

- Read checksum-verified E57 image blobs and scanner-aligned FARO RGB panoramas.
- Expose retained source point attributes and decoder concurrency through scene adapter options.

### Changed

- Leica LGSX version 22 decodes differential Morton positions, native RGB and intensity, retaining duplicate returns.
- FARO FLS distance mode 26 decodes both range-grid halves with optional Morton RGB and intensity.
- ReCap version 3.2 decodes stored point records with RGB, intensity and normals. ReCap project scans report their referenced scan's channels.

## [0.1.1] - 2026-11-25

### Added

- `PclIO.Scene` scene adapter: `PclSceneReader.Read` turns a point cloud file or an opened `PclDocument` into an IOScene `SceneDocument` in metres — one model, one element per scan with the engine's scan id as `SourceId`, non-indexed `Points` geometry with normals when every point of a scan has one, and the scan properties as text. `PclSceneOptions` sets the model key, a total point cap (default 1,000,000, the IOScene contract holds small clouds), a subsampling step and a metres-per-unit factor; `PclSceneResult` reports the scene, the counts and diagnostics for what was left out (per-point colour, intensity and classification are not part of IOScene 0.1.0). The engine stays a leaf: only the adapter references IOScene (`[0.1.0, 0.2.0-0.0)`), and it pins the engine exactly because both ship on one tag.
- Command line: `pclio export <input> <output> --format scene` (also inferred from the extension `.scene.json`) writes the IOScene scene JSON, prints the conversion diagnostics on standard error, keeps at most 1,000,000 points unless `--limit` is given and rejects `--no-transform`.
- Read packed CC BIN point normals in file versions 41, 42 and 50.
- CC BIN (`*.bin`, `CCB2`) reader supporting single and multi-cloud entity datasets with 32-bit floating point Cartesian XYZ coordinates, global shift and scale vectors, 8-bit RGB colour arrays, 4x4 coordinate transform matrices, and scalar fields (including intensity). Added `CcBinDocument`, `CcBinScan`, and `PclFileKind.CcBin`.
- Leica PTG (`*.ptg`) gridded point cloud reader supporting binary scan files with `PTG\0` signature, magic number `0x928FA3C7`, a binary TLV metadata header (`%%version`, `%%cols`, `%%rows`, `%%properties`, `%%transform` and name records), a uint64 column offset array, and column validity bitmasks (most significant bit first) with single or double precision Cartesian XYZ coordinates, intensity and RGB colour. The scanner pose matrix is transposed from the PTG row-vector convention on load. Top-level ASCII index files (`.ptg`) referencing binary scan files are aggregated into multi-scan documents. Added `PtgDocument`, `PtgScan`, and `PclFileKind.LeicaPtg`.
- Entwine Point Tile (EPT) reader supporting dataset manifests (`ept.json`), octree hierarchy traversal (`ept-hierarchy/`) with sub-hierarchy page resolution and cycle detection, and point data tile streaming (`ept-data/`) across `"laszip"`, `"binary"`, and `"zstandard"` compression formats. Added `EptDocument`, `EptScan`, `EptKey`, `EptNode`, and `EptDimension`, with spatial bounding box queries (`FindNodes`, `ReadPoints`) and schema-driven dimension extraction.

### Changed

- Leica containers that assign their points to their setups now open as one scan per setup, with the id and the name of the
  setup. A container that does not assign its points to its setups still opens as one scan, with a warning.
- The pose and the bounds of a Leica setup are read from the record of the setup and applied to its points, unless
  `ApplyTransform` is false. A record that does not hold usable values is left unread, and the setup keeps an unknown pose.
- The point count of a Leica scan is taken from the container when it states one, so that reading it does not decode the
  point data. Only a container without that number still needs the decoding.
- The Leica reader counts the data it cannot use (the points that are dropped as padding, the compressed streams that are
  skipped and the point data that ends at an unknown block) and reports it in the warnings of the document. The new
  `PclReadOptions.Strict` makes such a read fail with `InvalidDataException` instead.
- The point count of a FARO scan is now the number of valid returns, which is what a full read returns. The size of the
  scan grid is available as `FaroScan.GridSize`.
- The layout of the samples of a FARO scan folder is derived from the size of its data stream and the size of the grid, and
  the scale of the intensity from the values that are stored. The warning about an assumed layout is only made when the
  sizes do not fit.
- The node layout of a ReCap scan is described in one place per container version. A file of a version without a described
  layout is rejected with a message that names the version and the described ones.
- A ReCap node payload whose byte count is not a whole multiple of a known point record stride (as in BLK360 exports,
  container 3.2, whose records are variable-length) is rejected with a message that names the container version instead of
  being decoded with a guessed stride.
- The channels of a ReCap scan follow from the file: the size of the payload of the nodes tells whether the points hold a
  colour, an intensity and a normal. `HasColors`, `HasIntensities` and `HasNormals` are no longer constants.
- The transform of a ReCap project scan node is applied to its points unless `ApplyTransform` is false; when the manifest
  states no transform, the transform of the scan file is used.
- The per-point flags (`FilterBits`) of the PinPoint sectioned layout are read and validated. The new
  `PclReadOptions.ExcludeFilteredPoints` excludes the points with a non-zero flag; by default every stored point is returned.
- The normals (`Normals`) of the PinPoint sectioned layout are read when the file holds them, and `HasNormals` reports
  what the file contains.
- The PinPoint coordinate plausibility rule is now `PclReadOptions.MaxCoordinateMagnitude` (default 5000, null for no
  limit); non-finite coordinates are still never returned. A full read reports how many points it dropped in the warnings
  of the document, and fails instead with `PclReadOptions.Strict`.
- The point count of a PinPoint location of a manifest with a data object list is taken from the data file the object
  refers to, as for manifests with a scan position list. Locations that share one file each report its full count.
- The Snappy decoder now keeps a window of up to 8 MiB per stream (the declared uncompressed length, capped), instead of
  a fixed 1 MiB, so streams with copies further back decode within bounded memory.
- Scaled-integer Cartesian coordinates of E57 scans are decoded (raw value times scale plus offset, with the binary width
  from the range of the field).
- Spherical coordinates of E57 scans are converted to Cartesian points as the standard defines; scaled integers work for
  the spherical components too.
- Points that the E57 validity flags mark as invalid are skipped, and flagged colour or intensity channels are left empty.
  Colour with a wider Integer range from zero (16 or 32 bits) and intensity as a wider Integer, a Float or a scaled
  integer are decoded; other shapes stay unread.
- The E57 reader decodes plain bit-packing only and names any other codec of the scan in the rejection message. The point
  prototype limit is the packet header bound of 65535 fields.
- The Zstandard decoder is faster on Huffman-heavy data: the four Huffman streams of a block now decode interleaved
  instead of one after another, so independent bit readers overlap in the processor; the per-symbol mask is hoisted out
  of the bit reader loop. No unsafe code, no weakened checks; the benchmark in `ZstdBenchmarkTests` shows the speed
  next to the reference decoder (about 1.7 times slower on the benchmark payload, down from about 2).
- The EdgeWise cluster position scale is now `PclReadOptions.EdgeWiseCoordinateScale`, so the caller states it; the
  default keeps the long-standing assumption (32768 units = 0.128 m).
- The LAS exporter writes 1.4 with point formats 6 to 8 (`PclLasOptions` selects version, format, scale and offset);
  1.2 with point format 2 stays the default and is byte-identical to before. A projected `EPSG:NNNN` coordinate system
  of the source is written as a GeoTIFF record for LAS 1.2 when asked; LAS 1.4 point formats 6 and above require WKT,
  which the exporter does not produce, so a 1.4 file carries no coordinate system record.
- LAS files are read (`PclFileKind.Las`): versions 1.0 to 1.4 with point formats 0 to 10, the legacy and the extended
  1.4 point counts, scale and offset, and the coordinate system records when present. GPS time, return numbers, scan
  angles, point source ids, near infrared and waveform packet descriptors are not interpreted.
- PCD files are read (`PclFileKind.Pcd`): ASCII, binary and binary compressed (LZF, decoded by a decoder of its own)
  point data with the declared fields, organised and unorganised clouds, and the viewpoint as metadata. Points with
  non-finite coordinates are not returned.
- PLY files are read (`PclFileKind.Ply`): ASCII and binary little and big endian vertices with positions, 8-bit
  colour, intensity and normals by conventional names; faces and other elements are ignored. Vertices with
  non-finite coordinates are not returned.
- PTS files are read (`PclFileKind.Pts`): Leica Cyclone ASCII exchange point clouds with or without an initial
  point count line; positions, intensity, 8-bit colour and normals across 3, 4, 6, 7, 8, 9 and 10 column layouts.
  Points with non-finite coordinates are not returned.
- PTX files are read (`PclFileKind.Ptx`): Leica Cyclone gridded ASCII exchange point clouds containing one or
  more scans per file. Reads 10-line headers (columns, rows, scanner position, scanner orientation axes, 4x4
  transformation matrix) and points across 3, 4, 6 and 7 column layouts (with intensity and 8-bit RGB colour).
  Empty grid cells (coordinates 0, 0, 0) and non-finite coordinates are skipped. Scans apply their 4x4 transformation
  matrices unless `ApplyTransform` is false.
- Delimited text point clouds are read (`PclFileKind.Xyz`): `.xyz`, `.asc`, `.txt` and `.csv` files using comma,
  semicolon, tab or whitespace delimiters. Reads column layouts from a header line (e.g. `x,y,z,nx,ny,nz`), explicit
  `PclReadOptions.TextColumns`, or column count heuristics across 3, 4, 6, 7, 8, 9 and 10 column layouts (with intensity,
  8-bit RGB colour or unit normals, and alpha). Options for `TextColumns`, `TextDelimiter`, `TextCommentPrefix` and
  `TextCoordinateScale`. Comment lines (`#`, `//` or `TextCommentPrefix`) and points with non-finite coordinates are skipped.
- Simple Binary Format point clouds are read (`PclFileKind.Sbf`): binary files (`.sbf.data`, `.data`) and companion
  INI-style header text files (`.sbf`). Reads 32-bit floating point XYZ coordinates and optional 32-bit scalar fields
  mapped to intensity, 8-bit RGB colour or unit normals. Big-endian and little-endian byte orders supported. Applies
  global shift and scale transformations when `ApplyTransform` is true. Points with non-finite coordinates are skipped.
- OGC 3D Tiles point clouds and tilesets are read (`PclFileKind.Tiles3d`):
  `.pnts` tile files (version 1) with float32 or 16-bit quantised positions (`POSITION_QUANTIZED`), RGB, RGBA,
  RGB565 or constant RGBA colour, float32 or octahedral oct16p normals (`NORMAL_OCT16P`), relative-to-center
  offsets (`RTC_CENTER`), and batch table scalar properties (`Intensity`, `Classification`);
  glTF 2.0 binary point clouds (`.glb`) with mesh primitive mode 0 (POINTS), reading `POSITION`, `COLOR_0`,
  `NORMAL`, and `INTENSITY` accessors with standard component types and node transforms;
  3D Tiles tilesets (`tileset.json`) or directories containing them, traversing hierarchical tile trees
  and composing 4x4 transformation matrices for referenced point cloud tiles.
- Potree octree point cloud datasets are read (`PclFileKind.Potree`):
  Potree 1.x datasets with `cloud.js` manifest, reading bounding boxes, coordinate scale/offset, point attributes (`POSITION_CARTESIAN`, `COLOR_PACKED`, `RGB`, `INTENSITY`, `CLASSIFICATION`, `NORMAL_SPHEREMAPPED`, `NORMAL_OCT16`, `NORMAL_FLOATS`), node binary files (`.bin`), and hierarchy files (`.hrc`);
  Potree 2.x datasets with `metadata.json` manifest and `octree.bin` binary point streams with custom attribute schemas;
  Opening supported from manifest files (`cloud.js`, `metadata.json`), hierarchy files (`.hrc`), node binary files (`.bin` with companion manifest in parent directories), or dataset directories.
- LASzip compressed ASPRS LAS point clouds are read (`*.laz`, `PclFileKind.Laz`):
  Point formats 0 to 3 decoded via clean-room arithmetic decoder and integer decompressor, supporting pointwise chunked compression (compressor 2) and pointwise uncompressed records (compressor 1);
  Spatial coordinates, intensity, classification, and 8-bit RGB colour; coordinate scale and offset applied;
  CRS read from GeoTIFF key directory or OGC WKT VLRs;
  Chunk table offsets and per-chunk point counts validated against file boundaries.
- Cloud Optimized Point Clouds are read (`*.copc.laz`, `PclFileKind.Copc`):
  Reads octree hierarchy pages (root and child pages) with cycle detection and boundary checks;
  Octree voxel bounding boxes calculated from center and halfsize metadata;
  Spatial querying by bounding box (`FindNodes`, `ReadPoints(bounds)`) and by specific node (`ReadPoints(node)`);
  LAS point formats 0 to 3 decompressed via LASzip arithmetic decoding;
  LAS 1.4 point formats 6 to 8 read anchor points with coordinates, intensity, classification, and 8-bit RGB colour.
- Leica scans read a block range with opt-in parallel decoding: the new `PclReadOptions.Blocks` selects the blocks of the
  scan in file order (per scan) and the new `PclReadOptions.MaxDegreeOfParallelism` (default 1, sequential streaming)
  decodes the selected blocks in parallel, keeping file order, consecutive `Index` values and `MaxPoints`/`SubsampleStep`
  semantics. Other readers ignore both options. A damaged block fails the read in both paths (the parallel failure is
  unwrapped, not an `AggregateException`); a truncated read reports no incomplete-data warning.

## [0.1.0] - 2026-11-15

First release.

### Added

- Core types `PclDocument`, `PclScan`, `PclPoint`, `PclVector3`, `PclBounds`, `PclColor`, `PclTransform` and `PclReadOptions`; `PclReadOptions.MaxPoints` and `SubsampleStep` are validated, and `MaxPoints` of 0 yields no points.
- Automatic format detection in `PclFile.DetectKind` and `PclFile.Open`, from the signature, the extension or the folder layout. A file with a recognised extension and the wrong content is `PclFileKind.Unknown`, except `.c3db` and `.c3ptx`, which are detected by extension alone and fail when opened.
- Readers for ASTM E57 (a defined subset, with page checksum verification and pose rotation), ReCap scans (`.rcs`) and projects (`.rcp`), Leica containers (`.lgsx`, `.lgs`, with Zstandard decompression of point blocks by a decoder of its own; all points of a container form one scan), FARO scans (`.fls` and scan folders), PinPoint projects (`.srf`, `.smf`, with point data files that store named channels or Snappy-compressed channels in numbered sections) and EdgeWise databases and clusters (`.c3db`, `.c3ptx`).
- Channel availability (`HasColors`, `HasIntensities`, `HasNormals`) follows what the file contains, except for ReCap scans, where it is fixed by the supported layout, and for the scans of a ReCap project, where it depends only on whether the `.rcs` file was found. Colour and intensity that a file does not store are null, and a project manifest that states no point count reports 0, instead of invented values.
- Reading of untrusted files: declared sizes and counts are checked against the file and against fixed limits, XML is read without DTDs, decompressed sizes are capped before allocation, FARO planes are inflated in chunks, and malformed or truncated input fails with `InvalidDataException` and unsupported layouts with `NotSupportedException`. The limits are listed in the README.
- `SafePath`, which resolves file names stored inside ReCap, PinPoint and EdgeWise project files only inside the project folder. The check is lexical; symbolic links are not resolved.
- Exporters for ASPRS LAS 1.2 point format 2, ASCII XYZ, PTS and JSON, with overloads that report points skipped because a coordinate was NaN or infinite. LAS and PTS read the source twice instead of buffering the points. XYZ and PTS output is culture independent and ends lines with `\n`. JSON writes the file name, not its path.
- The command line tool `pclio` with `info`, `scans`, `points` and `export`. Exit codes are 0 success, 1 command line, 2 input unreadable, 3 corrupt or unsupported, 4 unexpected, with one `error:` line on standard error. Options are parsed strictly. `export` refuses to overwrite an existing file without `--force`, refuses to write to the input or into an input folder (compared after following links and junctions), and writes through a temporary file. `points --format xyz|pts` prints the same lines as the exporters. Files written by `export` are UTF-8 without a BOM.
- A test suite with synthetic fixtures; tests that need private scan files are skipped when the files are not available.
- Documentation in `docs/` (getting started, public API, dependencies, private test fixtures), `CONTRIBUTING.md`, `CODE_OF_CONDUCT.md`, a security policy with private vulnerability reporting, issue and pull request templates, CI, documentation and release workflows, `docfx.json` and `tools/pack-release.ps1`.
- XML documentation on every public type and member.
- No runtime dependencies on other packages: the Zstandard and Snappy decoders are part of the library. `Microsoft.SourceLink.GitHub` is a build-time package only.
