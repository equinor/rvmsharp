namespace RvmSharp.XRSlicing.Proxy;

using Deform;
using Geometry;

public enum ProxyPartKind
{
    Box,
    Cylinder,
    Hex,
    Self,

    /// <summary>A variant of a deformable canonical mesh (<see cref="ProxyPart.Variant"/>), such as a profile prism.</summary>
    Deform,
}

/// <summary>A shared unit shape placed by <see cref="Matrix"/> (unit shape to template local).</summary>
public sealed record ProxyPart(ProxyPartKind Kind, Affine Matrix)
{
    /// <summary>For <see cref="ProxyPartKind.Deform"/>: the canonical mesh and its variant; <see cref="Matrix"/> is its frame.</summary>
    public DeformFit? Variant { get; init; }

    /// <summary>The kind in the parts table; a deformable part is named by its canonical template.</summary>
    public string KindName =>
        Kind switch
        {
            ProxyPartKind.Box => "box",
            ProxyPartKind.Cylinder => "cylinder",
            ProxyPartKind.Hex => "hex",
            ProxyPartKind.Deform => Variant!.TemplateId,
            _ => "self",
        };
}

/// <summary>L1..L3 primitive stand-ins of a template, its OBB and the measured error per level.</summary>
public sealed record ProxyLadder(Affine Obb, ProxyPart[][] Levels, double[] Errors, double[] ErrorsMax)
{
    public int[] PartCounts => Levels.Select(level => level.Length).ToArray();

    /// <summary>
    /// For a template that stays itself at L2: the L1 fit before the gates (up to eight boxes and cylinders).
    /// Never drawn. The HLOD fit works from solids, and without these it would take the box of the
    /// placement's world bounds, a cube around a frame or a diagonal brace.
    /// </summary>
    public ProxyPart[]? Solids { get; init; }
}

/// <summary>
/// ProxyLOD fit of <c>fit_proxy_ladder</c> in <c>Scripts/Shared/proxy_lod.py</c>: candidate boxes grown
/// from seed cells, a greedy pick per level within its budget, boxes tightened to the surface and
/// round ones turned into cylinders, then a two-sided error per level.
/// </summary>
public static class ProxyFitter
{
    public const int FittedLevels = 3;

    private sealed class Part(ProxyPartKind kind, Vec3 low, Vec3 high, int axis = 2)
    {
        public ProxyPartKind Kind { get; } = kind;

        public Vec3 Low { get; } = low;

        public Vec3 High { get; } = high;

        public int Axis { get; } = axis;
    }

    /// <summary>The exact ladder of the shared unit cube: one unit box at every level.</summary>
    public static ProxyLadder UnitCubeLadder()
    {
        var part = new ProxyPart(ProxyPartKind.Box, Affine.Identity);
        return new ProxyLadder(
            Affine.Identity,
            Enumerable.Range(0, FittedLevels).Select(_ => new[] { part }).ToArray(),
            new double[FittedLevels],
            new double[FittedLevels]
        );
    }

    /// <summary>The axis-aligned box of the vertices at every level, its half diagonal as the error.</summary>
    public static ProxyLadder Fallback(IReadOnlyList<Vec3> vertices)
    {
        var low = new Vec3(double.MaxValue, double.MaxValue, double.MaxValue);
        var high = new Vec3(double.MinValue, double.MinValue, double.MinValue);
        foreach (var v in vertices)
        {
            low = Vec3.Min(low, v);
            high = Vec3.Max(high, v);
        }
        var size = high - low;
        var matrix = new Affine(Mat3.Diagonal(size), (low + high) * 0.5);
        var error = 0.5 * size.Length;
        var part = new ProxyPart(ProxyPartKind.Box, matrix);
        return new ProxyLadder(
            matrix,
            Enumerable.Range(0, FittedLevels).Select(_ => new[] { part }).ToArray(),
            Enumerable.Repeat(error, FittedLevels).ToArray(),
            Enumerable.Repeat(error, FittedLevels).ToArray()
        );
    }

