namespace RvmSharp.XRSlicing.Tests;

using System.Text;
using Geometry;
using IO;
using NUnit.Framework;
using Pipeline;

[TestFixture]
public class TemplateSidecarTests
{
    private string _tempDir = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "xrslicing-sidecar-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private const string ExpectedHeader =
        "templateId,disciplines,sampleNames,useCount,"
        + "scaleMaxX,scaleMaxY,scaleMaxZ,"
        + "diagRatioMinX,diagRatioMinY,diagRatioMinZ,"
        + "worldDiagMin,worldDiagMax,"
        + "scaleP999X,scaleP999Y,scaleP999Z,"
        + "diagRatioP001X,diagRatioP001Y,diagRatioP001Z,"
        + "outlierPlacements";

    [Test]
    public void WriteTemplateSidecars_WritesDisciplinesNamesAndUseCounts_MatchingObjOrder()
    {
        var metadataDir = Path.Combine(_tempDir, "0_Metadata");
        var outDir = Path.Combine(_tempDir, "out");
        Directory.CreateDirectory(metadataDir);
        Directory.CreateDirectory(outDir);

        // Two sources: DB-HVAC and DM-SAFE
        File.WriteAllText(
            Path.Combine(metadataDir, "DB-HVAC.jsonl"),
            string.Join(
                "\n",
                """{"recordType":"header","schemaVersion":1,"sourceId":"DB-HVAC"}""",
                """{"recordType":"node","nodeId":10,"nodeName":"/NODE-10","attributes":{"Tag":" /77D0814 ","Name":"/NAME-10"}}""",
                """{"recordType":"node","nodeId":11,"nodeName":"/NODE-11","attributes":{"Name":" /NAME-11 "}}""",
                """{"recordType":"node","nodeId":12,"nodeName":"/FALLBACK-12","attributes":{}}""",
                """{"recordType":"node","nodeId":13,"nodeName":"/EXTRA-13","attributes":{"Tag":"VALVE, A"}}""",
                """{"recordType":"object","sourceObjectId":"101","nodeId":10}""",
                """{"recordType":"object","sourceObjectId":"102","nodeId":10}""",
                """{"recordType":"object","sourceObjectId":"103","nodeId":11}""",
                """{"recordType":"object","sourceObjectId":"104","nodeId":12}""",
                """{"recordType":"object","sourceObjectId":"105","nodeId":13}"""
            ) + "\n",
            new UTF8Encoding(false)
        );
        File.WriteAllText(
            Path.Combine(metadataDir, "DM-SAFE.jsonl"),
            string.Join(
                "\n",
                """{"recordType":"header","schemaVersion":1,"sourceId":"DM-SAFE"}""",
                """{"recordType":"node","nodeId":20,"nodeName":"/SAFE-NODE","attributes":{"Tag":"72PST8112"}}""",
                """{"recordType":"object","sourceObjectId":"201","nodeId":20}"""
            ) + "\n",
            new UTF8Encoding(false)
        );

        var (sources, dedup, batchOf) = BuildSyntheticFixture();

        OutputWriter.WriteLibraries(outDir, "all", dedup, batchOf, _ => true, threads: 1);
        OutputWriter.WriteTemplateSidecars(outDir, "all", sources, dedup, batchOf, metadataDir, threads: 1);

        var objPath = Path.Combine(outDir, "all.batch0001.deduplicated.obj");
        var csvPath = Path.Combine(outDir, "all.batch0001.deduplicated.templates.csv");
        Assert.That(File.Exists(objPath), Is.True);
        Assert.That(File.Exists(csvPath), Is.True);

        // Verify template order matches OBJ object names minus "template_"
        var (objects, _) = ObjReader.Read(objPath);
        var objIds = objects.Select(o => o.Name.StartsWith("template_", StringComparison.Ordinal) ? o.Name[9..] : o.Name).ToList();

        var lines = File.ReadAllLines(csvPath);
        Assert.That(lines[0], Is.EqualTo(ExpectedHeader));
        Assert.That(lines.Length, Is.EqualTo(objIds.Count + 1));

        var rows = new Dictionary<string, string[]>();
        var csvOrder = new List<string>();
        Span<Range> fields = stackalloc Range[24];
        foreach (var line in lines.Skip(1))
        {
            var bytes = Encoding.UTF8.GetBytes(line);
            var count = CompactCsv.Split(bytes, fields);
            Assert.That(count, Is.EqualTo(19));
            var vals = new string[count];
            for (var i = 0; i < count; i++)
                vals[i] = CompactCsv.Text(bytes.AsSpan()[fields[i]]);
            csvOrder.Add(vals[0]);
            rows[vals[0]] = vals;
        }

        Assert.That(csvOrder, Is.EqualTo(objIds));

        // t-multi: 5 placements across SAFE and HVAC; 101 & 102 share "77D0814", 103 -> "NAME-11", 104 -> "FALLBACK-12", 201 -> "72PST8112" (capped at 3)
        Assert.That(rows["t-remains-multi"][1], Is.EqualTo("HVAC|SAFE"));
        Assert.That(rows["t-remains-multi"][2], Is.EqualTo("77D0814|NAME-11|FALLBACK-12"));
        Assert.That(rows["t-remains-multi"][3], Is.EqualTo("5"));
        Assert.That(rows["t-remains-multi"][4], Is.EqualTo("1"));
        Assert.That(double.Parse(rows["t-remains-multi"][10], System.Globalization.CultureInfo.InvariantCulture), Is.EqualTo(Math.Sqrt(3)).Within(1e-7));
        Assert.That(rows["t-remains-multi"][18], Is.EqualTo("0"));

        // t-comma: single placement with comma in Tag -> properly CSV-quoted and round-tripped
        Assert.That(rows["t-remains-comma"][1], Is.EqualTo("HVAC"));
        Assert.That(rows["t-remains-comma"][2], Is.EqualTo("VALVE, A"));
        Assert.That(rows["t-remains-comma"][3], Is.EqualTo("1"));

        // t-unused: 0 placements -> still present with empty disciplines/names/scale columns and useCount=0
        Assert.That(rows["t-remains-unused"][1], Is.EqualTo(""));
        Assert.That(rows["t-remains-unused"][2], Is.EqualTo(""));
        Assert.That(rows["t-remains-unused"][3], Is.EqualTo("0"));
        for (var col = 4; col < 19; col++)
            Assert.That(rows["t-remains-unused"][col], Is.EqualTo(""));
    }

