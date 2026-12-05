namespace RvmSharp.XRSlicing.Proxy;

using Deform;
using Geometry;

public enum ShapeKind
{
    /// <summary>An outline extruded along an OBB axis (the profile mode of <c>t-deform-prism-N</c>).</summary>
    Profile,

    /// <summary>Rings of one radius each around an OBB axis.</summary>
    Lathe,

    /// <summary>Rectangular cross-sections along an OBB axis.</summary>
    Loft,
}

/// <summary>
/// One deformable primitive fitted to a template, as the mesh it would draw (template-local space).
/// <see cref="Existing"/>: a variant of a canonical mesh the pipeline and the engine already have
/// (a fan-capped profile prism, a two-ring round prism, a hexahedron); otherwise it needs a new
/// canonical mesh (strip caps, or more than two rings).
/// </summary>
public sealed record ShapeFit(ShapeKind Kind, bool Existing, int Axis, int Count, Vec3[] Vertices, int[] Triangles)
{
    /// <summary>The variant of an existing canonical mesh that draws this fit (fan-capped profile prisms), else null.</summary>
    public DeformFit? Variant { get; init; }

    public int TriangleCount => Triangles.Length / 3;

    public string Name =>
        Kind switch
        {
            ShapeKind.Profile => (Existing ? "profile-fan-" : "profile-strip-") + Count,
            ShapeKind.Lathe => (Existing ? "cone-" : "lathe-") + Count,
            _ => (Existing ? "hex-" : "loft-") + Count,
        };
}

/// <summary>
/// Direct fits of deformable primitives to a template, in its OBB frame: no search, a projection or a
/// slicing along each OBB axis and a polyline simplification.
/// </summary>
public static class ShapeFits
{
    public const int MaxProfilePoints = 12;
    public const int MaxLatheRings = 8;
    public const int MaxLoftRings = 5;
    private const int Resolution = 96;
    private const int Slices = 32;

    /// <summary><paramref name="variantsOnly"/>: only fits an existing canonical mesh can draw (<see cref="ShapeFit.Variant"/>).</summary>
    public static List<ShapeFit> Candidates(Vec3[] vertices, int[] triangles, bool variantsOnly = false)
    {
        var result = new List<ShapeFit>();
        var triangleCount = triangles.Length / 3;
        if (triangleCount == 0)
            return result;
        var normals = new Vec3[triangleCount];
        var areas = new double[triangleCount];
        for (var t = 0; t < triangleCount; t++)
        {
            var a = vertices[triangles[t * 3]];
            normals[t] = Vec3.Cross(vertices[triangles[t * 3 + 1]] - a, vertices[triangles[t * 3 + 2]] - a);
            areas[t] = 0.5 * normals[t].Length;
        }
        var usedIndices = triangles.Distinct().Order().ToArray();
        var used = usedIndices.Select(i => vertices[i]).ToArray();
        var (centre, axes, half) = OrientedBox.Fit(used, normals);
        var longest = 2.0 * half.MaxComponent;
        if (!(longest > 1.0e-9))
            return result;
        var toLocal = axes.Transpose();
        Vec3 FromFrame(Vec3 p) => centre + toLocal.Transform(p);
        var frame = vertices.Select(p => axes.Transform(p - centre)).ToArray();

        // surface samples in the frame: vertices, edges and faces
        var dense = new List<Vec3>(usedIndices.Select(i => frame[i]));
        var spacing = longest / (Slices * 1.5);
        if (!variantsOnly)
        {
            foreach (var p in ProxyShape.EdgeSamples(vertices, triangles, spacing, 20_000))
                dense.Add(axes.Transform(p - centre));
            foreach (var p in ProxyShape.TriangleSamples(vertices, triangles, areas, 3_000, new Rng(ProxyShape.Seed)))
                dense.Add(axes.Transform(p - centre));
        }

        for (var axis = 0; axis < 3; axis++)
        {
            int u = (axis + 1) % 3, v = (axis + 2) % 3;
            if (half[axis] <= 1.0e-6 * longest)
                continue;
            if (half[u] > 1.0e-6 * longest && half[v] > 1.0e-6 * longest)
            {
                Profiles(result, frame, triangles, usedIndices, half, axis, u, v, centre, toLocal);
                if (!variantsOnly)
                    Lathes(result, dense, half, axis, u, v, FromFrame);
            }
            if (!variantsOnly)
                Lofts(result, dense, half, axis, u, v, FromFrame);
        }
        if (variantsOnly)
            result.RemoveAll(fit => fit.Variant == null);
        result.Sort((a, b) => a.TriangleCount != b.TriangleCount ? a.TriangleCount.CompareTo(b.TriangleCount) : b.Existing.CompareTo(a.Existing));
        return result;
    }

