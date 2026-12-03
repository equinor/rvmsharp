namespace RvmSharp.XRSlicing.Pipeline;

using System.Text;
using Geometry;

/// <summary>
/// What the <c>library</c> phase hands to the <c>finish</c> phase across the Blender optimiser: the
/// deduplicated templates (without meshes, which the optimiser rewrites) and each placement's final
/// template and composed map. Placements are matched by order and a signature of their source rows.
/// </summary>
public sealed class PipelineState
{
    private const uint Magic = 0x4C535258; // "XRSL"
    private const int Version = 1;
    public const string FileName = "xrslicing-state.bin";

    public required string RunId { get; init; }

    public required ulong RowSignature { get; init; }

    public required List<(string Id, Vec3 HalfExtents, bool IsUnitCube, int Batch)> Templates { get; init; }

    public required int[] RowTemplate { get; init; }

    public required Affine[] RowTransform { get; init; }

    /// <summary>A hash of every placement's source file and position, in order.</summary>
    public static ulong Signature(PlacementStore placements)
    {
        var hash = 14695981039346656037UL;
        void Mix(ulong value)
        {
            for (var i = 0; i < 8; i++)
                hash = unchecked((hash ^ ((value >> (i * 8)) & 0xFF)) * 1099511628211UL);
        }
        foreach (var name in placements.FileNames)
        {
            foreach (var c in name)
                Mix(c);
        }
        for (var row = 0; row < placements.Count; row++)
        {
            Mix((ulong)placements.File[row]);
            Mix((ulong)placements.Start[row]);
        }
        return hash;
    }

    public void Save(string path)
    {
        var temporary = path + ".tmp";
        using (var writer = new BinaryWriter(File.Create(temporary), Encoding.UTF8))
        {
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(RunId);
            writer.Write(RowSignature);
            writer.Write(Templates.Count);
            foreach (var (id, half, unitCube, batch) in Templates)
            {
                writer.Write(id);
                Write(writer, half);
                writer.Write(unitCube);
                writer.Write(batch);
            }
            writer.Write(RowTemplate.Length);
            for (var row = 0; row < RowTemplate.Length; row++)
            {
                writer.Write(RowTemplate[row]);
                var m = RowTransform[row];
                foreach (var value in m.Linear.Ravel())
                    writer.Write(value);
                Write(writer, m.Translation);
            }
        }
        File.Move(temporary, path, true);
    }

    public static PipelineState Load(string path)
    {
        using var reader = new BinaryReader(new BufferedStream(File.OpenRead(path), 1 << 20), Encoding.UTF8);
        if (reader.ReadUInt32() != Magic || reader.ReadInt32() != Version)
            throw new InvalidDataException("Not an XRSlicing state file: " + path);
        var runId = reader.ReadString();
        var signature = reader.ReadUInt64();
        var templateCount = reader.ReadInt32();
        var templates = new List<(string, Vec3, bool, int)>(templateCount);
        for (var i = 0; i < templateCount; i++)
            templates.Add((reader.ReadString(), Read(reader), reader.ReadBoolean(), reader.ReadInt32()));
        var rows = reader.ReadInt32();
        var rowTemplate = new int[rows];
        var rowTransform = new Affine[rows];
        for (var row = 0; row < rows; row++)
        {
            rowTemplate[row] = reader.ReadInt32();
            var m = new double[9];
            for (var i = 0; i < 9; i++)
                m[i] = reader.ReadDouble();
            rowTransform[row] = new Affine(new Mat3(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8]), Read(reader));
        }
        return new PipelineState
        {
            RunId = runId,
            RowSignature = signature,
            Templates = templates,
            RowTemplate = rowTemplate,
            RowTransform = rowTransform,
        };
    }

    private static void Write(BinaryWriter writer, Vec3 v)
    {
        writer.Write(v.X);
        writer.Write(v.Y);
        writer.Write(v.Z);
    }

    private static Vec3 Read(BinaryReader reader) => new(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());
}
