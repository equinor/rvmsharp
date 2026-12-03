namespace RvmSharp.XRSlicing.Proxy;

using Geometry;

/// <summary>
/// A template in its OBB frame: surface samples, occupancy grid (visual hull from the three OBB axes,
/// deep holes filled) and the distance field to the occupied cells (<c>_Shape</c> in proxy_lod.py).
/// </summary>
internal sealed class ProxyShape
{
    public const ulong Seed = 20261124;

    /// <summary>OBB centre in template-local space.</summary>
    public Vec3 Centre { get; }

    /// <summary>OBB axes as rows; <c>Axes.Transform(p - Centre)</c> gives frame coordinates.</summary>
    public Mat3 Axes { get; }

    public Vec3 Half { get; }

    public double Longest { get; }

    public int Nx { get; }

    public int Ny { get; }

    public int Nz { get; }

    public Vec3 Cell { get; }

    /// <summary>Surface samples in the OBB frame (vertices, area samples and edge samples).</summary>
    public Vec3[] Surface { get; }

    /// <summary><see cref="Surface"/> sorted by grid cell; cell <c>c</c> holds <c>[CellStart[c], CellStart[c + 1])</c>.</summary>
    private Vec3[] _bucketed = [];

    private int[] _cellStart = [];

    /// <summary>Area samples in the OBB frame for the template-to-proxy error.</summary>
    public Vec3[] ErrorPoints { get; }

    public bool[] Occupied { get; }

    public int OccupiedCount { get; }

    /// <summary>Distance from each cell centre to the nearest occupied cell.</summary>
    public double[] Distance { get; }

    public int CellCount => Nx * Ny * Nz;

    public int Index(int x, int y, int z) => (x * Ny + y) * Nz + z;

    public int Dimension(int axis) => axis switch
    {
        0 => Nx,
        1 => Ny,
        _ => Nz,
    };

    public ProxyShape(Vec3[] vertices, int[] triangles, ProxySettings settings)
    {
        var rng = new Rng(Seed);
        var triangleCount = triangles.Length / 3;
        var normals = new Vec3[triangleCount];
        var areas = new double[triangleCount];
        for (var t = 0; t < triangleCount; t++)
        {
            var a = vertices[triangles[t * 3]];
            normals[t] = Vec3.Cross(vertices[triangles[t * 3 + 1]] - a, vertices[triangles[t * 3 + 2]] - a);
            areas[t] = 0.5 * normals[t].Length;
        }
        var usedIndices = triangles.Distinct().Order().ToArray();
        var used = usedIndices.Length > 0 ? usedIndices.Select(i => vertices[i]).ToArray() : vertices;

        var (centre, axes, half) = OrientedBox.Fit(used, normals);
        Centre = centre;
        Axes = axes;
        Half = half;
        Longest = Math.Max(2.0 * half.MaxComponent, 1.0e-9);
        Nx = CellsAlong(half.X, settings);
        Ny = CellsAlong(half.Y, settings);
        Nz = CellsAlong(half.Z, settings);
        Cell = new Vec3(
            Math.Max(2.0 * half.X / Nx, 1.0e-12),
            Math.Max(2.0 * half.Y / Ny, 1.0e-12),
            Math.Max(2.0 * half.Z / Nz, 1.0e-12)
        );

        double[] cells = [Cell.X, Cell.Y, Cell.Z];
        Array.Sort(cells);
        var spacing = 0.5 * cells[1];
        var totalArea = areas.Sum();
        var density = totalArea / Math.Max(spacing * spacing, 1.0e-24);
        var wanted = (int)Math.Min(settings.MaxSamples, Math.Ceiling(density));
        var capped = density > settings.MaxSamples;
        var areaPoints = TriangleSamples(vertices, triangles, areas, wanted, rng);
        var edgePoints = EdgeSamples(vertices, triangles, spacing, settings.MaxSamples);

        var surface = new Vec3[used.Length + areaPoints.Count + edgePoints.Count];
        var n = 0;
        foreach (var p in used)
            surface[n++] = ToFrame(p);
        foreach (var p in areaPoints)
            surface[n++] = ToFrame(p);
        foreach (var p in edgePoints)
            surface[n++] = ToFrame(p);
        Surface = surface;

        if (areaPoints.Count > settings.ErrorSamples)
            areaPoints = rng.Choose(areaPoints.Count, settings.ErrorSamples).Select(i => areaPoints[i]).ToList();
        ErrorPoints = (areaPoints.Count > 0 ? areaPoints : used.ToList()).Select(ToFrame).ToArray();

        var grid = new bool[CellCount];
        var cellOf = new int[Surface.Length];
        _cellStart = new int[CellCount + 1];
        for (var i = 0; i < Surface.Length; i++)
        {
            var (x, y, z) = CellIndex(Surface[i]);
            var cell = Index(x, y, z);
            grid[cell] = true;
            cellOf[i] = cell;
            _cellStart[cell + 1]++;
        }
        for (var c = 0; c < CellCount; c++)
            _cellStart[c + 1] += _cellStart[c];
        _bucketed = new Vec3[Surface.Length];
        var fill = (int[])_cellStart.Clone();
        for (var i = 0; i < Surface.Length; i++)
            _bucketed[fill[cellOf[i]]++] = Surface[i];
        // view a holds the projection along axis a over the other two axes, in array order
        var views = new bool[3][,];
        views[0] = new bool[Ny, Nz];
        views[1] = new bool[Nx, Nz];
        views[2] = new bool[Nx, Ny];
        for (var x = 0; x < Nx; x++)
        for (var y = 0; y < Ny; y++)
        for (var z = 0; z < Nz; z++)
        {
            if (!grid[Index(x, y, z)])
                continue;
            views[0][y, z] = true;
            views[1][x, z] = true;
            views[2][x, y] = true;
        }
        if (capped)
        {
            for (var axis = 0; axis < 3; axis++)
                views[axis] = Grid2D.Closing(views[axis]);
        }
        views[0] = Grid2D.FillDeepHoles(views[0], 2.0 * half.X, Cell.Y, Cell.Z);
        views[1] = Grid2D.FillDeepHoles(views[1], 2.0 * half.Y, Cell.X, Cell.Z);
        views[2] = Grid2D.FillDeepHoles(views[2], 2.0 * half.Z, Cell.X, Cell.Y);

        Occupied = new bool[CellCount];
        for (var x = 0; x < Nx; x++)
        for (var y = 0; y < Ny; y++)
        for (var z = 0; z < Nz; z++)
        {
            if (views[0][y, z] && views[1][x, z] && views[2][x, y])
            {
                Occupied[Index(x, y, z)] = true;
                OccupiedCount++;
            }
        }
        Distance = DistanceField();
    }