    // ---------------------------------------------------------------- profile prism

    private static void Profiles(
        List<ShapeFit> result, Vec3[] frame, int[] triangles, int[] used, Vec3 half, int axis, int u, int v, Vec3 centre, Mat3 toLocal)
    {
        Vec3 fromFrame(Vec3 p) => centre + toLocal.Transform(p);
        double extentU = 2.0 * half[u], extentV = 2.0 * half[v];
        var scale = (Resolution - 4) / Math.Max(extentU, extentV);
        var width = (int)Math.Ceiling(extentU * scale) + 4;
        var height = (int)Math.Ceiling(extentV * scale) + 4;
        var mask = new byte[width * height];
        var us = frame.Select(p => p[u]).ToArray();
        var vs = frame.Select(p => p[v]).ToArray();
        // one empty pixel around the shape
        ProxyQuality.Raster(mask, 1, width, height, us, vs, triangles, -half[u] - 1.0 / scale, -half[v] - 1.0 / scale, scale);
        var outline = Trace(mask, width, height);
        if (outline.Count < 3)
            return;
        // lattice vertex (x, y) is the low corner of pixel (x, y); Raster puts the low bound at pixel 1, here shifted by one more
        var points = outline.Select(p => (U: -half[u] + (p.X - 2) / scale, V: -half[v] + (p.Y - 2) / scale)).ToList();
        var seen = new HashSet<int>();
        foreach (var tolerance in new[] { 1.0, 2.0, 3.5 })
        {
            var polygon = SimplifyClosed(points, tolerance / scale);
            // corners of an extrusion are vertices of the template: take those where one is near
            for (var i = 0; i < polygon.Count; i++)
            {
                var best = 2.0 / scale;
                var snapped = polygon[i];
                foreach (var index in used)
                {
                    var d = Math.Sqrt(Sq(us[index] - polygon[i].U) + Sq(vs[index] - polygon[i].V));
                    if (d < best)
                    {
                        best = d;
                        snapped = (us[index], vs[index]);
                    }
                }
                polygon[i] = snapped;
            }
            polygon = Distinct(polygon, 1.0e-6 * Math.Max(extentU, extentV));
            if (polygon.Count < 3 || polygon.Count > MaxProfilePoints || !seen.Add(polygon.Count))
                continue;
            if (SignedArea(polygon) < 0)
                polygon.Reverse();
            var n = polygon.Count;
            var fan = FanStart(polygon);
            if (fan >= 0)
            {
                // a variant of the canonical N-sided prism in profile mode: its caps are a fan from vertex 0
                polygon = Enumerable.Range(0, n).Select(k => polygon[(fan + k) % n]).ToList();
                result.Add(ProfileVariant(polygon, half, axis, u, v, centre, toLocal));
                continue;
            }
            var caps = Strip(polygon);
            if (caps == null)
                continue;
            var vertices = new Vec3[2 * n];
            for (var k = 0; k < n; k++)
            {
                var low = Vec3.Zero.With(u, polygon[k].U).With(v, polygon[k].V).With(axis, -half[axis]);
                vertices[k] = fromFrame(low);
                vertices[n + k] = fromFrame(low.With(axis, half[axis]));
            }
            var mesh = new List<int>();
            for (var k = 0; k < n; k++)
            {
                var next = (k + 1) % n;
                mesh.AddRange([k, next, n + next, k, n + next, n + k]);
            }
            for (var t = 0; t < caps.Length; t += 3)
            {
                mesh.AddRange([caps[t], caps[t + 2], caps[t + 1]]);
                mesh.AddRange([n + caps[t], n + caps[t + 1], n + caps[t + 2]]);
            }
            result.Add(new ShapeFit(ShapeKind.Profile, false, axis, n, vertices, mesh.ToArray()));
        }
    }

