namespace RvmSharp.XRSlicing.Pipeline;

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Geometry;
using IO;

/// <summary>
/// Loads rvmConvert outputs (<c>*.rvm-instances.csv</c> with manifest, inventory and unique OBJ parts)
/// and the facet catalog, resolving template identity the way the remains joiner does: catalog
/// templates win over unique OBJ copies, and one id with different geometry in two sources gets a
/// <c>-v&lt;vertices&gt;</c> suffix.
/// </summary>
public static class SourceLoader
{
    private const string InstancesSuffix = ".rvm-instances.csv";

    private sealed class LoadedSource
    {
        public required string Name { get; init; }

        public required byte[] Bytes { get; init; }

        public required string RunId { get; init; }

        public required List<string> ManifestSources { get; init; }

        public List<(int Start, int Length, string Template, Affine Matrix, float Diagonal)> Rows { get; } = [];

        public Dictionary<string, TriMesh> ObjMeshes { get; } = new(StringComparer.Ordinal);
    }

    public static SourceSet Load(IReadOnlyList<string> folders, string? catalogDirectory, int threads, Action<string> log)
    {
        var csvFiles = folders
            .SelectMany(folder => Directory.GetFiles(folder, "*" + InstancesSuffix))
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToList();
        if (csvFiles.Count == 0)
            throw new InvalidDataException("No *" + InstancesSuffix + " files in " + string.Join(", ", folders));
        var duplicates = csvFiles.GroupBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList();
        if (duplicates.Count > 0)
            throw new InvalidDataException("Source " + duplicates[0].Key + " exists in more than one input folder");
        var catalog = catalogDirectory != null ? new FacetCatalog(catalogDirectory) : null;
        log($"Loading {csvFiles.Count} source(s){(catalog != null ? $", facet catalog with {catalog.Count} template(s)" : "")}");

        var loaded = new LoadedSource[csvFiles.Count];
        Parallel.For(
            0,
            csvFiles.Count,
            new ParallelOptions { MaxDegreeOfParallelism = threads },
            index => loaded[index] = LoadSource(csvFiles[index], catalog)
        );
        return Assemble(loaded, catalog, threads, log);
    }

    private static LoadedSource LoadSource(string csvPath, FacetCatalog? catalog)
    {
        var directory = Path.GetDirectoryName(csvPath)!;
        var name = Path.GetFileName(csvPath)[..^InstancesSuffix.Length];
        var bytes = File.ReadAllBytes(csvPath);
        var (runId, manifestSources, instanceCount) = ReadManifest(csvPath + ".manifest.json");
        var source = new LoadedSource
        {
            Name = name,
            Bytes = bytes,
            RunId = runId,
            ManifestSources = manifestSources,
        };

        var position = 0;
        var header = NextLine(bytes, ref position, out var headerStart, out var headerLength);
        if (!header)
            throw new InvalidDataException("Empty CSV: " + csvPath);
        var headerText = Encoding.UTF8.GetString(bytes, headerStart, headerLength).TrimStart('\uFEFF');
        if (headerText != CompactCsv.HeaderLine(false))
            throw new InvalidDataException("Unexpected compact CSV schema: " + csvPath);
        Span<Range> fields = stackalloc Range[CompactCsv.Columns.Length + 1];
        Span<double> m = stackalloc double[16];
        var templates = new Dictionary<string, string>(StringComparer.Ordinal);
        while (NextLine(bytes, ref position, out var start, out var length))
        {
            if (length == 0)
                continue;
            var line = bytes.AsSpan(start, length);
            if (CompactCsv.Split(line, fields) != CompactCsv.Columns.Length)
                throw new InvalidDataException("CSV column count mismatch in " + csvPath);
            var templateText = Encoding.UTF8.GetString(line[fields[CompactCsv.TemplateId]]);
            if (!templates.TryGetValue(templateText, out var template))
                templates[templateText] = template = templateText;
            for (var i = 0; i < 16; i++)
                m[i] = CompactCsv.Number(line[fields[CompactCsv.MatrixFirst + i]]);
            var matrix = new Affine(new Mat3(m[0], m[4], m[8], m[1], m[5], m[9], m[2], m[6], m[10]), new Vec3(m[12], m[13], m[14]));
            var low = new Vec3(
                CompactCsv.Number(line[fields[CompactCsv.WorldFirst]]),
                CompactCsv.Number(line[fields[CompactCsv.WorldFirst + 1]]),
                CompactCsv.Number(line[fields[CompactCsv.WorldFirst + 2]])
            );
            var high = new Vec3(
                CompactCsv.Number(line[fields[CompactCsv.WorldFirst + 3]]),
                CompactCsv.Number(line[fields[CompactCsv.WorldFirst + 4]]),
                CompactCsv.Number(line[fields[CompactCsv.WorldFirst + 5]])
            );
            source.Rows.Add((start, length, template, matrix, (float)(high - low).Length));
        }
        if (source.Rows.Count != instanceCount)
            throw new InvalidDataException($"Compact CSV row count disagrees with manifest: {csvPath}");

        var aliases = ReadInventoryAliases(Path.Combine(directory, name + ".rvm-inventory.csv"));
        foreach (var part in UniqueParts(directory, name))
        {
            var (objects, _) = ObjReader.Read(part);
            foreach (var obj in objects)
            {
                string id;
                if (obj.Name.StartsWith("template_", StringComparison.Ordinal))
                    id = obj.Name[9..];
                else if (!aliases.TryGetValue(obj.Name, out id!))
                    throw new InvalidDataException($"Expected template object or known inventory alias in {part}: {obj.Name}");
                if (catalog != null && catalog.Contains(id))
                    continue;
                if (!source.ObjMeshes.TryAdd(id, obj.Mesh))
                    throw new InvalidDataException($"Template {id} is defined twice in the unique OBJ parts of {name}");
            }
        }
        return source;
    }

