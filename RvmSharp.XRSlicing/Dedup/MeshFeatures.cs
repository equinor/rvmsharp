namespace RvmSharp.XRSlicing.Dedup;

using Geometry;

/// <summary>A mesh in its deterministic fitted frame (<c>MeshFeatures</c> in the Python dedup core).</summary>
public sealed class MeshFeatures
{
    public required Vec3[] Vertices { get; init; }

    public required int[] Triangles { get; init; }

    public required Vec3 Center { get; init; }

    /// <summary>Fitted frame; its columns are the OBB axes.</summary>
    public required Mat3 Axes { get; init; }

    public required Vec3 Dimensions { get; init; }

    public required Vec3[] NormalizedVertices { get; init; }

    public int VertexCount => Vertices.Length;

    public int TriangleCount => Triangles.Length / 3;

    public required double NormalizedArea { get; init; }

    /// <summary>Enclosed volume in normalized space; null for open meshes.</summary>
    public required double? NormalizedVolume { get; init; }

    public required int BoundaryEdgeCount { get; init; }

    public required string ExactHash { get; init; }

    public required int CanonicalOrientation { get; init; }

    public required string? NearHash { get; init; }

    public required int NearCanonicalOrientation { get; init; }

    public required Vec3[] Samples { get; init; }

    public required double[] Grid { get; init; }

    public required double[] SortedGrid { get; init; }

    /// <summary>Output dimensions override; the unit cube template uses (1, 1, 1).</summary>
    public Vec3? CanonicalDimensions { get; init; }

    public string TemplateId => "t-remains-" + ExactHash;

    /// <summary>A plain rectangular box: 8 vertices, 12 triangles, every vertex on a corner of its frame.</summary>
    public bool IsExactBox
    {
        get
        {
            if (VertexCount != 8 || TriangleCount != 12)
                return false;
            foreach (var v in NormalizedVertices)
            {
                if (Math.Abs(Math.Abs(v.X) - 0.5) > 1e-6 || Math.Abs(Math.Abs(v.Y) - 0.5) > 1e-6
                    || Math.Abs(Math.Abs(v.Z) - 0.5) > 1e-6)
                    return false;
            }
            return true;
        }
    }

    /// <summary>An exact box that also encloses its whole frame, so the unit cube can stand in for it.</summary>
    public bool IsPlainBox => IsExactBox && NormalizedVolume is { } volume && Math.Abs(volume - 1.0) <= 1e-6;
}