    /// <summary>
    /// The outline as a profile variant of <c>t-deform-prism-N</c>. The frame maps the canonical mesh's bounds onto
    /// the template's OBB, so the instance's bounds hold the deformed shape.
    /// </summary>
    private static ShapeFit ProfileVariant(List<(double U, double V)> polygon, Vec3 half, int axis, int u, int v, Vec3 centre, Mat3 toLocal)
    {
        var n = polygon.Count;
        var (low, high) = DeformableTemplates.CanonicalBounds("prism", n);
        double scaleU = 2.0 * half[u] / (high.X - low.X), scaleV = 2.0 * half[v] / (high.Y - low.Y);
        var variant = new double[DeformableTemplates.VariantFloats];
        for (var k = 0; k < n; k++)
        {
            variant[2 * k] = low.X + (polygon[k].U + half[u]) / scaleU;
            variant[2 * k + 1] = low.Y + (polygon[k].V + half[v]) / scaleV;
        }
        variant[26] = -0.5;
        variant[29] = 0.5;
        variant[31] = DeformableTemplates.ModeProfile;
        variant = DeformableTemplates.Quantize(variant);
        var linear = toLocal * Mat3.FromColumns(Vec3.Zero.With(u, scaleU), Vec3.Zero.With(v, scaleV), Vec3.Zero.With(axis, 2.0 * half[axis]));
        var offset = Vec3.Zero.With(u, -half[u] - low.X * scaleU).With(v, -half[v] - low.Y * scaleV);
        var frame = new Affine(linear, centre + toLocal.Transform(offset));
        var fit = new DeformFit(
            "prism", n, 2, DeformableTemplates.PrismTemplateId(n, 2), frame, variant,
            DeformableTemplates.VariantId("prism", n, 2, variant), 0.0, false
        );
        var vertices = DeformableTemplates.Deform("prism", n, variant).Select(frame.Apply).ToArray();
        var (_, triangles) = DeformableTemplates.CanonicalMesh("prism", n, 2);
        return new ShapeFit(ShapeKind.Profile, true, axis, n, vertices, triangles) { Variant = fit };
    }

    /// <summary>
    /// The outer boundary of the first region met in scan order, as lattice vertices (interior on the right
    /// of the walk in image coordinates, which is counter-clockwise with y up).
    /// </summary>
    private static List<(int X, int Y)> Trace(byte[] mask, int width, int height)
    {
        bool Filled(int x, int y) => x >= 0 && y >= 0 && x < width && y < height && mask[y * width + x] != 0;
        var start = -1;
        for (var i = 0; i < mask.Length && start < 0; i++)
        {
            if (mask[i] != 0)
                start = i;
        }
        var outline = new List<(int X, int Y)>();
        if (start < 0)
            return outline;
        int x = start % width, y = start / width, direction = 0;
        int startX = x, startY = y;
        for (var step = 0; step < 8 * (width + height) * 4; step++)
        {
            var (left, right) = direction switch
            {
                0 => (Filled(x, y - 1), Filled(x, y)),
                1 => (Filled(x, y), Filled(x - 1, y)),
                2 => (Filled(x - 1, y), Filled(x - 1, y - 1)),
                _ => (Filled(x - 1, y - 1), Filled(x, y - 1)),
            };
            var turned = direction;
            if (left)
                turned = (direction + 3) % 4;
            else if (!right)
                turned = (direction + 1) % 4;
            if (turned != direction || outline.Count == 0)
                outline.Add((x, y));
            direction = turned;
            if (left || right)
            {
                x += direction == 0 ? 1 : direction == 2 ? -1 : 0;
                y += direction == 1 ? 1 : direction == 3 ? -1 : 0;
            }
            if (x == startX && y == startY && direction == 0 && step > 0)
                break;
        }
        return outline;
    }