    private int CellsAlong(double half, ProxySettings settings)
    {
        if (half <= 1.0e-9 * Longest)
            return 1;
        var cells = (int)Math.Ceiling(2.0 * half / Longest * settings.Resolution - 1.0e-9);
        return Math.Clamp(cells, Math.Min(settings.MinCells, settings.Resolution), settings.Resolution);
    }

    public Vec3 ToFrame(Vec3 p) => Axes.Transform(p - Centre);

    /// <summary>Calls <paramref name="visit"/> for every surface sample inside the frame box [lo, hi].</summary>
    public void SurfaceIn<TState>(Vec3 lo, Vec3 hi, ref TState state, SurfaceVisitor<TState> visit)
    {
        var (x0, y0, z0) = CellIndex(lo);
        var (x1, y1, z1) = CellIndex(hi);
        for (var x = x0; x <= x1; x++)
        for (var y = y0; y <= y1; y++)
        {
            var start = _cellStart[Index(x, y, z0)];
            var end = _cellStart[Index(x, y, z1) + 1];
            for (var i = start; i < end; i++)
            {
                var p = _bucketed[i];
                if (p.X < lo.X || p.Y < lo.Y || p.Z < lo.Z || p.X > hi.X || p.Y > hi.Y || p.Z > hi.Z)
                    continue;
                visit(ref state, p);
            }
        }
    }

    public delegate void SurfaceVisitor<TState>(ref TState state, Vec3 point);

    public (int X, int Y, int Z) CellIndex(Vec3 local) =>
        (
            Math.Clamp((int)Math.Floor((local.X + Half.X) / Cell.X), 0, Nx - 1),
            Math.Clamp((int)Math.Floor((local.Y + Half.Y) / Cell.Y), 0, Ny - 1),
            Math.Clamp((int)Math.Floor((local.Z + Half.Z) / Cell.Z), 0, Nz - 1)
        );

    /// <summary>Frame bounds of grid cell bounds.</summary>
    public (Vec3 Low, Vec3 High) GridBounds((int X, int Y, int Z) low, (int X, int Y, int Z) high) =>
        (
            new Vec3(-Half.X + low.X * Cell.X, -Half.Y + low.Y * Cell.Y, -Half.Z + low.Z * Cell.Z),
            new Vec3(-Half.X + high.X * Cell.X, -Half.Y + high.Y * Cell.Y, -Half.Z + high.Z * Cell.Z)
        );

