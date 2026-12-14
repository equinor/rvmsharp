namespace RvmSharp.XRSlicing.Proxy;

using Deform;
using Geometry;

/// <summary>
/// How well a level's parts stand in for the template, measured on what is drawn (the shared meshes
/// placed by the parts): cost, silhouette and size.
/// </summary>
/// <param name="Triangles">Triangles drawn for the level.</param>
/// <param name="CostRatio"><paramref name="Triangles"/> over the template's.</param>
/// <param name="Silhouette">Worst view: silhouette pixels shared by both over pixels covered by either (1 = identical).</param>
/// <param name="MeanSilhouette">The same, averaged over the views.</param>
/// <param name="Missing">Worst view: share of the template's silhouette the parts leave open.</param>
/// <param name="Added">Worst view: silhouette the parts add, as a share of the template's.</param>
/// <param name="Size">Largest difference in extent along an OBB axis, relative to the template's extent there.</param>
public readonly record struct LevelQuality(int Triangles, double CostRatio, double Silhouette, double MeanSilhouette, double Missing, double Added, double Size)
{
    /// <summary>Worst view: the area the parts cover that the template does not, as the template's largest placement shows it (<see cref="ProxySettings.PlacementScale"/>).</summary>
    public double AddedArea { get; init; }

    public static LevelQuality Self(int templateTriangles) => new(templateTriangles, 1.0, 1.0, 1.0, 0.0, 0.0, 0.0);

    /// <summary>
    /// Whether the stand-in may replace the template at a fitted level (0 = L1): cheap enough, close enough in
    /// silhouette and in size. A stand-in that looks the same and costs no more always may.
    /// </summary>
    public bool Passes(int level, ProxySettings settings)
    {
        if (CostRatio <= 1.0 && Silhouette >= 0.98 && Size <= 0.02)
            return true;
        // One view is enough to give a stand-in away: a ring drawn as a disc, a dished end as a block. Where what it
        // adds in its worst view is both a good part of the template and large enough to see from the level's
        // distance, the average over the views does not save it.
        if (settings.MaxAdded > 0.0 && Added > settings.MaxAdded)
        {
            var distance = settings.LevelDistances[Math.Min(level, settings.LevelDistances.Length - 1)];
            if (AddedArea > Math.Pow(settings.Allowance * distance, 2.0))
                return false;
        }
        var minimum = level < settings.MinSilhouette.Length ? settings.MinSilhouette[level] : 0.0;
        // a stand-in that is hard to tell from the template is worth a smaller saving
        var close = settings.CloseSilhouette > 0.0 && MeanSilhouette >= settings.CloseSilhouette;
        var maxCost = close ? Math.Max(settings.MaxCostRatio, settings.MaxCloseCostRatio) : settings.MaxCostRatio;
        return (settings.MaxCostRatio <= 0.0 || CostRatio <= maxCost)
            && MeanSilhouette >= minimum
            && (settings.MaxSizeError <= 0.0 || Size <= settings.MaxSizeError);
    }
}

public static class ProxyQuality
{
    /// <summary>The three OBB axes and the four body diagonals.</summary>
    public const int Views = 7;

    private static readonly (Vec3[] Vertices, int[] Triangles) BoxMesh = Shared(ProxyMeshes.Box);
    private static readonly (Vec3[] Vertices, int[] Triangles) CylinderMesh = Shared(ProxyMeshes.Cylinder);
    private static readonly (Vec3[] Vertices, int[] Triangles) CylinderLowMesh = Shared(ProxyMeshes.CylinderLow);
    private static readonly (Vec3[] Vertices, int[] Triangles) CylinderHighMesh = Shared(ProxyMeshes.CylinderHigh);