    /// <summary>Douglas-Peucker on a closed polygon, split at its first point and the point farthest from it.</summary>
    private static List<(double U, double V)> SimplifyClosed(List<(double U, double V)> points, double tolerance)
    {
        var far = 0;
        var best = -1.0;
        for (var i = 1; i < points.Count; i++)
        {
            var d = Sq(points[i].U - points[0].U) + Sq(points[i].V - points[0].V);
            if (d > best)
            {
                best = d;
                far = i;
            }
        }
        var keep = new bool[points.Count + 1];
        keep[0] = keep[far] = keep[points.Count] = true;
        (double U, double V) At(int i) => points[i % points.Count];
        void Reduce(int first, int last)
        {
            var worst = -1.0;
            var index = -1;
            var (a, b) = (At(first), At(last));
            double dx = b.U - a.U, dy = b.V - a.V;
            var length = Math.Sqrt(dx * dx + dy * dy);
            for (var i = first + 1; i < last; i++)
            {
                var p = At(i);
                var d = length > 1.0e-30
                    ? Math.Abs((p.U - a.U) * dy - (p.V - a.V) * dx) / length
                    : Math.Sqrt(Sq(p.U - a.U) + Sq(p.V - a.V));
                if (d > worst)
                {
                    worst = d;
                    index = i;
                }
            }
            if (index < 0 || worst <= tolerance)
                return;
            keep[index] = true;
            Reduce(first, index);
            Reduce(index, last);
        }
        Reduce(0, far);
        Reduce(far, points.Count);
        var result = new List<(double U, double V)>();
        for (var i = 0; i < points.Count; i++)
        {
            if (keep[i])
                result.Add(points[i]);
        }
        return result;
    }

    private static List<(double U, double V)> Distinct(List<(double U, double V)> polygon, double epsilon)
    {
        var result = new List<(double U, double V)>();
        foreach (var p in polygon)
        {
            if (result.Count == 0 || Math.Abs(p.U - result[^1].U) > epsilon || Math.Abs(p.V - result[^1].V) > epsilon)
                result.Add(p);
        }
        if (result.Count > 1 && Math.Abs(result[0].U - result[^1].U) <= epsilon && Math.Abs(result[0].V - result[^1].V) <= epsilon)
            result.RemoveAt(result.Count - 1);
        // drop points on a straight line between their neighbours
        for (var i = 0; i < result.Count && result.Count > 3; i++)
        {
            var a = result[(i + result.Count - 1) % result.Count];
            var b = result[(i + 1) % result.Count];
            var cross = (result[i].U - a.U) * (b.V - a.V) - (result[i].V - a.V) * (b.U - a.U);
            var span = Sq(b.U - a.U) + Sq(b.V - a.V);
            if (span > 0 && Math.Abs(cross) / Math.Sqrt(span) <= epsilon)
                result.RemoveAt(i--);
        }
        return result;
    }

    private static double SignedArea(List<(double U, double V)> polygon)
    {
        var area = 0.0;
        for (var i = 0; i < polygon.Count; i++)
        {
            var (a, b) = (polygon[i], polygon[(i + 1) % polygon.Count]);
            area += a.U * b.V - b.U * a.V;
        }
        return 0.5 * area;
    }

    private static double Area(List<(double U, double V)> p, int a, int b, int c) =>
        0.5 * ((p[b].U - p[a].U) * (p[c].V - p[a].V) - (p[b].V - p[a].V) * (p[c].U - p[a].U));

    /// <summary>The existing prism caps are a fan from the first vertex: the vertex to start at so that the fan is valid, else -1.</summary>
    private static int FanStart(List<(double U, double V)> polygon)
    {
        var n = polygon.Count;
        var epsilon = 1.0e-9 * Math.Abs(SignedArea(polygon));
        for (var start = 0; start < n; start++)
        {
            var valid = true;
            for (var k = 1; k < n - 1 && valid; k++)
                valid = Area(polygon, start, (start + k) % n, (start + k + 1) % n) >= -epsilon;
            if (valid)
                return start;
        }
        return -1;
    }

