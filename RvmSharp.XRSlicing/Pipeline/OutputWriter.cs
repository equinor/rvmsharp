namespace RvmSharp.XRSlicing.Pipeline;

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