    /// <summary>
    /// Sides (6, 12 or 24) a cylinder part is drawn with at a fitted level: the fewest whose facets (sagitta
    /// r (1 - cos(pi / N))) stay within the pixel error at the level's nearest distance.
    /// </summary>
    public static int CylinderSides(ProxyPart part, int level, ProxySettings settings)
    {
        var radius = 0.5 * Math.Max(settings.ScaledLength(part.Matrix.Linear.Column(0)), settings.ScaledLength(part.Matrix.Linear.Column(1)));
        var distance = settings.LevelDistances[Math.Min(level, settings.LevelDistances.Length - 1)];
        var perMetre = settings.PixelsPerRadian / distance;
        return radius * 0.1340 * perMetre <= settings.SidesPixelError ? 6 : radius * 0.0341 * perMetre <= settings.SidesPixelError ? 12 : 24;
    }

    private static (Vec3[] Vertices, int[] Triangles) Cylinder(ProxyPart part, int level, ProxySettings settings) =>
        CylinderSides(part, level, settings) switch
        {
            6 => CylinderLowMesh,
            12 => CylinderMesh,
            _ => CylinderHighMesh,
        };

    private static (Vec3[], int[]) Shared(string id)
    {
        var (vertices, _, triangles, _) = ProxyMeshes.Mesh(id);
        return (vertices, triangles);
    }

    /// <summary>
    /// Triangles the sectorJob draws for a part at a fitted level (0 = L1): a box thinner than the level's
    /// plane fraction becomes a plane, the last fitted level uses the 6-sided cylinder.
    /// </summary>
    public static int PartTriangles(ProxyPart part, int level, int templateTriangles, ProxySettings settings)
    {
        switch (part.Kind)
        {
            case ProxyPartKind.Self:
                return templateTriangles;
            case ProxyPartKind.Cylinder:
                return Cylinder(part, level, settings).Triangles.Length / 3;
            case ProxyPartKind.Box:
            {
                double[] sides = [part.Matrix.Linear.Column(0).Length, part.Matrix.Linear.Column(1).Length, part.Matrix.Linear.Column(2).Length];
                Array.Sort(sides);
                var fraction = level < settings.PlaneFractions.Length ? settings.PlaneFractions[level] : 0.0;
                return sides[0] < fraction * sides[1] ? 4 : 12;
            }
            case ProxyPartKind.Deform:
                return DeformableTemplates.CanonicalMesh(part.Variant!.Kind, part.Variant.Segments, part.Variant.Caps).Triangles.Length / 3;
            default:
                return 12;
        }
    }

    /// <summary>Whether one part is a plane: a box thinner than the level's plane fraction of its middle side.</summary>
    public static bool IsPlanePart(ProxyPart part, int level, ProxySettings settings)
    {
        if (part.Kind != ProxyPartKind.Box)
            return false;
        double[] sides = [part.Matrix.Linear.Column(0).Length, part.Matrix.Linear.Column(1).Length, part.Matrix.Linear.Column(2).Length];
        Array.Sort(sides);
        var fraction = level < settings.PlaneFractions.Length ? settings.PlaneFractions[level] : 0.0;
        return sides[0] < fraction * sides[1];
    }

    /// <summary>Whether the level is drawn as one plane (a single box thinner than the level's plane fraction, as <see cref="PartTriangles"/> draws it).</summary>
    public static bool IsPlane(ProxyPart[] parts, int level, ProxySettings settings)
    {
        if (parts.Length != 1 || parts[0].Kind != ProxyPartKind.Box)
            return false;
        double[] sides = [parts[0].Matrix.Linear.Column(0).Length, parts[0].Matrix.Linear.Column(1).Length, parts[0].Matrix.Linear.Column(2).Length];
        Array.Sort(sides);
        var fraction = level < settings.PlaneFractions.Length ? settings.PlaneFractions[level] : 0.0;
        return sides[0] < fraction * sides[1];
    }

