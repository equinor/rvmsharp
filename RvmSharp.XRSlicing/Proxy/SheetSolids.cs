namespace RvmSharp.XRSlicing.Proxy;

using Geometry;

/// <summary>
/// HLOD solids for a bent sheet-like template (a curved flange bar, a bent plate): the template cut into a few
/// slabs along its long axis, each slab boxed with its own orientation, so the boxes follow the bend and are about
/// as thick as the sheet instead of as thick as the chord sag of an OBB-aligned fit.
/// </summary>
internal static class SheetSolids
{
    private const int MaxTriangles = 50_000;
    private const double Slack = 0.01;

    /// <summary>The slab boxes, or null when the template is no sheet or the slabs are no clear improvement on <paramref name="plain"/>.</summary>
    internal static ProxyPart[]? Fit(Vec3[] vertices, int[] triangles, Affine obb, ProxyPart[] plain, ProxySettings settings)
    {
        if (triangles.Length == 0 || triangles.Length / 3 > MaxTriangles || plain.Length == 0 || plain.Any(part => part.Kind != ProxyPartKind.Box))
            return null;
        var budget = settings.SolidsBudget;
        if (budget < 2)
            return null;
        var axis = LongAxis(obb);
        var (t0, t1) = Range(vertices, triangles, obb.Translation, axis);
        if (t1 - t0 <= 1.0e-9)
            return null;

        var reference = Slabs(vertices, triangles, obb.Translation, axis, t0, t1, budget);
        if (reference.Parts.Length == 0)
            return null;
        var limit = Math.Max(1.5 * reference.Thickness, reference.Thickness + Slack);
        (ProxyPart[] Parts, double Thickness) chosen = reference;
        for (var n = 2; n < budget; n++)
        {
            var candidate = Slabs(vertices, triangles, obb.Translation, axis, t0, t1, n);
            if (candidate.Parts.Length > 0 && candidate.Thickness <= limit)
            {
                chosen = candidate;
                break;
            }
        }

        var thinnest = plain.Max(part => MinSide(part.Matrix));
        if (chosen.Thickness > 0.5 * thinnest || chosen.Parts.Length > budget)
            return null;
        var sheet = ProxyQuality.Measure(vertices, triangles, obb, chosen.Parts, 0, settings).MeanSilhouette;
        var fitted = ProxyQuality.Measure(vertices, triangles, obb, plain, 0, settings).MeanSilhouette;
        return sheet >= fitted - 0.02 ? chosen.Parts : null;
    }

    private static double MinSide(Affine matrix) =>
        Math.Min(matrix.Linear.Column(0).Length, Math.Min(matrix.Linear.Column(1).Length, matrix.Linear.Column(2).Length));

    private static Vec3 LongAxis(Affine obb)
    {
        var best = obb.Linear.Column(0);
        for (var c = 1; c < 3; c++)
        {
            if (obb.Linear.Column(c).Length > best.Length)
                best = obb.Linear.Column(c);
        }
        return best / best.Length;
    }

    private static (double Low, double High) Range(Vec3[] vertices, int[] triangles, Vec3 origin, Vec3 axis)
    {
        double low = double.MaxValue, high = double.MinValue;
        foreach (var index in triangles)
        {
            var t = Vec3.Dot(vertices[index] - origin, axis);
            low = Math.Min(low, t);
            high = Math.Max(high, t);
        }
        return (low, high);
    }

    /// <summary>
    /// <paramref name="count"/> equal slabs along the axis, one box each (slabs without surface skipped), and the
    /// thickest box's smallest side.
    /// </summary>
    internal static (ProxyPart[] Parts, double Thickness) Slabs(Vec3[] vertices, int[] triangles, Vec3 origin, Vec3 axis, double t0, double t1, int count)
    {
        var points = new List<Vec3>[count];
        var normals = new List<Vec3>[count];
        for (var s = 0; s < count; s++)
        {
            points[s] = [];
            normals[s] = [];
        }
        var step = (t1 - t0) / count;
        var polygon = new List<Vec3>(8);
        var scratch = new List<Vec3>(8);
        for (var t = 0; t + 2 < triangles.Length; t += 3)
        {
            Vec3 a = vertices[triangles[t]], b = vertices[triangles[t + 1]], c = vertices[triangles[t + 2]];
            double ta = Vec3.Dot(a - origin, axis), tb = Vec3.Dot(b - origin, axis), tc = Vec3.Dot(c - origin, axis);
            var first = Math.Clamp((int)Math.Floor((Math.Min(ta, Math.Min(tb, tc)) - t0) / step), 0, count - 1);
            var last = Math.Clamp((int)Math.Floor((Math.Max(ta, Math.Max(tb, tc)) - t0) / step), 0, count - 1);
            for (var s = first; s <= last; s++)
            {
                polygon.Clear();
                polygon.AddRange([a, b, c]);
                Clip(polygon, scratch, origin, axis, t0 + s * step, keepAbove: true);
                Clip(polygon, scratch, origin, axis, t0 + (s + 1) * step, keepAbove: false);
                if (polygon.Count < 3)
                    continue;
                for (var k = 1; k + 1 < polygon.Count; k++)
                {
                    var normal = Vec3.Cross(polygon[k] - polygon[0], polygon[k + 1] - polygon[0]);
                    if (normal.Length <= 1.0e-14)
                        continue;
                    normals[s].Add(normal);
                }
                points[s].AddRange(polygon);
            }
        }

        var parts = new List<ProxyPart>(count);
        var thickness = 0.0;
        for (var s = 0; s < count; s++)
        {
            if (normals[s].Count == 0)
                continue;
            var (centre, axes, half) = OrientedBox.Fit(points[s].ToArray(), normals[s].ToArray());
            var size = half * 2.0;
            thickness = Math.Max(thickness, Math.Min(size.X, Math.Min(size.Y, size.Z)));
            var rows = axes.Transpose();
            parts.Add(new ProxyPart(ProxyPartKind.Box, new Affine(Mat3.FromColumns(rows.Column(0) * size.X, rows.Column(1) * size.Y, rows.Column(2) * size.Z), centre)));
        }
        return (parts.ToArray(), thickness);
    }

    /// <summary>Clips the convex polygon to one side of the plane normal to <paramref name="axis"/> at <paramref name="t"/>.</summary>
    private static void Clip(List<Vec3> polygon, List<Vec3> scratch, Vec3 origin, Vec3 axis, double t, bool keepAbove)
    {
        if (polygon.Count == 0)
            return;
        scratch.Clear();
        double Side(Vec3 p) => (Vec3.Dot(p - origin, axis) - t) * (keepAbove ? 1.0 : -1.0);
        for (var i = 0; i < polygon.Count; i++)
        {
            var p = polygon[i];
            var q = polygon[(i + 1) % polygon.Count];
            double sp = Side(p), sq = Side(q);
            if (sp >= 0.0)
                scratch.Add(p);
            if ((sp >= 0.0) != (sq >= 0.0))
                scratch.Add(p + (q - p) * (sp / (sp - sq)));
        }
        polygon.Clear();
        polygon.AddRange(scratch);
    }
}
