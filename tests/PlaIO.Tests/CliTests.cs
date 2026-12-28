using System.Text.Json;
using PlaIO.CommandLine;
using PlaIO.Model;
using Xunit;

namespace PlaIO.Tests;

public sealed class CliTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "plaio-tests-" + Guid.NewGuid().ToString("N"));

    public CliTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Write(string name, byte[] content)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int code = Cli.Run(args, stdout, stderr);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static readonly ObjectDirectoryRecord[] DirectoryRecords = Synthetic.Extents(80, new Random(12));

    private static byte[] SampleFdb() => Synthetic.Fdb(
        Synthetic.Block(PlaBlockMode.Raw, new byte[20]),
        Synthetic.Block(PlaBlockMode.ZeroMask, Synthetic.ZeroMask(new byte[16]), unpacked: 16, guid: Guid.NewGuid(), extra: 2),
        Synthetic.Block(PlaBlockMode.Lz, new byte[10], tag: "DY", unpacked: 30, flagsOverride: 0x8290),
        Synthetic.Block(PlaBlockMode.Raw, Synthetic.DirectoryPayload(2, DirectoryRecords)));

    [Fact]
    public void UsageErrorsExitWithOne()
    {
        string file = Write("a.pla", SampleFdb());
        Assert.Equal(1, Run().Code);
        Assert.Equal(1, Run("export", file).Code);
        Assert.Equal(1, Run("--frobnicate").Code);
        Assert.Equal(1, Run("info").Code);
        Assert.Equal(1, Run("info", file, "--out", "x.json").Code);
        Assert.Equal(1, Run("blocks", file, "--verbose").Code);
        Assert.Equal(1, Run("info", file, file).Code);
        Assert.Equal(1, Run("directory", file, "--out").Code);
        Assert.Equal(1, Run("info", "").Code);
        Assert.Equal(1, Run("directory", file, "--out", "").Code);
        var (_, _, err) = Run("export", file);
        Assert.Contains("export", err);
    }

    [Theory]
    [InlineData("--out")]
    [InlineData("--verbose")]
    public void DirectoryRequiresAFileNameBeforeAnotherOption(string option)
    {
        // Do not touch the filesystem: invalid syntax is reported before opening the input.
        var (code, output, error) = Run("directory", Path.Combine(_folder, "missing.pla"), "--out", option);
        Assert.Equal(1, code);
        Assert.Empty(output);
        Assert.Contains("--out needs a file name.", error);
    }

    [Fact]
    public void HelpPrintsUsageAndVersionPrintsTheToolVersion()
    {
        var (code, output, _) = Run("--help");
        Assert.Equal(0, code);
        Assert.Contains("Exit codes", output);
        Assert.Contains("plaio directory <file>", output);
        (code, output, _) = Run("--version");
        Assert.Equal(0, code);
        Assert.Matches(@"^plaio \d+\.\d+\.\d+$", output.Trim());
    }

    [Fact]
    public void InputsThatCannotBeUsedExitWithTwo()
    {
        Assert.Equal(2, Run("info", Path.Combine(_folder, "missing.pla")).Code);
        var (code, _, err) = Run("info", Write("x.pla", "not a container"u8.ToArray()));
        Assert.Equal(2, code);
        Assert.Contains("not a recognized", err);
        string bimx = Write("b.bimx", Synthetic.Bimx(Synthetic.SimplePng(), [1, 2]));
        Assert.Equal(2, Run("blocks", bimx).Code);
        Assert.Equal(2, Run("directory", bimx).Code);
        Assert.Equal(2, Run("stories", bimx).Code);
        Assert.Equal(2, Run("layers", bimx).Code);
        Assert.Equal(2, Run("materials", bimx).Code);
        Assert.Equal(2, Run("profiles", bimx).Code);
        Assert.Equal(2, Run("classifications", bimx).Code);
        Assert.Equal(2, Run("properties", bimx).Code);
        Assert.Equal(2, Run("layouts", bimx).Code);
        Assert.Equal(2, Run("info", Write("cut.pla", Synthetic.Header()[..20])).Code);
        Assert.Equal(2, Run("info", Write("bad.bimx", Synthetic.Bimx([1, 2, 3], []))).Code);
        Assert.Equal(2, Run("info", "a\0b").Code);
    }

    [Fact]
    public void ProfilesWritesProjectProfileAttributes()
    {
        Guid id = Guid.NewGuid();
        var (code, output, error) = Run("profiles", Write("profiles.pln", ElementReaderTests.ProfileCatalogFile(id)));
        Assert.Equal(0, code);
        Assert.Empty(error);
        using var json = JsonDocument.Parse(output);
        var profile = Assert.Single(json.RootElement.GetProperty("profiles").EnumerateArray());
        Assert.Equal(id, profile.GetProperty("guid").GetGuid());
        Assert.Equal(3, profile.GetProperty("index").GetInt32());
        Assert.Equal("Профиль", profile.GetProperty("name").GetString());
        Assert.True(profile.GetProperty("hasCoreSkin").GetBoolean());
    }

    [Fact]
    public void ClassificationsWritesCatalogAndElementsReferenceItsItems()
    {
        var fixture = ElementReaderTests.ClassificationFixture();
        string file = Write("classifications.pln", fixture.File);
        var (code, output, error) = Run("classifications", file);
        Assert.Equal(0, code);
        Assert.Empty(error);
        using var catalog = JsonDocument.Parse(output);
        var system = catalog.RootElement.GetProperty("classificationSystems")[0];
        Assert.Equal(fixture.First, system.GetProperty("guid").GetGuid());
        Assert.Equal("2024-02-29", system.GetProperty("date").GetString());
        Assert.Equal(fixture.Branch, system.GetProperty("items")[1].GetProperty("parentGuid").GetGuid());

        (code, output, error) = Run("elements", file);
        Assert.Equal(0, code);
        Assert.Empty(error);
        using var elements = JsonDocument.Parse(output);
        var element = Assert.Single(elements.RootElement.GetProperty("elements").EnumerateArray(),
            value => value.GetProperty("guid").GetGuid() == fixture.Classified);
        var classification = element.GetProperty("classifications")[0];
        Assert.Equal(fixture.First, classification.GetProperty("systemGuid").GetGuid());
        Assert.Equal(fixture.Leaf, classification.GetProperty("itemGuid").GetGuid());
    }

    [Fact]
    public void PropertiesWritesGroupsAndTypedDefinitionValues()
    {
        var fixture = ElementReaderTests.PropertyCatalogFixture(withOverride: true);
        string file = Write("properties.pln", fixture.File);
        var (code, output, error) = Run("properties", file);
        Assert.Equal(0, code);
        Assert.Empty(error);
        using var json = JsonDocument.Parse(output);
        var group = Assert.Single(json.RootElement.GetProperty("groups").EnumerateArray());
        var definition = Assert.Single(json.RootElement.GetProperty("definitions").EnumerateArray(),
            value => value.GetProperty("guid").GetGuid() == fixture.Length);
        Assert.Equal(fixture.Group, group.GetProperty("guid").GetGuid());
        Assert.Equal(fixture.Group, definition.GetProperty("groupGuid").GetGuid());
        Assert.Equal("length", definition.GetProperty("dataType").GetString());
        Assert.Equal(0.125, definition.GetProperty("defaultValue").GetProperty("value").GetDouble());

        (code, output, error) = Run("elements", file);
        Assert.Equal(0, code);
        Assert.Empty(error);
        using var elements = JsonDocument.Parse(output);
        var element = Assert.Single(elements.RootElement.GetProperty("elements").EnumerateArray());
        var saved = Assert.Single(element.GetProperty("propertyOverrides").EnumerateArray(),
            value => value.GetProperty("definitionGuid").GetGuid() == fixture.Length);
        Assert.Equal(0.5, saved.GetProperty("value").GetProperty("value").GetDouble());
    }

    [Fact]
    public void LayoutsWritesTheBookAndPlacedEntries()
    {
        var fixture = ElementReaderTests.LayoutBookFixture();
        var (code, output, error) = Run("layouts", Write("book.pln", fixture.File));
        Assert.Equal(0, code);
        Assert.Empty(error);
        using var json = JsonDocument.Parse(output);
        var book = json.RootElement.GetProperty("layoutBook");
        Assert.Equal(fixture.Book, book.GetProperty("guid").GetGuid());
        var drawing = book.GetProperty("items")[2];
        Assert.Equal("DrawingItem", drawing.GetProperty("type").GetString());
        Assert.Equal(fixture.Items[1].Guid, drawing.GetProperty("parentGuid").GetGuid());
        Assert.Equal(fixture.Items[2].SourceGuid, drawing.GetProperty("sourceGuid").GetGuid());
        var layout = book.GetProperty("items")[1];
        Assert.Equal(fixture.Items[1].DatabaseGuid, layout.GetProperty("databaseGuid").GetGuid());
        Assert.Equal(fixture.Items[1].MasterLayoutGuid, layout.GetProperty("masterLayoutGuid").GetGuid());
        Assert.Equal(0.420, layout.GetProperty("paperSize").GetProperty("width").GetDouble());
    }

    [Fact]
    public void LayoutsWritesIssuedAndOpenRevisionData()
    {
        var fixture = ElementReaderTests.LayoutBookFixture(revisions: "mixed");
        var (code, output, error) = Run("layouts", Write("revisions.pln", fixture.File));
        Assert.Equal(0, code);
        Assert.Empty(error);
        using var json = JsonDocument.Parse(output);
        var revision = json.RootElement.GetProperty("layoutBook").GetProperty("items")[1].GetProperty("revision");
        Assert.True(revision.GetProperty("hasIssuedRevision").GetBoolean());
        Assert.True(revision.GetProperty("hasActualRevision").GetBoolean());
        Assert.Equal("A", revision.GetProperty("issuedRevisions")[1].GetProperty("id").GetString());
        Assert.Equal("Draft", revision.GetProperty("openTransmittal").GetProperty("id").GetString());
        Assert.Equal("01", revision.GetProperty("currentRevisionId").GetString());
        Assert.Equal(JsonValueKind.Null, revision.GetProperty("currentFinalRevisionId").ValueKind);
    }

    [Fact]
    public void InfoOnFdbPrintsHeaderFieldsAndBlockCounts()
    {
        var (code, output, _) = Run("info", Write("a.pla", SampleFdb()));
        Assert.Equal(0, code);
        Assert.Contains("kind: FDB", output);
        Assert.Contains("layoutVersion: 0x0010", output);
        Assert.Contains("blocks: 4", output);
        Assert.Contains("mode Raw: 2", output);
        Assert.Contains("mode ZeroMask: 1", output);
        Assert.Contains("mode Lz: 1", output);
        Assert.Contains("tag DY: 1", output);
        Assert.Contains("flag 0x10: 1", output);
        // The synthetic blocks are not laid out in allocation units, so the byte scan builds the index from offset 32.
        Assert.Contains("index: allocation walk, byte scan from 0x20", output);
        Assert.Contains("walkStop: a block header at 0x20 lies in a unit the walk would skip", output);
    }

    [Fact]
    public void InfoOnAllocatedFdbReportsTheWalk()
    {
        var data = Synthetic.Fdb(Synthetic.AllocatedBlock(PlaBlockMode.Raw, new byte[20]), Synthetic.GapUnits(2),
            Synthetic.AllocatedBlock(PlaBlockMode.Raw, new byte[40], kind: 0xFFDC, flagsOverride: 0));
        var (code, output, _) = Run("info", Write("w.pla", data));
        Assert.Equal(0, code);
        Assert.Contains("blocks: 1", output);
        Assert.Contains("index: allocation walk" + Environment.NewLine, output);
        Assert.DoesNotContain("walkStop:", output);
        Assert.Contains("compressedSections: 0", output);
        Assert.Contains("gapUnits: 2", output);
        Assert.Contains("unparsedAllocations: 1", output);
    }

    [Fact]
    public void InfoOnBimxPrintsTheCoverBounds()
    {
        var png = Synthetic.SimplePng();
        var (code, output, _) = Run("info", Write("b.bimx", Synthetic.Bimx(png, [1, 2])));
        Assert.Equal(0, code);
        Assert.Contains("kind: BIMx", output);
        Assert.Contains($"coverLength: {png.Length}", output);
        Assert.Contains("coverOffset: 0x4", output);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(236)]
    public void CoverWritesOnlyTheOriginalPng(int nameLength)
    {
        var png = Synthetic.SimplePng();
        var bytes = Synthetic.Bimx(png, [1, 2, 3]);
        string input = Write("project.bimx", bytes);
        string output = Path.Combine(_folder, new string('a', nameLength) + ".png");
        var (code, _, err) = Run("cover", input, output);
        Assert.Equal(0, code);
        Assert.Empty(err);
        Assert.Equal(png, File.ReadAllBytes(output));
        Assert.Equal(bytes, File.ReadAllBytes(input));
        Assert.Empty(Directory.EnumerateFiles(_folder, "*.tmp"));
    }

    [Fact]
    public void CoverRequiresExactlyTwoPaths()
    {
        string input = Write("project.bimx", Synthetic.Bimx(Synthetic.SimplePng(), []));
        string output = Path.Combine(_folder, "cover.png");
        Assert.Equal(1, Run("cover", input).Code);
        Assert.Equal(1, Run("cover", input, "").Code);
        Assert.Equal(1, Run("cover", input, output, "extra").Code);
        Assert.Equal(1, Run("cover", input, "--out", output).Code);
        Assert.False(File.Exists(output));
        Assert.Contains("plaio cover <file.bimx> <output.png>", Run("--help").Out);
    }

    [Fact]
    public void CoverRejectsWrongKindAndMissingInput()
    {
        string target = Path.Combine(_folder, "cover.png");
        Assert.Equal(2, Run("cover", Write("project.pln", SampleFdb()), target).Code);
        Assert.Equal(2, Run("cover", Path.Combine(_folder, "missing.bimx"), target).Code);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void CoverNeverReplacesAnExistingFile()
    {
        var bytes = Synthetic.Bimx(Synthetic.SimplePng(), []);
        string input = Write("project.bimx", bytes);
        string output = Write("cover.png", "keep"u8.ToArray());
        Assert.Equal(2, Run("cover", input, output).Code);
        Assert.Equal(2, Run("cover", input, input).Code);
        Assert.Equal("keep"u8.ToArray(), File.ReadAllBytes(output));
        Assert.Equal(bytes, File.ReadAllBytes(input));
        Assert.Empty(Directory.EnumerateFiles(_folder, "*.tmp"));
    }

    [Fact]
    public void CoverWriteFailureLeavesNoTemporaryFile()
    {
        string input = Write("project.bimx", Synthetic.Bimx(Synthetic.SimplePng(), []));
        string target = Directory.CreateDirectory(Path.Combine(_folder, "taken")).FullName;
        Assert.Equal(2, Run("cover", input, target).Code);
        Assert.Equal(2, Run("cover", input, Path.Combine(_folder, "missing", "cover.png")).Code);
        Assert.True(Directory.Exists(target));
        Assert.Empty(Directory.EnumerateFiles(_folder, "*.tmp"));
    }

    [Fact]
    public void CoverRejectsNonemptyIendWithoutWritingOutput()
    {
        var png = Synthetic.Png(("IHDR", new byte[13]), ("IDAT", [1]), ("IEND", [2, 3]));
        string input = Write("project.bimx", Synthetic.Bimx(png, [4, 5]));
        string output = Path.Combine(_folder, "cover.png");
        Assert.Equal(2, Run("info", input).Code);
        var (code, _, err) = Run("cover", input, output);
        Assert.Equal(2, code);
        Assert.Contains("IEND", err);
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.EnumerateFiles(_folder, "*.tmp"));
    }

    [Fact]
    public void CoverOverTheSizeLimitIsReportedAsAnInputError()
    {
        // A cover one byte over the 64 MiB limit; the file is extended without writing its data.
        const long dataLength = (64L << 20) - 8 - 25 - 12 - 12 + 1;
        string input = Path.Combine(_folder, "large.bimx");
        using (var file = new FileStream(input, FileMode.CreateNew, FileAccess.Write))
        {
            file.Write("BIMx"u8);
            file.Write(Synthetic.PngSignature);
            file.Write([0, 0, 0, 13, .. "IHDR"u8, .. new byte[13 + 4]]);
            var length = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(length, (uint)dataLength);
            file.Write(length);
            file.Write("IDAT"u8);
            file.Seek(dataLength + 4, SeekOrigin.Current);
            file.Write([0, 0, 0, 0, .. "IEND"u8, 0xAE, 0x42, 0x60, 0x82]);
        }
        string output = Path.Combine(_folder, "cover.png");

        var (code, _, err) = Run("cover", input, output);

        Assert.Equal(2, code);
        Assert.Contains("reads at most 67108864", err);
        Assert.DoesNotContain("cannot be written", err);
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.EnumerateFiles(_folder, "*.tmp"));
    }

    [Fact]
    public void BlocksListsEveryBlock()
    {
        var (code, output, _) = Run("blocks", Write("a.pla", SampleFdb()));
        Assert.Equal(0, code);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal(5, lines.Length);
        Assert.StartsWith("offset\ttag\t", lines[0]);
        Assert.StartsWith("0x20\tBL\t0x01020304\t0xfdea\t0\t", lines[1]);
        Assert.All(lines, l => Assert.Equal(13, l.Split('\t').Length));
        Assert.Contains("\tLz\t", lines[3]);
    }

    [Fact]
    public void DirectoryWritesSummaryAndJson()
    {
        string json = Path.Combine(_folder, "out.json");
        var (code, output, _) = Run("directory", Write("a.pla", SampleFdb()), "--out", json);
        Assert.Equal(0, code);
        Assert.Contains("\t2\t2\t80\t79\t0\t0", output);

        using var document = JsonDocument.Parse(File.ReadAllBytes(json));
        var root = document.RootElement;
        Assert.Equal(new FileInfo(Path.Combine(_folder, "a.pla")).Length, root.GetProperty("length").GetInt64());
        var directory = Assert.Single(root.GetProperty("directories").EnumerateArray().ToList());
        Assert.Equal(2, directory.GetProperty("recordOffset").GetInt32());
        Assert.Equal(2, directory.GetProperty("phase").GetInt32());
        Assert.Equal(80, directory.GetProperty("recordCount").GetInt32());
        Assert.Equal(79, directory.GetProperty("abuttingPairs").GetInt32());
        Assert.Equal(0, directory.GetProperty("overlappingPairs").GetInt32());
        Assert.Equal(0, directory.GetProperty("duplicatePositions").GetInt32());
        Assert.True(directory.GetProperty("payloadOffset").GetInt64() > directory.GetProperty("blockOffset").GetInt64());
        var records = directory.GetProperty("records").EnumerateArray().Select(r => new ObjectDirectoryRecord(
            r.GetProperty("class").GetUInt16(), r.GetProperty("pos").GetUInt64(), r.GetProperty("count").GetUInt32(),
            Guid.Parse(r.GetProperty("guid").GetString()!))).ToArray();
        Assert.Equal(DirectoryRecords, records);
    }

    [Fact]
    public void DirectoryWithoutOutPrintsOnlyTheSummary()
    {
        var (code, output, _) = Run("directory", Write("a.pla", SampleFdb()));
        Assert.Equal(0, code);
        Assert.Equal(2, output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void ElementsPrintsTheReadOnlyModelAsJson()
    {
        Guid id = Guid.NewGuid();
        string input = Write("model.pln", ElementReaderTests.WallFile(id));
        var (code, output, error) = Run("elements", input);
        Assert.Equal(0, code);
        Assert.Empty(error);
        using var json = JsonDocument.Parse(output);
        var element = Assert.Single(json.RootElement.GetProperty("elements").EnumerateArray());
        Assert.Equal(id, element.GetProperty("guid").GetGuid());
        Assert.Equal("Wall", element.GetProperty("type").GetString());
        Assert.Equal("Wall-1", element.GetProperty("elementId").GetString());
        Assert.Equal(0.25, element.GetProperty("wallThickness").GetDouble());
        Assert.Equal(5, element.GetProperty("wallReferenceLineChordLength").GetDouble());
        Assert.Equal(JsonValueKind.Null, element.GetProperty("topLinkedStoryIndex").ValueKind);
        Assert.Equal(JsonValueKind.Null, element.GetProperty("bottomElevationToProjectZero").ValueKind);
        Assert.Equal(JsonValueKind.Null, element.GetProperty("topElevationToProjectZero").ValueKind);
        Assert.Equal(JsonValueKind.Null, element.GetProperty("bottomElevationToHomeStory").ValueKind);
        Assert.Equal(JsonValueKind.Null, element.GetProperty("topElevationToHomeStory").ValueKind);
    }

    [Fact]
    public void OutputThatCannotBeReplacedExitsWithTwoAndLeavesNoTemporaryFile()
    {
        string target = Directory.CreateDirectory(Path.Combine(_folder, "taken")).FullName;
        Assert.Equal(2, Run("directory", Write("a.pla", SampleFdb()), "--out", target).Code);
        Assert.Empty(Directory.EnumerateFiles(_folder, "*.tmp"));
        Assert.True(Directory.Exists(target));
    }

    [Fact]
    public void AnExistingFileNamedLikeATemporaryFileIsLeftAlone()
    {
        string json = Path.Combine(_folder, "out.json");
        string bystander = Write("out.json.tmp", "keep"u8.ToArray());
        Assert.Equal(0, Run("directory", Write("a.pla", SampleFdb()), "--out", json).Code);
        Assert.Equal("keep"u8.ToArray(), File.ReadAllBytes(bystander));
        Assert.Single(Directory.EnumerateFiles(_folder, "*.tmp"));
        Assert.True(File.Exists(json));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectoryDoesNotReplaceItsInput(bool useDotSegment)
    {
        byte[] original = SampleFdb();
        string input = Write("project.pln", original);
        string target = useDotSegment ? Path.Combine(_folder, ".", "project.pln") : input;
        var (code, output, err) = Run("directory", input, "--out", target);

        Assert.Equal(2, code);
        Assert.Empty(output);
        Assert.Contains("must differ from the input file", err);
        Assert.Equal(original, File.ReadAllBytes(input));
        Assert.Empty(Directory.EnumerateFiles(_folder, "*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectoryDoesNotReplaceAnotherModelRecognizedByItsHeader(bool bimx)
    {
        string input = Write("project.pln", SampleFdb());
        byte[] original = bimx ? "BIMx"u8.ToArray() : SampleFdb();
        string target = Write("directories.json", original);
        var (code, output, err) = Run("directory", input, "--out", target);

        Assert.Equal(2, code);
        Assert.Empty(output);
        Assert.Contains("refusing to replace an Archicad or BIMx file", err);
        Assert.Equal(original, File.ReadAllBytes(target));
        Assert.Empty(Directory.EnumerateFiles(_folder, "*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectoryKeepsAProjectSavedToTheTargetDuringExport(bool targetExists)
    {
        string input = Write("project.pln", SampleFdb());
        string target = Path.Combine(_folder, "directories.json");
        if (targetExists)
            File.WriteAllText(target, "{}");
        byte[] project = SampleFdb();
        // The summary is printed after the initial destination check and before publishing the JSON.
        using var stdout = new DirectorySummaryWriter(() => File.WriteAllBytes(target, project));
        using var stderr = new StringWriter();

        int code = Cli.Run(["directory", input, "--out", target], stdout, stderr);

        Assert.Equal(2, code);
        Assert.Contains("refusing to replace an Archicad or BIMx file", stderr.ToString());
        Assert.Equal(project, File.ReadAllBytes(target));
        Assert.Empty(Directory.EnumerateFiles(_folder, "*.tmp"));
    }

    private sealed class DirectorySummaryWriter(Action beforeFirstLine) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            if (GetStringBuilder().Length == 0)
                beforeFirstLine();
            base.WriteLine(value);
        }
    }

    [Fact]
    public void OutputReplacesAnExistingFile()
    {
        string json = Write("old.json", "stale"u8.ToArray());
        Assert.Equal(0, Run("directory", Write("a.pla", SampleFdb()), "--out", json).Code);
        using var document = JsonDocument.Parse(File.ReadAllBytes(json));
        Assert.Single(document.RootElement.GetProperty("directories").EnumerateArray());
    }

    [Fact]
    public void OutputThatCannotBeWrittenExitsWithTwoAndNamesTheOutput()
    {
        string json = Path.Combine(_folder, "no-such-folder", "out.json");
        var (code, _, err) = Run("directory", Write("a.pla", SampleFdb()), "--out", json);
        Assert.Equal(2, code);
        Assert.Contains($"'{json}' cannot be written", err);
    }
}
