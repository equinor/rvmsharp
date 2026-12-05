namespace RvmSharp.XRSlicing.Proxy;

using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Geometry;
using IO;

/// <summary>
/// Measures the ProxyLOD ladders of a template library against the templates they stand in for:
/// what a level costs, how much of the silhouette it keeps and how its size compares, weighted by how
/// often each template is placed.
/// </summary>
public static class ProxyAudit
{
    public sealed record Options
    {
        /// <summary>Folders with <c>*.deduplicated.obj</c> template libraries; the first folder with a template wins.</summary>
        public required IReadOnlyList<string> Libraries { get; init; }

        /// <summary>The sectorJob's <c>templates.csv</c>: which templates are placed as meshes, and how often.</summary>
        public string? Templates { get; init; }

        public string? Output { get; init; }

        /// <summary>Pictures of the placed templates whose stand-ins are worst, per level.</summary>
        public int Pictures { get; init; } = 40;

        public int Threads { get; init; } = Environment.ProcessorCount;

        /// <summary>Also fit deformable primitives (profile prism, lathe, loft) and report what they would add.</summary>
        public bool Deformables { get; init; }
    }

    private sealed record Entry(string Id, int Triangles, long Uses, ProxyLadder Ladder, LevelQuality[] Quality)
    {
        /// <summary>[tier, level]: the deformable primitive that would stand in at the level (tier 0: existing canonical meshes only; 1: any).</summary>
        public (string Name, int Triangles)?[,] Choice { get; } = new (string, int)?[2, ProxyFitter.FittedLevels];

        /// <summary>[tier]: the deformable primitive that could replace the template outright, within the collapse tolerance.</summary>
        public (string Name, int Triangles)?[] Replace { get; } = new (string, int)?[2];
    }