    [Test]
    public void WriteTemplateSidecars_WithoutMetadata_WritesEmptySampleNames()
    {
        var outDir = Path.Combine(_tempDir, "out-nometa");
        Directory.CreateDirectory(outDir);

        var (sources, dedup, batchOf) = BuildSyntheticFixture();
        OutputWriter.WriteTemplateSidecars(outDir, "all", sources, dedup, batchOf, metadataFolder: null, threads: 1);

        var csvPath = Path.Combine(outDir, "all.batch0001.deduplicated.templates.csv");
        Assert.That(File.Exists(csvPath), Is.True);
        var lines = File.ReadAllLines(csvPath);
        Assert.That(lines[0], Is.EqualTo(ExpectedHeader));
        Assert.That(lines.Skip(1).Any(l => l.StartsWith("t-remains-multi,HVAC|SAFE,,5,1,1,1,", StringComparison.Ordinal)), Is.True);
        Assert.That(lines.Skip(1).Any(l => l.StartsWith("t-remains-comma,HVAC,,1,1,1,1,", StringComparison.Ordinal)), Is.True);
        Assert.That(lines.Skip(1), Does.Contain("t-remains-unused,,,0,,,,,,,,,,,,,,,"));
    }

    [Test]
    public void WriteTemplateSidecars_ComputesAnisotropicScaleDiagRatioAndPercentiles()
    {
        var outDir = Path.Combine(_tempDir, "out-scale");
        Directory.CreateDirectory(outDir);

        // Template 0: extents e = (1, 2, 2) (HalfExtents = (0.5, 1, 1)), 2 placements:
        //   p0: rotated 90 deg around Z, composed scale S = (2, 1, 3) -> dw = sqrt((2*1)^2 + (1*2)^2 + (3*2)^2) = sqrt(4+4+36) = sqrt(44)
        //   p1: identity rotation, composed scale S = (1, 5, 1) -> dw = sqrt((1*1)^2 + (5*2)^2 + (1*2)^2) = sqrt(1+100+4) = sqrt(105)
        // Template 1: extents e = (1, 1, 1), 1000 placements: 999 with S=(1,1,1), 1 outlier with S=(1,1,100)
        //   scaleMaxZ = 100, scaleP999Z = 1, diagRatioMinZ = sqrt(1+1+10000)/100, diagRatioP001Z = sqrt(3), outlierPlacements = 1
        var triVerts = new Vec3[] { new(0, 0, 0), new(1, 0, 0), new(0, 1, 0) };
        var sources = new SourceSet { RunId = Guid.NewGuid().ToString() };

        const int totalRows = 2 + 1000;
        var rawLines = new string[totalRows];
        for (var i = 0; i < totalRows; i++)
            rawLines[i] = MakePlacementLine($"S:o{i}", i < 2 ? "t-aniso" : "t-pct", "S", i.ToString(), "A", "PIPE");

        var fileBytes = Encoding.UTF8.GetBytes(string.Join('\n', rawLines) + "\n");
        sources.Placements.Files.Add(fileBytes);
        sources.Placements.FileDisciplines.Add("PIPE");
        sources.Placements.FileNames.Add("S.rvm-instances.csv");

        var files = new int[totalRows];
        var starts = new int[totalRows];
        var lengths = new int[totalRows];
        var pos = 0;
        for (var i = 0; i < totalRows; i++)
        {
            var len = Encoding.UTF8.GetByteCount(rawLines[i]);
            starts[i] = pos;
            lengths[i] = len;
            pos += len + 1;
        }

        // 90 deg rotation around Z: c0=(0,1,0), c1=(-1,0,0), c2=(0,0,1)
        var rotZ = Mat3.FromColumns(new Vec3(0, 1, 0), new Vec3(-1, 0, 0), new Vec3(0, 0, 1));
        var matrices = new Affine[totalRows];
        var rowTransforms = new Affine[totalRows];
        var rowTemplates = new int[totalRows];

        // p0: placement has rotZ * diag(1, 1, 3), rowTransform has diag(2, 1, 1) -> composed = rotZ * diag(2, 1, 3)
        matrices[0] = new Affine(rotZ * Mat3.Diagonal(new Vec3(1, 1, 3)), Vec3.Zero);
        rowTransforms[0] = new Affine(Mat3.Diagonal(new Vec3(2, 1, 1)), Vec3.Zero);
        rowTemplates[0] = 0;

        // p1: diag(1, 5, 1)
        matrices[1] = new Affine(Mat3.Diagonal(new Vec3(1, 5, 1)), Vec3.Zero);
        rowTransforms[1] = Affine.Identity;
        rowTemplates[1] = 0;

        // Template 1: 999 unit-scaled + 1 outlier (1, 1, 100)
        for (var i = 2; i < totalRows; i++)
        {
            var scale = i == totalRows - 1 ? new Vec3(1, 1, 100) : new Vec3(1, 1, 1);
            matrices[i] = new Affine(Mat3.Diagonal(scale), Vec3.Zero);
            rowTransforms[i] = Affine.Identity;
            rowTemplates[i] = 1;
        }

        sources.Placements.Set(totalRows, files, starts, lengths, new int[totalRows], matrices, Enumerable.Repeat(1f, totalRows).ToArray());

        var dedup = new DedupResult
        {
            RowTemplate = rowTemplates,
            RowTransform = rowTransforms,
            Summary = "synthetic-scale",
        };
        dedup.Templates.Add(new FinalTemplate { Id = "t-aniso", Vertices = triVerts, Triangles = [0, 1, 2], HalfExtents = new Vec3(0.5, 1.0, 1.0) });
        dedup.Templates.Add(new FinalTemplate { Id = "t-pct", Vertices = triVerts, Triangles = [0, 1, 2], HalfExtents = new Vec3(0.5, 0.5, 0.5) });

        OutputWriter.WriteTemplateSidecars(outDir, "all", sources, dedup, [0, 0], metadataFolder: null, threads: 2);

        var csvPath = Path.Combine(outDir, "all.batch0001.deduplicated.templates.csv");
        var lines = File.ReadAllLines(csvPath);
        Assert.That(lines[0], Is.EqualTo(ExpectedHeader));

        var parsed = new Dictionary<string, string[]>();
        foreach (var line in lines.Skip(1))
        {
            var cols = line.Split(',');
            Assert.That(cols.Length, Is.EqualTo(19));
            parsed[cols[0]] = cols;
        }

        static double D(string s) => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture);