    /// <summary>
    /// Fits L1..L3 for a template (RVM template-local vertices). <paramref name="selfLevels"/> keeps the
    /// first levels as the template itself (deformable variants use 1, being cheap shared meshes already).
    /// </summary>
    public static ProxyLadder Fit(Vec3[] vertices, int[] triangles, ProxySettings settings, int selfLevels = 0)
    {
        if (triangles.Length == 0)
            throw new ArgumentException("template has no triangles");
        var shape = new ProxyShape(vertices, triangles, settings);
        var frame = new Affine(shape.Axes.Transpose(), shape.Centre);
        var obb = frame * new Affine(Mat3.Diagonal(shape.Half * 2.0), Vec3.Zero);
        var (fullLow, fullHigh) = shape.GridBounds((0, 0, 0), (shape.Nx, shape.Ny, shape.Nz));
        var full = MakePart(shape, fullLow, fullHigh, settings);

        var fitted = new List<List<Part>>();
        Box[]? candidates = null;
        for (var level = 0; level < settings.Budgets.Length; level++)
        {
            if (level < selfLevels)
            {
                fitted.Add([]);
                continue;
            }
            candidates ??= Candidates(shape, settings);
            var chosen = Select(shape, candidates, settings.Budgets[level], settings.Overfill[level], settings.MinGain);
            fitted.Add(chosen.Select(i =>
            {
                var (low, high) = shape.GridBounds(candidates[i].Low, candidates[i].High);
                return MakePart(shape, low, high, settings);
            }).ToList());
        }
        fitted.Add([full]);

        var measured = new (double P95, double Max)[FittedLevels];
        for (var level = selfLevels; level < FittedLevels; level++)
            measured[level] = LevelError(shape, fitted[level], settings);
        // A level takes the next coarser level's parts when those are fewer and about as accurate.
        for (var level = FittedLevels - 2; level >= selfLevels; level--)
        {
            var coarser = measured[level + 1];
            var finer = measured[level];
            if (fitted[level + 1].Count < fitted[level].Count && coarser.P95 <= finer.P95 * 1.05 + 1.0e-6 * shape.Longest)
            {
                fitted[level] = fitted[level + 1];
                measured[level] = coarser;
            }
        }

        var levels = new ProxyPart[FittedLevels][];
        var errors = new double[FittedLevels];
        var errorsMax = new double[FittedLevels];
        for (var level = 0; level < FittedLevels; level++)
        {
            if (level < selfLevels)
            {
                levels[level] = [new ProxyPart(ProxyPartKind.Self, Affine.Identity)];
                continue;
            }
            levels[level] = fitted[level].Select(p => new ProxyPart(p.Kind, PartMatrix(frame, p))).ToArray();
            errors[level] = measured[level].P95;
            errorsMax[level] = measured[level].Max;
        }
        // A coarser level never claims to be more accurate than a finer one.
        for (var level = 1; level < FittedLevels; level++)
        {
            errors[level] = Math.Max(errors[level], errors[level - 1]);
            errorsMax[level] = Math.Max(errorsMax[level], errorsMax[level - 1]);
        }
        ProxyPart[]? solids = null;
        if (settings.HasGates)
        {
            var ungated = levels[Math.Min(selfLevels, FittedLevels - 1)];
            ApplyGates(vertices, triangles, obb, levels, errors, errorsMax, settings, selfLevels);
            if (settings.ProfileStandIns)
                ApplyProfiles(vertices, triangles, obb, levels, errors, errorsMax, settings, selfLevels);
            if (levels[1].All(part => part.Kind == ProxyPartKind.Self))
            {
                var plain = ungated.All(part => part.Kind is ProxyPartKind.Box or ProxyPartKind.Cylinder) ? ungated : null;
                if (plain != null && candidates != null && plain.Length >= settings.Budgets[0] && settings.SolidsBudget > settings.Budgets[0])
                {
                    var richer = Select(shape, candidates, settings.SolidsBudget, settings.Overfill[0], settings.MinGain);
                    if (richer.Count > plain.Length)
                        plain = richer.Select(i =>
                        {
                            var (low, high) = shape.GridBounds(candidates[i].Low, candidates[i].High);
                            var part = MakePart(shape, low, high, settings);
                            return new ProxyPart(part.Kind, PartMatrix(frame, part));
                        }).ToArray();
                }
                solids = HlodSolids(vertices, triangles, obb, plain, settings);
            }
        }
        return new ProxyLadder(obb, levels, errors, errorsMax) { Solids = solids };
    }

    /// <summary>
    /// The solids the HLOD fit takes for a template that stays itself at L2. A round template is a full cylinder
    /// there: a tube (a vessel's shell course, a duct) always, as its fit keeps the bore open and becomes a ring
    /// of wall slabs; another round shape (a dished head, a cone) when the cylinder shows at least as much of
    /// its silhouette as the fit, which for a dish is a cross of boxes. Otherwise the plain fit, or null.
    /// </summary>
    internal static ProxyPart[]? HlodSolids(Vec3[] vertices, int[] triangles, Affine obb, ProxyPart[]? plain, ProxySettings settings)
    {
        var round = RoundSolid(vertices, triangles, obb, out var tube);
        if (round == null)
        {
            if (settings.SheetSolids && plain != null && SheetSolids.Fit(vertices, triangles, obb, plain, settings) is { } sheet)
            {
                ProxyGateStats.SheetSolidsTaken(plain.Length, sheet.Length);
                return sheet;
            }
            return plain;
        }
        if (tube || plain == null)
            return [round];
        var cylinder = ProxyQuality.Measure(vertices, triangles, obb, [round], 0, settings);
        var fitted = ProxyQuality.Measure(vertices, triangles, obb, plain, 0, settings);
        return cylinder.MeanSilhouette >= fitted.MeanSilhouette - 0.02 ? [round] : plain;
    }