    /// <summary>What deformable primitives would add, for every template: as stand-ins per level and as replacements of the template.</summary>
    private static void EvaluateShapes(Entry entry, TriMesh mesh, ProxySettings settings)
    {
        var candidates = ShapeFits.Candidates(mesh.Vertices, mesh.Triangles);
        if (candidates.Count == 0)
            return;
        var quality = candidates
            .Select(c => ProxyQuality.MeasureMesh(mesh.Vertices, mesh.Triangles, entry.Ladder.Obb, c.Vertices, c.Triangles, c.TriangleCount, settings))
            .ToArray();
        var (low, high) = mesh.Bounds();
        // the deformable collapse's tolerance for a placement of scale 1
        var tolerance = Math.Min(0.0125, 0.01 * (high - low).Length);
        for (var tier = 0; tier < 2; tier++)
        {
            for (var level = 0; level < ProxyFitter.FittedLevels; level++)
            {
                for (var i = 0; i < candidates.Count; i++)
                {
                    // sorted by triangles: the cheapest that passes, when it saves at least a tenth
                    if (candidates[i].TriangleCount > 0.9 * entry.Quality[level].Triangles)
                        break;
                    if ((tier == 1 || candidates[i].Existing) && quality[i].Passes(level, settings))
                    {
                        entry.Choice[tier, level] = (candidates[i].Name, candidates[i].TriangleCount);
                        break;
                    }
                }
            }
            if (mesh.TriangleCount > 4000)
                continue;
            for (var i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].TriangleCount > mesh.TriangleCount)
                    break;
                if ((tier == 1 || candidates[i].Existing) && quality[i].Silhouette >= 0.9
                    && ShapeFits.TwoSidedDistance(mesh.Vertices, mesh.Triangles, candidates[i]) <= tolerance)
                {
                    entry.Replace[tier] = (candidates[i].Name, candidates[i].TriangleCount);
                    break;
                }
            }
        }
    }

    private static string Family(string name) => name[..name.LastIndexOf('-')];

    private static void ReportShapes(Entry[] entries, Action<string> log, Dictionary<string, object?> report)
    {
        string[] tiers = ["existing canonical meshes only (fan-capped profile prism, two-ring round prism, hexahedron)", "with new canonical meshes (strip caps, more rings)"];
        var output = new List<object>();
        for (var tier = 0; tier < 2; tier++)
        {
            log($"Deformable primitives, {tiers[tier]}:");
            var levels = new List<object>();
            for (var level = 0; level < ProxyFitter.FittedLevels; level++)
            {
                int t = tier, l = level;
                double placements = entries.Sum(e => (double)e.Uses);
                double before = entries.Sum(e => (double)e.Uses * e.Quality[l].Triangles);
                double after = entries.Sum(e => (double)e.Uses * (e.Choice[t, l]?.Triangles ?? e.Quality[l].Triangles));
                double partsBefore = entries.Sum(e => (double)e.Uses * e.Ladder.Levels[l].Length);
                double partsAfter = entries.Sum(e => (double)e.Uses * (e.Choice[t, l] != null ? 1 : e.Ladder.Levels[l].Length));
                bool Self(Entry e) => e.Ladder.Levels[l].All(p => p.Kind == ProxyPartKind.Self);
                double selfBefore = entries.Where(Self).Sum(e => (double)e.Uses) / placements;
                double selfAfter = entries.Where(e => Self(e) && e.Choice[t, l] == null).Sum(e => (double)e.Uses) / placements;
                var families = entries
                    .Where(e => e.Choice[t, l] != null)
                    .GroupBy(e => Family(e.Choice[t, l]!.Value.Name))
                    .Select(g => (g.Key, Placements: g.Sum(e => (double)e.Uses), Saved: g.Sum(e => (double)e.Uses * (e.Quality[l].Triangles - e.Choice[t, l]!.Value.Triangles)), Templates: g.Count()))
                    .OrderByDescending(f => f.Saved)
                    .ToList();
                log(
                    $"  L{level + 1}: {before / 1e6:F1}M -> {after / 1e6:F1}M triangles ({100 * (after - before) / before:+0.0;-0.0}%), parts per placement {partsBefore / placements:F2} -> {partsAfter / placements:F2}, "
                        + $"kept as the template {100 * selfBefore:F1}% -> {100 * selfAfter:F1}% | "
                        + string.Join(", ", families.Select(f => $"{f.Key} {f.Placements / 1e6:F2}M placements of {f.Templates:N0} templates save {f.Saved / 1e6:F1}M"))
                );
                levels.Add(new
                {
                    level = level + 1,
                    trianglesBefore = before,
                    trianglesAfter = after,
                    partsPerPlacementBefore = partsBefore / placements,
                    partsPerPlacementAfter = partsAfter / placements,
                    keptAsTemplateBefore = selfBefore,
                    keptAsTemplateAfter = selfAfter,
                    families = families.Select(f => new { family = f.Key, templates = f.Templates, placements = f.Placements, trianglesSaved = f.Saved }),
                });
            }
            var replaced = entries.Where(e => e.Replace[tier] != null).ToArray();
            var byFamily = replaced
                .GroupBy(e => Family(e.Replace[tier]!.Value.Name))
                .Select(g => (g.Key, Templates: g.Count(), Placements: g.Sum(e => (double)e.Uses), Before: g.Sum(e => (double)e.Uses * e.Triangles), After: g.Sum(e => (double)e.Uses * e.Replace[tier]!.Value.Triangles)))
                .OrderByDescending(f => f.Templates)
                .ToList();
            log(
                $"  Template replacement (two-sided distance within the collapse tolerance): {replaced.Length:N0} of {entries.Length:N0} templates, "
                    + $"{replaced.Sum(e => (double)e.Uses) / 1e6:F2}M placements, {replaced.Sum(e => (double)e.Uses * e.Triangles) / 1e6:F1}M -> {replaced.Sum(e => (double)e.Uses * e.Replace[tier]!.Value.Triangles) / 1e6:F1}M triangles | "
                    + string.Join(", ", byFamily.Select(f => $"{f.Key} {f.Templates:N0} templates, {f.Placements / 1e6:F2}M placements, {f.Before / 1e6:F1}M -> {f.After / 1e6:F1}M"))
            );
            output.Add(new
            {
                tier = tiers[tier],
                levels,
                replacement = byFamily.Select(f => new { family = f.Key, templates = f.Templates, placements = f.Placements, trianglesBefore = f.Before, trianglesAfter = f.After }),
            });
        }
        report["deformablePrimitives"] = output;
    }

    private static readonly (string Name, int Max)[] Classes =
    [
        ("<= 12", 12), ("13-24", 24), ("25-50", 50), ("51-100", 100), ("101-300", 300), ("301-1000", 1000), ("> 1000", int.MaxValue),
    ];

    public static int Run(Options options, ProxySettings settings, Action<string> log)
    {
        settings.Validate();
        Dictionary<string, long>? uses = null;
        if (options.Templates != null)
        {
            uses = new Dictionary<string, long>(StringComparer.Ordinal);
            var lines = File.ReadAllLines(options.Templates);
            var header = lines[0].Split(',');
            int id = Array.IndexOf(header, "templateId"), count = Array.IndexOf(header, "useCount"), deform = Array.IndexOf(header, "deformClass");
            foreach (var line in lines.Skip(1))
            {
                var fields = line.Split(',');
                if (fields.Length <= Math.Max(id, Math.Max(count, deform)) || (fields[deform].Length > 0 && fields[deform] != "none") || fields[id].StartsWith("t-proxy-", StringComparison.Ordinal))
                    continue;
                uses[fields[id]] = long.Parse(fields[count], CultureInfo.InvariantCulture);
            }
            log($"{uses.Count:N0} placed mesh template(s) in {options.Templates}");
        }

        var meshes = new System.Collections.Concurrent.ConcurrentDictionary<string, TriMesh>(StringComparer.Ordinal);
        foreach (var folder in options.Libraries)
        {
            Parallel.ForEach(
                Directory.GetFiles(folder, "*.deduplicated.obj"),
                new ParallelOptions { MaxDegreeOfParallelism = options.Threads },
                file =>
                {
                    foreach (var obj in ObjReader.Read(file).Objects)
                    {
                        var id = obj.Name.StartsWith("template_", StringComparison.Ordinal) ? obj.Name[9..] : obj.Name;
                        if (id.StartsWith("t-deform-", StringComparison.Ordinal) || id.StartsWith("t-proxy-", StringComparison.Ordinal) || obj.Mesh.TriangleCount == 0)
                            continue;
                        if (uses == null || uses.ContainsKey(id))
                            meshes.TryAdd(id, obj.Mesh);
                    }
                }
            );
        }
        var ids = meshes.Keys.Order(StringComparer.Ordinal).ToArray();
        log($"{ids.Length:N0} template(s) read; fitting and measuring");

        var entries = new Entry[ids.Length];
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Parallel.For(
            0,
            ids.Length,
            new ParallelOptions { MaxDegreeOfParallelism = options.Threads },
            i =>
            {
                var mesh = meshes[ids[i]];
                ProxyLadder ladder;
                try
                {
                    ladder = ProxyFitter.Fit(mesh.Vertices, mesh.Triangles, settings);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IndexOutOfRangeException)
                {
                    ladder = ProxyFitter.Fallback(mesh.Triangles.Distinct().Select(index => mesh.Vertices[index]).ToArray());
                }
                var quality = new LevelQuality[ProxyFitter.FittedLevels];
                // the audit reports the silhouette the gates judge: the mean over the views
                for (var level = 0; level < quality.Length; level++)
                {
                    var measured = ProxyQuality.Measure(mesh.Vertices, mesh.Triangles, ladder.Obb, ladder.Levels[level], level, settings);
                    quality[level] = measured with { Silhouette = measured.MeanSilhouette };
                }
                entries[i] = new Entry(ids[i], mesh.TriangleCount, uses?[ids[i]] ?? 1, ladder, quality);
                if (options.Deformables)
                    EvaluateShapes(entries[i], mesh, settings);
            }
        );
        log($"Fitted in {timer.Elapsed.TotalSeconds:F1}s");

        var report = new Dictionary<string, object?>
        {
            ["templates"] = entries.Length,
            ["placements"] = entries.Sum(e => e.Uses),
            ["placedTriangles"] = entries.Sum(e => e.Uses * e.Triangles),
            ["settings"] = settings,
        };
        var levels = new List<object>();
        for (var level = 0; level < ProxyFitter.FittedLevels; level++)
        {
            var l = level;
            double placements = entries.Sum(e => (double)e.Uses);
            double templateTriangles = entries.Sum(e => (double)e.Uses * e.Triangles);
            double drawn = entries.Sum(e => (double)e.Uses * e.Quality[l].Triangles);
            double parts = entries.Sum(e => (double)e.Uses * e.Ladder.Levels[l].Length);
            double Share(Func<Entry, bool> test) => entries.Where(test).Sum(e => (double)e.Uses) / Math.Max(placements, 1);
            var self = Share(e => e.Ladder.Levels[l].All(p => p.Kind == ProxyPartKind.Self));
            var standIns = entries.Where(e => !e.Ladder.Levels[l].All(p => p.Kind == ProxyPartKind.Self)).ToArray();
            log(
                $"L{level + 1}: {drawn / 1e6:F1}M triangles for {templateTriangles / 1e6:F1}M of templates ({100 * drawn / templateTriangles:F0}%), "
                    + $"{parts / placements:F2} parts per placement | kept as the template {100 * self:F1}% of placements | "
                    + $"cost: as many triangles as the template or more {100 * Share(e => e.Quality[l].CostRatio >= 1 && e.Quality[l].Silhouette < 1):F1}%, more than half {100 * Share(e => e.Quality[l].CostRatio > 0.5 && e.Quality[l].Silhouette < 1):F1}% | "
                    + $"silhouette of stand-ins: p10 {Weighted(standIns, e => e.Quality[l].Silhouette, 0.1):F2}, median {Weighted(standIns, e => e.Quality[l].Silhouette, 0.5):F2}; below 0.5 {100 * Share(e => e.Quality[l].Silhouette < 0.5):F1}%, below 0.7 {100 * Share(e => e.Quality[l].Silhouette < 0.7):F1}%, below 0.85 {100 * Share(e => e.Quality[l].Silhouette < 0.85):F1}% | "
                    + $"missing more than 10% {100 * Share(e => e.Quality[l].Missing > 0.1):F1}%, added more than 25% {100 * Share(e => e.Quality[l].Added > 0.25):F1}%, size off by more than 10% {100 * Share(e => e.Quality[l].Size > 0.1):F1}%"
            );
            var classes = new List<object>();
            var low = 0;
            foreach (var (name, max) in Classes)
            {
                var from = low;
                var members = entries.Where(e => e.Triangles > from && e.Triangles <= max).ToArray();
                low = max;
                if (members.Length == 0)
                    continue;
                double classPlacements = members.Sum(e => (double)e.Uses);
                double classTriangles = members.Sum(e => (double)e.Uses * e.Triangles);
                double classDrawn = members.Sum(e => (double)e.Uses * e.Quality[l].Triangles);
                var classStandIns = members.Where(e => !e.Ladder.Levels[l].All(p => p.Kind == ProxyPartKind.Self)).ToArray();
                var classSelf = members.Where(e => e.Ladder.Levels[l].All(p => p.Kind == ProxyPartKind.Self)).Sum(e => (double)e.Uses) / Math.Max(classPlacements, 1);
                log(
                    $"   {name,-9} triangles: {members.Length,6:N0} templates, {classPlacements / 1e6,6:F2}M placements, {classTriangles / 1e6,6:F1}M -> {classDrawn / 1e6,6:F1}M triangles ({100 * classDrawn / classTriangles,3:F0}%), "
                        + $"{members.Sum(e => (double)e.Uses * e.Ladder.Levels[l].Length) / classPlacements:F2} parts, template kept {100 * classSelf,3:F0}%, silhouette p10 {Weighted(classStandIns, e => e.Quality[l].Silhouette, 0.1):F2} median {Weighted(classStandIns, e => e.Quality[l].Silhouette, 0.5):F2}"
                );
                classes.Add(new
                {
                    triangles = name,
                    templates = members.Length,
                    placements = classPlacements,
                    templateTriangles = classTriangles,
                    drawnTriangles = classDrawn,
                    keptAsTemplate = classSelf,
                    silhouetteP10 = Weighted(classStandIns, e => e.Quality[l].Silhouette, 0.1),
                    silhouetteMedian = Weighted(classStandIns, e => e.Quality[l].Silhouette, 0.5),
                });
            }
            levels.Add(new
            {
                level = level + 1,
                templateTriangles,
                drawnTriangles = drawn,
                partsPerPlacement = parts / placements,
                keptAsTemplate = self,
                costAtLeastTemplate = Share(e => e.Quality[l].CostRatio >= 1 && e.Quality[l].Silhouette < 1),
                costOverHalf = Share(e => e.Quality[l].CostRatio > 0.5 && e.Quality[l].Silhouette < 1),
                silhouetteP10 = Weighted(standIns, e => e.Quality[l].Silhouette, 0.1),
                silhouetteMedian = Weighted(standIns, e => e.Quality[l].Silhouette, 0.5),
                silhouetteBelowHalf = Share(e => e.Quality[l].Silhouette < 0.5),
                silhouetteBelow07 = Share(e => e.Quality[l].Silhouette < 0.7),
                silhouetteBelow085 = Share(e => e.Quality[l].Silhouette < 0.85),
                missingOver10 = Share(e => e.Quality[l].Missing > 0.1),
                addedOver25 = Share(e => e.Quality[l].Added > 0.25),
                sizeOffOver10 = Share(e => e.Quality[l].Size > 0.1),
                classes,
            });
        }
        report["levels"] = levels;
        if (options.Deformables)
            ReportShapes(entries, log, report);

        if (options.Output != null)
        {
            Directory.CreateDirectory(options.Output);
            File.WriteAllText(
                Path.Combine(options.Output, "proxy-audit.json"),
                JsonSerializer.Serialize(
                    report,
                    new JsonSerializerOptions { WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals }
                )
            );
            using (var writer = new StreamWriter(Path.Combine(options.Output, "proxy-audit.csv")))
            {
                writer.WriteLine("templateId,triangles,uses,partsL1,partsL2,partsL3,kindL1,trianglesL1,trianglesL2,trianglesL3,silhouetteL1,silhouetteL2,silhouetteL3,missingL1,missingL2,missingL3,addedL1,addedL2,addedL3,sizeL1,sizeL2,sizeL3");
                foreach (var e in entries)
                {
                    string Values(Func<LevelQuality, double> value) => string.Join(',', e.Quality.Select(q => value(q).ToString("G4", CultureInfo.InvariantCulture)));
                    writer.WriteLine(
                        $"{e.Id},{e.Triangles},{e.Uses},{string.Join(',', e.Ladder.PartCounts)},{string.Join('+', e.Ladder.Levels[0].Select(p => p.KindName).Distinct())},"
                            + $"{string.Join(',', e.Quality.Select(q => q.Triangles))},{Values(q => q.Silhouette)},{Values(q => q.Missing)},{Values(q => q.Added)},{Values(q => q.Size)}"
                    );
                }
            }
            if (options.Pictures > 0)
            {
                var folder = Path.Combine(options.Output, "pictures");
                if (Directory.Exists(folder))
                    Directory.Delete(folder, true);
                Directory.CreateDirectory(folder);
                // furthest from the template at L1 or L2, among those drawn often
                var worst = entries
                    .Where(e => e.Quality.Take(2).Any(q => q.Silhouette < 1))
                    .OrderByDescending(e => Math.Sqrt((double)e.Uses * e.Triangles) * (1.0 - Math.Min(e.Quality[0].Silhouette, e.Quality[1].Silhouette)))
                    .Take(options.Pictures)
                    .ToArray();
                for (var rank = 0; rank < worst.Length; rank++)
                {
                    var e = worst[rank];
                    var mesh = meshes[e.Id];
                    var name = $"{rank + 1:D3}_{e.Triangles}tri_{e.Uses}uses_L1-{e.Quality[0].Triangles}tri-{e.Quality[0].Silhouette:F2}_L2-{e.Quality[1].Triangles}tri-{e.Quality[1].Silhouette:F2}_{e.Id[..Math.Min(e.Id.Length, 20)]}.png";
                    WritePicture(Path.Combine(folder, name), mesh, e.Ladder, settings);
                }
                log($"{worst.Length} picture(s) in {folder}: rows L1..L3, columns the three OBB axes and a diagonal; grey both, red template only, blue stand-in only");
            }
        }
        return 0;
    }

    /// <summary>Use-weighted quantile.</summary>
    private static double Weighted(Entry[] entries, Func<Entry, double> value, double quantile)
    {
        if (entries.Length == 0)
            return double.NaN;
        var sorted = entries.Select(e => (Value: value(e), Weight: (double)e.Uses)).OrderBy(x => x.Value).ToArray();
        var target = quantile * sorted.Sum(x => x.Weight);
        var sum = 0.0;
        foreach (var (v, w) in sorted)
        {
            sum += w;
            if (sum >= target)
                return v;
        }
        return sorted[^1].Value;
    }

    private static void WritePicture(string path, TriMesh mesh, ProxyLadder ladder, ProxySettings settings)
    {
        const int Zoom = 4, Columns = 4;
        var cell = settings.SilhouetteResolution * Zoom;
        int width = Columns * cell, height = ProxyFitter.FittedLevels * cell;
        var pixels = new byte[width * height * 3];
        Array.Fill(pixels, (byte)24);
        for (var level = 0; level < ProxyFitter.FittedLevels; level++)
        {
            var row = level;
            ProxyQuality.Measure(
                mesh.Vertices,
                mesh.Triangles,
                ladder.Obb,
                ladder.Levels[level],
                level,
                settings,
                (view, mask, w, h) =>
                {
                    if (view >= Columns)
                        return;
                    for (var y = 0; y < h * Zoom; y++)
                    for (var x = 0; x < w * Zoom; x++)
                    {
                        var value = mask[(h - 1 - y / Zoom) * w + x / Zoom];
                        if (value == 0)
                            continue;
                        var offset = ((row * cell + y) * width + view * cell + x) * 3;
                        (pixels[offset], pixels[offset + 1], pixels[offset + 2]) = value switch
                        {
                            3 => ((byte)200, (byte)200, (byte)200),
                            1 => ((byte)230, (byte)60, (byte)50),
                            _ => ((byte)60, (byte)110, (byte)240),
                        };
                    }
                }
            );
        }
        WritePng(path, pixels, width, height);
    }

    private static void WritePng(string path, byte[] rgb, int width, int height)
    {
        using var file = File.Create(path);
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = 2;
        Chunk(file, "IHDR", header);
        using var data = new MemoryStream();
        using (var zlib = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var y = 0; y < height; y++)
            {
                zlib.WriteByte(0);
                zlib.Write(rgb, y * width * 3, width * 3);
            }
        }
        Chunk(file, "IDAT", data.ToArray());
        Chunk(file, "IEND", []);
    }

    private static void Chunk(Stream stream, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);
        var body = new byte[4 + data.Length];
        System.Text.Encoding.ASCII.GetBytes(type, body);
        data.CopyTo(body, 4);
        stream.Write(body);
        var crc = 0xFFFFFFFFu;
        foreach (var b in body)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(length, ~crc);
        stream.Write(length);
    }
}