    /// <summary>Distance from a frame point to the nearest occupied cell, outside the grid included.</summary>
    public double HullDistance(Vec3 local)
    {
        var outside = new Vec3(
            Math.Max(Math.Abs(local.X) - Half.X, 0.0),
            Math.Max(Math.Abs(local.Y) - Half.Y, 0.0),
            Math.Max(Math.Abs(local.Z) - Half.Z, 0.0)
        ).Length;
        var (x, y, z) = CellIndex(local);
        return Distance[Index(x, y, z)] + outside;
    }

    /// <summary>Separable exact distance: the per-axis gap is <c>max(|i - j| - 0.5, 0) * cell</c>.</summary>
    private double[] DistanceField()
    {
        var field = new double[CellCount];
        for (var i = 0; i < field.Length; i++)
            field[i] = Occupied[i] ? 0.0 : double.PositiveInfinity;
        int[] dims = [Nx, Ny, Nz];
        double[] cell = [Cell.X, Cell.Y, Cell.Z];
        for (var axis = 0; axis < 3; axis++)
        {
            var n = dims[axis];
            if (n == 1)
                continue;
            var offsets = new double[n];
            for (var step = 0; step < n; step++)
            {
                var gap = Math.Max(step - 0.5, 0.0) * cell[axis];
                offsets[step] = gap * gap;
            }
            var line = new double[n];
            var stride = axis switch
            {
                0 => Ny * Nz,
                1 => Nz,
                _ => 1,
            };
            for (var x = 0; x < (axis == 0 ? 1 : Nx); x++)
            for (var y = 0; y < (axis == 1 ? 1 : Ny); y++)
            for (var z = 0; z < (axis == 2 ? 1 : Nz); z++)
            {
                var start = Index(x, y, z);
                for (var i = 0; i < n; i++)
                    line[i] = field[start + i * stride];
                for (var i = 0; i < n; i++)
                {
                    var best = double.PositiveInfinity;
                    for (var j = 0; j < n; j++)
                        best = Math.Min(best, line[j] + offsets[Math.Abs(i - j)]);
                    field[start + i * stride] = best;
                }
            }
        }
        for (var i = 0; i < field.Length; i++)
            field[i] = Math.Sqrt(field[i]);
        return field;
    }

    /// <summary>Area-proportional random points on the triangles (<c>_triangle_samples</c>).</summary>
    public static List<Vec3> TriangleSamples(Vec3[] vertices, int[] triangles, double[] areas, int count, Rng rng)
    {
        var result = new List<Vec3>();
        var total = areas.Sum();
        if (total <= 0 || count <= 0)
            return result;
        for (var t = 0; t < areas.Length; t++)
        {
            var per = (int)Math.Floor(areas[t] / total * count + rng.NextDouble());
            if (per <= 0)
                continue;
            var a = vertices[triangles[t * 3]];
            var b = vertices[triangles[t * 3 + 1]];
            var c = vertices[triangles[t * 3 + 2]];
            for (var k = 0; k < per; k++)
            {
                var r1 = Math.Sqrt(rng.NextDouble());
                var r2 = rng.NextDouble();
                result.Add(a * (1.0 - r1) + b * (r1 * (1.0 - r2)) + c * (r1 * r2));
            }
        }
        return result;
    }

    /// <summary>Evenly spaced points along every triangle edge longer than <paramref name="spacing"/>.</summary>
    public static List<Vec3> EdgeSamples(Vec3[] vertices, int[] triangles, double spacing, int limit)
    {
        var edges = new List<(Vec3 Start, Vec3 End, int Count)>();
        long total = 0;
        for (var t = 0; t < triangles.Length; t += 3)
        {
            for (var e = 0; e < 3; e++)
            {
                var start = vertices[triangles[t + e]];
                var end = vertices[triangles[t + (e + 1) % 3]];
                var length = (end - start).Length;
                if (length <= spacing)
                    continue;
                var count = (int)Math.Min(Math.Ceiling(length / spacing), 64);
                edges.Add((start, end, count));
                total += count;
            }
        }
        var result = new List<Vec3>();
        if (edges.Count == 0)
            return result;
        var factor = total > limit ? limit / (double)total : 1.0;
        foreach (var (start, end, original) in edges)
        {
            var count = factor < 1.0 ? Math.Max(1, (int)(original * factor)) : original;
            for (var k = 0; k < count; k++)
                result.Add(start + (end - start) * ((k + 0.5) / count));
        }
        return result;
    }
}
