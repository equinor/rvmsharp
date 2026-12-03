namespace RvmSharp.XRSlicing.Geometry;

/// <summary>Indexed triangle mesh; <see cref="Triangles"/> holds three vertex indices per triangle.</summary>
public sealed class TriMesh(Vec3[] vertices, int[] triangles)
{
    public Vec3[] Vertices { get; } = vertices;

    public int[] Triangles { get; } = triangles;

    public int TriangleCount => Triangles.Length / 3;

    public (Vec3 Min, Vec3 Max) Bounds()
    {
        var min = new Vec3(double.MaxValue, double.MaxValue, double.MaxValue);
        var max = new Vec3(double.MinValue, double.MinValue, double.MinValue);
        foreach (var v in Vertices)
        {
            min = Vec3.Min(min, v);
            max = Vec3.Max(max, v);
        }
        return (min, max);
    }
}
