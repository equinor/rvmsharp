namespace RvmSharp.XRSlicing.Pipeline;

using Geometry;

/// <summary>A template as loaded from the rvmConvert outputs (RVM template-local axes).</summary>
public sealed class SourceTemplate(string id, TriMesh mesh)
{
    public string Id { get; } = id;

    public TriMesh Mesh { get; } = mesh;
}

/// <summary>
/// Every placement of the run, kept as its original compact CSV line plus the parsed column-vector
/// matrix; fields that later stages change are rewritten on output, the rest is copied verbatim.
/// </summary>
public sealed class PlacementStore
{
    public List<byte[]> Files { get; } = [];

    /// <summary>Discipline group of each file (the source name's <c>AREA-DISCIPLINE</c> part).</summary>
    public List<string> FileDisciplines { get; } = [];

    public List<string> FileNames { get; } = [];

    public int Count { get; private set; }

    public int[] File { get; private set; } = [];

    public int[] Start { get; private set; } = [];

    public int[] Length { get; private set; } = [];

    /// <summary>Index into <see cref="SourceSet.Templates"/>.</summary>
    public int[] Template { get; private set; } = [];

    public Affine[] Matrix { get; private set; } = [];

    /// <summary>Diagonal of the placement's world bounds (worldMin..worldMax columns).</summary>
    public float[] WorldDiagonal { get; private set; } = [];

    internal void Set(int count, int[] file, int[] start, int[] length, int[] template, Affine[] matrix, float[] diagonal)
    {
        Count = count;
        File = file;
        Start = start;
        Length = length;
        Template = template;
        Matrix = matrix;
        WorldDiagonal = diagonal;
    }

    public ReadOnlySpan<byte> Line(int row) => Files[File[row]].AsSpan(Start[row], Length[row]);
}

/// <summary>The loaded sources: templates, placements and the shared run identity.</summary>
public sealed class SourceSet
{
    public List<SourceTemplate> Templates { get; } = [];

    public PlacementStore Placements { get; } = new();

    public string RunId { get; set; } = "";

    public SortedSet<string> SourceIds { get; } = new(StringComparer.Ordinal);

    /// <summary>Rows whose template is neither in the source's unique OBJ nor in the facet catalog (the joiner drops them too).</summary>
    public long UnresolvedRows { get; set; }

    /// <summary>Discipline group of a source name: <c>AREA-DISCIPLINE[-...|.…]</c> gives DISCIPLINE.</summary>
    public static string DisciplineOf(string sourceName)
    {
        var firstDash = sourceName.IndexOf('-');
        if (firstDash <= 0)
            throw new InvalidDataException("Source name must follow AREA-DISCIPLINE...: " + sourceName);
        var rest = sourceName[(firstDash + 1)..];
        var end = rest.IndexOfAny(['-', '.']);
        var discipline = end < 0 ? rest : rest[..end];
        if (discipline.Length == 0)
            throw new InvalidDataException("Source name has an empty discipline: " + sourceName);
        return discipline;
    }
}