        // Verify t-aniso
        var a = parsed["t-aniso"];
        var dw0 = Math.Sqrt(44.0);
        var dw1 = Math.Sqrt(105.0);
        Assert.That(D(a[4]), Is.EqualTo(2.0).Within(1e-7)); // scaleMaxX
        Assert.That(D(a[5]), Is.EqualTo(5.0).Within(1e-7)); // scaleMaxY
        Assert.That(D(a[6]), Is.EqualTo(3.0).Within(1e-7)); // scaleMaxZ
        Assert.That(D(a[7]), Is.EqualTo(Math.Min(dw0 / 2.0, dw1 / 1.0)).Within(1e-7)); // diagRatioMinX
        Assert.That(D(a[8]), Is.EqualTo(Math.Min(dw0 / 1.0, dw1 / 5.0)).Within(1e-7)); // diagRatioMinY
        Assert.That(D(a[9]), Is.EqualTo(Math.Min(dw0 / 3.0, dw1 / 1.0)).Within(1e-7)); // diagRatioMinZ
        Assert.That(D(a[10]), Is.EqualTo(dw0).Within(1e-7)); // worldDiagMin
        Assert.That(D(a[11]), Is.EqualTo(dw1).Within(1e-7)); // worldDiagMax
        // N < 1000: P999 == Max, P001 == Min, outliers == 0
        Assert.That(D(a[12]), Is.EqualTo(2.0).Within(1e-7));
        Assert.That(D(a[13]), Is.EqualTo(5.0).Within(1e-7));
        Assert.That(D(a[14]), Is.EqualTo(3.0).Within(1e-7));
        Assert.That(D(a[15]), Is.EqualTo(D(a[7])).Within(1e-7));
        Assert.That(D(a[16]), Is.EqualTo(D(a[8])).Within(1e-7));
        Assert.That(D(a[17]), Is.EqualTo(D(a[9])).Within(1e-7));
        Assert.That(a[18], Is.EqualTo("0"));