    /// <summary>
    /// How much of the stand-in's footprint the template covers, seen along the OBB's thinnest axis (a 64 x 64 raster
    /// over the OBB face): template pixels inside the stand-in over the stand-in's pixels. <paramref name="parts"/>
    /// null = the whole face rectangle (a plane over the OBB).
    /// </summary>
    public static double FaceFill(Vec3[] vertices, int[] triangles, Affine obb, ProxyPart[]? parts, int level, ProxySettings settings)
    {
        var columns = new[] { obb.Linear.Column(0), obb.Linear.Column(1), obb.Linear.Column(2) };
        var thin = 0;
        for (var i = 1; i < 3; i++)
        {
            if (columns[i].LengthSquared < columns[thin].LengthSquared)
                thin = i;
        }
        Vec3[]? proxyVertices = null;
        int[]? proxyTriangles = null;
        if (parts != null)
            (proxyVertices, proxyTriangles) = LevelMesh(parts, level, settings);
        return ProjectedFill(vertices, triangles, obb.Translation, columns[(thin + 1) % 3], columns[(thin + 2) % 3], proxyVertices, proxyTriangles);
    }

    /// <summary>
    /// Template pixels inside the stand-in over the stand-in's pixels, on a 64 x 64 grid over the rectangle
    /// <paramref name="centre"/> +- <paramref name="axisU"/>/2 +- <paramref name="axisV"/>/2 (a one pixel margin keeps
    /// geometry outside it from marking the grid). No stand-in mesh = the whole rectangle.
    /// </summary>
    internal static double ProjectedFill(Vec3[] vertices, int[] triangles, Vec3 centre, Vec3 axisU, Vec3 axisV, Vec3[]? proxyVertices, int[]? proxyTriangles)
    {
        const int Grid = 64;
        const int Size = Grid + 2;
        double lengthU = axisU.LengthSquared, lengthV = axisV.LengthSquared;
        if (lengthU < 1.0e-24 || lengthV < 1.0e-24)
            return 1.0;
        double[] Along(Vec3[] points, Vec3 axis, double lengthSquared) =>
            points.Select(p => Vec3.Dot(p - centre, axis) / lengthSquared + 0.5).ToArray();
        var mask = new byte[Size * Size];
        Raster(mask, 1, Size, Size, Along(vertices, axisU, lengthU), Along(vertices, axisV, lengthV), triangles, 0.0, 0.0, Grid);
        if (proxyVertices != null && proxyTriangles != null)
            Raster(mask, 2, Size, Size, Along(proxyVertices, axisU, lengthU), Along(proxyVertices, axisV, lengthV), proxyTriangles, 0.0, 0.0, Grid);
        int proxy = 0, both = 0;
        for (var y = 1; y <= Grid; y++)
        {
            for (var x = 1; x <= Grid; x++)
            {
                var value = mask[y * Size + x];
                if (proxyVertices != null && (value & 2) == 0)
                    continue;
                proxy++;
                if ((value & 1) != 0)
                    both++;
            }
        }
        return proxy > 0 ? both / (double)proxy : 0.0;
    }