    /// <summary>
    /// The OBB as a cylinder when the template is round about one of its axes: the two other sides equal and,
    /// seen along it, a full disc (no vertex outside the circle, and the outline reaching it all round). A tube's
    /// vertices also all lie on the circle, or on the axis.
    /// </summary>
    internal static ProxyPart? RoundSolid(Vec3[] vertices, int[] triangles, Affine obb, out bool tube)
    {
        tube = false;
        const int sectors = 16;
        if (Math.Abs(obb.Linear.Determinant) < 1.0e-18 || triangles.Length == 0)
            return null;
        var used = new bool[vertices.Length];
        foreach (var index in triangles)
            used[index] = true;
        var inverse = obb.Linear.Inverse();
        var local = new List<Vec3>(vertices.Length);
        for (var i = 0; i < vertices.Length; i++)
        {
            if (used[i])
                local.Add(inverse.Transform(vertices[i] - obb.Translation));
        }
        var size = new Vec3(obb.Linear.Column(0).Length, obb.Linear.Column(1).Length, obb.Linear.Column(2).Length);
        for (var axis = 0; axis < 3; axis++)
        {
            int u = (axis + 1) % 3, v = (axis + 2) % 3;
            if (Math.Abs(size[u] - size[v]) > 0.03 * Math.Max(size[u], size[v]))
                continue;
            var reach = new double[sectors];
            var inside = true;
            var onCircle = true;
            void Reach(Vec3 p)
            {
                var radius = Math.Sqrt(p[u] * p[u] + p[v] * p[v]);
                var sector = (int)Math.Floor((Math.Atan2(p[v], p[u]) + Math.PI) / (2.0 * Math.PI) * sectors) % sectors;
                reach[sector] = Math.Max(reach[sector], radius);
            }
            foreach (var p in local)
            {
                var radius = Math.Sqrt(p[u] * p[u] + p[v] * p[v]);
                if (radius > 0.53)
                {
                    inside = false;
                    break;
                }
                if (Math.Abs(radius - 0.5) > 0.03 && radius > 0.03)
                    onCircle = false;
                Reach(p);
            }
            if (!inside)
                continue;
            // a coarse polygon has fewer corners than sectors: its edges reach the sectors between them
            for (var t = 0; t + 2 < triangles.Length && reach.Any(r => r < 0.45); t += 3)
            {
                for (var e = 0; e < 3; e++)
                {
                    var a = inverse.Transform(vertices[triangles[t + e]] - obb.Translation);
                    var b = inverse.Transform(vertices[triangles[t + (e + 1) % 3]] - obb.Translation);
                    for (var s = 1; s < 4; s++)
                        Reach(a + (b - a) * (s / 4.0));
                }
            }
            // a disc seen along the axis: the outline reaches the circle in every direction
            if (reach.Any(r => r < 0.45))
                continue;
            tube = onCircle;
            var linear = Mat3.FromColumns(obb.Linear.Column(u), obb.Linear.Column(v), obb.Linear.Column(axis));
            return new ProxyPart(ProxyPartKind.Cylinder, new Affine(linear, obb.Translation));
        }
        return null;
    }

    /// <summary>
    /// A plane stand-in the template does not fill (<see cref="ProxySettings.PlaneMinFill"/>) or that spans a large
    /// opening (<see cref="ProxySettings.PlaneMaxGap"/>).
    /// </summary>
    private static bool PlaneOpen(Vec3[] vertices, int[] triangles, Affine obb, ProxyPart[] parts, int level, ProxySettings settings) =>
        (settings.PlaneMinFill > 0.0 && ProxyQuality.IsPlane(parts, level, settings)
            && ProxyQuality.FaceFill(vertices, triangles, obb, null, level, settings) < settings.PlaneMinFill)
        || GapTooLarge(vertices, triangles, parts, level, settings);

    /// <summary>
    /// A plane part (a box thinner than the level's plane fraction: the one plane of a level or a part of a multi-part
    /// fit) over an empty disc larger than <see cref="ProxySettings.PlaneMaxGap"/> x the template diagonal, seen along
    /// the part's thin axis over its own face.
    /// </summary>
    private static bool GapTooLarge(Vec3[] vertices, int[] triangles, ProxyPart[] parts, int level, ProxySettings settings)
    {
        if (settings.PlaneMaxGap <= 0.0)
            return false;
        var limit = settings.PlaneMaxGap * ProxyQuality.Diagonal(vertices, triangles);
        foreach (var part in parts)
        {
            if (!ProxyQuality.IsPlanePart(part, level, settings))
                continue;
            var columns = new[] { part.Matrix.Linear.Column(0), part.Matrix.Linear.Column(1), part.Matrix.Linear.Column(2) };
            var thin = 0;
            for (var i = 1; i < 3; i++)
            {
                if (columns[i].LengthSquared < columns[thin].LengthSquared)
                    thin = i;
            }
            if (ProxyQuality.ProjectedGap(vertices, triangles, part.Matrix.Translation, columns[(thin + 1) % 3], columns[(thin + 2) % 3], null, null) > limit)
                return true;
        }
        return false;
    }

    /// <summary>
    /// A profile prism that sticks out of the template's local bounds by more than max(0.02 m, 2 % of the diagonal),
    /// or whose outline the template covers less than <see cref="ProxySettings.PrismMinFill"/> of
    /// (<see cref="ProxyQuality.ProjectedFill"/> along the extrusion axis).
    /// </summary>
    internal static bool PrismTooLoose(Vec3[] vertices, int[] triangles, ShapeFit candidate, double minFill)
    {
        Vec3 low = new(double.MaxValue, double.MaxValue, double.MaxValue), high = new(double.MinValue, double.MinValue, double.MinValue);
        foreach (var index in triangles)
        {
            low = Vec3.Min(low, vertices[index]);
            high = Vec3.Max(high, vertices[index]);
        }
        var margin = Math.Max(0.02, 0.02 * (high - low).Length);
        foreach (var v in candidate.Vertices)
        {
            for (var axis = 0; axis < 3; axis++)
            {
                if (v[axis] < low[axis] - margin || v[axis] > high[axis] + margin)
                    return true;
            }
        }
        if (!ProfilePlane(candidate, out var centre, out var uExtent, out var wExtent))
            return false;
        var fill = ProxyQuality.ProjectedFill(vertices, triangles, centre, uExtent, wExtent, candidate.Vertices, candidate.Triangles);
        return fill < minFill;
    }

