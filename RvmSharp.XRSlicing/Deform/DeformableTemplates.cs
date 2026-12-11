namespace RvmSharp.XRSlicing.Deform;

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Geometry;

public sealed record FitSettings
{
    public int MinSegments { get; init; } = 3;

    public int MaxSegments { get; init; } = 64;

    public int MaxRawVertices { get; init; } = 512;

    /// <summary>Weld distance as a share of the template's bounding-box diagonal.</summary>
    public double WeldFraction { get; init; } = 1.0e-6;

    /// <summary>Planarity tolerance as a share of the template's bounding-box diagonal.</summary>
    public double PlanarFraction { get; init; } = 1.0e-5;

    /// <summary>Round prisms get smooth normals when their segment angle is below this (degrees).</summary>
    public double SharpAngle { get; init; } = 30.0;

    /// <summary>Cap round (ellipse) prism/pipe canonicals to at most this many sides; 0 = no cap.</summary>
    public int CylinderMaxSides { get; init; } = 0;

    /// <summary>Give ellipse-mode prism/pipe fits separate canonical IDs (t-deform-cyl-N / cyl1 / tube).</summary>
    public bool EllipseCylinderIds { get; init; } = false;
}

/// <summary>The template is not one of the deformable classes; <see cref="Reason"/> says why.</summary>
public sealed class FitRejected(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// A deformable fit: <see cref="Frame"/> maps canonical local space to template local, so a placement
/// <c>M</c> becomes <c>M * Frame</c>; <see cref="Variant"/> holds the 32 shader values.
/// </summary>
public sealed record DeformFit(
    string Kind,
    int Segments,
    int Caps,
    string TemplateId,
    Affine Frame,
    double[] Variant,
    string VariantId,
    double Error,
    bool IsBox
);

/// <summary>
/// Port of <c>Scripts/Shared/deformable_templates.py</c>: fits small templates as per-variant
/// deformations of a few shared canonical meshes (hexahedra and N-sided prisms).
/// </summary>
public static class DeformableTemplates
{
    public const int VariantTexels = 8;
    public const int VariantFloats = VariantTexels * 4;
    public const string CubeTemplateId = "t-deform-cube";
    public const double ModeEllipse = 0.0;
    public const double ModeProfile = 1.0;
    public const int ProfileMaxSegments = 12;
    private const double Quantum = 1.0e-7;

    public static readonly Vec3[] CubeCorners = Enumerable
        .Range(0, 8)
        .Select(i => new Vec3((i & 1) - 0.5, ((i >> 1) & 1) - 0.5, ((i >> 2) & 1) - 0.5))
        .ToArray();

    /// <summary>Six outward-wound corner cycles; each is drawn as (q0, q1, q2), (q0, q2, q3).</summary>
    public static readonly int[][] CubeFaces = BuildCubeFaces();

    private static int[][] BuildCubeFaces()
    {
        var faces = new List<int[]>();
        for (var axis = 0; axis < 3; axis++)
        {
            var others = Enumerable.Range(0, 3).Where(o => o != axis).ToArray();
            int u = others[0], v = others[1];
            for (var side = 0; side < 2; side++)
            {
                var cycle = new List<int>();
                foreach (var (bu, bv) in new[] { (0, 0), (1, 0), (1, 1), (0, 1) })
                    cycle.Add((side << axis) | (bu << u) | (bv << v));
                var a = CubeCorners[cycle[0]];
                var b = CubeCorners[cycle[1]];
                var c = CubeCorners[cycle[2]];
                var outward = Vec3.Zero.With(axis, side == 1 ? 1.0 : -1.0);
                if (Vec3.Dot(Vec3.Cross(b - a, c - a), outward) < 0)
                    cycle = [cycle[0], cycle[3], cycle[2], cycle[1]];
                faces.Add(cycle.ToArray());
            }
        }
        return faces.ToArray();
    }

    public static string PrismTemplateId(int segments, int caps) =>
        caps switch
        {
            2 => "t-deform-prism-",
            1 => "t-deform-prism1-",
            _ => "t-deform-pipe-",
        } + segments;

    public static string CylinderTemplateId(int segments, int caps) =>
        caps switch
        {
            2 => "t-deform-cyl-",
            1 => "t-deform-cyl1-",
            _ => "t-deform-tube-",
        } + segments;

    /// <summary>(kind, segments, caps) of a canonical deformable template id, else null.</summary>
    public static (string Kind, int Segments, int Caps)? ParseTemplateId(string templateId)
    {
        if (templateId == CubeTemplateId)
            return ("cube", 4, 2);
        foreach (
            var (prefix, caps) in new[]
            {
                ("t-deform-prism1-", 1),
                ("t-deform-prism-", 2),
                ("t-deform-pipe-", 0),
                ("t-deform-cyl1-", 1),
                ("t-deform-cyl-", 2),
                ("t-deform-tube-", 0),
            }
        )
        {
            if (!templateId.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var digits = templateId[prefix.Length..];
            if (digits.Length > 0 && digits.All(char.IsAsciiDigit))
                return ("prism", int.Parse(digits), caps);
        }
        return null;
    }

    /// <summary>Canonical (undeformed) vertices and triangles, RVM local axes.</summary>
    public static (Vec3[] Vertices, int[] Triangles) CanonicalMesh(string kind, int segments = 4, int caps = 2)
    {
        var triangles = new List<int>();
        if (kind == "cube")
        {
            foreach (var q in CubeFaces)
                triangles.AddRange([q[0], q[1], q[2], q[0], q[2], q[3]]);
            return (CubeCorners.ToArray(), triangles.ToArray());
        }
        var n = segments;
        var vertices = new Vec3[2 * n];
        for (var k = 0; k < n; k++)
        {
            var theta = 2.0 * Math.PI * k / n;
            vertices[k] = new Vec3(Math.Cos(theta), Math.Sin(theta), -0.5);
            vertices[n + k] = new Vec3(Math.Cos(theta), Math.Sin(theta), 0.5);
        }
        for (var k = 0; k < n; k++)
        {
            var q = PrismSideQuad(k, n);
            triangles.AddRange([q[0], q[1], q[2], q[0], q[2], q[3]]);
        }
        if (caps >= 1)
        {
            for (var k = 1; k < n - 1; k++)
                triangles.AddRange([0, k + 1, k]);
        }
        if (caps == 2)
        {
            for (var k = 1; k < n - 1; k++)
                triangles.AddRange([n, n + k, n + k + 1]);
        }
        return (vertices, triangles.ToArray());
    }

    /// <summary>Outward cycle (b_k, b_k+1, t_k+1, t_k); the diagonal is b_k - t_k+1.</summary>
    private static int[] PrismSideQuad(int k, int n) => [k, (k + 1) % n, n + (k + 1) % n, n + k];

    public static (Vec3 Low, Vec3 High) CanonicalBounds(string kind, int segments = 4)
    {
        var (vertices, _) = CanonicalMesh(kind, segments, kind == "prism" ? 0 : 2);
        var low = new Vec3(double.MaxValue, double.MaxValue, double.MaxValue);
        var high = new Vec3(double.MinValue, double.MinValue, double.MinValue);
        foreach (var v in vertices)
        {
            low = Vec3.Min(low, v);
            high = Vec3.Max(high, v);
        }
        return (low, high);
    }

    /// <summary>The canonical vertices moved by a variant, exactly as the shader does it.</summary>
    public static Vec3[] Deform(string kind, int segments, double[] variant)
    {
        Vec3 Texel(int i) => new(variant[i * 4], variant[i * 4 + 1], variant[i * 4 + 2]);
        var (vertices, _) = CanonicalMesh(kind, segments, kind == "prism" ? 0 : 2);
        var result = new Vec3[vertices.Length];
        if (kind == "cube")
        {
            for (var i = 0; i < vertices.Length; i++)
            {
                var v = vertices[i];
                var index = (v.X > 0 ? 1 : 0) | (v.Y > 0 ? 2 : 0) | (v.Z > 0 ? 4 : 0);
                result[i] = Texel(index);
            }
            return result;
        }
        for (var i = 0; i < vertices.Length; i++)
        {
            var v = vertices[i];
            var top = v.Z > 0;
            if (variant[31] == ModeProfile)
            {
                var k = (int)Math.Round(Math.Atan2(v.Y, v.X) / (2.0 * Math.PI / segments));
                k = ((k % segments) + segments) % segments;
                var x = variant[2 * k];
                var y = variant[2 * k + 1];
                var plane = top ? 27 : 24;
                result[i] = new Vec3(x, y, variant[plane] * x + variant[plane + 1] * y + variant[plane + 2]);
            }
            else
            {
                result[i] = top
                    ? Texel(3) + Texel(4) * v.X + Texel(5) * v.Y
                    : Texel(0) + Texel(1) * v.X + Texel(2) * v.Y;
            }
        }
        return result;
    }

    public static string VariantId(string kind, int segments, int caps, double[] variant)
    {
        var prefix = Encoding.UTF8.GetBytes($"{kind}:{segments}:{caps}:");
        var bytes = new byte[prefix.Length + variant.Length * 8];
        prefix.CopyTo(bytes, 0);
        for (var i = 0; i < variant.Length; i++)
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(prefix.Length + i * 8), (long)Math.Round(variant[i] / Quantum));
        return "v-" + Convert.ToHexStringLower(SHA256.HashData(bytes))[..32];
    }

    public static double[] Quantize(double[] variant) => variant.Select(v => Math.Round(v / Quantum) * Quantum).ToArray();

    /// <summary>
    /// Fits RVM-local template geometry as a cube or prism variant; throws <see cref="FitRejected"/>
    /// otherwise. The error is in template-local units.
    /// </summary>
    public static DeformFit FitTemplate(Vec3[] vertices, int[] triangles, FitSettings settings)
    {
        if (vertices.Length == 0 || triangles.Length == 0)
            throw new FitRejected("empty");
        if (vertices.Length > settings.MaxRawVertices)
            throw new FitRejected("too-many-vertices");
        var used = triangles.Distinct().Order().ToArray();
        var local = new Dictionary<int, int>();
        for (var i = 0; i < used.Length; i++)
            local[used[i]] = i;
        var compact = used.Select(i => vertices[i]).ToArray();
        var tris = triangles.Select(i => local[i]).ToArray();
        var low = new Vec3(double.MaxValue, double.MaxValue, double.MaxValue);
        var high = new Vec3(double.MinValue, double.MinValue, double.MinValue);
        foreach (var v in compact)
        {
            low = Vec3.Min(low, v);
            high = Vec3.Max(high, v);
        }
        var diagonal = (high - low).Length;
        if (diagonal <= 0)
            throw new FitRejected("degenerate");
        var (points, welded) = Weld(compact, tris, diagonal * settings.WeldFraction);
        var uses = EdgeUses(welded);
        if (points.Length == 8 && welded.Length == 36)
            return FitCube(points, welded, uses, diagonal * settings.PlanarFraction);
        if (points.Length % 2 != 0)
            throw new FitRejected("odd-vertex-count");
        var n = points.Length / 2;
        if (n == 4 || n < Math.Max(3, settings.MinSegments) || n > settings.MaxSegments)
            throw new FitRejected("segment-count");
        return FitPrism(points, welded, uses, settings, diagonal * settings.PlanarFraction);
    }

    // ---------------------------------------------------------------- mesh helpers

    private static (Vec3[] Points, int[] Triangles) Weld(Vec3[] vertices, int[] triangles, double distance)
    {
        var count = vertices.Length;
        var remap = Enumerable.Range(0, count).ToArray();
        for (var index = 0; index < count; index++)
        {
            if (remap[index] != index)
                continue;
            for (var other = 0; other < count; other++)
            {
                if ((vertices[other] - vertices[index]).Length <= distance && remap[other] == other)
                    remap[other] = index;
            }
        }
        var kept = remap.Distinct().Order().ToArray();
        var compact = new Dictionary<int, int>();
        for (var i = 0; i < kept.Length; i++)
            compact[kept[i]] = i;
        var seen = new HashSet<(int, int, int)>();
        var result = new List<int>();
        for (var t = 0; t < triangles.Length; t += 3)
        {
            int a = compact[remap[triangles[t]]], b = compact[remap[triangles[t + 1]]], c = compact[remap[triangles[t + 2]]];
            if (a == b || b == c || a == c)
                continue;
            if (!seen.Add(SortedKey(a, b, c)))
                continue;
            result.AddRange([a, b, c]);
        }
        return (kept.Select(i => vertices[i]).ToArray(), result.ToArray());
    }

    private static (int, int, int) SortedKey(int a, int b, int c)
    {
        if (a > b)
            (a, b) = (b, a);
        if (b > c)
            (b, c) = (c, b);
        if (a > b)
            (a, b) = (b, a);
        return (a, b, c);
    }

    /// <summary>Undirected edge use counts in first-seen order.</summary>
    private static OrderedCounts EdgeUses(int[] triangles)
    {
        var uses = new OrderedCounts();
        for (var t = 0; t < triangles.Length; t += 3)
        {
            for (var e = 0; e < 3; e++)
            {
                int a = triangles[t + e], b = triangles[t + (e + 1) % 3];
                uses.Add((Math.Min(a, b), Math.Max(a, b)));
            }
        }
        return uses;
    }

    private sealed class OrderedCounts
    {
        private readonly Dictionary<(int, int), int> _index = new();

        public List<((int A, int B) Edge, int Count)> Items { get; } = [];

        public void Add((int, int) edge)
        {
            if (_index.TryGetValue(edge, out var position))
                Items[position] = (Items[position].Edge, Items[position].Count + 1);
            else
            {
                _index[edge] = Items.Count;
                Items.Add((edge, 1));
            }
        }

        public bool Contains((int, int) edge) => _index.ContainsKey(edge);

        public int Count => Items.Count;
    }

    private static int CyclicOrder(IReadOnlyList<int> positions, int length)
    {
        var steps = 0;
        for (var i = 0; i < 3; i++)
            steps += ((positions[(i + 1) % 3] - positions[i]) % length + length) % length;
        return steps == length ? 1 : steps == 2 * length ? -1 : 0;
    }

    private static double SegmentDistance(Vec3 p0, Vec3 p1, Vec3 q0, Vec3 q1)
    {
        var d1 = p1 - p0;
        var d2 = q1 - q0;
        var r = p0 - q0;
        var a = Vec3.Dot(d1, d1);
        var e = Vec3.Dot(d2, d2);
        var f = Vec3.Dot(d2, r);
        double s, t;
        if (a <= 1e-30 && e <= 1e-30)
            return r.Length;
        if (a <= 1e-30)
        {
            s = 0.0;
            t = Math.Clamp(f / e, 0.0, 1.0);
        }
        else
        {
            var c = Vec3.Dot(d1, r);
            if (e <= 1e-30)
            {
                t = 0.0;
                s = Math.Clamp(-c / a, 0.0, 1.0);
            }
            else
            {
                var b = Vec3.Dot(d1, d2);
                var denominator = a * e - b * b;
                s = denominator > 1e-30 ? Math.Clamp((b * f - c * e) / denominator, 0.0, 1.0) : 0.0;
                t = (b * s + f) / e;
                if (t < 0.0)
                {
                    t = 0.0;
                    s = Math.Clamp(-c / a, 0.0, 1.0);
                }
                else if (t > 1.0)
                {
                    t = 1.0;
                    s = Math.Clamp((b - c) / a, 0.0, 1.0);
                }
            }
        }
        return (p0 + d1 * s - (q0 + d2 * t)).Length;
    }

    /// <summary>Triangles by their (sorted) vertex set, keeping the source winding.</summary>
    private static Dictionary<(int, int, int), int[]> TriangleLookup(int[] triangles)
    {
        var lookup = new Dictionary<(int, int, int), int[]>();
        for (var t = 0; t < triangles.Length; t += 3)
            lookup[SortedKey(triangles[t], triangles[t + 1], triangles[t + 2])] = [triangles[t], triangles[t + 1], triangles[t + 2]];
        return lookup;
    }

    private static List<int[]> QuadTriangles(Dictionary<(int, int, int), int[]> lookup, int[] quad)
    {
        var found = new List<int[]>();
        for (var skip = 0; skip < 4; skip++)
        {
            var others = quad.Where((_, index) => index != skip).ToArray();
            if (lookup.TryGetValue(SortedKey(others[0], others[1], others[2]), out var triangle))
                found.Add(triangle);
        }
        return found;
    }

    /// <summary>(orientation, uses the canonical diagonal) for a quad covered by two triangles, or null.</summary>
    private static (int Orientation, bool CanonicalDiagonal)? QuadTopology(int[] quad, List<int[]> source)
    {
        if (source.Count != 2)
            return null;
        var position = new Dictionary<int, int>();
        for (var i = 0; i < 4; i++)
            position[quad[i]] = i;
        var orders = source.Select(t => CyclicOrder(t.Select(v => position[v]).ToArray(), 4)).Distinct().ToArray();
        if (orders.Length != 1 || orders[0] == 0)
            return null;
        var shared = source[0].Intersect(source[1]).ToArray();
        if (shared.Length != 2)
            return null;
        var slots = shared.Select(v => position[v]).Order().ToArray();
        var canonical = slots[0] == 0 && slots[1] == 2;
        if (!canonical && !(slots[0] == 1 && slots[1] == 3))
            return null;
        return (orders[0], canonical);
    }

    private static (double Deviation, double Fold) QuadGeometry(Vec3[] points, int[] quad, bool canonicalDiagonal)
    {
        var p = quad.Select(v => points[v]).ToArray();
        var fold = SegmentDistance(p[0], p[2], p[1], p[3]);
        if (canonicalDiagonal)
            return (0.0, fold);
        var first = Vec3.Cross(p[1] - p[0], p[2] - p[0]);
        var second = Vec3.Cross(p[2] - p[0], p[3] - p[0]);
        var reference = Vec3.Cross(p[2] - p[1], p[3] - p[1]) + Vec3.Cross(p[3] - p[1], p[0] - p[1]);
        if (Vec3.Dot(first, reference) <= 0 || Vec3.Dot(second, reference) <= 0)
            return (double.PositiveInfinity, fold);
        return (fold, fold);
    }

    /// <summary>Exact labellings first, the flattest among them; otherwise the smallest deviation.</summary>
    private readonly record struct LabellingKey(int Inexact, double First, double Second) : IComparable<LabellingKey>
    {
        public int CompareTo(LabellingKey other)
        {
            var compared = Inexact.CompareTo(other.Inexact);
            if (compared != 0)
                return compared;
            compared = First.CompareTo(other.First);
            return compared != 0 ? compared : Second.CompareTo(other.Second);
        }

        public double Worst => Inexact == 0 ? Second : First;
    }

    private static LabellingKey? QuadsCost(
        Vec3[] points,
        Dictionary<(int, int, int), int[]> lookup,
        List<int[]> quads,
        int triangleCount,
        double exact,
        int extraCovered = 0
    )
    {
        var topology = new List<bool>();
        foreach (var quad in quads)
        {
            var found = QuadTopology(quad, QuadTriangles(lookup, quad));
            if (found is not { Orientation: 1 } f)
                return null;
            topology.Add(f.CanonicalDiagonal);
        }
        if (2 * quads.Count + extraCovered != triangleCount)
            return null;
        double worst = 0.0, folds = 0.0;
        for (var i = 0; i < quads.Count; i++)
        {
            var (deviation, fold) = QuadGeometry(points, quads[i], topology[i]);
            if (!double.IsFinite(deviation))
                return null;
            worst = Math.Max(worst, deviation);
            folds += fold;
        }
        return worst <= exact ? new LabellingKey(0, folds, worst) : new LabellingKey(1, worst, folds);
    }

    /// <summary>Column-vector frame mapping the canonical box [low, high] onto the points' box along <paramref name="axes"/> (rows).</summary>
    private static Affine Frame(IEnumerable<Vec3> points, Mat3 axes, Vec3 low, Vec3 high)
    {
        var minimum = new Vec3(double.MaxValue, double.MaxValue, double.MaxValue);
        var maximum = new Vec3(double.MinValue, double.MinValue, double.MinValue);
        foreach (var p in points)
        {
            var projected = axes.Transform(p);
            minimum = Vec3.Min(minimum, projected);
            maximum = Vec3.Max(maximum, projected);
        }
        var extent = maximum - minimum;
        var largest = extent.MaxComponent;
        if (largest <= 0.0)
            throw new FitRejected("degenerate");
        extent = Vec3.Max(extent, new Vec3(1, 1, 1) * (largest * 1.0e-9));
        var scale = Vec3.Divide(extent, high - low);
        var offset = minimum - Vec3.Scale(low, scale);
        var basis = axes.Transpose();
        return new Affine(basis * Mat3.Diagonal(scale), basis.Transform(offset));
    }

    private static Vec3 ToLocal(Affine frame, Vec3 point) => frame.Linear.Inverse().Transform(point - frame.Translation);

    private static Vec3 ToLocalVector(Affine frame, Vec3 vector) => frame.Linear.Inverse().Transform(vector);

    /// <summary>Orthonormal right-handed rows (x, y, z): x along <paramref name="first"/>, y towards <paramref name="second"/>.</summary>
    private static Mat3 RightHanded(Vec3 first, Vec3 second)
    {
        var x = first / first.Length;
        var y = second - x * Vec3.Dot(second, x);
        if (y.Length <= 1e-12 * second.Length + 1e-300)
        {
            var abs = x.Abs();
            var axis = abs.X <= abs.Y ? (abs.X <= abs.Z ? 0 : 2) : (abs.Y <= abs.Z ? 1 : 2);
            y = Vec3.Cross(x, Vec3.Zero.With(axis, 1.0));
        }
        y /= y.Length;
        var z = Vec3.Cross(x, y);
        return new Mat3(x.X, x.Y, x.Z, y.X, y.Y, y.Z, z.X, z.Y, z.Z);
    }

    private static Mat3 Rows(Vec3 a, Vec3 b, Vec3 c) => new(a.X, a.Y, a.Z, b.X, b.Y, b.Z, c.X, c.Y, c.Z);

    private static Vec3 Row(Mat3 m, int row) => new(m[row, 0], m[row, 1], m[row, 2]);

    private static double ReconstructionError(Affine frame, string kind, int segments, double[] variant, IReadOnlyList<Vec3> expected)
    {
        var rebuilt = Deform(kind, segments, variant);
        var worst = 0.0;
        for (var i = 0; i < rebuilt.Length; i++)
            worst = Math.Max(worst, (frame.Apply(rebuilt[i]) - expected[i]).Length);
        return worst;
    }

    // ---------------------------------------------------------------- hexahedra

    private static DeformFit FitCube(Vec3[] points, int[] triangles, OrderedCounts uses, double exact)
    {
        if (uses.Count != 18 || uses.Items.Any(item => item.Count != 2))
            throw new FitRejected("cube-not-closed");
        var lookup = TriangleLookup(triangles);
        (LabellingKey Cost, int[] Labels)? best = null;
        foreach (var quads in QuadMatchings(triangles))
        {
            var neighbours = Enumerable.Range(0, 8).Select(_ => new SortedSet<int>()).ToArray();
            foreach (var quad in quads)
            {
                for (var i = 0; i < 4; i++)
                {
                    int a = quad[i], b = quad[(i + 1) % 4];
                    neighbours[a].Add(b);
                    neighbours[b].Add(a);
                }
            }
            if (neighbours.Any(linked => linked.Count != 3))
                continue;
            var quadSets = new HashSet<string>(quads.Select(SetKey));
            for (var origin = 0; origin < 8; origin++)
            {
                var around = neighbours[origin].ToArray();
                foreach (var (first, second, third) in Permutations3(around))
                {
                    var labels = new[] { origin, first, second, -1, third, -1, -1, -1 };
                    foreach (var (corner, p, q) in new[] { (3, 1, 2), (5, 1, 4), (6, 2, 4) })
                    {
                        var common = neighbours[labels[p]].Intersect(neighbours[labels[q]]).Where(v => v != origin).ToArray();
                        labels[corner] = common.Length == 1 ? common[0] : -1;
                    }
                    var remaining = Enumerable.Range(0, 8).Except(labels).ToArray();
                    if (labels.Take(7).Contains(-1) || remaining.Length != 1)
                        continue;
                    labels[7] = remaining[0];
                    var faces = new HashSet<string>(CubeFaces.Select(face => SetKey(face.Select(c => labels[c]).ToArray())));
                    if (!faces.SetEquals(quadSets))
                        continue;
                    var cost = CubeLabellingCost(points, lookup, labels, triangles.Length / 3, exact);
                    if (cost is { } c && (best is null || c.CompareTo(best.Value.Cost) < 0))
                        best = (c, labels);
                }
            }
        }
        if (best is null)
            throw new FitRejected("cube-topology");
        var bestLabels = best.Value.Labels;
        var deviation = CubeLabellingCost(points, lookup, bestLabels, triangles.Length / 3, double.PositiveInfinity)!.Value.Worst;
        var corners = bestLabels.Select(l => points[l]).ToArray();
        var axes = RightHanded(
            ((corners[1] - corners[0]) + (corners[3] - corners[2]) + (corners[5] - corners[4]) + (corners[7] - corners[6])) / 4.0,
            ((corners[2] - corners[0]) + (corners[3] - corners[1]) + (corners[6] - corners[4]) + (corners[7] - corners[5])) / 4.0
        );
        var (low, high) = CanonicalBounds("cube");
        var frame = Frame(corners, axes, low, high);
        var variant = new double[VariantFloats];
        for (var i = 0; i < 8; i++)
        {
            var local = ToLocal(frame, corners[i]);
            variant[i * 4] = local.X;
            variant[i * 4 + 1] = local.Y;
            variant[i * 4 + 2] = local.Z;
        }
        variant = Quantize(variant);
        var isBox = true;
        for (var i = 0; i < 8 && isBox; i++)
        {
            isBox = Math.Abs(variant[i * 4] - CubeCorners[i].X) <= 1e-5 && Math.Abs(variant[i * 4 + 1] - CubeCorners[i].Y) <= 1e-5
                && Math.Abs(variant[i * 4 + 2] - CubeCorners[i].Z) <= 1e-5;
        }
        var error = deviation + ReconstructionError(frame, "cube", 4, variant, corners);
        return new DeformFit("cube", 4, 2, CubeTemplateId, frame, variant, VariantId("cube", 4, 2, variant), error, isBox);
    }

    private static string SetKey(int[] values) => string.Join(',', values.Order());

    private static IEnumerable<(int, int, int)> Permutations3(int[] values)
    {
        for (var i = 0; i < values.Length; i++)
        for (var j = 0; j < values.Length; j++)
        for (var k = 0; k < values.Length; k++)
        {
            if (i != j && j != k && i != k)
                yield return (values[i], values[j], values[k]);
        }
    }

    private static LabellingKey? CubeLabellingCost(
        Vec3[] points,
        Dictionary<(int, int, int), int[]> lookup,
        int[] labels,
        int triangleCount,
        double exact
    )
    {
        var quads = CubeFaces.Select(face => face.Select(corner => labels[corner]).ToArray()).ToList();
        return QuadsCost(points, lookup, quads, triangleCount, exact);
    }

    /// <summary>Every way to pair all triangles across a shared edge, as quad cycles (apex, d0, other, d1).</summary>
    private static IEnumerable<List<int[]>> QuadMatchings(int[] triangles)
    {
        var count = triangles.Length / 3;
        int[] T(int index) => [triangles[index * 3], triangles[index * 3 + 1], triangles[index * 3 + 2]];
        var byEdge = new List<((int, int) Edge, List<int> Members)>();
        var edgeIndex = new Dictionary<(int, int), int>();
        for (var t = 0; t < count; t++)
        {
            var triangle = T(t);
            for (var k = 0; k < 3; k++)
            {
                var edge = (Math.Min(triangle[k], triangle[(k + 1) % 3]), Math.Max(triangle[k], triangle[(k + 1) % 3]));
                if (!edgeIndex.TryGetValue(edge, out var position))
                {
                    edgeIndex[edge] = position = byEdge.Count;
                    byEdge.Add((edge, []));
                }
                byEdge[position].Members.Add(t);
            }
        }
        var partners = Enumerable.Range(0, count).Select(_ => new List<(int Other, (int, int) Edge)>()).ToArray();
        foreach (var (edge, members) in byEdge)
        {
            if (members.Count != 2)
                continue;
            partners[members[0]].Add((members[1], edge));
            partners[members[1]].Add((members[0], edge));
        }
        var matched = new bool[count];
        var chosen = new List<(int A, int B, (int, int) Edge)>();

        int[] QuadOf(int a, int b, (int E0, int E1) edge)
        {
            var triangle = T(a);
            var k = Enumerable.Range(0, 3).First(i => triangle[i] != edge.E0 && triangle[i] != edge.E1);
            var other = T(b).First(v => v != edge.E0 && v != edge.E1);
            return [triangle[k], triangle[(k + 1) % 3], other, triangle[(k + 2) % 3]];
        }

        IEnumerable<List<int[]>> Search()
        {
            var first = Array.IndexOf(matched, false);
            if (first < 0)
            {
                yield return chosen.Select(c => QuadOf(c.A, c.B, c.Edge)).ToList();
                yield break;
            }
            matched[first] = true;
            foreach (var (other, edge) in partners[first])
            {
                if (matched[other])
                    continue;
                matched[other] = true;
                chosen.Add((first, other, edge));
                foreach (var result in Search())
                    yield return result;
                chosen.RemoveAt(chosen.Count - 1);
                matched[other] = false;
            }
            matched[first] = false;
        }

        return Search();
    }

    // ---------------------------------------------------------------- prisms

    private static List<List<int>>? BoundaryCycles(OrderedCounts uses)
    {
        var links = new Dictionary<int, List<int>>();
        var order = new List<int>();
        foreach (var ((a, b), count) in uses.Items)
        {
            if (count != 1)
                continue;
            foreach (var (from, to) in new[] { (a, b), (b, a) })
            {
                if (!links.TryGetValue(from, out var list))
                {
                    links[from] = list = [];
                    order.Add(from);
                }
                list.Add(to);
            }
        }
        if (links.Values.Any(list => list.Count != 2))
            return null;
        var cycles = new List<List<int>>();
        var seen = new HashSet<int>();
        foreach (var start in order)
        {
            if (seen.Contains(start))
                continue;
            var cycle = new List<int> { start };
            seen.Add(start);
            int? previous = null;
            var current = start;
            while (true)
            {
                var next = previous is null ? links[current][0] : links[current].First(v => v != previous);
                if (next == start)
                    break;
                if (seen.Contains(next))
                    return null;
                cycle.Add(next);
                seen.Add(next);
                previous = current;
                current = next;
            }
            cycles.Add(cycle);
        }
        return cycles;
    }

    /// <summary>Rings of connected coplanar triangle groups that look like an N-gon cap.</summary>
    private static List<List<int>> PlanarCaps(Vec3[] points, int[] triangles, int segments, double tolerance)
    {
        var count = triangles.Length / 3;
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
        var normals = new Vec3[count];
        var areas = new double[count];
        for (var t = 0; t < count; t++)
        {
            var a = points[triangles[t * 3]];
            normals[t] = Vec3.Cross(points[triangles[t * 3 + 1]] - a, points[triangles[t * 3 + 2]] - a);
            areas[t] = normals[t].Length;
        }
        var rings = new List<List<int>>();
        var assigned = new bool[count];
        foreach (var seed in Enumerable.Range(0, count).OrderByDescending(t => areas[t]))
        {
            if (assigned[seed] || areas[seed] <= 0)
                continue;
            var normal = normals[seed] / areas[seed];
            var origin = points[triangles[seed * 3]];
            var group = new HashSet<int> { seed };
            var frontier = new Stack<int>();
            frontier.Push(seed);
            while (frontier.Count > 0)
            {
                var current = frontier.Pop();
                for (var e = 0; e < 3; e++)
                {
                    int a = triangles[current * 3 + e], b = triangles[current * 3 + (e + 1) % 3];
                    foreach (var other in byEdge[(Math.Min(a, b), Math.Max(a, b))])
                    {
                        if (group.Contains(other) || assigned[other])
                            continue;
                        var coplanar = true;
                        for (var c = 0; c < 3 && coplanar; c++)
                            coplanar = Math.Abs(Vec3.Dot(points[triangles[other * 3 + c]] - origin, normal)) <= tolerance;
                        if (coplanar && Vec3.Dot(normals[other], normal) > 0)
                        {
                            group.Add(other);
                            frontier.Push(other);
                        }
                    }
                }
            }
            if (group.Count != segments - 2)
                continue;
            var members = group.Order().SelectMany(t => new[] { triangles[t * 3], triangles[t * 3 + 1], triangles[t * 3 + 2] }).ToArray();
            if (members.Distinct().Count() != segments)
                continue;
            var cycles = BoundaryCycles(EdgeUses(members));
            if (cycles is not { Count: 1 } || cycles[0].Count != segments)
                continue;
            foreach (var t in group)
                assigned[t] = true;
            rings.Add(cycles[0]);
        }
        return rings;
    }

    /// <summary>Least-squares (c, U, V) of <c>c + U cos theta_k + V sin theta_k</c> through the ring points.</summary>
    private static (Vec3 C, Vec3 U, Vec3 V) FitRing(IReadOnlyList<Vec3> ring)
    {
        var n = ring.Count;
        var basis = new double[n, 3];
        for (var k = 0; k < n; k++)
        {
            var theta = 2.0 * Math.PI * k / n;
            basis[k, 0] = 1.0;
            basis[k, 1] = Math.Cos(theta);
            basis[k, 2] = Math.Sin(theta);
        }
        var solved = LeastSquares(basis, ring);
        return (solved[0], solved[1], solved[2]);
    }

    /// <summary>Solves <c>A X = B</c> (A is n x 3, rows of B are vectors) in the least-squares sense.</summary>
    private static Vec3[] LeastSquares(double[,] a, IReadOnlyList<Vec3> b)
    {
        var n = a.GetLength(0);
        var normal = new double[3, 3];
        var rhs = new Vec3[3];
        for (var i = 0; i < n; i++)
        {
            for (var r = 0; r < 3; r++)
            {
                for (var c = 0; c < 3; c++)
                    normal[r, c] += a[i, r] * a[i, c];
                rhs[r] += b[i] * a[i, r];
            }
        }
        var inverse = new Mat3(
            normal[0, 0], normal[0, 1], normal[0, 2],
            normal[1, 0], normal[1, 1], normal[1, 2],
            normal[2, 0], normal[2, 1], normal[2, 2]
        ).Inverse();
        var result = new Vec3[3];
        for (var r = 0; r < 3; r++)
            result[r] = rhs[0] * inverse[r, 0] + rhs[1] * inverse[r, 1] + rhs[2] * inverse[r, 2];
        return result;
    }

    private static DeformFit FitPrism(Vec3[] points, int[] triangles, OrderedCounts uses, FitSettings settings, double tolerance)
    {
        var n = points.Length / 2;
        var triangleCount = triangles.Length / 3;
        int caps;
        if (triangleCount == 4 * n - 4)
            caps = 2;
        else if (triangleCount == 3 * n - 2)
            caps = 1;
        else if (triangleCount == 2 * n)
            caps = 0;
        else
            throw new FitRejected("prism-triangle-count");
        if (uses.Items.Any(item => item.Count > 2))
            throw new FitRejected("prism-non-manifold");
        var boundary = BoundaryCycles(uses) ?? throw new FitRejected("prism-boundary");
        var ringPairs = new List<(List<int> Bottom, List<int> Top)>();
        if (caps == 0)
        {
            if (boundary.Count != 2 || boundary.Any(cycle => cycle.Count != n))
                throw new FitRejected("prism-boundary");
            ringPairs.Add((boundary[0], boundary[1]));
            ringPairs.Add((boundary[1], boundary[0]));
        }
        else if (caps == 1)
        {
            if (boundary.Count != 1 || boundary[0].Count != n)
                throw new FitRejected("prism-boundary");
            foreach (var cycle in PlanarCaps(points, triangles, n, tolerance))
            {
                if (!cycle.Intersect(boundary[0]).Any())
                    ringPairs.Add((cycle, boundary[0]));
            }
        }
        else
        {
            if (boundary.Count > 0)
                throw new FitRejected("prism-boundary");
            var capped = PlanarCaps(points, triangles, n, tolerance);
            for (var i = 0; i < capped.Count; i++)
            for (var j = 0; j < capped.Count; j++)
            {
                if (i != j && !capped[i].Intersect(capped[j]).Any() && capped[i].Union(capped[j]).Count() == 2 * n)
                    ringPairs.Add((capped[i], capped[j]));
            }
        }
        if (ringPairs.Count == 0)
            throw new FitRejected("prism-caps");

        var lookup = TriangleLookup(triangles);
        var edges = new HashSet<(int, int)>(uses.Items.Select(item => item.Edge));
        (LabellingKey Cost, int[] Labels)? best = null;
        foreach (var (bottom, top) in ringPairs)
        {
            var bottomTriangles = RingTriangles(triangles, bottom);
            var topTriangles = RingTriangles(triangles, top);
            foreach (var ordered in new[] { bottom, Enumerable.Reverse(bottom).ToList() })
            foreach (var other in new[] { top, Enumerable.Reverse(top).ToList() })
            {
                for (var shift = 0; shift < n; shift++)
                {
                    var labels = new int[2 * n];
                    for (var k = 0; k < n; k++)
                    {
                        labels[k] = ordered[k];
                        labels[n + k] = other[(shift + k) % n];
                    }
                    var connected = true;
                    for (var k = 0; k < n && connected; k++)
                        connected = edges.Contains((Math.Min(labels[k], labels[n + k]), Math.Max(labels[k], labels[n + k])));
                    if (!connected)
                        continue;
                    var cost = PrismLabellingCost(points, lookup, labels, n, caps, bottomTriangles, topTriangles, triangleCount, tolerance);
                    if (cost is { } c && (best is null || c.CompareTo(best.Value.Cost) < 0))
                        best = (c, labels);
                }
            }
        }
        if (best is null)
            throw new FitRejected("prism-topology");
        var (key, bestLabels) = best.Value;
        var deviation = key.Worst;
        var candidates = new List<(Affine Frame, double[] Variant, double Error, int Segments, int Order)>();
        if (EllipseVariant(points, bestLabels, n, caps, settings) is { } ellipse)
            candidates.Add((ellipse.Frame, ellipse.Variant, ellipse.Error, ellipse.Segments, 0));
        if (n <= ProfileMaxSegments && ProfileVariant(points, bestLabels, n, caps) is { } profile)
            candidates.Add((profile.Frame, profile.Variant, profile.Error, n, 1));
        if (candidates.Count == 0)
            throw new FitRejected("prism-flat");
        // Ellipses unless the profile is clearly better: they give smooth normals to round shapes.
        var chosen = candidates.OrderBy(c => Math.Max(c.Error, tolerance)).ThenBy(c => c.Order).First();
        var templateId = settings.EllipseCylinderIds && chosen.Variant[31] == ModeEllipse
            ? CylinderTemplateId(chosen.Segments, caps)
            : PrismTemplateId(chosen.Segments, caps);
        return new DeformFit(
            "prism",
            chosen.Segments,
            caps,
            templateId,
            chosen.Frame,
            chosen.Variant,
            VariantId("prism", chosen.Segments, caps, chosen.Variant),
            deviation + chosen.Error,
            false
        );
    }

    private static List<int[]> RingTriangles(int[] triangles, List<int> ring)
    {
        var members = new HashSet<int>(ring);
        var result = new List<int[]>();
        for (var t = 0; t < triangles.Length; t += 3)
        {
            if (members.Contains(triangles[t]) && members.Contains(triangles[t + 1]) && members.Contains(triangles[t + 2]))
                result.Add([triangles[t], triangles[t + 1], triangles[t + 2]]);
        }
        return result;
    }

    private static LabellingKey? PrismLabellingCost(
        Vec3[] points,
        Dictionary<(int, int, int), int[]> lookup,
        int[] labels,
        int n,
        int caps,
        List<int[]> bottomTriangles,
        List<int[]> topTriangles,
        int triangleCount,
        double exact
    )
    {
        var position = new Dictionary<int, int>();
        for (var i = 0; i < labels.Length; i++)
            position[labels[i]] = i;
        var covered = 0;
        var rings = new List<(int Start, int Expected, List<int[]> Source)>();
        if (caps >= 1)
            rings.Add((0, -1, bottomTriangles));
        if (caps == 2)
            rings.Add((n, 1, topTriangles));
        foreach (var (start, expected, source) in rings)
        {
            if (source.Count != n - 2)
                return null;
            foreach (var triangle in source)
            {
                if (CyclicOrder(triangle.Select(v => position[v] - start).ToArray(), n) != expected)
                    return null;
            }
            covered += source.Count;
        }
        var quads = Enumerable.Range(0, n).Select(k => PrismSideQuad(k, n).Select(i => labels[i]).ToArray()).ToList();
        return QuadsCost(points, lookup, quads, triangleCount, exact, covered);
    }

    private static (Affine Frame, double[] Variant, double Error, int Segments)? EllipseVariant(
        Vec3[] points,
        int[] labels,
        int n,
        int caps,
        FitSettings settings
    )
    {
        var bottom = FitRing(labels.Take(n).Select(l => points[l]).ToArray());
        var top = FitRing(labels.Skip(n).Select(l => points[l]).ToArray());
        var axis = top.C - bottom.C;
        var low = new Vec3(double.MaxValue, double.MaxValue, double.MaxValue);
        var high = new Vec3(double.MinValue, double.MinValue, double.MinValue);
        foreach (var p in points)
        {
            low = Vec3.Min(low, p);
            high = Vec3.Max(high, p);
        }
        if (axis.Length <= 1e-12 * (high - low).Length)
            return null;
        var z = axis / axis.Length;
        var x = bottom.U - z * Vec3.Dot(bottom.U, z);
        if (x.Length <= 1e-12)
            x = bottom.V - z * Vec3.Dot(bottom.V, z);
        var rows = RightHanded(z, x);
        var axes = Rows(Row(rows, 1), Row(rows, 2), Row(rows, 0));
        var targetN = settings.CylinderMaxSides >= 3 && n > settings.CylinderMaxSides ? settings.CylinderMaxSides : n;
        var (canonicalLow, canonicalHigh) = CanonicalBounds("prism", targetN);
        var frame = Frame(points, axes, canonicalLow, canonicalHigh);
        var variant = new double[VariantFloats];
        void Put(int texel, Vec3 value)
        {
            variant[texel * 4] = value.X;
            variant[texel * 4 + 1] = value.Y;
            variant[texel * 4 + 2] = value.Z;
        }
        Put(0, ToLocal(frame, bottom.C));
        Put(1, ToLocalVector(frame, bottom.U));
        Put(2, ToLocalVector(frame, bottom.V));
        Put(3, ToLocal(frame, top.C));
        Put(4, ToLocalVector(frame, top.U));
        Put(5, ToLocalVector(frame, top.V));
        variant[28] = targetN;
        variant[29] = caps;
        variant[30] = 360.0 / n < settings.SharpAngle ? 1.0 : 0.0;
        variant[31] = ModeEllipse;
        variant = Quantize(variant);
        // Error is measured against the source n-ring so non-elliptical shapes (flanges, valves) are still rejected.
        return (frame, variant, ReconstructionError(frame, "prism", n, variant, labels.Select(l => points[l]).ToArray()), targetN);
    }

    private static (Affine Frame, double[] Variant, double Error)? ProfileVariant(Vec3[] points, int[] labels, int n, int caps)
    {
        var bottom = labels.Take(n).Select(l => points[l]).ToArray();
        var top = labels.Skip(n).Select(l => points[l]).ToArray();
        var rungs = top.Zip(bottom, (t, b) => t - b).ToArray();
        var lengths = rungs.Select(r => r.Length).ToArray();
        var longest = lengths.Max();
        if (longest <= 0 || lengths.Any(l => l <= 1e-12 * longest))
            return null;
        var directions = rungs.Select((r, i) => r / lengths[i]).ToArray();
        var z = directions.Aggregate(Vec3.Zero, (sum, d) => sum + d) / n;
        if (z.Length <= 0.5 || directions.Any(d => Vec3.Dot(d, z) <= 0))
            return null;
        z /= z.Length;
        var flat = bottom.Select(b => b - z * Vec3.Dot(b, z)).ToArray();
        var mean = flat.Aggregate(Vec3.Zero, (sum, f) => sum + f) / n;
        var scatter = new Mat3(0, 0, 0, 0, 0, 0, 0, 0, 0);
        foreach (var f in flat)
            scatter += Mat3.Outer(f - mean, f - mean);
        var principal = SymmetricEigen.Decompose(scatter).Vectors.Column(2);
        var rows = RightHanded(z, principal);
        var axes = Rows(Row(rows, 1), Row(rows, 2), Row(rows, 0));
        if (caps > 0 && !FanIsValid(bottom.Select(b => axes.Transform(b)).ToArray()))
        {
            var rotatedOk = false;
            for (var start = 1; start < n; start++)
            {
                var rotated = new int[2 * n];
                for (var k = 0; k < n; k++)
                {
                    rotated[k] = labels[(k + start) % n];
                    rotated[n + k] = labels[n + (k + start) % n];
                }
                if (FanIsValid(rotated.Take(n).Select(l => axes.Transform(points[l])).ToArray()))
                {
                    labels = rotated;
                    bottom = labels.Take(n).Select(l => points[l]).ToArray();
                    top = labels.Skip(n).Select(l => points[l]).ToArray();
                    rotatedOk = true;
                    break;
                }
            }
            if (!rotatedOk)
                return null;
        }
        var (low, high) = CanonicalBounds("prism", n);
        var frame = Frame(points, axes, low, high);
        var localBottom = bottom.Select(b => ToLocal(frame, b)).ToArray();
        var localTop = top.Select(t => ToLocal(frame, t)).ToArray();
        var design = new double[n, 3];
        var profile = new (double X, double Y)[n];
        for (var k = 0; k < n; k++)
        {
            profile[k] = ((localBottom[k].X + localTop[k].X) * 0.5, (localBottom[k].Y + localTop[k].Y) * 0.5);
            design[k, 0] = profile[k].X;
            design[k, 1] = profile[k].Y;
            design[k, 2] = 1.0;
        }
        var planes = LeastSquares(design, localBottom.Zip(localTop, (b, t) => new Vec3(b.Z, t.Z, 0)).ToArray());
        var variant = new double[VariantFloats];
        for (var k = 0; k < n; k++)
        {
            variant[2 * k] = profile[k].X;
            variant[2 * k + 1] = profile[k].Y;
        }
        variant[24] = planes[0].X;
        variant[25] = planes[1].X;
        variant[26] = planes[2].X;
        variant[27] = planes[0].Y;
        variant[28] = planes[1].Y;
        variant[29] = planes[2].Y;
        variant[31] = ModeProfile;
        variant = Quantize(variant);
        return (frame, variant, ReconstructionError(frame, "prism", n, variant, labels.Select(l => points[l]).ToArray()));
    }

    /// <summary>Whether the fan from vertex 0 triangulates the simple polygon (xy of the points) without folding.</summary>
    private static bool FanIsValid(Vec3[] polygon)
    {
        var n = polygon.Length;
        var area = 0.0;
        for (var i = 0; i < n; i++)
            area += polygon[i].X * polygon[(i + 1) % n].Y - polygon[(i + 1) % n].X * polygon[i].Y;
        area *= 0.5;
        if (Math.Abs(area) <= 0)
            return false;
        var sum = 0.0;
        for (var k = 1; k < n - 1; k++)
        {
            var first = polygon[k] - polygon[0];
            var second = polygon[k + 1] - polygon[0];
            var fan = 0.5 * (first.X * second.Y - first.Y * second.X);
            if (fan * area <= 0)
                return false;
            sum += fan;
        }
        return Math.Abs(sum - area) <= 1e-9 * Math.Abs(area);
    }
}