    /// <summary>
    /// The radius, in template units, of the largest disc inside the rectangle <paramref name="centre"/> +-
    /// <paramref name="axisU"/>/2 +- <paramref name="axisV"/>/2 that holds no template triangle (64 x 64 raster, distance
    /// transform of the empty cells; the rectangle's edge and, with a stand-in mesh, everything outside its footprint
    /// count as filled). Same raster as <see cref="ProjectedFill"/>; no stand-in mesh = the whole rectangle.
    /// </summary>
    internal static double ProjectedGap(Vec3[] vertices, int[] triangles, Vec3 centre, Vec3 axisU, Vec3 axisV, Vec3[]? proxyVertices, int[]? proxyTriangles)
    {
        const int Grid = 64;
        const int Size = Grid + 2;
        double lengthU = axisU.LengthSquared, lengthV = axisV.LengthSquared;
        if (lengthU < 1.0e-24 || lengthV < 1.0e-24)
            return 0.0;
        double[] Along(Vec3[] points, Vec3 axis, double lengthSquared) =>
            points.Select(p => Vec3.Dot(p - centre, axis) / lengthSquared + 0.5).ToArray();
        var mask = new byte[Size * Size];
        Raster(mask, 1, Size, Size, Along(vertices, axisU, lengthU), Along(vertices, axisV, lengthV), triangles, 0.0, 0.0, Grid);
        if (proxyVertices != null && proxyTriangles != null)
            Raster(mask, 2, Size, Size, Along(proxyVertices, axisU, lengthU), Along(proxyVertices, axisV, lengthV), proxyTriangles, 0.0, 0.0, Grid);
        var hasProxy = proxyVertices != null && proxyTriangles != null;
        bool Empty(int x, int y)
        {
            if (x < 1 || y < 1 || x > Grid || y > Grid)
                return false;
            var value = mask[y * Size + x];
            return (value & 1) == 0 && (!hasProxy || (value & 2) != 0);
        }
        double pixelU = Math.Sqrt(lengthU) / Grid, pixelV = Math.Sqrt(lengthV) / Grid;
        // per column: the distance to the nearest filled cell above / below (rows 0 and Grid + 1 are the edge)
        var column = new double[Size * Size];
        for (var x = 0; x < Size; x++)
        {
            var last = int.MinValue / 2;
            var near = new int[Size];
            for (var y = 0; y < Size; y++)
            {
                if (!Empty(x, y))
                    last = y;
                near[y] = y - last;
            }
            last = int.MaxValue / 2;
            for (var y = Size - 1; y >= 0; y--)
            {
                if (!Empty(x, y))
                    last = y;
                near[y] = Math.Min(near[y], last - y);
                column[y * Size + x] = near[y] * pixelV;
            }
        }
        var best = 0.0;
        for (var y = 1; y <= Grid; y++)
        {
            for (var x = 1; x <= Grid; x++)
            {
                if (!Empty(x, y))
                    continue;
                var d2 = double.MaxValue;
                for (var other = 0; other < Size; other++)
                {
                    var dx = (x - other) * pixelU;
                    var dy = column[y * Size + other];
                    d2 = Math.Min(d2, dx * dx + dy * dy);
                }
                best = Math.Max(best, d2);
            }
        }
        return Math.Sqrt(best);
    }

    /// <summary>The largest empty disc of the template over the stand-in's footprint along the OBB's thinnest axis (see <see cref="ProjectedGap"/>); null parts = the whole OBB face.</summary>
    public static double FaceGap(Vec3[] vertices, int[] triangles, Affine obb, ProxyPart[]? parts, int level, ProxySettings settings)
    {
        var columns = new[] { obb.Linear.Column(0), obb.Linear.Column(1), obb.Linear.Column(2) };
        var thin = 0;
        for (var i = 1; i < 3; i++)
        {
            if (columns[i].LengthSquared < columns[thin].LengthSquared)
                thin = i;
        }
        Vec3[]? proxyVertices = null;
        int[]? proxyTriangles = null;
        if (parts != null)
            (proxyVertices, proxyTriangles) = LevelMesh(parts, level, settings);
        return ProjectedGap(vertices, triangles, obb.Translation, columns[(thin + 1) % 3], columns[(thin + 2) % 3], proxyVertices, proxyTriangles);
    }

    /// <summary>The diagonal of the bounding box of the template's triangles.</summary>
    public static double Diagonal(Vec3[] vertices, int[] triangles)
    {
        Vec3 low = new(double.MaxValue, double.MaxValue, double.MaxValue), high = new(double.MinValue, double.MinValue, double.MinValue);
        foreach (var index in triangles)
        {
            low = Vec3.Min(low, vertices[index]);
            high = Vec3.Max(high, vertices[index]);
        }
        return triangles.Length == 0 ? 0.0 : (high - low).Length;
    }

    public static int LevelTriangles(ProxyPart[] parts, int level, int templateTriangles, ProxySettings settings) =>
        parts.Sum(part => PartTriangles(part, level, templateTriangles, settings));