    /// <summary>
    /// A profile prism over an empty disc (inside its outline) larger than <paramref name="maxGap"/> x the template
    /// diagonal: a prism of the outer outline over an arch opening. Seen along the candidate's thinnest extent, so a
    /// slab whose outline is the plate edge-on is judged on the plate's face (the extrusion axis when it is thinnest).
    /// </summary>
    internal static bool PrismGapTooLarge(Vec3[] vertices, int[] triangles, ShapeFit candidate, double maxGap) =>
        PrismGap(vertices, triangles, candidate) > maxGap * ProxyQuality.Diagonal(vertices, triangles);

    /// <summary>The largest empty disc radius (metres) <see cref="PrismGapTooLarge"/> compares with its limit; 0 for a degenerate frame.</summary>
    internal static double PrismGap(Vec3[] vertices, int[] triangles, ShapeFit candidate) =>
        ProfilePlane(candidate, out var centre, out var uExtent, out var wExtent, thinnestAxis: true)
            ? ProxyQuality.ProjectedGap(vertices, triangles, centre, uExtent, wExtent, candidate.Vertices, candidate.Triangles)
            : 0.0;

    /// <summary>
    /// The profile plane of a prism candidate: the variant's first two frame columns, over the outline's extent in them.
    /// With <paramref name="thinnestAxis"/> the plane is perpendicular to the smallest of the extents along u, w and
    /// n = u x w instead (ties keep n, the extrusion axis).
    /// </summary>
    private static bool ProfilePlane(ShapeFit candidate, out Vec3 centre, out Vec3 uExtent, out Vec3 wExtent, bool thinnestAxis = false)
    {
        centre = uExtent = wExtent = default;
        var frame = candidate.Variant!.Frame.Linear;
        Vec3 u = frame.Column(0), w = frame.Column(1);
        if (u.Length < 1.0e-12 || w.Length < 1.0e-12)
            return false;
        u /= u.Length;
        w /= w.Length;
        if (thinnestAxis)
        {
            var n = Vec3.Cross(u, w);
            if (n.Length < 1.0e-12)
                return false;
            n /= n.Length;
            double Extent(Vec3 axis)
            {
                double low = double.MaxValue, high = double.MinValue;
                foreach (var v in candidate.Vertices)
                {
                    var d = Vec3.Dot(v, axis);
                    low = Math.Min(low, d);
                    high = Math.Max(high, d);
                }
                return high - low;
            }
            double eu = Extent(u), ew = Extent(w), en = Extent(n);
            if (eu < en - 1.0e-9 && eu <= ew)
                (u, w) = (w, n);
            else if (ew < en - 1.0e-9)
                (u, w) = (u, n);
        }
        double lowU = double.MaxValue, highU = double.MinValue, lowW = double.MaxValue, highW = double.MinValue;
        foreach (var v in candidate.Vertices)
        {
            double a = Vec3.Dot(v, u), b = Vec3.Dot(v, w);
            lowU = Math.Min(lowU, a);
            highU = Math.Max(highU, a);
            lowW = Math.Min(lowW, b);
            highW = Math.Max(highW, b);
        }
        centre = u * (0.5 * (lowU + highU)) + w * (0.5 * (lowW + highW));
        uExtent = u * (highU - lowU);
        wExtent = w * (highW - lowW);
        return true;
    }

    /// <summary>
    /// Whether a level may take the finer level's stand-in as its own: the finer level has one (is not the template)
    /// and it passes the plane tests the level's own candidates get. A refused copy is counted.
    /// </summary>
    internal static bool FinerStandInCopyable(Vec3[] vertices, int[] triangles, Affine obb, ProxyPart[][] levels, int level, ProxySettings settings)
    {
        if (levels[level - 1].Any(part => part.Kind == ProxyPartKind.Self))
            return false;
        if (!PlaneOpen(vertices, triangles, obb, levels[level - 1], level, settings))
            return true;
        ProxyGateStats.CopyRefused(level);
        return false;
    }

