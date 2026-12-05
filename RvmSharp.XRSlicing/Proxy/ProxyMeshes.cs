namespace RvmSharp.XRSlicing.Proxy;

using Deform;
using Geometry;

/// <summary>The shared ProxyLOD meshes (<c>proxy_mesh</c> in proxy_lod.py), RVM local axes, inside the unit cube.</summary>
public static class ProxyMeshes
{
    public const string Box = "t-proxy-box";
    public const string Cylinder = "t-proxy-cylinder";
    public const string CylinderLow = "t-proxy-cylinder-low";

    /// <summary>24 sides, for cylinders large on screen (tanks). The sectorJob picks the sides by diameter and distance.</summary>
    public const string CylinderHigh = "t-proxy-cylinder-high";
    public const string Plane = "t-proxy-plane";
    public const string BillboardAxial = "t-proxy-billboard-axial";
    public const string BillboardSphere = "t-proxy-billboard-sphere";

    public static readonly string[] Ids = [Box, Cylinder, CylinderLow, CylinderHigh, Plane, BillboardAxial, BillboardSphere];

    /// <summary>(vertices, normals, triangle vertex indices, triangle normal indices).</summary>
    public static (Vec3[] Vertices, Vec3[] Normals, int[] Triangles, int[] NormalIndex) Mesh(string id)
    {
        switch (id)
        {
            case Box:
            {
                var vertices = DeformableTemplates.CubeCorners;
                var normals = new List<Vec3>();
                var triangles = new List<int>();
                var normalIndex = new List<int>();
                for (var face = 0; face < 6; face++)
                {
                    var cycle = DeformableTemplates.CubeFaces[face];
                    var a = vertices[cycle[0]];
                    var normal = Vec3.Cross(vertices[cycle[1]] - a, vertices[cycle[2]] - a);
                    normals.Add(normal / normal.Length);
                    triangles.AddRange([cycle[0], cycle[1], cycle[2], cycle[0], cycle[2], cycle[3]]);
                    normalIndex.AddRange([face, face, face, face, face, face]);
                }
                return (vertices, normals.ToArray(), triangles.ToArray(), normalIndex.ToArray());
            }
            case Cylinder:
            case CylinderLow:
            case CylinderHigh:
            {
                var n = id == Cylinder ? 12 : id == CylinderHigh ? 24 : 6;
                var vertices = new Vec3[2 * n];
                var normals = new Vec3[n + 2];
                for (var k = 0; k < n; k++)
                {
                    var theta = 2.0 * Math.PI * k / n;
                    vertices[k] = new Vec3(0.5 * Math.Cos(theta), 0.5 * Math.Sin(theta), -0.5);
                    vertices[n + k] = new Vec3(0.5 * Math.Cos(theta), 0.5 * Math.Sin(theta), 0.5);
                    normals[k] = new Vec3(Math.Cos(theta), Math.Sin(theta), 0);
                }
                normals[n] = new Vec3(0, 0, -1);
                normals[n + 1] = new Vec3(0, 0, 1);
                var triangles = new List<int>();
                var normalIndex = new List<int>();
                for (var k = 0; k < n; k++)
                {
                    int b0 = k, b1 = (k + 1) % n, t1 = n + (k + 1) % n, t0 = n + k;
                    triangles.AddRange([b0, b1, t1, b0, t1, t0]);
                    normalIndex.AddRange([b0, b1, b1, b0, b1, b0]);
                }
                for (var k = 1; k < n - 1; k++)
                {
                    triangles.AddRange([0, k + 1, k, n, n + k, n + k + 1]);
                    normalIndex.AddRange([n, n, n, n + 1, n + 1, n + 1]);
                }
                return (vertices, normals, triangles.ToArray(), normalIndex.ToArray());
            }
            case Plane:
                return (
                    [new(-0.5, -0.5, 0), new(0.5, -0.5, 0), new(0.5, 0.5, 0), new(-0.5, 0.5, 0)],
                    [new(0, 0, 1), new(0, 0, -1)],
                    [0, 1, 2, 0, 2, 3, 0, 2, 1, 0, 3, 2],
                    [0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1]
                );
            case BillboardAxial:
            case BillboardSphere:
            {
                var half = id == BillboardAxial ? 0.5 : 0.5 / Math.Sqrt(2.0);
                // faces local +y; the material turns local +y towards the camera
                return (
                    [new(-half, 0, -half), new(half, 0, -half), new(half, 0, half), new(-half, 0, half)],
                    [new(0, 1, 0)],
                    [0, 2, 1, 0, 3, 2],
                    [0, 0, 0, 0, 0, 0]
                );
            }
            default:
                throw new ArgumentException("Not a proxy template: " + id);
        }
    }
}