    /// <summary>The drawn mesh of a level's parts in template-local space (nothing for <c>self</c> parts).</summary>
    public static (Vec3[] Vertices, int[] Triangles) LevelMesh(ProxyPart[] parts, int level, ProxySettings? settings = null)
    {
        settings ??= new ProxySettings();
        var vertices = new List<Vec3>();
        var triangles = new List<int>();
        foreach (var part in parts)
        {
            if (part.Kind == ProxyPartKind.Self)
                continue;
            var offset = vertices.Count;
            if (part.Kind == ProxyPartKind.Deform)
            {
                var fit = part.Variant!;
                foreach (var v in DeformableTemplates.Deform(fit.Kind, fit.Segments, fit.Variant))
                    vertices.Add(part.Matrix.Apply(v));
                foreach (var index in DeformableTemplates.CanonicalMesh(fit.Kind, fit.Segments, fit.Caps).Triangles)
                    triangles.Add(offset + index);
                continue;
            }
            var mesh = part.Kind == ProxyPartKind.Cylinder ? Cylinder(part, level, settings) : BoxMesh;
            foreach (var v in mesh.Vertices)
                vertices.Add(part.Matrix.Apply(v));
            foreach (var index in mesh.Triangles)
                triangles.Add(offset + index);
        }
        return (vertices.ToArray(), triangles.ToArray());
    }

    public static LevelQuality Measure(
        Vec3[] vertices,
        int[] triangles,
        Affine obb,
        ProxyPart[] parts,
        int level,
        ProxySettings settings,
        Action<int, byte[], int, int>? onView = null
    )
    {
        var templateTriangles = triangles.Length / 3;
        if (parts.Length > 0 && parts.All(part => part.Kind == ProxyPartKind.Self))
            return LevelQuality.Self(templateTriangles);
        var drawn = LevelTriangles(parts, level, templateTriangles, settings);
        var (proxyVertices, proxyTriangles) = LevelMesh(parts, level, settings);
        return MeasureMesh(vertices, triangles, obb, proxyVertices, proxyTriangles, drawn, settings, onView);
    }