    /// <summary>
    /// One profile prism (an outline extruded along an OBB axis, a variant of <c>t-deform-prism-N</c>) takes a
    /// level when it passes the level's gates and draws at least <see cref="ProxySettings.ProfileMinSaving"/>
    /// fewer triangles than what the level has: a few boxes, or the template itself.
    /// </summary>
    private static void ApplyProfiles(
        Vec3[] vertices,
        int[] triangles,
        Affine obb,
        ProxyPart[][] levels,
        double[] errors,
        double[] errorsMax,
        ProxySettings settings,
        int selfLevels
    )
    {
        var templateTriangles = triangles.Length / 3;
        int Drawn(int level) => ProxyQuality.LevelTriangles(levels[level], level, templateTriangles, settings);
        // the smallest prism draws 8 triangles: nothing to gain below that
        if (Enumerable.Range(selfLevels, FittedLevels - selfLevels).All(level => Drawn(level) * (1.0 - settings.ProfileMinSaving) < 8))
            return;
        var candidates = ShapeFits.Candidates(vertices, triangles, variantsOnly: true);
        if (candidates.Count == 0)
            return;
        var quality = new LevelQuality?[candidates.Count];
        for (var level = selfLevels; level < FittedLevels; level++)
        {
            // the shared cylinder is smooth-shaded; a faceted prism of the same outline would look worse
            if (levels[level].Length == 1 && levels[level][0].Kind == ProxyPartKind.Cylinder)
                continue;
            var limit = Drawn(level) * (1.0 - settings.ProfileMinSaving);
            for (var i = 0; i < candidates.Count && candidates[i].TriangleCount <= limit; i++)
            {
                var candidate = candidates[i];
                quality[i] ??= ProxyQuality.MeasureMesh(vertices, triangles, obb, candidate.Vertices, candidate.Triangles, candidate.TriangleCount, settings);
                if (!quality[i]!.Value.Passes(level, settings))
                    continue;
                if (settings.PrismMinFill > 0.0 && PrismTooLoose(vertices, triangles, candidate, settings.PrismMinFill))
                {
                    ProxyGateStats.PrismRejected();
                    continue;
                }
                if (settings.PrismGapLimit > 0.0 && PrismGapTooLarge(vertices, triangles, candidate, settings.PrismGapLimit))
                {
                    ProxyGateStats.PrismGapRejected();
                    continue;
                }
                var (error, errorMax) = ShapeFits.TwoSidedError(vertices, triangles, candidate);
                levels[level] = [new ProxyPart(ProxyPartKind.Deform, candidate.Variant!.Frame) { Variant = candidate.Variant }];
                errors[level] = error;
                errorsMax[level] = errorMax;
                break;
            }
        }
        for (var level = Math.Max(selfLevels, 1); level < FittedLevels; level++)
        {
            // a coarser level never draws more than the finer one's stand-in
            if (Drawn(level) > Drawn(level - 1) && FinerStandInCopyable(vertices, triangles, obb, levels, level, settings))
            {
                levels[level] = levels[level - 1];
                errors[level] = errors[level - 1];
                errorsMax[level] = errorsMax[level - 1];
            }
            errors[level] = Math.Max(errors[level], errors[level - 1]);
            errorsMax[level] = Math.Max(errorsMax[level], errorsMax[level - 1]);
        }
    }

    /// <summary>
    /// A stand-in only replaces the template where it is worth it (<see cref="LevelQuality.Passes"/>). A level
    /// whose fit fails takes the first coarser fit that passes at this level, and otherwise stays the
    /// template itself. A level never ends up finer than the one before it.
    /// </summary>
    private static void ApplyGates(
        Vec3[] vertices,
        int[] triangles,
        Affine obb,
        ProxyPart[][] levels,
        double[] errors,
        double[] errorsMax,
        ProxySettings settings,
        int selfLevels
    )
    {
        var fitted = (ProxyPart[][])levels.Clone();
        var fittedErrors = (double[])errors.Clone();
        var fittedErrorsMax = (double[])errorsMax.Clone();
        ProxyPart[] self = [new ProxyPart(ProxyPartKind.Self, Affine.Identity)];
        for (var level = selfLevels; level < FittedLevels; level++)
        {
            var chosen = -1;
            var planeRefused = false;
            for (var candidate = level; candidate < FittedLevels && chosen < 0; candidate++)
            {
                if (candidate > level && fitted[candidate].SequenceEqual(fitted[candidate - 1]))
                    continue;
                if (!ProxyQuality.Measure(vertices, triangles, obb, fitted[candidate], level, settings).Passes(level, settings))
                    continue;
                if (PlaneOpen(vertices, triangles, obb, fitted[candidate], level, settings))
                {
                    planeRefused = true;
                    continue;
                }
                chosen = candidate;
            }
            if (planeRefused)
            {
                ProxyGateStats.PlaneRefused(level);
                // a finer multi-part fit that passes the gates and keeps the openings
                for (var candidate = level - 1; candidate >= selfLevels && chosen < 0; candidate--)
                {
                    if (ProxyQuality.IsPlane(fitted[candidate], level, settings)
                        || !ProxyQuality.Measure(vertices, triangles, obb, fitted[candidate], level, settings).Passes(level, settings)
                        || ProxyQuality.FaceFill(vertices, triangles, obb, fitted[candidate], level, settings) < settings.PlaneMinFill
                        || GapTooLarge(vertices, triangles, fitted[candidate], level, settings))
                        continue;
                    chosen = candidate;
                    ProxyGateStats.PlaneReplaced(level);
                }
            }
            if (chosen >= 0)
            {
                levels[level] = fitted[chosen];
                errors[level] = fittedErrors[chosen];
                errorsMax[level] = fittedErrorsMax[chosen];
            }
            else if (level > 0 && FinerStandInCopyable(vertices, triangles, obb, levels, level, settings))
            {
                // the finer level's stand-in passed stricter limits: better than going back to the template
                levels[level] = levels[level - 1];
                errors[level] = errors[level - 1];
                errorsMax[level] = errorsMax[level - 1];
            }
            else
            {
                levels[level] = self;
                errors[level] = 0.0;
                errorsMax[level] = 0.0;
            }
        }
        for (var level = 1; level < FittedLevels; level++)
        {
            errors[level] = Math.Max(errors[level], errors[level - 1]);
            errorsMax[level] = Math.Max(errorsMax[level], errorsMax[level - 1]);
        }
    }

    private readonly record struct Box((int X, int Y, int Z) Low, (int X, int Y, int Z) High);

    private sealed class Prefix
    {
        private readonly long[] _table;
        private readonly int _sy, _sz;

