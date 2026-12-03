namespace RvmSharp.XRSlicing.IO;

using Geometry;

/// <summary>
/// Read access to RvmSharp's facet catalog (<c>facet-templates.idx</c> / <c>.bin</c>): shared templates
/// stored once as float32 positions and normals (RVM axes) and uint32 indices.
/// </summary>
public sealed class FacetCatalog
{
    private readonly string _dataPath;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private readonly record struct Entry(long Offset, int VertexCount, int IndexCount);

    public FacetCatalog(string directory)
    {
        _dataPath = Path.Combine(directory, "facet-templates.bin");
        var indexPath = Path.Combine(directory, "facet-templates.idx");
        using var reader = new BinaryReader(File.OpenRead(indexPath));
        var magic = reader.ReadUInt32();
        var version = reader.ReadInt32();
        var count = reader.ReadInt32();
        if (magic != 0x49544652u || version != 1 || count < 0)
            throw new InvalidDataException("Unsupported facet catalog index: " + indexPath);
        for (var i = 0; i < count; i++)
        {
            var key = reader.ReadBytes(32);
            var entry = new Entry(reader.ReadInt64(), reader.ReadInt32(), reader.ReadInt32());
            if (entry.VertexCount < 0 || entry.IndexCount < 0 || entry.IndexCount % 3 != 0)
                throw new InvalidDataException("Corrupt facet catalog index: " + indexPath);
            _entries["t-" + Convert.ToHexStringLower(key)] = entry;
        }
    }

    public int Count => _entries.Count;

    public bool Contains(string templateId) => _entries.ContainsKey(templateId);

    /// <summary>Reads the given templates (RVM axes); each worker opens its own stream.</summary>
    public Dictionary<string, TriMesh> Read(IReadOnlyCollection<string> templateIds, int threads)
    {
        var ids = templateIds.Where(_entries.ContainsKey).OrderBy(id => _entries[id].Offset).ToArray();
        var result = new TriMesh[ids.Length];
        var chunks = Partitioner(ids.Length, Math.Max(1, threads));
        Parallel.ForEach(
            chunks,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) },
            range =>
            {
                using var stream = new FileStream(_dataPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                using var reader = new BinaryReader(stream);
                for (var i = range.Start; i < range.End; i++)
                {
                    var entry = _entries[ids[i]];
                    stream.Seek(entry.Offset, SeekOrigin.Begin);
                    var vertices = new Vec3[entry.VertexCount];
                    // the joiner wrote catalog templates rounded to six decimals; the Python stages read those
                    for (var v = 0; v < entry.VertexCount; v++)
                        vertices[v] = new Vec3(Round6(reader.ReadSingle()), Round6(reader.ReadSingle()), Round6(reader.ReadSingle()));
                    stream.Seek((long)entry.VertexCount * 12, SeekOrigin.Current); // normals
                    var triangles = new int[entry.IndexCount];
                    for (var t = 0; t < entry.IndexCount; t += 3)
                    {
                        // RvmSharp's OBJ export (and the joiner) write corner order (1, 2, 0)
                        var a = (int)reader.ReadUInt32();
                        var b = (int)reader.ReadUInt32();
                        var c = (int)reader.ReadUInt32();
                        if (a >= entry.VertexCount || b >= entry.VertexCount || c >= entry.VertexCount)
                            throw new InvalidDataException("Corrupt facet catalog template " + ids[i]);
                        triangles[t] = b;
                        triangles[t + 1] = c;
                        triangles[t + 2] = a;
                    }
                    result[i] = new TriMesh(vertices, triangles);
                }
            }
        );
        var map = new Dictionary<string, TriMesh>(ids.Length, StringComparer.Ordinal);
        for (var i = 0; i < ids.Length; i++)
            map[ids[i]] = result[i];
        return map;
    }

    private static double Round6(float value) => Math.Round(value * 1e6, MidpointRounding.AwayFromZero) / 1e6;

    private static IEnumerable<(int Start, int End)> Partitioner(int count, int parts)
    {
        var size = Math.Max(1, (count + parts - 1) / parts);
        for (var start = 0; start < count; start += size)
            yield return (start, Math.Min(count, start + size));
    }
}
