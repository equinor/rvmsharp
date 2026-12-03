namespace RvmSharp.XRSlicing.Proxy;

using Geometry;

/// <summary>A small-volume oriented box around a point set (<c>oriented_box</c> in proxy_lod.py).</summary>
internal static class OrientedBox
{
    /// <summary>(centre, axes as rows, half extents).</summary>
    public static (Vec3 Centre, Mat3 Axes, Vec3 Half) Fit(Vec3[] points, Vec3[]? areaNormals)
    {
        if (points.Length > 8192)
        {
            var rng = new Rng(ProxyShape.Seed);
            points = rng.Choose(points.Length, 8192).Select(i => points[i]).ToArray();
        }
        var mean = Vec3.Zero;
        foreach (var p in points)
            mean += p;
        mean /= points.Length;
        var centred = points.Select(p => p - mean).ToArray();

        var scatter = new Mat3(0, 0, 0, 0, 0, 0, 0, 0, 0);
        foreach (var c in centred)
            scatter += Mat3.Outer(c, c);
        var vectors = SymmetricEigen.Decompose(scatter).Vectors;
        // rows in descending eigenvalue order
        var pca = RightHanded(new Mat3(
            vectors.M02, vectors.M12, vectors.M22,
            vectors.M01, vectors.M11, vectors.M21,
            vectors.M00, vectors.M10, vectors.M20));
        var candidates = new List<Mat3> { Mat3.Identity, pca };
        var firsts = new List<Vec3> { Row(pca, 0), Row(pca, 1), Row(pca, 2) };
        if (areaNormals is { Length: > 0 })
        {
            var weighted = new Mat3(0, 0, 0, 0, 0, 0, 0, 0, 0);
            var any = false;
            foreach (var n in areaNormals)
            {
                var weight = n.Length;
                if (weight <= 0)
                    continue;
                var unit = n / weight;
                weighted += Mat3.Outer(unit, unit) * weight;
                any = true;
            }
            if (any)
                firsts.Insert(0, SymmetricEigen.Decompose(weighted).Vectors.Column(2));
        }
        foreach (var first in firsts)
            candidates.Add(ScanFrame(centred, first));

        var lo = new Vec3(double.MaxValue, double.MaxValue, double.MaxValue);
        var hi = new Vec3(double.MinValue, double.MinValue, double.MinValue);
        foreach (var c in centred)
        {
            lo = Vec3.Min(lo, c);
            hi = Vec3.Max(hi, c);
        }
        var scale = Math.Max((hi - lo).MaxComponent, 1.0e-12);
        Mat3 best = Mat3.Identity;
        var bestVolume = double.PositiveInfinity;
        foreach (var axes in candidates)
        {
            var (low, high) = Extent(centred, axes);
            var extent = high - low + new Vec3(1, 1, 1) * (1.0e-3 * scale);
            var volume = extent.X * extent.Y * extent.Z;
            if (volume < bestVolume * (1.0 - 1.0e-9))
            {
                best = axes;
                bestVolume = volume;
            }
        }
        var (min, max) = Extent(points, best);
        var middle = (min + max) * 0.5;
        var centre = best.TransformRow(middle);
        return (centre, best, (max - min) * 0.5);
    }

    private static Vec3 Row(Mat3 m, int row) => m.Transpose().Column(row);

    private static (Vec3 Low, Vec3 High) Extent(Vec3[] points, Mat3 axes)
    {
        var low = new Vec3(double.MaxValue, double.MaxValue, double.MaxValue);
        var high = new Vec3(double.MinValue, double.MinValue, double.MinValue);
        foreach (var p in points)
        {
            var local = axes.Transform(p);
            low = Vec3.Min(low, local);
            high = Vec3.Max(high, local);
        }
        return (low, high);
    }

    /// <summary>Axes as rows; a left-handed set has its last row flipped.</summary>
    private static Mat3 RightHanded(Mat3 axes) =>
        axes.Determinant < 0 ? new Mat3(axes.M00, axes.M01, axes.M02, axes.M10, axes.M11, axes.M12, -axes.M20, -axes.M21, -axes.M22) : axes;

    private static Vec3 Perpendicular(Vec3 direction)
    {
        var abs = direction.Abs();
        var axis = abs.X <= abs.Y ? (abs.X <= abs.Z ? 0 : 2) : (abs.Y <= abs.Z ? 1 : 2);
        var first = Vec3.Cross(direction, Vec3.Zero.With(axis, 1.0));
        return first / first.Length;
    }