        public Prefix(ProxyShape shape, bool[] include, bool[]? exclude = null, bool invert = false)
        {
            int nx = shape.Nx, ny = shape.Ny, nz = shape.Nz;
            _sy = ny + 1;
            _sz = nz + 1;
            _table = new long[(nx + 1) * _sy * _sz];
            var cell = 0;
            for (var x = 1; x <= nx; x++)
            for (var y = 1; y <= ny; y++)
            for (var z = 1; z <= nz; z++, cell++)
            {
                var set = include[cell] != invert && (exclude == null || !exclude[cell]);
                _table[At(x, y, z)] = (set ? 1 : 0) + _table[At(x - 1, y, z)] + _table[At(x, y - 1, z)] + _table[At(x, y, z - 1)]
                    - _table[At(x - 1, y - 1, z)] - _table[At(x - 1, y, z - 1)] - _table[At(x, y - 1, z - 1)]
                    + _table[At(x - 1, y - 1, z - 1)];
            }
        }

        private int At(int x, int y, int z) => (x * _sy + y) * _sz + z;

        public long Sum((int X, int Y, int Z) low, (int X, int Y, int Z) high) =>
            _table[At(high.X, high.Y, high.Z)] - _table[At(low.X, high.Y, high.Z)] - _table[At(high.X, low.Y, high.Z)]
            - _table[At(high.X, high.Y, low.Z)] + _table[At(low.X, low.Y, high.Z)] + _table[At(low.X, high.Y, low.Z)]
            + _table[At(high.X, low.Y, low.Z)] - _table[At(low.X, low.Y, low.Z)];
    }

    private static Box[] Candidates(ProxyShape shape, ProxySettings settings)
    {
        var occupied = new List<(int, int, int)>();
        for (var x = 0; x < shape.Nx; x++)
        for (var y = 0; y < shape.Ny; y++)
        for (var z = 0; z < shape.Nz; z++)
        {
            if (shape.Occupied[shape.Index(x, y, z)])
                occupied.Add((x, y, z));
        }
        var table = new Prefix(shape, shape.Occupied);
        var rng = new Rng(ProxyShape.Seed);
        var permutation = rng.Permutation(occupied.Count);
        var seeds = permutation.Take(settings.Seeds).Select(i => occupied[i]).ToArray();
        var boxes = new SortedSet<Box>(Comparer<Box>.Create(CompareBoxes))
        {
            new((0, 0, 0), (shape.Nx, shape.Ny, shape.Nz)),
        };
        foreach (var fill in settings.Fills)
        {
            foreach (var seed in seeds)
                boxes.Add(Grow(table, shape, seed, fill));
        }
        return boxes.ToArray();
    }

    private static int CompareBoxes(Box a, Box b)
    {
        var compared = a.Low.CompareTo(b.Low);
        return compared != 0 ? compared : a.High.CompareTo(b.High);
    }

    /// <summary>Grows a box from a seed cell, one layer at a time, while each layer is at least <paramref name="fill"/> occupied.</summary>
    private static Box Grow(Prefix table, ProxyShape shape, (int X, int Y, int Z) seed, double fill)
    {
        int[] low = [seed.X, seed.Y, seed.Z];
        int[] high = [seed.X + 1, seed.Y + 1, seed.Z + 1];
        int[] dims = [shape.Nx, shape.Ny, shape.Nz];
        var iterations = dims.Sum() + 3;
        for (var iteration = 0; iteration < iterations; iteration++)
        {
            var current = table.Sum((low[0], low[1], low[2]), (high[0], high[1], high[2]));
            long volume = (long)(high[0] - low[0]) * (high[1] - low[1]) * (high[2] - low[2]);
            long bestGain = 0;
            var bestDirection = -1;
            for (var direction = 0; direction < 6; direction++)
            {
                var axis = direction / 2;
                var positive = direction % 2 == 1;
                int[] newLow = [low[0], low[1], low[2]];
                int[] newHigh = [high[0], high[1], high[2]];
                if (positive)
                    newHigh[axis] = Math.Min(newHigh[axis] + 1, dims[axis]);
                else
                    newLow[axis] = Math.Max(newLow[axis] - 1, 0);
                var added = table.Sum((newLow[0], newLow[1], newLow[2]), (newHigh[0], newHigh[1], newHigh[2])) - current;
                long addedVolume = (long)(newHigh[0] - newLow[0]) * (newHigh[1] - newLow[1]) * (newHigh[2] - newLow[2]) - volume;
                if (addedVolume > 0 && added >= fill * addedVolume && added > bestGain)
                {
                    bestGain = added;
                    bestDirection = direction;
                }
            }
            if (bestDirection < 0)
                break;
            var growAxis = bestDirection / 2;
            if (bestDirection % 2 == 1)
                high[growAxis]++;
            else
                low[growAxis]--;
        }
        return new Box((low[0], low[1], low[2]), (high[0], high[1], high[2]));
    }

    /// <summary>Greedy pick: most newly covered occupied cells minus <paramref name="overfill"/> times the empty ones added.</summary>
    private static List<int> Select(ProxyShape shape, Box[] boxes, int budget, double overfill, double minGain)
    {
        var covered = new bool[shape.CellCount];
        var total = shape.OccupiedCount;
        var chosen = new List<int>();
        for (var round = 0; round < budget; round++)
        {
            var filled = new Prefix(shape, shape.Occupied, covered);
            var empty = new Prefix(shape, shape.Occupied, covered, invert: true);
            var best = 0;
            var bestGain = double.NegativeInfinity;
            for (var i = 0; i < boxes.Length; i++)
            {
                var gain = filled.Sum(boxes[i].Low, boxes[i].High) - overfill * empty.Sum(boxes[i].Low, boxes[i].High);
                if (gain > bestGain)
                {
                    bestGain = gain;
                    best = i;
                }
            }
            if (chosen.Count > 0 && bestGain <= minGain * total)
                break;
            chosen.Add(best);
            var box = boxes[best];
            for (var x = box.Low.X; x < box.High.X; x++)
            for (var y = box.Low.Y; y < box.High.Y; y++)
            for (var z = box.Low.Z; z < box.High.Z; z++)
                covered[shape.Index(x, y, z)] = true;
        }
        return chosen;
    }

