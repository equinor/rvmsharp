namespace RvmSharp.XRSlicing.Deform;

using Geometry;

/// <summary>
/// Option C: a light cleanup used only to fit deformable templates, standing in for the Blender
/// optimiser's planar dissolve. Connected coplanar triangles (within <see cref="MaxAngleDegrees"/>)
/// whose region is bounded by a single loop are re-triangulated from that loop, which drops interior
/// vertices such as the centre of a fan-triangulated cap. The template's own mesh is not changed.
/// </summary>
public static class FitCleanup
{
    public const double MaxAngleDegrees = 1.0;

    public static (Vec3[] Vertices, int[] Triangles) Tidy(Vec3[] vertices, int[] triangles)
    {
        var count = triangles.Length / 3;
        if (count < 2)
            return (vertices, triangles);
        var low = new Vec3(double.MaxValue, double.MaxValue, double.MaxValue);
        var high = new Vec3(double.MinValue, double.MinValue, double.MinValue);
        foreach (var v in vertices)
        {
            low = Vec3.Min(low, v);
            high = Vec3.Max(high, v);
        }
        var planeTolerance = 1.0e-6 * Math.Max((high - low).Length, 1.0e-12);
        var cosLimit = Math.Cos(MaxAngleDegrees * Math.PI / 180.0);

        var normals = new Vec3[count];
        for (var t = 0; t < count; t++)
        {
            var a = vertices[triangles[t * 3]];
            var n = Vec3.Cross(vertices[triangles[t * 3 + 1]] - a, vertices[triangles[t * 3 + 2]] - a);
            var length = n.Length;
            normals[t] = length > 0 ? n / length : Vec3.Zero;
        }
        var byEdge = new Dictionary<(int, int), List<int>>();
        for (var t = 0; t < count; t++)
        {
            for (var e = 0; e < 3; e++)
            {
                int a = triangles[t * 3 + e], b = triangles[t * 3 + (e + 1) % 3];
                var key = (Math.Min(a, b), Math.Max(a, b));
                if (!byEdge.TryGetValue(key, out var list))
                    byEdge[key] = list = [];
                list.Add(t);
            }
        }

        var region = new int[count];
        Array.Fill(region, -1);
        var output = new List<int>();
        var changed = false;
        for (var seed = 0; seed < count; seed++)
        {
            if (region[seed] >= 0)
                continue;
            region[seed] = seed;
            var members = new List<int> { seed };
            if (normals[seed] != Vec3.Zero)
            {
                var normal = normals[seed];
                var origin = vertices[triangles[seed * 3]];
                for (var i = 0; i < members.Count; i++)
                {
                    var current = members[i];
                    for (var e = 0; e < 3; e++)
                    {
                        int a = triangles[current * 3 + e], b = triangles[current * 3 + (e + 1) % 3];
                        var shared = byEdge[(Math.Min(a, b), Math.Max(a, b))];
                        if (shared.Count != 2)
                            continue;
                        foreach (var other in shared)
                        {
                            if (region[other] >= 0 || Vec3.Dot(normals[other], normal) < cosLimit)
                                continue;
                            var coplanar = true;
                            for (var c = 0; c < 3 && coplanar; c++)
                                coplanar = Math.Abs(Vec3.Dot(vertices[triangles[other * 3 + c]] - origin, normal)) <= planeTolerance;
                            if (!coplanar)
                                continue;
                            region[other] = seed;
                            members.Add(other);
                        }
                    }
                }
            }
            if (members.Count < 2 || Retriangulate(vertices, triangles, members, normals[seed]) is not { } replaced)
            {
                foreach (var t in members)
                    output.AddRange([triangles[t * 3], triangles[t * 3 + 1], triangles[t * 3 + 2]]);
                continue;
            }
            if (replaced.Count != members.Count * 3)
                changed = true;
            output.AddRange(replaced);
        }
        if (!changed)
            return (vertices, triangles);

        var used = output.Distinct().Order().ToArray();
        var local = new Dictionary<int, int>();
        for (var i = 0; i < used.Length; i++)
            local[used[i]] = i;
        return (used.Select(i => vertices[i]).ToArray(), output.Select(i => local[i]).ToArray());
    }