    /// <summary>The same for any stand-in mesh in template-local space, drawn with <paramref name="drawn"/> triangles.</summary>
    public static LevelQuality MeasureMesh(
        Vec3[] vertices,
        int[] triangles,
        Affine obb,
        Vec3[] proxyVertices,
        int[] proxyTriangles,
        int drawn,
        ProxySettings settings,
        Action<int, byte[], int, int>? onView = null
    )
    {
        var templateTriangles = triangles.Length / 3;
        var cost = drawn / (double)Math.Max(templateTriangles, 1);
        if (proxyTriangles.Length == 0)
            return new LevelQuality(drawn, cost, 0.0, 0.0, 1.0, 0.0, 1.0);

        var frame = Frame(obb);
        var used = new bool[vertices.Length];
        foreach (var index in triangles)
            used[index] = true;

        // extents along the OBB axes
        var size = 0.0;
        var templateExtent = new double[3];
        var proxyExtent = new double[3];
        for (var axis = 0; axis < 3; axis++)
        {
            double low = double.MaxValue, high = double.MinValue;
            for (var i = 0; i < vertices.Length; i++)
            {
                if (!used[i])
                    continue;
                var t = Vec3.Dot(vertices[i], frame[axis]);
                low = Math.Min(low, t);
                high = Math.Max(high, t);
            }
            templateExtent[axis] = high - low;
            low = double.MaxValue;
            high = double.MinValue;
            foreach (var v in proxyVertices)
            {
                var t = Vec3.Dot(v, frame[axis]);
                low = Math.Min(low, t);
                high = Math.Max(high, t);
            }
            proxyExtent[axis] = high - low;
        }
        var longest = Math.Max(templateExtent.Max(), 1.0e-12);
        for (var axis = 0; axis < 3; axis++)
            size = Math.Max(size, Math.Abs(proxyExtent[axis] - templateExtent[axis]) / Math.Max(templateExtent[axis], 0.1 * longest));

        double silhouette = 1.0, missing = 0.0, added = 0.0, sum = 0.0, addedArea = 0.0;
        var resolution = Math.Max(settings.SilhouetteResolution, 8);
        var tu = new double[vertices.Length];
        var tv = new double[vertices.Length];
        var pu = new double[proxyVertices.Length];
        var pv = new double[proxyVertices.Length];
        byte[] mask = [];
        for (var view = 0; view < Views; view++)
        {
            var (u, v) = ViewAxes(frame, view);
            double lowU = double.MaxValue, lowV = double.MaxValue, highU = double.MinValue, highV = double.MinValue;
            for (var i = 0; i < vertices.Length; i++)
            {
                tu[i] = Vec3.Dot(vertices[i], u);
                tv[i] = Vec3.Dot(vertices[i], v);
                if (!used[i])
                    continue;
                lowU = Math.Min(lowU, tu[i]);
                highU = Math.Max(highU, tu[i]);
                lowV = Math.Min(lowV, tv[i]);
                highV = Math.Max(highV, tv[i]);
            }
            for (var i = 0; i < proxyVertices.Length; i++)
            {
                pu[i] = Vec3.Dot(proxyVertices[i], u);
                pv[i] = Vec3.Dot(proxyVertices[i], v);
                lowU = Math.Min(lowU, pu[i]);
                highU = Math.Max(highU, pu[i]);
                lowV = Math.Min(lowV, pv[i]);
                highV = Math.Max(highV, pv[i]);
            }
            var scale = (resolution - 2) / Math.Max(Math.Max(highU - lowU, highV - lowV), 1.0e-12);
            var width = Math.Clamp((int)Math.Ceiling((highU - lowU) * scale) + 2, 3, resolution);
            var height = Math.Clamp((int)Math.Ceiling((highV - lowV) * scale) + 2, 3, resolution);
            if (mask.Length < width * height)
                mask = new byte[resolution * resolution];
            Array.Clear(mask, 0, width * height);
            Raster(mask, 1, width, height, tu, tv, triangles, lowU, lowV, scale);
            Raster(mask, 2, width, height, pu, pv, proxyTriangles, lowU, lowV, scale);
            int both = 0, either = 0, template = 0;
            for (var i = 0; i < width * height; i++)
            {
                var value = mask[i];
                if (value == 0)
                    continue;
                either++;
                if (value == 3)
                    both++;
                if ((value & 1) != 0)
                    template++;
            }
            var shared = either > 0 ? both / (double)either : 1.0;
            silhouette = Math.Min(silhouette, shared);
            sum += shared;
            if (template > 0)
            {
                missing = Math.Max(missing, (template - both) / (double)template);
                added = Math.Max(added, (either - template) / (double)template);
            }
            var direction = Vec3.Cross(u, v);
            addedArea = Math.Max(addedArea, (either - template) / (scale * scale) * settings.AreaScale(direction / Math.Max(direction.Length, 1.0e-30)));
            onView?.Invoke(view, mask, width, height);
        }
        return new LevelQuality(drawn, cost, silhouette, sum / Views, missing, added, size) { AddedArea = addedArea };
    }

    /// <summary>Orthonormal OBB axes; a flat side takes the direction the others leave.</summary>
    private static Vec3[] Frame(Affine obb)
    {
        var columns = new[] { obb.Linear.Column(0), obb.Linear.Column(1), obb.Linear.Column(2) };
        var order = new[] { 0, 1, 2 };
        Array.Sort(order, (a, b) => columns[b].LengthSquared.CompareTo(columns[a].LengthSquared));
        var frame = new Vec3[3];
        var first = columns[order[0]];
        frame[order[0]] = first.Length > 1.0e-30 ? first / first.Length : new Vec3(1, 0, 0);
        var second = columns[order[1]] - frame[order[0]] * Vec3.Dot(columns[order[1]], frame[order[0]]);
        if (second.Length <= 1.0e-9 * Math.Max(first.Length, 1.0e-30))
        {
            var helper = Math.Abs(frame[order[0]].X) < 0.9 ? new Vec3(1, 0, 0) : new Vec3(0, 1, 0);
            second = Vec3.Cross(frame[order[0]], helper);
        }
        frame[order[1]] = second / second.Length;
        frame[order[2]] = Vec3.Cross(frame[order[0]], frame[order[1]]);
        return frame;
    }