    private static bool NextLine(byte[] bytes, ref int position, out int start, out int length)
    {
        start = position;
        if (position >= bytes.Length)
        {
            length = 0;
            return false;
        }
        var end = Array.IndexOf(bytes, (byte)'\n', position);
        if (end < 0)
            end = bytes.Length;
        position = end + 1;
        length = end - start;
        if (length > 0 && bytes[start + length - 1] == (byte)'\r')
            length--;
        return true;
    }

    private static (string RunId, List<string> Sources, int InstanceCount) ReadManifest(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1
            || root.GetProperty("format").GetString() != "RvmCompactInstances"
            || !root.GetProperty("complete").GetBoolean()
            || root.GetProperty("units").GetString() != "metres"
            || root.GetProperty("matrixConvention").GetString() != "System.Numerics row-vector")
            throw new InvalidDataException("Unsupported or incomplete compact manifest: " + path);
        var runId = root.GetProperty("runId").GetString() ?? "";
        if (!Guid.TryParse(runId, out _))
            throw new InvalidDataException("Invalid run id in " + path);
        var sources = root.GetProperty("sourceIds").EnumerateArray().Select(e => e.GetString() ?? "").ToList();
        return (runId, sources, root.GetProperty("instanceCount").GetInt32());
    }

    private static Dictionary<string, string> ReadInventoryAliases(string path)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(path))
            return aliases;
        var lines = File.ReadAllLines(path);
        if (lines.Length == 0)
            return aliases;
        var header = lines[0].TrimStart('\uFEFF').Split(',');
        var idColumn = Array.IndexOf(header, "id");
        var nameColumn = Array.IndexOf(header, "uniqueObjName");
        if (idColumn < 0 || nameColumn < 0)
            throw new InvalidDataException("Inventory must contain id and uniqueObjName: " + path);
        Span<Range> fields = stackalloc Range[header.Length + 1];
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0)
                continue;
            var bytes = Encoding.UTF8.GetBytes(line);
            var count = CompactCsv.Split(bytes, fields);
            if (count != header.Length)
                throw new InvalidDataException("Inventory column count mismatch in " + path);
            var alias = CompactCsv.Text(bytes.AsSpan()[fields[nameColumn]]);
            if (alias.Length == 0)
                continue;
            var id = CompactCsv.Text(bytes.AsSpan()[fields[idColumn]]);
            if (aliases.TryGetValue(alias, out var existing) && existing != id)
                throw new InvalidDataException($"Ambiguous uniqueObjName {alias} in {path}");
            aliases[alias] = id;
        }
        return aliases;
    }

    /// <summary>The unique OBJ files RvmSharp wrote for a source: base.unique.obj or base.partNN.unique.obj.</summary>
    private static List<string> UniqueParts(string directory, string name)
    {
        var parts = new List<string>();
        var single = Path.Combine(directory, name + ".unique.obj");
        if (File.Exists(single))
            parts.Add(single);
        for (var part = 1; ; part++)
        {
            var path = Path.Combine(directory, $"{name}.part{part:00}.unique.obj");
            if (!File.Exists(path))
                break;
            parts.Add(path);
        }
        return parts;
    }

    private static ulong Signature(TriMesh mesh)
    {
        var hash = 14695981039346656037UL;
        void Mix(ReadOnlySpan<byte> bytes)
        {
            foreach (var b in bytes)
                hash = unchecked((hash ^ b) * 1099511628211UL);
        }
        Mix(MemoryMarshal.AsBytes(mesh.Vertices.AsSpan()));
        Mix(MemoryMarshal.AsBytes(mesh.Triangles.AsSpan()));
        return hash;
    }

    private static SourceSet Assemble(LoadedSource[] sources, FacetCatalog? catalog, int threads, Action<string> log)
    {
        var set = new SourceSet();
        var runs = sources.Select(s => s.RunId).Distinct().ToList();
        if (runs.Count != 1)
            throw new InvalidDataException("Cannot join sources of different RVM runs: " + string.Join(", ", runs));
        set.RunId = runs[0];

        // As in the remains joiner, catalog templates win: unique OBJ copies of catalog ids are dropped.
        var catalogIds = new HashSet<string>(StringComparer.Ordinal);
        if (catalog != null)
        {
            foreach (var source in sources)
            {
                foreach (var id in source.ObjMeshes.Keys.Where(catalog.Contains).ToList())
                    source.ObjMeshes.Remove(id);
                foreach (var row in source.Rows)
                {
                    if (!source.ObjMeshes.ContainsKey(row.Template) && catalog.Contains(row.Template))
                        catalogIds.Add(row.Template);
                }
            }
        }
        var catalogMeshes = catalog?.Read(catalogIds, threads) ?? new Dictionary<string, TriMesh>();

        var variants = new Dictionary<(string Id, int Vertices, ulong Signature), int>();
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        int Resolve(string id, TriMesh mesh, ulong signature)
        {
            var key = (id, mesh.Vertices.Length, signature);
            if (variants.TryGetValue(key, out var index))
                return index;
            var remapped = id;
            if (assigned.Contains(remapped))
            {
                remapped = $"{id}-v{mesh.Vertices.Length}";
                var stem = remapped;
                for (var suffix = 2; assigned.Contains(remapped); suffix++)
                    remapped = $"{stem}-{suffix}";
            }
            assigned.Add(remapped);
            set.Templates.Add(new SourceTemplate(remapped, mesh));
            return variants[key] = set.Templates.Count - 1;
        }

        var total = sources.Sum(s => s.Rows.Count);
        var file = new int[total];
        var start = new int[total];
        var length = new int[total];
        var template = new int[total];
        var matrix = new Affine[total];
        var diagonal = new float[total];
        var count = 0;
        long unresolved = 0;
        var catalogSignatures = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            var fileIndex = set.Placements.Files.Count;
            set.Placements.Files.Add(source.Bytes);
            set.Placements.FileNames.Add(source.Name);
            set.Placements.FileDisciplines.Add(SourceSet.DisciplineOf(source.Name));
            foreach (var id in source.ManifestSources)
                set.SourceIds.Add(id);
            var local = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (id, mesh) in source.ObjMeshes.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                local[id] = Resolve(id, mesh, Signature(mesh));
            foreach (var row in source.Rows)
            {
                if (!local.TryGetValue(row.Template, out var index))
                {
                    if (!catalogMeshes.TryGetValue(row.Template, out var mesh))
                    {
                        unresolved++;
                        continue;
                    }
                    if (!catalogSignatures.TryGetValue(row.Template, out var signature))
                        catalogSignatures[row.Template] = signature = (ulong)catalogSignatures.Count + 1;
                    local[row.Template] = index = Resolve(row.Template, mesh, ~signature);
                }
                file[count] = fileIndex;
                start[count] = row.Start;
                length[count] = row.Length;
                template[count] = index;
                matrix[count] = row.Matrix;
                diagonal[count] = row.Diagonal;
                count++;
            }
            source.Rows.Clear();
            source.Rows.TrimExcess();
        }
        set.Placements.Set(count, file[..count], start[..count], length[..count], template[..count], matrix[..count], diagonal[..count]);
        set.UnresolvedRows = unresolved;
        log(
            $"Loaded {count:N0} placement(s) of {set.Templates.Count:N0} template(s) ({catalogIds.Count:N0} from the facet catalog), "
                + $"run {set.RunId}{(unresolved > 0 ? $"; {unresolved:N0} row(s) without a template were dropped" : "")}"
        );
        return set;
    }
}