    /// <summary>
    /// Caps as a strip between the two sides of the outline (vertex s + i against s - 1 - i): valid for a
    /// thickened open shape, such as an angle, a channel or a Z section.
    /// </summary>
    private static int[]? Strip(List<(double U, double V)> polygon)
    {
        var n = polygon.Count;
        var epsilon = 1.0e-9 * Math.Abs(SignedArea(polygon));
        for (var start = 0; start < n; start++)
        {
            var triangles = new List<int>();
            int i = start, j = (start + n - 1) % n;
            var valid = true;
            var forward = true;
            while (triangles.Count < 3 * (n - 2) && valid)
            {
                int a, b, c;
                if (forward)
                {
                    (a, b, c) = (i, (i + 1) % n, j);
                    i = (i + 1) % n;
                }
                else
                {
                    (a, b, c) = (i, (j + n - 1) % n, j);
                    j = (j + n - 1) % n;
                }
                forward = !forward;
                valid = Area(polygon, a, b, c) >= -epsilon;
                triangles.AddRange([a, b, c]);
            }
            if (valid)
                return triangles.ToArray();
        }
        return null;
    }

    // ---------------------------------------------------------------- lathe

    private static void Lathes(List<ShapeFit> result, List<Vec3> dense, Vec3 half, int axis, int u, int v, Func<Vec3, Vec3> fromFrame)
    {
        var widest = Math.Max(half[u], half[v]);
        if (Math.Abs(half[u] - half[v]) > 0.12 * widest)
            return;
        var radius = new double[Slices];
        var any = new bool[Slices];
        foreach (var p in dense)
        {
            var slice = Math.Clamp((int)((p[axis] + half[axis]) / (2.0 * half[axis]) * Slices), 0, Slices - 1);
            radius[slice] = Math.Max(radius[slice], Math.Sqrt(p[u] * p[u] + p[v] * p[v]));
            any[slice] = true;
        }
        FillEmpty(any, slice => new[] { radius[slice] }, (slice, value) => radius[slice] = value[0]);
        var knots = new List<(double Z, double[] Value)> { (-half[axis], [radius[0]]) };
        for (var slice = 0; slice < Slices; slice++)
            knots.Add((-half[axis] + (slice + 0.5) / Slices * 2.0 * half[axis], [radius[slice]]));
        knots.Add((half[axis], [radius[Slices - 1]]));
        var seen = new HashSet<int>();
        foreach (var tolerance in new[] { 0.03, 0.07 })
        {
            var rings = Simplify(knots, tolerance * widest);
            if (rings.Count > MaxLatheRings || !seen.Add(rings.Count))
                continue;
            foreach (var sides in new[] { 8, 12 })
            {
                var vertices = new Vec3[rings.Count * sides];
                for (var ring = 0; ring < rings.Count; ring++)
                for (var k = 0; k < sides; k++)
                {
                    var theta = 2.0 * Math.PI * k / sides;
                    var r = Math.Max(rings[ring].Value[0], 1.0e-9 * widest);
                    vertices[ring * sides + k] = fromFrame(
                        Vec3.Zero.With(u, r * Math.Cos(theta)).With(v, r * Math.Sin(theta)).With(axis, rings[ring].Z)
                    );
                }
                result.Add(new ShapeFit(ShapeKind.Lathe, rings.Count == 2, axis, rings.Count, vertices, RingMesh(rings.Count, sides)));
            }
        }
    }

    // ---------------------------------------------------------------- rectangular loft