    private static (Vec3 U, Vec3 V) ViewAxes(Vec3[] frame, int view)
    {
        if (view < 3)
            return (frame[(view + 1) % 3], frame[(view + 2) % 3]);
        var k = view - 3;
        var direction = frame[0] * ((k & 1) == 0 ? 1.0 : -1.0) + frame[1] * ((k & 2) == 0 ? 1.0 : -1.0) + frame[2];
        direction /= direction.Length;
        var u = Vec3.Cross(direction, frame[2]);
        u /= u.Length;
        return (u, Vec3.Cross(direction, u));
    }

    /// <summary>Sets <paramref name="bit"/> for every pixel a triangle covers (pixel centres) or one of its edges crosses.</summary>
    internal static void Raster(byte[] mask, byte bit, int width, int height, double[] us, double[] vs, int[] triangles, double lowU, double lowV, double scale)
    {
        for (var t = 0; t + 2 < triangles.Length; t += 3)
        {
            double ax = (us[triangles[t]] - lowU) * scale + 1, ay = (vs[triangles[t]] - lowV) * scale + 1;
            double bx = (us[triangles[t + 1]] - lowU) * scale + 1, by = (vs[triangles[t + 1]] - lowV) * scale + 1;
            double cx = (us[triangles[t + 2]] - lowU) * scale + 1, cy = (vs[triangles[t + 2]] - lowV) * scale + 1;
            Line(mask, bit, width, height, ax, ay, bx, by);
            Line(mask, bit, width, height, bx, by, cx, cy);
            Line(mask, bit, width, height, cx, cy, ax, ay);
            var area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
            if (Math.Abs(area) < 1.0e-9)
                continue;
            var sign = area > 0 ? 1.0 : -1.0;
            var x0 = Math.Max((int)Math.Floor(Math.Min(ax, Math.Min(bx, cx))), 0);
            var x1 = Math.Min((int)Math.Floor(Math.Max(ax, Math.Max(bx, cx))), width - 1);
            var y0 = Math.Max((int)Math.Floor(Math.Min(ay, Math.Min(by, cy))), 0);
            var y1 = Math.Min((int)Math.Floor(Math.Max(ay, Math.Max(by, cy))), height - 1);
            for (var y = y0; y <= y1; y++)
            {
                var py = y + 0.5;
                for (var x = x0; x <= x1; x++)
                {
                    var px = x + 0.5;
                    if (
                        sign * ((bx - ax) * (py - ay) - (by - ay) * (px - ax)) >= 0
                        && sign * ((cx - bx) * (py - by) - (cy - by) * (px - bx)) >= 0
                        && sign * ((ax - cx) * (py - cy) - (ay - cy) * (px - cx)) >= 0
                    )
                        mask[y * width + x] |= bit;
                }
            }
        }
    }

    private static void Line(byte[] mask, byte bit, int width, int height, double ax, double ay, double bx, double by)
    {
        var steps = (int)Math.Ceiling(2.0 * Math.Max(Math.Abs(bx - ax), Math.Abs(by - ay))) + 1;
        for (var k = 0; k <= steps; k++)
        {
            var s = k / (double)steps;
            var x = Math.Clamp((int)Math.Floor(ax + (bx - ax) * s), 0, width - 1);
            var y = Math.Clamp((int)Math.Floor(ay + (by - ay) * s), 0, height - 1);
            mask[y * width + x] |= bit;
        }
    }
}