    private static Part MakePart(ProxyShape shape, Vec3 low, Vec3 high, ProxySettings settings)
    {
        (low, high) = Tighten(shape, low, high);
        var axis = CylinderAxis(shape, low, high, settings);
        return axis is { } a ? new Part(ProxyPartKind.Cylinder, low, high, a) : new Part(ProxyPartKind.Box, low, high);
    }

    /// <summary>Shrinks frame bounds to the surface samples inside them (within half a cell); flat sides stay flat.</summary>
    private static (Vec3 Low, Vec3 High) Tighten(ProxyShape shape, Vec3 low, Vec3 high)
    {
        var margin = shape.Cell * 0.5;
        var bounds = (
            Min: new Vec3(double.MaxValue, double.MaxValue, double.MaxValue),
            Max: new Vec3(double.MinValue, double.MinValue, double.MinValue),
            Any: false
        );
        shape.SurfaceIn(
            low - margin,
            high + margin,
            ref bounds,
            static (ref (Vec3 Min, Vec3 Max, bool Any) b, Vec3 p) =>
            {
                b.Min = Vec3.Min(b.Min, p);
                b.Max = Vec3.Max(b.Max, p);
                b.Any = true;
            }
        );
        if (bounds.Any)
        {
            low = Vec3.Max(low, bounds.Min);
            high = Vec3.Min(high, bounds.Max);
        }
        return (low, Vec3.Max(high, low));
    }

    private static int? CylinderAxis(ProxyShape shape, Vec3 low, Vec3 high, ProxySettings settings)
    {
        var size = high - low;
        var centre = (low + high) * 0.5;
        var margin = 1.0e-6 * shape.Longest;
        var marginVector = new Vec3(margin, margin, margin);
        var points = _cylinderPoints ??= new List<Vec3>(1 << 16);
        points.Clear();
        shape.SurfaceIn(low - marginVector, high + marginVector, ref points, static (ref List<Vec3> list, Vec3 p) => list.Add(p));
        if (points.Count < 24)
            return null;
        int? best = null;
        (double Size, double NegP98) bestKey = default;
        if (_cylinderRadius == null || _cylinderRadius.Length < points.Count)
            _cylinderRadius = new double[Math.Max(points.Count, 1 << 16)];
        var radius = _cylinderRadius.AsSpan(0, points.Count);
        Span<bool> bins = stackalloc bool[16];
        for (var axis = 0; axis < 3; axis++)
        {
            int u = (axis + 1) % 3, v = (axis + 2) % 3;
            if (size[u] <= 2.0 * margin || size[v] <= 2.0 * margin)
                continue;
            bins.Clear();
            var filled = 0;
            for (var i = 0; i < points.Count; i++)
            {
                var x = (points[i][u] - centre[u]) / (size[u] * 0.5);
                var y = (points[i][v] - centre[v]) / (size[v] * 0.5);
                radius[i] = Math.Sqrt(x * x + y * y);
                if (radius[i] > 0.8 && filled < 16)
                {
                    var bin = ((int)Math.Floor((Math.Atan2(y, x) + Math.PI) / (2.0 * Math.PI) * 16) % 16 + 16) % 16;
                    if (!bins[bin])
                    {
                        bins[bin] = true;
                        filled++;
                    }
                }
            }
            if (filled < settings.CylinderBins)
                continue;
            var p98 = Quantile(radius, 0.98);
            if (p98 > settings.CylinderRadius)
                continue;
            var key = (size[axis], -p98);
            if (best is null || key.CompareTo(bestKey) > 0)
            {
                best = axis;
                bestKey = key;
            }
        }
        return best;
    }

    /// <summary>numpy's linear quantile by selection; reorders <paramref name="values"/>.</summary>
    internal static double Quantile(Span<double> values, double q)
    {
        var rank = q * (values.Length - 1);
        var lower = (int)Math.Floor(rank);
        var upper = Math.Min(lower + 1, values.Length - 1);
        var low = SelectNth(values, 0, values.Length - 1, lower);
        if (upper == lower)
            return low;
        // after selection everything right of 'lower' is at least as large: the next order statistic is their minimum
        var high = double.PositiveInfinity;
        for (var i = lower + 1; i < values.Length; i++)
            high = Math.Min(high, values[i]);
        return low + (high - low) * (rank - lower);
    }

    [ThreadStatic]
    private static List<Vec3>? _cylinderPoints;

    [ThreadStatic]
    private static double[]? _cylinderRadius;

    private static double SelectNth(Span<double> values, int left, int right, int n)
    {
        while (left < right)
        {
            var middle = left + (right - left) / 2;
            if (values[middle] < values[left])
                (values[middle], values[left]) = (values[left], values[middle]);
            if (values[right] < values[left])
                (values[right], values[left]) = (values[left], values[right]);
            if (values[right] < values[middle])
                (values[right], values[middle]) = (values[middle], values[right]);
            var pivot = values[middle];
            int i = left, j = right;
            while (i <= j)
            {
                while (values[i] < pivot)
                    i++;
                while (values[j] > pivot)
                    j--;
                if (i <= j)
                {
                    (values[i], values[j]) = (values[j], values[i]);
                    i++;
                    j--;
                }
            }
            if (n <= j)
                right = j;
            else if (n >= i)
                left = i;
            else
                return values[n];
        }
        return values[n];
    }

