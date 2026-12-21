![PlaIO](https://raw.githubusercontent.com/IOExtend/PlaIO/main/docs/images/plaio-banner.png)

[![NuGet downloads for all PlaIO packages](https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fraw.githubusercontent.com%2FIOExtend%2F.github%2Fnuget-stats%2Fdownloads.json&query=%24.totals.PlaIO&label=NuGet%20downloads&style=flat-square&color=EC4899&logo=nuget)](https://github.com/IOExtend/.github/blob/nuget-stats/README.md#plaio)

PlaIO is a pure managed .NET library and command line tool that reads the container of Archicad project files (`.pla`,
`.pln`) and the cover image of BIMx files (`.bimx`) directly from disk, without Archicad and without native dependencies.

In the [IOExtend](https://github.com/IOExtend) ecosystem PlaIO is a leaf engine with no dependency on scene types.
The `PlaIO.Scene` adapter maps decoded elements, storeys, grids, properties and supported slab meshes into an `IOScene`
document for [IOViewer](https://github.com/IOExtend/IOViewer) and coordination tools. See [the scene adapter](https://github.com/IOExtend/PlaIO/blob/main/docs/scene.md).

## What it does

- Detects the file kind from the first bytes: the container shared by `.pla` and `.pln`, or `.bimx`.
- Reads the container header and exposes its fields as raw values where their meaning is not documented.
- Indexes the `BL` and `DY` blocks of the container by walking its 16-byte allocation units, without loading the whole
  file; where the bytes do not follow that layout, a byte scan indexes the rest.
- Decodes block payloads stored raw (mode 0), with zero masks (mode 1), or with LZ compression (mode 2).
  An entry that does not decode to its declared size makes `ReadPayload` throw `InvalidDataException` (see
  [Limitations](#limitations)).
- Searches raw blocks for object directories (30-byte records of class number, position, count and object GUID).
- Reads the object class GUID table and lists recognized model elements with their GUIDs, type and basic parameters
  where available. See [element coverage](https://github.com/IOExtend/PlaIO/blob/main/docs/public-api.md#model-elements).
- Lists project stories with their signed indices, saved names and elevations in metres.
- Lists supported straight and circular grid axes with their saved labels and geometry in project coordinates.
- Lists layer attributes with their GUIDs, project-local indices, saved names and intersection groups.
- Lists complex profile definitions with their GUIDs, indices, names, enabled element types and saved sections.
- Reads the PNG cover image at the start of a `.bimx` file and reports where the rest of the content begins.

## Install

The packages are published on nuget.org, not on GitHub Packages, so the Packages box of this repository stays empty.

[![PlaIO on NuGet](https://img.shields.io/nuget/v/PlaIO?label=PlaIO)](https://www.nuget.org/packages/PlaIO) [![PlaIO.Cli on NuGet](https://img.shields.io/nuget/v/PlaIO.Cli?label=PlaIO.Cli)](https://www.nuget.org/packages/PlaIO.Cli)

Install the command line tool:

```sh
dotnet tool install --global PlaIO.Cli
```

Add the library to a .NET project:

```sh
dotnet add package PlaIO
```

The library targets .NET 8 and .NET 10. It uses managed code without native dependencies, package dependencies or
Windows-only APIs and supports Windows, Linux and macOS. CI builds and runs the test suite on all three systems.

## Command line

```sh
plaio info <file>                            # kind, length, header fields, block counts (or the .bimx cover bounds)
plaio blocks <file>                          # one tab-separated line per indexed block (.pla, .pln)
plaio directory <file> [--out <file.json>]   # object directories found in raw blocks (.pla, .pln)
plaio cover <file.bimx> <output.png>          # save embedded PNG to a new file (no overwrite)
plaio elements <file>                        # recognized elements as JSON (.pla, .pln)
plaio stories <file>                         # saved project stories as JSON (.pla, .pln)
plaio grids <file>                           # supported grid axes as JSON (.pla, .pln)
plaio layers <file>                          # saved project layers as JSON (.pla, .pln)
plaio profiles <file>                        # complex profile definitions as JSON (.pla, .pln)
plaio classifications <file>                 # classification systems and items as JSON (.pla, .pln)
plaio properties <file>                      # user-defined property catalog as JSON (.pla, .pln)
plaio layouts <file>                         # layout book and drawing entries as JSON (.pla, .pln)
plaio --help
plaio --version
```

`info` prints `key: value` lines. For a `.pla` or `.pln` file these are the kind, the length, the header fields
`layoutVersion`, `formatVersion` and `field12` in hex, the raw header bytes 32 to 63 in hex, the number of blocks, the
number of blocks per mode and per tag, and the number of blocks with flag `0x10`. For a `.bimx` file they are the kind,
the length, the cover offset, the cover length and the content offset.

`blocks` prints a tab-separated header line and one line per block with the columns `offset tag id kind ver flags class
mode packed unpacked extra payloadOffset guid`. Offsets, ids, kinds and flags are hex; `extra` and `guid` are `-` when the
block has none.

`directory` prints a tab-separated header line and one line per directory with the columns `blockOffset recordOffset
phase records abutting overlapping duplicates`. With `--out` it also writes every record as JSON. The JSON file is first
written under a temporary name next to the target and then moved over it, so a failed write leaves no truncated file. The
input file name is not written into the JSON.

`blocks`, `directory`, `elements`, `stories`, `grids`, `layers`, `materials`, `profiles`, `classifications`, `properties` and `layouts` work on `.pla`
and `.pln` files. Messages go to standard error, prefixed with `plaio: `.

### Exit codes

| Code | Meaning |
| --- | --- |
| 0 | Done. |
| 1 | The command line is wrong: no command, an unknown command or option, a missing, empty or extra argument, or `--out` given twice or without a value. |
| 2 | The input or output file cannot be used: it is missing, unreadable, not a recognised `.pla`, `.pln` or `.bimx` file, malformed, of the wrong kind for the command, or the output cannot be written. One line on standard error, no stack trace. |

The commands, the JSON shape and a scripting example are described in [the command line page](https://github.com/IOExtend/PlaIO/blob/main/docs/cli.md).

## Library

Open a project file, list its blocks, read the payloads that can be decoded, find object directories, and save the cover
of a `.bimx` file:

```csharp
using System;
using System.IO;
using PlaIO;

using (var document = PlaDocument.Open("project.pln"))
{
    Console.WriteLine($"{document.Length} bytes, {document.Blocks.Count} blocks");

    foreach (var block in document.Blocks)
    {
        try
        {
            byte[] payload = document.ReadPayload(block);
            Console.WriteLine($"{block.Tag} at 0x{block.Offset:x}: {payload.Length} bytes");
        }
        catch (InvalidDataException)
        {
            Console.WriteLine($"{block.Tag} at 0x{block.Offset:x}: does not decode to its declared size");
        }
    }

    foreach (var directory in document.FindDirectories())
        Console.WriteLine($"directory in block 0x{directory.Block.Offset:x}: {directory.Records.Count} records");
}

using (var bimx = BimxDocument.Open("model.bimx"))
    File.WriteAllBytes("cover.png", bimx.ReadCover());
```

`PlaFile.DetectKind` tells the kinds apart before a file is opened. `ReadPayload` throws `InvalidDataException` for a
payload that does not decode. Each mode 2 read rebuilds the decoded history of preceding blocks. The library reports
errors through exceptions.

See the [public API](https://github.com/IOExtend/PlaIO/blob/main/docs/public-api.md) for the supported surface and [dependencies](https://github.com/IOExtend/PlaIO/blob/main/docs/dependencies.md) for package
details.

## Documentation

The documentation site with the API reference is at <https://ioextend.github.io/PlaIO/>. [![Ask DeepWiki](https://deepwiki.com/badge.svg)](https://deepwiki.com/IOExtend/PlaIO) offers an automatically generated overview of the repository.

## Examples

The output below comes from a small synthetic container built for this example, not from an Archicad project.

```text
$ plaio info synthetic.pla
kind: FDB
length: 2550
layoutVersion: 0x0010
formatVersion: 0x0002
field12: 0x01010000
headerBytes32to63: 424C04030201EAFD008180140000000000000000000000000000000000000000
blocks: 4
mode Raw: 2
mode ZeroMask: 1
mode Lz: 1
tag BL: 3
tag DY: 1
flag 0x10: 1
```

```text
$ plaio blocks synthetic.pla
offset  tag  id          kind    ver  flags   class  mode      packed  unpacked  extra       payloadOffset  guid
0x20    BL   0x01020304  0xfdea  0    0x8081  1      Raw       20      20        -           0x2d           -
0x41    BL   0x01020304  0xfdea  0    0x85a0  0      ZeroMask  6       16        0x00000002  0x66           ec6aea00-1f59-5596-4c55-4c3524620902
0x6c    DY   0x01020304  0xfdea  0    0x8290  0      Lz        10      30        -           0x7d           -
0x87    BL   0x01020304  0xfdea  0    0x8084  4      Raw       2402    2402      -           0x94           -
```

The real output separates the columns with tabs; they are aligned here for reading.

```text
$ plaio directory synthetic.pla --out directories.json
blockOffset  recordOffset  phase  records  abutting  overlapping  duplicates
0x87         2             2      80       79        0            0
```

```json
{
  "length": 2550,
  "directories": [
    {
      "blockOffset": 135,
      "payloadOffset": 148,
      "recordOffset": 2,
      "phase": 2,
      "recordCount": 80,
      "abuttingPairs": 79,
      "overlappingPairs": 0,
      "duplicatePositions": 0,
      "records": [
        { "class": 152, "pos": 5043, "count": 168, "guid": "d0d18fb0-81da-fbbb-2bd4-afc18e1e5540" }
      ]
    }
  ]
}
```

The JSON is shortened to one record and written on fewer lines than the tool writes it.

```text
$ plaio info synthetic.bimx
kind: BIMx
length: 69
coverOffset: 0x4
coverLength: 62
contentOffset: 0x42
```

## Supported files

- `.pla` and `.pln` files. Both use the same container, which starts with `ROF FDB `; PlaIO does not tell them apart and
  reports both as `FDB`.
- `.bimx` files, which start with `BIMx` followed by a PNG cover image. Only the cover is read; the content after it is
  not interpreted.

The reader was developed against files saved by Archicad 27, 29 and 30 and against `.bimx` files. No Archicad files are
included in the repository. Files from other versions are not tested.

## Limitations

- Version 0.1.0 is a preview. The API can change before 1.0.
- `PlaDocument.OpenStream().ReadExtent(record)` reads object bytes for directory records that address the reliable range
  of the decoded stream. Class names and the contents of objects (elements, parameters, geometry) are not interpreted.
- Several header and block fields are exposed as raw values because their meaning is not documented.
- The block index is built by walking the 16-byte allocation units from offset 32. No block map stored in the file is
  known, so completeness is not claimed. Blocks inside compressed sections are not listed, and allocations whose header
  the reader does not parse are stepped over. Where the walk stops early (`PlaDocument.BlockIndex`), the rest of the
  index comes from a byte scan, which skips compressed sections, steps over free allocations (kind 0xFFDC) whose end is
  confirmed, and rejects a header whose payload would swallow a confirmed block that starts inside it (see
  [Block index](https://github.com/IOExtend/PlaIO/blob/main/docs/public-api.md#block-index)). It cannot tell a
  header-like byte run from a real block when none of these applies, for example in the padding after a block's payload
  or in junk, so that part may still contain false entries.
- A false entry of the byte scan that looks like a mode 1 block may not decode to its declared size, and `ReadPayload`
  throws `InvalidDataException` for it. Earlier versions took header-like bytes inside compressed sections for blocks;
  these were the mode 1 entries that did not decode on real files, and the byte scan no longer takes them. On the files
  checked every indexed mode 1 block decodes, through the allocation walk and through the byte scan alone, but that is
  not verified for all files.
- Object directories are searched in raw (mode 0) blocks only, at most one per block. The record run that is found is an
  estimate and can be shorter than the real directory.
- Of a `.bimx` file only the cover image is read.
- There is no support for writing or modifying Archicad or BIMx files.

## Build from source and tests

Use the .NET SDK selected by `global.json`, which specifies 10.0.100 with `latestFeature` roll-forward.

From the repository root:

```sh
dotnet build PlaIO.slnx -c Release
dotnet test PlaIO.slnx -c Release
```

The tests build their inputs synthetically. Tests that need private inputs are reported as skipped, with the reason,
when the inputs are not available:

- `PLAIO_TEST_FILES` names a folder of `.pla`, `.pln` and `.bimx` files, directly in it or one subfolder down. After it,
  every `test_files` folder in an ancestor folder of the test binary is searched, the nearest first; `test_files` is
  ignored by git.
- `PLAIO_TEST_VECTORS` names a folder of test vectors: a `manifest.json` with inputs and expected outputs.

The repository includes no Archicad files. See [private test fixtures](https://github.com/IOExtend/PlaIO/blob/main/docs/test-fixtures.md) for details.

## Contributing

See [CONTRIBUTING.md](https://github.com/IOExtend/PlaIO/blob/main/CONTRIBUTING.md) and the [Code of Conduct](https://github.com/IOExtend/PlaIO/blob/main/CODE_OF_CONDUCT.md). Release changes are recorded in
[CHANGELOG.md](https://github.com/IOExtend/PlaIO/blob/main/CHANGELOG.md).

## Security

Report vulnerabilities through GitHub private vulnerability reporting in the repository's Security tab. Do not open
public issues for security vulnerabilities. See [SECURITY.md](https://github.com/IOExtend/PlaIO/blob/main/SECURITY.md).

## License and trademarks

PlaIO is licensed under the [MIT License](https://github.com/IOExtend/PlaIO/blob/main/LICENSE). Copyright holder: mahach666.

Graphisoft, Archicad and BIMx are trademarks of Graphisoft SE. PlaIO is not affiliated with, endorsed by or sponsored
by Graphisoft.

The file format is read by analysing files for interoperability. No Graphisoft code or binaries are included.