        // Verify t-pct (N = 1000, 1 outlier on Z)
        var p = parsed["t-pct"];
        var dwUnit = Math.Sqrt(3.0);
        var dwOut = Math.Sqrt(1.0 + 1.0 + 10000.0);
        Assert.That(p[3], Is.EqualTo("1000"));
        Assert.That(D(p[4]), Is.EqualTo(1.0).Within(1e-7));   // scaleMaxX
        Assert.That(D(p[5]), Is.EqualTo(1.0).Within(1e-7));   // scaleMaxY
        Assert.That(D(p[6]), Is.EqualTo(100.0).Within(1e-7)); // scaleMaxZ
        Assert.That(D(p[7]), Is.EqualTo(dwUnit).Within(1e-7)); // diagRatioMinX
        Assert.That(D(p[8]), Is.EqualTo(dwUnit).Within(1e-7)); // diagRatioMinY
        Assert.That(D(p[9]), Is.EqualTo(dwOut / 100.0).Within(1e-7)); // diagRatioMinZ
        Assert.That(D(p[10]), Is.EqualTo(dwUnit).Within(1e-7)); // worldDiagMin
        Assert.That(D(p[11]), Is.EqualTo(dwOut).Within(1e-6));  // worldDiagMax (G9 rounds 100.0099995 -> 100.01)
        Assert.That(D(p[12]), Is.EqualTo(1.0).Within(1e-7));    // scaleP999X
        Assert.That(D(p[13]), Is.EqualTo(1.0).Within(1e-7));    // scaleP999Y
        Assert.That(D(p[14]), Is.EqualTo(1.0).Within(1e-7));    // scaleP999Z (outlier excluded)
        Assert.That(D(p[15]), Is.EqualTo(dwUnit).Within(1e-7)); // diagRatioP001X
        Assert.That(D(p[16]), Is.EqualTo(dwUnit).Within(1e-7)); // diagRatioP001Y
        Assert.That(D(p[17]), Is.EqualTo(dwUnit).Within(1e-7)); // diagRatioP001Z (outlier excluded)
        Assert.That(p[18], Is.EqualTo("1")); // outlierPlacements
    }

    private static (SourceSet Sources, DedupResult Dedup, int[] BatchOf) BuildSyntheticFixture()
    {
        var triVerts = new Vec3[] { new(0, 0, 0), new(1, 0, 0), new(0, 1, 0) };
        var quadVerts = new Vec3[] { new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0) };
        var pentaVerts = new Vec3[] { new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0), new(0, 0, 1) };

        var sources = new SourceSet { RunId = Guid.NewGuid().ToString() };
        var hvacLines = new[]
        {
            MakePlacementLine("DB-HVAC:o101", "t-remains-multi", "DB-HVAC", "101", "DB", "HVAC"),
            MakePlacementLine("DB-HVAC:o102", "t-remains-multi", "DB-HVAC", "102", "DB", "HVAC"),
            MakePlacementLine("DB-HVAC:o103", "t-remains-multi", "DB-HVAC", "103", "DB", "HVAC"),
            MakePlacementLine("DB-HVAC:o104", "t-remains-multi", "DB-HVAC", "104", "DB", "HVAC"),
            MakePlacementLine("DB-HVAC:o105", "t-remains-comma", "DB-HVAC", "105", "DB", "HVAC"),
        };
        var safeLines = new[]
        {
            MakePlacementLine("DM-SAFE:o201", "t-remains-multi", "DM-SAFE", "201", "DM", "SAFE"),
        };

        var file0Bytes = Encoding.UTF8.GetBytes(string.Join('\n', hvacLines) + "\n");
        var file1Bytes = Encoding.UTF8.GetBytes(string.Join('\n', safeLines) + "\n");
        sources.Placements.Files.Add(file0Bytes);
        sources.Placements.Files.Add(file1Bytes);
        sources.Placements.FileDisciplines.Add("HVAC");
        sources.Placements.FileDisciplines.Add("SAFE");
        sources.Placements.FileNames.Add("DB-HVAC.rvm-instances.csv");
        sources.Placements.FileNames.Add("DM-SAFE.rvm-instances.csv");

        var files = new List<int>();
        var starts = new List<int>();
        var lengths = new List<int>();
        void AddFileLines(int fileIdx, string[] lines)
        {
            var pos = 0;
            foreach (var line in lines)
            {
                var len = Encoding.UTF8.GetByteCount(line);
                files.Add(fileIdx);
                starts.Add(pos);
                lengths.Add(len);
                pos += len + 1;
            }
        }
        AddFileLines(0, hvacLines);
        AddFileLines(1, safeLines);

        var rowCount = files.Count;
        var identity = new Affine(Mat3.Identity, Vec3.Zero);
        sources.Placements.Set(
            rowCount,
            files.ToArray(),
            starts.ToArray(),
            lengths.ToArray(),
            new int[rowCount],
            Enumerable.Repeat(identity, rowCount).ToArray(),
            Enumerable.Repeat(1f, rowCount).ToArray()
        );

        var dedup = new DedupResult
        {
            RowTemplate = [0, 0, 0, 0, 1, 0],
            RowTransform = Enumerable.Repeat(identity, rowCount).ToArray(),
            Summary = "synthetic",
        };
        dedup.Templates.Add(new FinalTemplate { Id = "t-remains-multi", Vertices = quadVerts, Triangles = [0, 1, 2, 0, 2, 3], HalfExtents = new Vec3(0.5, 0.5, 0.5) });
        dedup.Templates.Add(new FinalTemplate { Id = "t-remains-comma", Vertices = triVerts, Triangles = [0, 1, 2], HalfExtents = new Vec3(0.5, 0.5, 0.5) });
        dedup.Templates.Add(new FinalTemplate { Id = "t-remains-unused", Vertices = pentaVerts, Triangles = [0, 1, 2], HalfExtents = new Vec3(0.5, 0.5, 0.5) });

        var batchOf = new[] { 0, 0, 0 };
        return (sources, dedup, batchOf);
    }

    private static string MakePlacementLine(string instanceId, string templateId, string sourceId, string sourceObjectId, string area, string discipline)
    {
        var cols = new string[CompactCsv.Columns.Length];
        Array.Fill(cols, "0");
        cols[CompactCsv.InstanceId] = instanceId;
        cols[CompactCsv.TemplateId] = templateId;
        cols[CompactCsv.Kind] = "FacetGroup";
        cols[CompactCsv.ConverterRepresentation] = "Test";
        cols[CompactCsv.TransformDecomposable] = "true";
        cols[CompactCsv.SourceId] = sourceId;
        cols[CompactCsv.SourceObjectId] = sourceObjectId;
        cols[CompactCsv.ProcessingAttributes] = "";
        cols[CompactCsv.Area] = area;
        cols[CompactCsv.Discipline] = discipline;
        return string.Join(',', cols);
    }
}
