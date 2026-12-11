namespace RvmSharp.XRSlicing.Pipeline;

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Deform;
using Geometry;
using IO;
using Proxy;

/// <summary>
/// Writes the final library in the contract the sectorJob reads: template-library OBJ batches
/// (<c>&lt;group&gt;.batchNNNN.deduplicated.obj</c>, the Blender optimiser's input), placement CSVs with
/// manifests and a trailing <c>deformVariant</c> column, the canonical deformable meshes, the variant
/// table, and the ProxyLOD tables with the shared proxy meshes.
/// </summary>
public static class OutputWriter
{
    public const string CanonicalObj = "deformable-canonical.obj";
    public const string VariantsCsv = "deformable.variants.csv";
    public const string ProxyMeshesObj = "proxy-meshes.obj";
    public const string ProxyStem = "all";

    private static readonly UTF8Encoding Utf8 = new(false);

    public static string Stem(string group, int batch) => $"{group}.batch{batch + 1:0000}.deduplicated";

    public static void PrepareFolder(string path, bool clean)
    {
        Directory.CreateDirectory(path);
        if (!clean)
            return;
        foreach (var file in Directory.GetFiles(path))
            File.Delete(file);
    }

    /// <summary>
    /// Library batch of every template (-1 for canonical templates): by size, balanced by the optimiser's
    /// cost so its workers finish together. Blender spends about as long per template as on 80
    /// triangles; collapsed templates weigh almost nothing.
    /// </summary>
    public static int[] AssignBatches(DedupResult dedup, CollapseResult? collapse, int minBatches)
    {
        var templateCount = dedup.Templates.Count;
        var batchable = Enumerable.Range(0, templateCount)
            .Where(t => DeformableTemplates.ParseTemplateId(dedup.Templates[t].Id) == null)
            .OrderBy(t => dedup.Templates[t].Vertices.Length)
            .ThenBy(t => dedup.Templates[t].Id, StringComparer.Ordinal)
            .ToList();
        long Weight(int t) => collapse?.Plans.ContainsKey(t) == true ? 1 : dedup.Templates[t].Triangles.Length / 3 + 80;
        var totalWeight = batchable.Sum(Weight);
        var batchCount = Math.Max(1, Math.Min(minBatches, batchable.Count));
        var batchOf = new int[templateCount];
        Array.Fill(batchOf, -1);
        long running = 0;
        foreach (var t in batchable)
        {
            batchOf[t] = (int)Math.Min(batchCount - 1, running * batchCount / Math.Max(totalWeight, 1));
            running += Weight(t);
        }
        var used = batchOf.Where(b => b >= 0).Distinct().Order().ToArray();
        var renumber = used.Select((b, i) => (b, i)).ToDictionary(x => x.b, x => x.i);
        for (var t = 0; t < templateCount; t++)
        {
            if (batchOf[t] >= 0)
                batchOf[t] = renumber[batchOf[t]];
        }
        return batchOf;
    }

    /// <summary>The template-library OBJ of every batch, holding the templates <paramref name="include"/> accepts.</summary>
    public static int WriteLibraries(string output, string group, DedupResult dedup, int[] batchOf, Func<int, bool> include, int threads)
    {
        var batches = batchOf.Max() + 1;
        var byBatch = Enumerable.Range(0, batches).Select(_ => new List<int>()).ToArray();
        for (var t = 0; t < batchOf.Length; t++)
        {
            if (batchOf[t] >= 0 && include(t))
                byBatch[batchOf[t]].Add(t);
        }
        foreach (var list in byBatch)
            list.Sort((a, b) => (dedup.Templates[a].Vertices.Length, dedup.Templates[a].Id).CompareTo((dedup.Templates[b].Vertices.Length, dedup.Templates[b].Id)));
        Parallel.For(
            0,
            batches,
            new ParallelOptions { MaxDegreeOfParallelism = threads },
            batch => WriteLibrary(Path.Combine(output, Stem(group, batch) + ".obj"), byBatch[batch].Select(t => dedup.Templates[t]))
        );
        return byBatch.Sum(b => b.Count);
    }

    private static readonly string[] DisplayNameAttributeKeys = ["Tag", "Name"];

    private const string TemplateSidecarHeader =
        "templateId,disciplines,sampleNames,useCount,"
        + "scaleMaxX,scaleMaxY,scaleMaxZ,"
        + "diagRatioMinX,diagRatioMinY,diagRatioMinZ,"
        + "worldDiagMin,worldDiagMax,"
        + "scaleP999X,scaleP999Y,scaleP999Z,"
        + "diagRatioP001X,diagRatioP001Y,diagRatioP001Z,"
        + "outlierPlacements";

    private struct TemplateScaleStats
    {
        public bool HasPlacements;
        public double ScaleMaxX, ScaleMaxY, ScaleMaxZ;
        public double DiagRatioMinX, DiagRatioMinY, DiagRatioMinZ;
        public bool HasDiagRatioX, HasDiagRatioY, HasDiagRatioZ;
        public double WorldDiagMin, WorldDiagMax;
        public double ScaleP999X, ScaleP999Y, ScaleP999Z;
        public double DiagRatioP001X, DiagRatioP001Y, DiagRatioP001Z;
        public int OutlierPlacements;
    }

