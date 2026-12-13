---
title: Getting started
---

# Getting started

## Command line tool

```sh
dotnet tool install --global PlaIO.Cli
plaio info project.pln
```

`info` prints the kind and length of the file. For a `.pla` or `.pln` file it also prints the header fields and the block counts per mode and per tag; for a `.bimx` file it prints where the cover image lies.

```sh
plaio blocks project.pln
plaio directory project.pln --out directories.json
plaio stories project.pln
plaio layers project.pln
plaio profiles project.pln
```

`blocks` lists indexed blocks as tab-separated lines. `directory` prints one summary line per detected object directory, and with `--out` writes its records as JSON. `elements` writes recognized elements and available parameters as JSON. `stories`, `layers` and `profiles` write their project catalogs as JSON. These commands work on `.pla` and `.pln` files.

Run `plaio --help` for the usage. The output columns, the JSON shape and the exit codes are described in [Command line and exit codes](cli.md).

## Library

```sh
dotnet add package PlaIO
```

```csharp
using System;
using System.IO;
using PlaIO;
using PlaIO.Model;

using (var doc = PlaDocument.Open("project.pln"))
{
    Console.WriteLine($"format version 0x{doc.Header.FormatVersion:x4}, {doc.Blocks.Count} blocks");

    foreach (PlaBlock block in doc.Blocks)
    {
        try
        {
            byte[] payload = doc.ReadPayload(block);
        }
        catch (InvalidDataException)
        {
            // A mode 1 block that does not decode to its declared size.
        }
    }

    foreach (ObjectDirectory directory in doc.FindDirectories())
    {
        Console.WriteLine($"directory in the block at 0x{directory.Block.Offset:x}: {directory.Records.Count} records");
    }
}

using (var bimx = BimxDocument.Open("model.bimx"))
{
    File.WriteAllBytes("cover.png", bimx.ReadCover());
}
```

Use `PlaFile.DetectKind` to tell an FDB container (`.pla`, `.pln`) from a `.bimx` file before opening it.

The library never writes to the console and has no diagnostic writer. `PlaDocument.BlockIndex` reports how the block index was built, including where and why the allocation walk handed over to the byte scan. A file it cannot read is reported by an exception: `InvalidDataException` for data that is not the expected kind, does not decode to its declared size, or is cut short, and the usual I/O exceptions for a file that cannot be opened.

The supported surface is listed in [Public API](public-api.md); every type is in the [API reference](api/PlaIO.yml).

## Status

PlaIO 0.1.0 is a preview and the API can change before 1.0. Use `PlaDocument.OpenStream().ReadExtent(record)` to read object bytes at a directory record's position and count. The stream rejects extents beyond its reliable range. Class names and object contents are not interpreted. In real files a small share of mode 1 blocks does not decode to its declared size, and `ReadPayload` throws `InvalidDataException` for them. The block index is found by walking the container's 16-byte allocation units; where the walk stops early, `PlaDocument.BlockIndex` says from where a byte scan, which may take false entries, built the rest.