    /// <summary>The frame with <paramref name="first"/> as its third axis that minimises the cross-section box (1-degree steps).</summary>
    private static Mat3 ScanFrame(Vec3[] points, Vec3 first)
    {
        first /= first.Length;
        var e1 = Perpendicular(first);
        var e2 = Vec3.Cross(first, e1);
        var bestArea = double.PositiveInfinity;
        var bestAngle = 0;
        var px = new double[points.Length];
        var py = new double[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            px[i] = Vec3.Dot(points[i], e1);
            py[i] = Vec3.Dot(points[i], e2);
        }
        for (var degree = 0; degree < 90; degree++)
        {
            var angle = degree * Math.PI / 180.0;
            var cos = Math.Cos(angle);
            var sin = Math.Sin(angle);
            double alongMin = double.MaxValue, alongMax = double.MinValue, acrossMin = double.MaxValue, acrossMax = double.MinValue;
            for (var i = 0; i < px.Length; i++)
            {
                var along = px[i] * cos + py[i] * sin;
                var across = -px[i] * sin + py[i] * cos;
                alongMin = Math.Min(alongMin, along);
                alongMax = Math.Max(alongMax, along);
                acrossMin = Math.Min(acrossMin, across);
                acrossMax = Math.Max(acrossMax, across);
            }
            var area = (alongMax - alongMin) * (acrossMax - acrossMin);
            if (area < bestArea)
            {
                bestArea = area;
                bestAngle = degree;
            }
        }
        var best = bestAngle * Math.PI / 180.0;
        var u = e1 * Math.Cos(best) + e2 * Math.Sin(best);
        var v = Vec3.Cross(first, u);
        return RightHanded(new Mat3(u.X, u.Y, u.Z, v.X, v.Y, v.Z, first.X, first.Y, first.Z));
    }
}

/// <summary>2D boolean grid operations on the occupancy views.</summary>
internal static class Grid2D
{
    /// <summary>3x3 dilation, then 3x3 erosion with the border counted as set.</summary>
    public static bool[,] Closing(bool[,] mask)
    {
        int w = mask.GetLength(0), h = mask.GetLength(1);
        var dilated = new bool[w, h];
        for (var x = 0; x < w; x++)
        for (var y = 0; y < h; y++)
        {
            var any = false;
            for (var dx = -1; dx <= 1 && !any; dx++)
            for (var dy = -1; dy <= 1 && !any; dy++)
            {
                int u = x + dx, v = y + dy;
                any = u >= 0 && u < w && v >= 0 && v < h && mask[u, v];
            }
            dilated[x, y] = any;
        }
        var eroded = new bool[w, h];
        for (var x = 0; x < w; x++)
        for (var y = 0; y < h; y++)
        {
            var all = true;
            for (var dx = -1; dx <= 1 && all; dx++)
            for (var dy = -1; dy <= 1 && all; dy++)
            {
                int u = x + dx, v = y + dy;
                all = u < 0 || u >= w || v < 0 || v >= h || dilated[u, v];
            }
            eroded[x, y] = all;
        }
        return eroded;
    }

    /// <summary>
    /// Fills enclosed holes no wider than the shape is deep along the view: a pipe's bore seen end-on
    /// is a deep tunnel that hardly shows, a window frame's opening is shallow and stays open.
    /// </summary>
    public static bool[,] FillDeepHoles(bool[,] view, double depth, double cellU, double cellV)
    {
        int w = view.GetLength(0), h = view.GetLength(1);
        var label = new int[w, h];
        // 0: set, -1: outside, >0: hole component id
        var queue = new Queue<(int, int)>();
        for (var x = 0; x < w; x++)
        for (var y = 0; y < h; y++)
        {
            if (!view[x, y] && (x == 0 || y == 0 || x == w - 1 || y == h - 1))
            {
                label[x, y] = -1;
                queue.Enqueue((x, y));
            }
        }
        Flood(view, label, queue, -1);
        var holes = new List<int>();
        var filled = (bool[,])view.Clone();
        var cells = new List<(int, int)>();
        for (var x = 0; x < w; x++)
        for (var y = 0; y < h; y++)
        {
            if (view[x, y] || label[x, y] != 0)
                continue;
            var id = holes.Count + 1;
            label[x, y] = id;
            queue.Enqueue((x, y));
            cells.Clear();
            cells.Add((x, y));
            while (queue.Count > 0)
            {
                var (cx, cy) = queue.Dequeue();
                foreach (var (nx, ny) in Neighbours(cx, cy, w, h))
                {
                    if (view[nx, ny] || label[nx, ny] != 0)
                        continue;
                    label[nx, ny] = id;
                    queue.Enqueue((nx, ny));
                    cells.Add((nx, ny));
                }
            }
            holes.Add(cells.Count);
            if (2.0 * Math.Sqrt(cells.Count * cellU * cellV / Math.PI) <= depth)
            {
                foreach (var (fx, fy) in cells)
                    filled[fx, fy] = true;
            }
        }
        return filled;
    }

    private static void Flood(bool[,] view, int[,] label, Queue<(int, int)> queue, int id)
    {
        int w = view.GetLength(0), h = view.GetLength(1);
        while (queue.Count > 0)
        {
            var (x, y) = queue.Dequeue();
            foreach (var (nx, ny) in Neighbours(x, y, w, h))
            {
                if (view[nx, ny] || label[nx, ny] != 0)
                    continue;
                label[nx, ny] = id;
                queue.Enqueue((nx, ny));
            }
        }
    }

    private static IEnumerable<(int, int)> Neighbours(int x, int y, int w, int h)
    {
        if (x > 0)
            yield return (x - 1, y);
        if (x < w - 1)
            yield return (x + 1, y);
        if (y > 0)
            yield return (x, y - 1);
        if (y < h - 1)
            yield return (x, y + 1);
    }
}