    /// <summary>
    /// Per-batch sidecar (<c>&lt;group&gt;.batchNNNN.deduplicated.templates.csv</c>) written beside each library OBJ:
    /// metadata (<c>templateId,disciplines,sampleNames,useCount</c>) plus per-axis placement scale and world-diagonal
    /// statistics for scale-aware optimisation. Sample names are resolved from <paramref name="metadataFolder"/>
    /// (<c>&lt;sourceId&gt;.jsonl</c>) when available, keeping memory bounded to a small sample of placements per template.
    /// </summary>
    public static void WriteTemplateSidecars(
        string output,
        string group,
        SourceSet sources,
        DedupResult dedup,
        int[] batchOf,
        string? metadataFolder,
        int threads,
        Action<string>? log = null
    )
    {
        if (batchOf.Length == 0)
            return;
        var maxBatch = batchOf.Max();
        if (maxBatch < 0)
            return;
        var batches = maxBatch + 1;
        var byBatch = Enumerable.Range(0, batches).Select(_ => new List<int>()).ToArray();
        for (var t = 0; t < batchOf.Length; t++)
        {
            if (batchOf[t] >= 0)
                byBatch[batchOf[t]].Add(t);
        }
        foreach (var list in byBatch)
            list.Sort((a, b) => (dedup.Templates[a].Vertices.Length, dedup.Templates[a].Id).CompareTo((dedup.Templates[b].Vertices.Length, dedup.Templates[b].Id)));

        const int maxSampleNames = 3;
        const int maxRefsPerTemplate = 6;
        const int percentileMinPlacements = 1000; // 0.1% tail has >= 1 placement at N >= 1000

        var templateCount = dedup.Templates.Count;
        var useCounts = new int[templateCount];
        var placements = sources.Placements;
        for (var row = 0; row < placements.Count; row++)
        {
            var t = dedup.RowTemplate[row];
            if ((uint)t < (uint)templateCount)
                useCounts[t]++;
        }

        var extents = new Vec3[templateCount];
        var scaleStats = new TemplateScaleStats[templateCount];
        var scaleSamples = new Vec3[]?[templateCount];
        var sampleCursor = new int[templateCount];
        var percentileTemplates = new List<int>();
        for (var t = 0; t < templateCount; t++)
        {
            extents[t] = dedup.Templates[t].HalfExtents * 2.0;
            if (t < batchOf.Length && batchOf[t] >= 0 && useCounts[t] >= percentileMinPlacements)
            {
                scaleSamples[t] = new Vec3[useCounts[t]];
                percentileTemplates.Add(t);
            }
        }

        var disciplines = new SortedSet<string>?[templateCount];
        var hasMetadata = !string.IsNullOrEmpty(metadataFolder) && Directory.Exists(metadataFolder);
        var sampleRefs = hasMetadata ? new List<(string SourceId, string SourceObjectId)>?[templateCount] : null;
        var intern = new Dictionary<string, string>(StringComparer.Ordinal);
        string Intern(string s) => intern.TryGetValue(s, out var existing) ? existing : (intern[s] = s);

        Span<Range> scratch = stackalloc Range[CompactCsv.Columns.Length + 1];
        for (var row = 0; row < placements.Count; row++)
        {
            var t = dedup.RowTemplate[row];
            if ((uint)t >= (uint)templateCount)
                continue;

            var line = placements.Line(row);
            var fieldCount = CompactCsv.Split(line, scratch);

            var disc = fieldCount > CompactCsv.Discipline ? CompactCsv.Text(line[scratch[CompactCsv.Discipline]]).Trim() : "";
            if (disc.Length == 0 && placements.File[row] < placements.FileDisciplines.Count)
                disc = placements.FileDisciplines[placements.File[row]];
            if (disc.Length > 0)
                (disciplines[t] ??= new SortedSet<string>(StringComparer.Ordinal)).Add(Intern(disc));

            if (t < batchOf.Length && batchOf[t] >= 0)
            {
                var linear = placements.Matrix[row].Linear * dedup.RowTransform[row].Linear;
                var sx = linear.Column(0).Length;
                var sy = linear.Column(1).Length;
                var sz = linear.Column(2).Length;
                var ext = extents[t];
                var wx = sx * ext.X;
                var wy = sy * ext.Y;
                var wz = sz * ext.Z;
                var dw = Math.Sqrt(wx * wx + wy * wy + wz * wz);

                ref var st = ref scaleStats[t];
                if (!st.HasPlacements)
                {
                    st.HasPlacements = true;
                    st.ScaleMaxX = sx;
                    st.ScaleMaxY = sy;
                    st.ScaleMaxZ = sz;
                    st.WorldDiagMin = dw;
                    st.WorldDiagMax = dw;
                    st.DiagRatioMinX = double.PositiveInfinity;
                    st.DiagRatioMinY = double.PositiveInfinity;
                    st.DiagRatioMinZ = double.PositiveInfinity;
                }
                else
                {
                    if (sx > st.ScaleMaxX) st.ScaleMaxX = sx;
                    if (sy > st.ScaleMaxY) st.ScaleMaxY = sy;
                    if (sz > st.ScaleMaxZ) st.ScaleMaxZ = sz;
                    if (dw < st.WorldDiagMin) st.WorldDiagMin = dw;
                    if (dw > st.WorldDiagMax) st.WorldDiagMax = dw;
                }
                if (sx > 0.0)
                {
                    var r = dw / sx;
                    if (!st.HasDiagRatioX || r < st.DiagRatioMinX)
                    {
                        st.DiagRatioMinX = r;
                        st.HasDiagRatioX = true;
                    }
                }
                if (sy > 0.0)
                {
                    var r = dw / sy;
                    if (!st.HasDiagRatioY || r < st.DiagRatioMinY)
                    {
                        st.DiagRatioMinY = r;
                        st.HasDiagRatioY = true;
                    }
                }
                if (sz > 0.0)
                {
                    var r = dw / sz;
                    if (!st.HasDiagRatioZ || r < st.DiagRatioMinZ)
                    {
                        st.DiagRatioMinZ = r;
                        st.HasDiagRatioZ = true;
                    }
                }
                if (scaleSamples[t] is { } samples)
                    samples[sampleCursor[t]++] = new Vec3(sx, sy, sz);
            }

            if (sampleRefs != null && t < batchOf.Length && batchOf[t] >= 0)
            {
                var refs = sampleRefs[t];
                if (refs == null || refs.Count < maxRefsPerTemplate)
                {
                    var srcId = fieldCount > CompactCsv.SourceId ? CompactCsv.Text(line[scratch[CompactCsv.SourceId]]).Trim() : "";
                    var srcObjId = fieldCount > CompactCsv.SourceObjectId ? CompactCsv.Text(line[scratch[CompactCsv.SourceObjectId]]).Trim() : "";
                    if (srcId.Length > 0 && srcObjId.Length > 0)
                    {
                        srcId = Intern(srcId);
                        refs ??= sampleRefs[t] = new List<(string, string)>(maxRefsPerTemplate);
                        var duplicate = false;
                        for (var k = 0; k < refs.Count; k++)
                        {
                            if (refs[k].SourceId == srcId && refs[k].SourceObjectId == srcObjId)
                            {
                                duplicate = true;
                                break;
                            }
                        }
                        if (!duplicate)
                            refs.Add((srcId, srcObjId));
                    }
                }
            }
        }

        for (var t = 0; t < templateCount; t++)
        {
            if (scaleStats[t].HasPlacements && scaleSamples[t] == null)
            {
                ref var st = ref scaleStats[t];
                st.ScaleP999X = st.ScaleMaxX;
                st.ScaleP999Y = st.ScaleMaxY;
                st.ScaleP999Z = st.ScaleMaxZ;
                st.DiagRatioP001X = st.DiagRatioMinX;
                st.DiagRatioP001Y = st.DiagRatioMinY;
                st.DiagRatioP001Z = st.DiagRatioMinZ;
            }
        }

        if (percentileTemplates.Count > 0)
        {
            Parallel.ForEach(
                percentileTemplates,
                new ParallelOptions { MaxDegreeOfParallelism = threads },
                t =>
                {
                    var samples = scaleSamples[t]!;
                    var n = samples.Length;
                    var ext = extents[t];
                    var kScale = n / 1000;
                    var buf = new double[n];

                    for (var i = 0; i < n; i++) buf[i] = samples[i].X;
                    Array.Sort(buf);
                    var p999X = buf[n - 1 - kScale];

                    for (var i = 0; i < n; i++) buf[i] = samples[i].Y;
                    Array.Sort(buf);
                    var p999Y = buf[n - 1 - kScale];

                    for (var i = 0; i < n; i++) buf[i] = samples[i].Z;
                    Array.Sort(buf);
                    var p999Z = buf[n - 1 - kScale];

                    var dws = new double[n];
                    for (var i = 0; i < n; i++)
                    {
                        var wx = samples[i].X * ext.X;
                        var wy = samples[i].Y * ext.Y;
                        var wz = samples[i].Z * ext.Z;
                        dws[i] = Math.Sqrt(wx * wx + wy * wy + wz * wz);
                    }

                    var p001X = double.PositiveInfinity;
                    var p001Y = double.PositiveInfinity;
                    var p001Z = double.PositiveInfinity;

                    var m = 0;
                    for (var i = 0; i < n; i++) if (samples[i].X > 0.0) buf[m++] = dws[i] / samples[i].X;
                    if (m > 0) { Array.Sort(buf, 0, m); p001X = buf[m / 1000]; }

                    m = 0;
                    for (var i = 0; i < n; i++) if (samples[i].Y > 0.0) buf[m++] = dws[i] / samples[i].Y;
                    if (m > 0) { Array.Sort(buf, 0, m); p001Y = buf[m / 1000]; }

                    m = 0;
                    for (var i = 0; i < n; i++) if (samples[i].Z > 0.0) buf[m++] = dws[i] / samples[i].Z;
                    if (m > 0) { Array.Sort(buf, 0, m); p001Z = buf[m / 1000]; }

                    var outliers = 0;
                    for (var i = 0; i < n; i++)
                    {
                        var s = samples[i];
                        var dw = dws[i];
                        if (s.X > p999X || s.Y > p999Y || s.Z > p999Z
                            || (s.X > 0.0 && dw / s.X < p001X)
                            || (s.Y > 0.0 && dw / s.Y < p001Y)
                            || (s.Z > 0.0 && dw / s.Z < p001Z))
                        {
                            outliers++;
                        }
                    }

                    scaleStats[t].ScaleP999X = p999X;
                    scaleStats[t].ScaleP999Y = p999Y;
                    scaleStats[t].ScaleP999Z = p999Z;
                    scaleStats[t].DiagRatioP001X = p001X;
                    scaleStats[t].DiagRatioP001Y = p001Y;
                    scaleStats[t].DiagRatioP001Z = p001Z;
                    scaleStats[t].OutlierPlacements = outliers;
                    scaleSamples[t] = null;
                }
            );
        }

        List<string>?[]? sampleNames = null;
        if (sampleRefs != null)
        {
            var oidsBySource = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            for (var t = 0; t < templateCount; t++)
            {
                var refs = sampleRefs[t];
                if (refs == null)
                    continue;
                foreach (var (srcId, srcObjId) in refs)
                {
                    if (!oidsBySource.TryGetValue(srcId, out var set))
                        oidsBySource[srcId] = set = new HashSet<string>(StringComparer.Ordinal);
                    set.Add(srcObjId);
                }
            }

            var resolvedBySource = new ConcurrentDictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            Parallel.ForEach(
                oidsBySource,
                new ParallelOptions { MaxDegreeOfParallelism = threads },
                kvp =>
                {
                    var jsonlPath = Path.Combine(metadataFolder!, kvp.Key + ".jsonl");
                    if (File.Exists(jsonlPath))
                        resolvedBySource[kvp.Key] = LookupMetadataDisplayNames(jsonlPath, kvp.Value);
                }
            );

            sampleNames = new List<string>?[templateCount];
            var namedTemplates = 0;
            for (var t = 0; t < templateCount; t++)
            {
                var refs = sampleRefs[t];
                if (refs == null)
                    continue;
                List<string>? names = null;
                foreach (var (srcId, srcObjId) in refs)
                {
                    if (!resolvedBySource.TryGetValue(srcId, out var map) || !map.TryGetValue(srcObjId, out var name) || name.Length == 0)
                        continue;
                    names ??= new List<string>(maxSampleNames);
                    if (!names.Contains(name, StringComparer.Ordinal))
                    {
                        names.Add(name);
                        if (names.Count >= maxSampleNames)
                            break;
                    }
                }
                if (names is { Count: > 0 })
                {
                    sampleNames[t] = names;
                    namedTemplates++;
                }
            }
            var totalBatched = byBatch.Sum(b => b.Count);
            log?.Invoke($"  sidecars: {resolvedBySource.Count:N0} metadata source(s), {namedTemplates:N0}/{totalBatched:N0} template(s) with sample names");
        }

        Parallel.For(
            0,
            batches,
            new ParallelOptions { MaxDegreeOfParallelism = threads },
            batch => WriteTemplateSidecar(
                Path.Combine(output, Stem(group, batch) + ".templates.csv"),
                byBatch[batch],
                dedup,
                disciplines,
                sampleNames,
                useCounts,
                scaleStats
            )
        );
    }