    /// <summary>The region's single boundary loop ear-clipped in its plane, or null when it is not one simple loop.</summary>
    private static List<int>? Retriangulate(Vec3[] vertices, int[] triangles, List<int> members, Vec3 normal)
    {
        // directed boundary edges: an edge used once inside the region, in its triangle's winding
        var uses = new Dictionary<(int, int), int>();
        foreach (var t in members)
        {
            for (var e = 0; e < 3; e++)
            {
                int a = triangles[t * 3 + e], b = triangles[t * 3 + (e + 1) % 3];
                var key = (Math.Min(a, b), Math.Max(a, b));
                uses[key] = uses.GetValueOrDefault(key) + 1;
            }
        }
        var next = new Dictionary<int, int>();
        foreach (var t in members)
        {
            for (var e = 0; e < 3; e++)
            {
                int a = triangles[t * 3 + e], b = triangles[t * 3 + (e + 1) % 3];
                if (uses[(Math.Min(a, b), Math.Max(a, b))] != 1)
                    continue;
                if (!next.TryAdd(a, b))
                    return null;
            }
        }
        if (next.Count < 3)
            return null;
        var loop = new List<int>();
        var start = next.Keys.Min();
        var current = start;
        do
        {
            loop.Add(current);
            if (!next.TryGetValue(current, out current) || loop.Count > next.Count)
                return null;
        } while (current != start);
        if (loop.Count != next.Count)
            return null;
        if (loop.Count - 2 == members.Count)
            return null;

        // project onto the plane and ear-clip, keeping the region's winding
        var u = Math.Abs(normal.X) < 0.9 ? new Vec3(1, 0, 0) : new Vec3(0, 1, 0);
        var axisU = Vec3.Cross(normal, u);
        axisU /= axisU.Length;
        var axisV = Vec3.Cross(normal, axisU);
        var points = loop.Select(i => (X: Vec3.Dot(vertices[i], axisU), Y: Vec3.Dot(vertices[i], axisV))).ToList();
        var polygon = Enumerable.Range(0, loop.Count).ToList();
        var area = 0.0;
        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            var q = points[(i + 1) % points.Count];
            area += p.X * q.Y - q.X * p.Y;
        }
        // with (u, v, normal) right-handed, a loop wound around the normal has positive area
        var sign = Math.Sign(area);
        if (sign == 0)
            return null;
        var result = new List<int>();
        var guard = 0;
        while (polygon.Count > 3 && guard++ < 10_000)
        {
            var clipped = false;
            for (var i = 0; i < polygon.Count; i++)
            {
                int ia = polygon[(i + polygon.Count - 1) % polygon.Count], ib = polygon[i], ic = polygon[(i + 1) % polygon.Count];
                var (a, b, c) = (points[ia], points[ib], points[ic]);
                var cross = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
                if (cross * sign <= 0)
                    continue;
                var inside = false;
                foreach (var other in polygon)
                {
                    if (other == ia || other == ib || other == ic)
                        continue;
                    var p = points[other];
                    var d1 = ((b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X)) * sign;
                    var d2 = ((c.X - b.X) * (p.Y - b.Y) - (c.Y - b.Y) * (p.X - b.X)) * sign;
                    var d3 = ((a.X - c.X) * (p.Y - c.Y) - (a.Y - c.Y) * (p.X - c.X)) * sign;
                    if (d1 >= 0 && d2 >= 0 && d3 >= 0)
                    {
                        inside = true;
                        break;
                    }
                }
                if (inside)
                    continue;
                result.AddRange([loop[ia], loop[ib], loop[ic]]);
                polygon.RemoveAt(i);
                clipped = true;
                break;
            }
            if (!clipped)
                return null;
        }
        result.AddRange([loop[polygon[0]], loop[polygon[1]], loop[polygon[2]]]);
        return result;
    }
}