    private static void Lofts(List<ShapeFit> result, List<Vec3> dense, Vec3 half, int axis, int u, int v, Func<Vec3, Vec3> fromFrame)
    {
        var bounds = new double[Slices][];
        var any = new bool[Slices];
        for (var slice = 0; slice < Slices; slice++)
            bounds[slice] = [double.MaxValue, double.MinValue, double.MaxValue, double.MinValue];
        foreach (var p in dense)
        {
            var slice = Math.Clamp((int)((p[axis] + half[axis]) / (2.0 * half[axis]) * Slices), 0, Slices - 1);
            var b = bounds[slice];
            b[0] = Math.Min(b[0], p[u]);
            b[1] = Math.Max(b[1], p[u]);
            b[2] = Math.Min(b[2], p[v]);
            b[3] = Math.Max(b[3], p[v]);
            any[slice] = true;
        }
        FillEmpty(any, slice => bounds[slice], (slice, value) => bounds[slice] = value);
        var knots = new List<(double Z, double[] Value)> { (-half[axis], bounds[0]) };
        for (var slice = 0; slice < Slices; slice++)
            knots.Add((-half[axis] + (slice + 0.5) / Slices * 2.0 * half[axis], bounds[slice]));
        knots.Add((half[axis], bounds[Slices - 1]));
        var widest = Math.Max(Math.Max(half[u], half[v]), 1.0e-12);
        var seen = new HashSet<int>();
        foreach (var tolerance in new[] { 0.03, 0.07 })
        {
            var rings = Simplify(knots, tolerance * widest);
            if (rings.Count > MaxLoftRings || !seen.Add(rings.Count))
                continue;
            // a plain box is the shared box already
            if (rings.Count == 2 && rings.All(ring =>
                    Math.Abs(ring.Value[0] + half[u]) + Math.Abs(ring.Value[1] - half[u]) + Math.Abs(ring.Value[2] + half[v]) + Math.Abs(ring.Value[3] - half[v])
                    <= 4.0 * tolerance * widest))
                continue;
            var vertices = new Vec3[rings.Count * 4];
            for (var ring = 0; ring < rings.Count; ring++)
            {
                var b = rings[ring].Value;
                (double U, double V)[] corners = [(b[0], b[2]), (b[1], b[2]), (b[1], b[3]), (b[0], b[3])];
                for (var k = 0; k < 4; k++)
                    vertices[ring * 4 + k] = fromFrame(Vec3.Zero.With(u, corners[k].U).With(v, corners[k].V).With(axis, rings[ring].Z));
            }
            result.Add(new ShapeFit(ShapeKind.Loft, rings.Count == 2, axis, rings.Count, vertices, RingMesh(rings.Count, 4)));
        }
    }

    // ---------------------------------------------------------------- helpers

    private static void FillEmpty(bool[] any, Func<int, double[]> get, Action<int, double[]> set)
    {
        for (var slice = 0; slice < any.Length; slice++)
        {
            if (any[slice])
                continue;
            var before = slice - 1;
            while (before >= 0 && !any[before])
                before--;
            var after = slice + 1;
            while (after < any.Length && !any[after])
                after++;
            if (before < 0 && after >= any.Length)
            {
                set(slice, get(slice).Select(_ => 0.0).ToArray());
                continue;
            }
            if (before < 0 || after >= any.Length)
            {
                set(slice, (double[])get(before < 0 ? after : before).Clone());
                continue;
            }
            var t = (slice - before) / (double)(after - before);
            var (a, b) = (get(before), get(after));
            set(slice, a.Select((value, i) => value + (b[i] - value) * t).ToArray());
        }
    }

    /// <summary>Douglas-Peucker on values along z: the largest deviation of any component from the linear interpolation.</summary>
    private static List<(double Z, double[] Value)> Simplify(List<(double Z, double[] Value)> knots, double tolerance)
    {
        var keep = new bool[knots.Count];
        keep[0] = keep[^1] = true;
        void Reduce(int first, int last)
        {
            var worst = -1.0;
            var index = -1;
            for (var i = first + 1; i < last; i++)
            {
                var t = (knots[i].Z - knots[first].Z) / Math.Max(knots[last].Z - knots[first].Z, 1.0e-30);
                var d = 0.0;
                for (var c = 0; c < knots[i].Value.Length; c++)
                    d = Math.Max(d, Math.Abs(knots[i].Value[c] - (knots[first].Value[c] + (knots[last].Value[c] - knots[first].Value[c]) * t)));
                if (d > worst)
                {
                    worst = d;
                    index = i;
                }
            }
            if (index < 0 || worst <= tolerance)
                return;
            keep[index] = true;
            Reduce(first, index);
            Reduce(index, last);
        }
        Reduce(0, knots.Count - 1);
        return knots.Where((_, i) => keep[i]).ToList();
    }