    private static void WriteTemplateSidecar(
        string path,
        List<int> templateIndices,
        DedupResult dedup,
        SortedSet<string>?[] disciplines,
        List<string>?[]? sampleNames,
        int[] useCounts,
        TemplateScaleStats[] scaleStats
    )
    {
        var temporary = path + ".tmp";
        using (var writer = new StreamWriter(temporary, false, Utf8, 1 << 16) { NewLine = "\n" })
        {
            writer.Write(TemplateSidecarHeader + "\n");
            foreach (var t in templateIndices)
            {
                var id = CompactCsv.Quote(dedup.Templates[t].Id);
                var disc = disciplines[t] is { Count: > 0 } d ? CompactCsv.Quote(string.Join('|', d)) : "";
                var names = sampleNames?[t] is { Count: > 0 } n ? CompactCsv.Quote(string.Join('|', n)) : "";
                ref readonly var st = ref scaleStats[t];
                if (!st.HasPlacements)
                {
                    writer.Write($"{id},{disc},{names},{useCounts[t]},,,,,,,,,,,,,,,\n");
                    continue;
                }
                var drMinX = st.HasDiagRatioX ? CompactCsv.Format(st.DiagRatioMinX) : "";
                var drMinY = st.HasDiagRatioY ? CompactCsv.Format(st.DiagRatioMinY) : "";
                var drMinZ = st.HasDiagRatioZ ? CompactCsv.Format(st.DiagRatioMinZ) : "";
                var drP001X = st.HasDiagRatioX ? CompactCsv.Format(st.DiagRatioP001X) : "";
                var drP001Y = st.HasDiagRatioY ? CompactCsv.Format(st.DiagRatioP001Y) : "";
                var drP001Z = st.HasDiagRatioZ ? CompactCsv.Format(st.DiagRatioP001Z) : "";
                writer.Write(
                    $"{id},{disc},{names},{useCounts[t]},"
                    + $"{CompactCsv.Format(st.ScaleMaxX)},{CompactCsv.Format(st.ScaleMaxY)},{CompactCsv.Format(st.ScaleMaxZ)},"
                    + $"{drMinX},{drMinY},{drMinZ},"
                    + $"{CompactCsv.Format(st.WorldDiagMin)},{CompactCsv.Format(st.WorldDiagMax)},"
                    + $"{CompactCsv.Format(st.ScaleP999X)},{CompactCsv.Format(st.ScaleP999Y)},{CompactCsv.Format(st.ScaleP999Z)},"
                    + $"{drP001X},{drP001Y},{drP001Z},{st.OutlierPlacements}\n"
                );
            }
        }
        File.Move(temporary, path, true);
    }