    private static Affine PartMatrix(Affine frame, Part part)
    {
        var size = part.High - part.Low;
        var centre = (part.Low + part.High) * 0.5;
        int[] order = part.Kind == ProxyPartKind.Cylinder
            ? [(part.Axis + 1) % 3, (part.Axis + 2) % 3, part.Axis]
            : [0, 1, 2];
        var columns = new Vec3[3];
        for (var unitAxis = 0; unitAxis < 3; unitAxis++)
            columns[unitAxis] = Vec3.Zero.With(order[unitAxis], size[order[unitAxis]]);
        return frame * new Affine(Mat3.FromColumns(columns[0], columns[1], columns[2]), centre);
    }

    private static double SolidDistance(Vec3 p, List<Part> parts)
    {
        var best = double.PositiveInfinity;
        foreach (var part in parts)
        {
            double distance;
            if (part.Kind == ProxyPartKind.Box)
            {
                var gap = Vec3.Max(Vec3.Max(part.Low - p, p - part.High), Vec3.Zero);
                distance = gap.Length;
            }
            else
            {
                var centre = (part.Low + part.High) * 0.5;
                var half = (part.High - part.Low) * 0.5;
                int u = (part.Axis + 1) % 3, v = (part.Axis + 2) % 3, a = part.Axis;
                var scaled = Math.Sqrt(Square((p[u] - centre[u]) / half[u]) + Square((p[v] - centre[v]) / half[v]));
                var radial = Math.Max(scaled - 1.0, 0.0) * Math.Min(half[u], half[v]);
                var axial = Math.Max(Math.Abs(p[a] - centre[a]) - half[a], 0.0);
                distance = Math.Sqrt(radial * radial + axial * axial);
            }
            best = Math.Min(best, distance);
        }
        return best;
    }

    private static double Square(double x) => x * x;

    private static List<Vec3> PartSurface(Part part, int count, Rng rng)
    {
        var size = part.High - part.Low;
        var centre = (part.Low + part.High) * 0.5;
        var points = new List<Vec3>(count);
        if (part.Kind == ProxyPartKind.Box)
        {
            double[] areas = [size.Y * size.Z, size.Y * size.Z, size.X * size.Z, size.X * size.Z, size.X * size.Y, size.X * size.Y];
            var total = areas.Sum();
            for (var k = 0; k < count; k++)
            {
                int face;
                if (total > 0)
                {
                    var r = rng.NextDouble() * total;
                    face = 0;
                    while (face < 5 && r >= areas[face])
                        r -= areas[face++];
                }
                else
                {
                    face = rng.NextInt(6);
                }
                var unit = new Vec3(rng.NextDouble() - 0.5, rng.NextDouble() - 0.5, rng.NextDouble() - 0.5);
                unit = unit.With(face / 2, face % 2 == 1 ? 0.5 : -0.5);
                points.Add(centre + Vec3.Scale(unit, size));
            }
            return points;
        }
        int u = (part.Axis + 1) % 3, v = (part.Axis + 2) % 3, a = part.Axis;
        var halfSize = size * 0.5;
        var side = Math.PI * (halfSize[u] + halfSize[v]) * size[a];
        var cap = 2.0 * Math.PI * halfSize[u] * halfSize[v];
        var sideShare = side / Math.Max(side + cap, 1.0e-30);
        for (var k = 0; k < count; k++)
        {
            var onSide = rng.NextDouble() < sideShare;
            var theta = rng.NextDouble() * 2.0 * Math.PI;
            var radius = onSide ? 1.0 : Math.Sqrt(rng.NextDouble());
            var height = onSide ? rng.NextDouble() - 0.5 : (rng.NextDouble() < 0.5 ? -0.5 : 0.5);
            var p = Vec3.Zero
                .With(u, centre[u] + radius * Math.Cos(theta) * halfSize[u])
                .With(v, centre[v] + radius * Math.Sin(theta) * halfSize[v])
                .With(a, centre[a] + height * size[a]);
            points.Add(p);
        }
        return points;
    }

    /// <summary>(95th percentile, max) of the two-sided error: template samples to the parts, part samples to the hull.</summary>
    private static (double P95, double Max) LevelError(ProxyShape shape, List<Part> parts, ProxySettings settings)
    {
        var rng = new Rng(ProxyShape.Seed);
        var forward = new double[shape.ErrorPoints.Length];
        for (var i = 0; i < forward.Length; i++)
            forward[i] = SolidDistance(shape.ErrorPoints[i], parts);
        var backwardList = new List<double>();
        foreach (var part in parts)
        {
            foreach (var p in PartSurface(part, settings.PartSamples, rng))
                backwardList.Add(shape.HullDistance(p));
        }
        var backward = backwardList.ToArray();
        var maximum = Math.Max(forward.Max(), backward.Length > 0 ? backward.Max() : 0.0);
        var p95 = Math.Max(Quantile(forward, 0.95), backward.Length > 0 ? Quantile(backward, 0.95) : 0.0);
        return (p95, maximum);
    }
}