    /// <summary>Side quads between consecutive rings of <paramref name="sides"/> vertices, and fan caps on the first and last ring.</summary>
    private static int[] RingMesh(int rings, int sides)
    {
        var mesh = new List<int>();
        for (var ring = 0; ring + 1 < rings; ring++)
        for (var k = 0; k < sides; k++)
        {
            int a = ring * sides + k, b = ring * sides + (k + 1) % sides, c = (ring + 1) * sides + (k + 1) % sides, d = (ring + 1) * sides + k;
            mesh.AddRange([a, b, c, a, c, d]);
        }
        var top = (rings - 1) * sides;
        for (var k = 1; k < sides - 1; k++)
        {
            mesh.AddRange([0, k + 1, k]);
            mesh.AddRange([top, top + k, top + k + 1]);
        }
        return mesh.ToArray();
    }

    private static double Sq(double x) => x * x;

    /// <summary>Largest distance from samples of each mesh to the other mesh (template-local units).</summary>
    public static double TwoSidedDistance(Vec3[] vertices, int[] triangles, ShapeFit fit, int samples = 240) =>
        TwoSidedError(vertices, triangles, fit, samples).Max;

    /// <summary>The two-sided error as the fitter measures its levels: 95th percentile and largest distance.</summary>
    public static (double P95, double Max) TwoSidedError(Vec3[] vertices, int[] triangles, ShapeFit fit, int samples = 240)
    {
        var distances = new List<double>();
        foreach (var p in Samples(vertices, triangles, samples))
            distances.Add(Distance(p, fit.Vertices, fit.Triangles));
        foreach (var p in Samples(fit.Vertices, fit.Triangles, samples))
            distances.Add(Distance(p, vertices, triangles));
        return (ProxyFitter.Quantile(distances.ToArray(), 0.95), distances.Max());
    }

    private static List<Vec3> Samples(Vec3[] vertices, int[] triangles, int count)
    {
        var areas = new double[triangles.Length / 3];
        for (var t = 0; t < areas.Length; t++)
        {
            var a = vertices[triangles[t * 3]];
            areas[t] = 0.5 * Vec3.Cross(vertices[triangles[t * 3 + 1]] - a, vertices[triangles[t * 3 + 2]] - a).Length;
        }
        var points = ProxyShape.TriangleSamples(vertices, triangles, areas, count, new Rng(ProxyShape.Seed));
        foreach (var index in triangles.Distinct())
            points.Add(vertices[index]);
        return points;
    }

    private static double Distance(Vec3 p, Vec3[] vertices, int[] triangles)
    {
        var best = double.MaxValue;
        for (var t = 0; t + 2 < triangles.Length; t += 3)
            best = Math.Min(best, PointTriangleSquared(p, vertices[triangles[t]], vertices[triangles[t + 1]], vertices[triangles[t + 2]]));
        return Math.Sqrt(best);
    }

    /// <summary>Squared distance from a point to a triangle (Ericson, Real-Time Collision Detection 5.1.5).</summary>
    private static double PointTriangleSquared(Vec3 p, Vec3 a, Vec3 b, Vec3 c)
    {
        Vec3 ab = b - a, ac = c - a, ap = p - a;
        double d1 = Vec3.Dot(ab, ap), d2 = Vec3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0)
            return ap.LengthSquared;
        var bp = p - b;
        double d3 = Vec3.Dot(ab, bp), d4 = Vec3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3)
            return bp.LengthSquared;
        var vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
            return (ap - ab * (d1 / (d1 - d3))).LengthSquared;
        var cp = p - c;
        double d5 = Vec3.Dot(ab, cp), d6 = Vec3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6)
            return cp.LengthSquared;
        var vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
            return (ap - ac * (d2 / (d2 - d6))).LengthSquared;
        var va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0)
            return (bp - (c - b) * ((d4 - d3) / (d4 - d3 + d5 - d6))).LengthSquared;
        var denominator = va + vb + vc;
        if (Math.Abs(denominator) < 1.0e-300)
            return ap.LengthSquared;
        var closest = a + ab * (vb / denominator) + ac * (vc / denominator);
        return (p - closest).LengthSquared;
    }
}