    /// <summary>Two-pass bounded-memory lookup of <c>sourceObjectId -&gt; displayName</c> in one <c>0_Metadata</c> jsonl.</summary>
    internal static Dictionary<string, string> LookupMetadataDisplayNames(string jsonlPath, HashSet<string> wantedObjectIds)
    {
        if (wantedObjectIds.Count == 0 || !File.Exists(jsonlPath))
            return [];

        var oidToNode = new Dictionary<string, long>(StringComparer.Ordinal);
        using (var reader = new StreamReader(jsonlPath, Utf8, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 16))
        {
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0 || line.StartsWith("{\"recordType\":\"node\"", StringComparison.Ordinal))
                    continue;
                if (line.StartsWith("{\"recordType\":\"object\"", StringComparison.Ordinal))
                {
                    var quickOid = ExtractUnescapedQuotedField(line, "\"sourceObjectId\":\"");
                    if (quickOid != null && !wantedObjectIds.Contains(quickOid))
                        continue;
                    if (TryParseObjectRecord(line, out var oid, out var nodeId) && wantedObjectIds.Contains(oid))
                    {
                        oidToNode.TryAdd(oid, nodeId);
                        if (oidToNode.Count == wantedObjectIds.Count)
                            break;
                    }
                    continue;
                }
                if (line.Contains("\"object\"", StringComparison.Ordinal)
                    && TryParseObjectRecord(line, out var fallbackOid, out var fallbackNodeId)
                    && wantedObjectIds.Contains(fallbackOid))
                {
                    oidToNode.TryAdd(fallbackOid, fallbackNodeId);
                    if (oidToNode.Count == wantedObjectIds.Count)
                        break;
                }
            }
        }

        if (oidToNode.Count == 0)
            return [];

        var wantedNodes = new HashSet<long>(oidToNode.Values);
        var nodeNames = new Dictionary<long, string>(wantedNodes.Count);
        using (var reader = new StreamReader(jsonlPath, Utf8, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 16))
        {
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0 || line.StartsWith("{\"recordType\":\"object\"", StringComparison.Ordinal))
                    continue;
                if (line.StartsWith("{\"recordType\":\"node\"", StringComparison.Ordinal))
                {
                    var quickNid = ExtractLongField(line, "\"nodeId\":");
                    if (quickNid.HasValue && !wantedNodes.Contains(quickNid.Value))
                        continue;
                    if (TryParseNodeDisplayName(line, out var nid, out var displayName) && wantedNodes.Contains(nid))
                    {
                        nodeNames.TryAdd(nid, displayName);
                        if (nodeNames.Count == wantedNodes.Count)
                            break;
                    }
                    continue;
                }
                if (line.Contains("\"node\"", StringComparison.Ordinal)
                    && TryParseNodeDisplayName(line, out var fallbackNid, out var fallbackName)
                    && wantedNodes.Contains(fallbackNid))
                {
                    nodeNames.TryAdd(fallbackNid, fallbackName);
                    if (nodeNames.Count == wantedNodes.Count)
                        break;
                }
            }
        }

        var result = new Dictionary<string, string>(oidToNode.Count, StringComparer.Ordinal);
        foreach (var (oid, nid) in oidToNode)
        {
            if (nodeNames.TryGetValue(nid, out var name) && name.Length > 0)
                result[oid] = name;
        }
        return result;
    }

    private static string? ExtractUnescapedQuotedField(string line, string needle)
    {
        var start = line.IndexOf(needle, StringComparison.Ordinal);
        if (start < 0)
            return null;
        start += needle.Length;
        var end = line.IndexOf('"', start);
        if (end < 0)
            return null;
        var slice = line.AsSpan(start, end - start);
        return slice.IndexOf('\\') >= 0 ? null : slice.ToString();
    }

    private static long? ExtractLongField(string line, string needle)
    {
        var start = line.IndexOf(needle, StringComparison.Ordinal);
        if (start < 0)
            return null;
        start += needle.Length;
        while (start < line.Length && line[start] == ' ')
            start++;
        var negative = false;
        if (start < line.Length && line[start] == '-')
        {
            negative = true;
            start++;
        }
        long value = 0;
        var digits = 0;
        for (var i = start; i < line.Length && char.IsAsciiDigit(line[i]); i++, digits++)
            value = value * 10 + (line[i] - '0');
        return digits > 0 ? (negative ? -value : value) : null;
    }

    private static bool TryParseObjectRecord(string line, out string sourceObjectId, out long nodeId)
    {
        sourceObjectId = "";
        nodeId = 0;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("recordType", out var rt)
                || rt.ValueKind != JsonValueKind.String
                || rt.GetString() != "object")
                return false;
            if (!root.TryGetProperty("sourceObjectId", out var oidEl) || !root.TryGetProperty("nodeId", out var nidEl))
                return false;
            sourceObjectId = oidEl.ValueKind == JsonValueKind.String ? (oidEl.GetString() ?? "") : oidEl.ToString();
            return sourceObjectId.Length > 0 && nidEl.TryGetInt64(out nodeId);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryParseNodeDisplayName(string line, out long nodeId, out string displayName)
    {
        nodeId = 0;
        displayName = "";
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("recordType", out var rt)
                || rt.ValueKind != JsonValueKind.String
                || rt.GetString() != "node")
                return false;
            if (!root.TryGetProperty("nodeId", out var nidEl) || !nidEl.TryGetInt64(out nodeId))
                return false;
            displayName = DisplayNameFromNode(root);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string DisplayNameFromNode(JsonElement root)
    {
        if (root.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in DisplayNameAttributeKeys)
            {
                if (attrs.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
                {
                    var cleaned = (val.GetString() ?? "").Trim().TrimStart('/');
                    if (cleaned.Length > 0)
                        return cleaned;
                }
            }
        }
        if (root.TryGetProperty("nodeName", out var nodeName) && nodeName.ValueKind == JsonValueKind.String)
        {
            var cleaned = (nodeName.GetString() ?? "").Trim().TrimStart('/');
            if (cleaned.Length > 0)
                return cleaned;
        }
        return "";
    }

    /// <summary>The placement CSV (and manifest) of every batch; a placement goes with its deduplicated template.</summary>
    public static void WritePlacements(
        string output,
        string group,
        SourceSet sources,
        DedupResult dedup,
        CollapseResult collapse,
        int[] batchOf,
        int threads
    )
    {
        var placements = sources.Placements;
        var batches = batchOf.Max() + 1;
        var rowsByBatch = Enumerable.Range(0, batches).Select(_ => new List<int>()).ToArray();
        for (var row = 0; row < placements.Count; row++)
            rowsByBatch[batchOf[dedup.RowTemplate[row]]].Add(row);
        Parallel.For(
            0,
            batches,
            new ParallelOptions { MaxDegreeOfParallelism = threads },
            batch => WriteCsv(Path.Combine(output, Stem(group, batch) + ".csv"), rowsByBatch[batch], sources, dedup, collapse)
        );
    }

    /// <summary>Canonical deformable meshes and any other template not in a library batch, the variant table and ProxyLOD output.</summary>
    public static void WriteShared(string output, DedupResult dedup, int[] batchOf, CollapseResult collapse, ProxyResult? proxy, GroupResult? groups = null)
    {
        var shared = Enumerable.Range(0, dedup.Templates.Count)
            .Where(t => t >= batchOf.Length || batchOf[t] < 0)
            .Select(t => dedup.Templates[t])
            .OrderBy(t => t.Id, StringComparer.Ordinal)
            .ToList();
        WriteCanonical(Path.Combine(output, CanonicalObj), shared);
        WriteVariants(Path.Combine(output, VariantsCsv), collapse.Variants);
        if (proxy != null)
        {
            WriteProxyTables(Path.Combine(output, ProxyStem), proxy, groups);
            WriteProxyMeshes(Path.Combine(output, ProxyMeshesObj));
        }
    }

    private static void WriteLibrary(string path, IEnumerable<FinalTemplate> templates)
    {
        var temporary = path + ".tmp";
        using (var writer = new StreamWriter(temporary, false, Utf8, 1 << 20) { NewLine = "\n" })
        {
            writer.Write("# Deduplicated RVM remains templates\n");
            var offset = 1;
            foreach (var template in templates)
            {
                var name = "template_" + template.Id;
                writer.Write($"o {name}\ng {name}\n");
                foreach (var v in template.Vertices)
                {
                    var o = ObjReader.RvmToObj(v);
                    writer.Write($"v {CompactCsv.Format(o.X)} {CompactCsv.Format(o.Y)} {CompactCsv.Format(o.Z)}\n");
                }
                for (var t = 0; t < template.Triangles.Length; t += 3)
                    writer.Write($"f {template.Triangles[t] + offset} {template.Triangles[t + 1] + offset} {template.Triangles[t + 2] + offset}\n");
                offset += template.Vertices.Length;
            }
        }
        File.Move(temporary, path, true);
    }

    /// <summary>
    /// Templates outside the library batches: canonical deformable meshes, welded, with placeholder
    /// normals (the variant material shades them), and any other template without normals.
    /// </summary>
    private static void WriteCanonical(string path, IEnumerable<FinalTemplate> templates)
    {
        using var writer = new StreamWriter(path, false, Utf8) { NewLine = "\n" };
        writer.Write("# Canonical deformable templates (t-deform-*) and templates added after the library pass\n");
        int vertexOffset = 1, normalOffset = 1;
        foreach (var template in templates)
        {
            var name = "template_" + template.Id;
            writer.Write($"o {name}\ng {name}\n");
            var obj = template.Vertices.Select(ObjReader.RvmToObj).ToArray();
            foreach (var o in obj)
                writer.Write($"v {CompactCsv.Format(o.X)} {CompactCsv.Format(o.Y)} {CompactCsv.Format(o.Z)}\n");
            var deformable = DeformableTemplates.ParseTemplateId(template.Id) != null;
            if (deformable)
            {
                foreach (var o in obj)
                {
                    var n = o / o.Length;
                    writer.Write($"vn {Fixed6(n.X)} {Fixed6(n.Y)} {Fixed6(n.Z)}\n");
                }
                writer.Write("s 1\n");
            }
            for (var t = 0; t < template.Triangles.Length; t += 3)
            {
                int a = template.Triangles[t], b = template.Triangles[t + 1], c = template.Triangles[t + 2];
                if (deformable)
                    writer.Write($"f {a + vertexOffset}//{a + normalOffset} {b + vertexOffset}//{b + normalOffset} {c + vertexOffset}//{c + normalOffset}\n");
                else
                    writer.Write($"f {a + vertexOffset} {b + vertexOffset} {c + vertexOffset}\n");
            }
            vertexOffset += template.Vertices.Length;
            if (deformable)
                normalOffset += template.Vertices.Length;
        }
    }

    private static string Fixed6(double value) => (value + 0.0).ToString("F6", CultureInfo.InvariantCulture);

    private static void WriteVariants(string path, IDictionary<string, DeformFit> variants)
    {
        using var writer = new StreamWriter(path, false, Utf8) { NewLine = "\n" };
        writer.Write("variantId,templateId,kind,segments,caps," + string.Join(',', Enumerable.Range(0, DeformableTemplates.VariantFloats).Select(i => $"v{i}")) + "\n");
        foreach (var (id, fit) in variants)
            writer.Write($"{id},{fit.TemplateId},{fit.Kind},{fit.Segments},{fit.Caps}," + string.Join(',', fit.Variant.Select(CompactCsv.Format)) + "\n");
    }

    private static void WriteCsv(string path, List<int> rows, SourceSet sources, DedupResult dedup, CollapseResult collapse)
    {
        var placements = sources.Placements;
        Span<Range> scratch = stackalloc Range[CompactCsv.Columns.Length + 1];
        var keys = new (int Row, int IdLength)[rows.Count];
        for (var i = 0; i < rows.Count; i++)
            keys[i] = (rows[i], placements.Line(rows[i]).IndexOf((byte)','));
        Array.Sort(keys, (a, b) => placements.Line(a.Row)[..a.IdLength].SequenceCompareTo(placements.Line(b.Row)[..b.IdLength]));

        var sourceIds = new SortedSet<string>(StringComparer.Ordinal);
        var lastSource = Array.Empty<byte>();
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            stream.Write(Utf8.GetBytes(CompactCsv.HeaderLine(true) + "\n"));
            var row = new RowBuilder();
            Span<double> values = stackalloc double[16];
            foreach (var (index, _) in keys)
            {
                var line = placements.Line(index);
                CompactCsv.Split(line, scratch);
                var t = dedup.RowTemplate[index];
                var matrix = placements.Matrix[index] * dedup.RowTransform[index];
                var output = dedup.Templates[t];
                var variant = "";
                Vec3 localMin, localMax;
                if (collapse.Plans.TryGetValue(t, out var plan))
                {
                    matrix *= plan.Frame;
                    output = dedup.Templates[plan.OutputTemplate];
                    variant = plan.VariantId;
                    localMin = plan.LocalMin;
                    localMax = plan.LocalMax;
                }
                else
                {
                    localMin = -output.HalfExtents;
                    localMax = output.HalfExtents;
                }
                if (output.IsUnitCube)
                    matrix = Decomposition.ProperBox(matrix);

                row.Clear();
                row.Bytes(line[scratch[CompactCsv.InstanceId]]).Comma();
                row.Ascii(output.Id).Comma();
                row.Bytes(line[scratch[CompactCsv.Kind]]).Comma();
                row.Ascii("CrossFileRemainsDeduplicator").Comma();
                for (var c = 0; c < 4; c++)
                    row.Bytes(line[scratch[CompactCsv.ColorFirst + c]]).Comma();
                var l = matrix.Linear;
                values[0] = l.M00;
                values[1] = l.M10;
                values[2] = l.M20;
                values[3] = 0;
                values[4] = l.M01;
                values[5] = l.M11;
                values[6] = l.M21;
                values[7] = 0;
                values[8] = l.M02;
                values[9] = l.M12;
                values[10] = l.M22;
                values[11] = 0;
                values[12] = matrix.Translation.X;
                values[13] = matrix.Translation.Y;
                values[14] = matrix.Translation.Z;
                values[15] = 1;
                foreach (var value in values)
                    row.Number(value).Comma();
                if (Decomposition.Decompose(matrix) is { } parts)
                {
                    row.Number(parts.Translation.X).Comma().Number(parts.Translation.Y).Comma().Number(parts.Translation.Z).Comma();
                    row.Number(parts.Rotation.X).Comma().Number(parts.Rotation.Y).Comma().Number(parts.Rotation.Z).Comma().Number(parts.Rotation.W).Comma();
                    row.Number(parts.Scale.X).Comma().Number(parts.Scale.Y).Comma().Number(parts.Scale.Z).Comma().Ascii("true").Comma();
                }
                else
                {
                    row.Ascii(",,,,,,,,,,false,");
                }
                row.Number(localMin.X).Comma().Number(localMin.Y).Comma().Number(localMin.Z).Comma();
                row.Number(localMax.X).Comma().Number(localMax.Y).Comma().Number(localMax.Z).Comma();
                for (var c = CompactCsv.WorldFirst; c < CompactCsv.Columns.Length; c++)
                    row.Bytes(line[scratch[c]]).Comma();
                row.Ascii(variant).Newline();
                stream.Write(row.Written);

                var source = line[scratch[CompactCsv.SourceId]];
                if (!source.SequenceEqual(lastSource))
                {
                    lastSource = source.ToArray();
                    sourceIds.Add(CompactCsv.Text(source));
                }
            }
        }
        File.Move(temporary, path, true);
        var manifest = new Dictionary<string, object>
        {
            ["schemaVersion"] = 1,
            ["format"] = "RvmCompactInstances",
            ["complete"] = true,
            ["runId"] = sources.RunId,
            ["instanceCount"] = rows.Count,
            ["sourceIds"] = sourceIds.ToArray(),
            ["units"] = "metres",
            ["matrixConvention"] = "System.Numerics row-vector",
        };
        File.WriteAllText(path + ".manifest.json", JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), Utf8);
    }

    /// <summary>One output CSV line assembled as UTF-8 bytes.</summary>
    private sealed class RowBuilder
    {
        private byte[] _buffer = new byte[4096];
        private int _length;

        public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _length);

        public void Clear() => _length = 0;

        private Span<byte> Reserve(int count)
        {
            if (_length + count > _buffer.Length)
                Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + count));
            return _buffer.AsSpan(_length);
        }

        public RowBuilder Bytes(ReadOnlySpan<byte> bytes)
        {
            bytes.CopyTo(Reserve(bytes.Length));
            _length += bytes.Length;
            return this;
        }

        public RowBuilder Ascii(string text)
        {
            var span = Reserve(text.Length);
            for (var i = 0; i < text.Length; i++)
                span[i] = (byte)text[i];
            _length += text.Length;
            return this;
        }

        public RowBuilder Comma()
        {
            Reserve(1)[0] = (byte)',';
            _length++;
            return this;
        }

        public RowBuilder Newline()
        {
            Reserve(1)[0] = (byte)'\n';
            _length++;
            return this;
        }

        public RowBuilder Number(double value)
        {
            _length += CompactCsv.FormatTo(value, Reserve(32));
            return this;
        }
    }

    private static void WriteProxyTables(string stem, ProxyResult proxy, GroupResult? groups)
    {
        string[] rowVector = ["m11", "m12", "m13", "m21", "m22", "m23", "m31", "m32", "m33", "m41", "m42", "m43"];
        using (var writer = new StreamWriter(stem + ".proxy-shapes.csv", false, Utf8) { NewLine = "\n" })
        {
            writer.Write(
                "templateId,variantId," + string.Join(',', rowVector.Select(n => "obbM" + n[1..])) + ","
                    + string.Join(',', Enumerable.Range(1, ProxyFitter.FittedLevels).Select(l => $"errorL{l}")) + ","
                    + string.Join(',', Enumerable.Range(1, ProxyFitter.FittedLevels).Select(l => $"errorMaxL{l}")) + ","
                    + string.Join(',', Enumerable.Range(1, ProxyFitter.FittedLevels).Select(l => $"partsL{l}")) + "\n"
            );
            foreach (var (templateId, variantId, ladder) in proxy.Ladders)
            {
                writer.Write(
                    $"{templateId},{variantId},"
                        + string.Join(',', ladder.Obb.RowVector12().Select(CompactCsv.Format)) + ","
                        + string.Join(',', ladder.Errors.Concat(ladder.ErrorsMax).Select(CompactCsv.Format6)) + ","
                        + string.Join(',', ladder.PartCounts) + "\n"
                );
            }
        }
        using (var writer = new StreamWriter(stem + ".proxy-parts.csv", false, Utf8) { NewLine = "\n" })
        {
            writer.Write("templateId,variantId,level,part,kind," + string.Join(',', rowVector) + ",partVariant\n");
            foreach (var (templateId, variantId, ladder) in proxy.Ladders)
            {
                for (var level = 0; level < ladder.Levels.Length; level++)
                {
                    for (var part = 0; part < ladder.Levels[level].Length; part++)
                    {
                        var p = ladder.Levels[level][part];
                        writer.Write($"{templateId},{variantId},{level + 1},{part},{p.KindName}," + string.Join(',', p.Matrix.RowVector12().Select(CompactCsv.Format)) + $",{p.Variant?.VariantId}\n");
                    }
                }
            }
        }
        // solids for the HLOD fit of templates that stay themselves at L2 (never drawn); see docs/hlod.md
        using (var writer = new StreamWriter(stem + ".proxy-solids.csv", false, Utf8) { NewLine = "\n" })
        {
            writer.Write("templateId,variantId,part,kind," + string.Join(',', rowVector) + "\n");
            foreach (var (templateId, variantId, ladder) in proxy.Ladders)
            {
                for (var part = 0; part < (ladder.Solids?.Length ?? 0); part++)
                {
                    var p = ladder.Solids![part];
                    writer.Write($"{templateId},{variantId},{part},{p.KindName}," + string.Join(',', p.Matrix.RowVector12().Select(CompactCsv.Format)) + "\n");
                }
            }
        }
        // variants of the deformable parts (profile prisms); the sectorJob adds them to its variant table
        var variants = new SortedDictionary<string, DeformFit>(StringComparer.Ordinal);
        foreach (var (_, _, ladder) in proxy.Ladders)
        foreach (var level in ladder.Levels)
        foreach (var p in level)
        {
            if (p.Variant != null)
                variants.TryAdd(p.Variant.VariantId, p.Variant);
        }
        // group stand-ins (world space) and placements whose own stand-in is left out; see docs/proxy-lod.md
        using (var writer = new StreamWriter(stem + ".proxy-groups.csv", false, Utf8) { NewLine = "\n" })
        {
            writer.Write("groupId,ownerInstanceId,level,part,kind," + string.Join(',', rowVector) + ",partVariant,error\n");
            foreach (var group in groups?.Groups ?? [])
            {
                for (var level = 0; level < group.Levels.Length; level++)
                {
                    for (var part = 0; part < (group.Levels[level]?.Length ?? 0); part++)
                    {
                        var p = group.Levels[level]![part];
                        if (p.Variant != null)
                            variants.TryAdd(p.Variant.VariantId, p.Variant);
                        writer.Write(
                            $"{group.Id},{group.Owner},{level + 1},{part},{p.KindName}," + string.Join(',', p.Matrix.RowVector12().Select(CompactCsv.Format))
                                + $",{p.Variant?.VariantId},{CompactCsv.Format6(group.Errors[level])}\n"
                        );
                    }
                }
            }
        }
        using (var writer = new StreamWriter(stem + ".proxy-members.csv", false, Utf8) { NewLine = "\n" })
        {
            writer.Write("instanceId,groupId,dropLevels\n");
            foreach (var group in groups?.Groups ?? [])
            {
                foreach (var member in group.Members)
                    writer.Write($"{member},{group.Id},0\n");
            }
            foreach (var (instanceId, mask) in groups?.Drops ?? [])
                writer.Write($"{instanceId},,{mask}\n");
        }
        WriteVariants(stem + ".proxy.variants.csv", variants);
    }

    private static void WriteProxyMeshes(string path)
    {
        using var writer = new StreamWriter(path, false, Utf8) { NewLine = "\n" };
        writer.Write("# Shared ProxyLOD meshes (t-proxy-*); see EchoVRMeshRunner/docs/proxy-lod.md\n");
        int vertexBase = 1, normalBase = 1;
        foreach (var id in ProxyMeshes.Ids)
        {
            var (vertices, normals, triangles, normalIndex) = ProxyMeshes.Mesh(id);
            writer.Write($"o template_{id}\ng template_{id}\n");
            foreach (var v in vertices.Select(ObjReader.RvmToObj))
                writer.Write($"v {CompactCsv.Format(v.X)} {CompactCsv.Format(v.Y)} {CompactCsv.Format(v.Z)}\n");
            foreach (var n in normals.Select(ObjReader.RvmToObj))
                writer.Write($"vn {Fixed6(n.X)} {Fixed6(n.Y)} {Fixed6(n.Z)}\n");
            writer.Write("s off\n");
            for (var t = 0; t < triangles.Length; t += 3)
            {
                writer.Write(
                    $"f {triangles[t] + vertexBase}//{normalIndex[t] + normalBase} {triangles[t + 1] + vertexBase}//{normalIndex[t + 1] + normalBase} "
                        + $"{triangles[t + 2] + vertexBase}//{normalIndex[t + 2] + normalBase}\n"
                );
            }
            vertexBase += vertices.Length;
            normalBase += normals.Length;
        }
    }
}
