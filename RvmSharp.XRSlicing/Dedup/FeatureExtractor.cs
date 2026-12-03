namespace RvmSharp.XRSlicing.Dedup;

using System.Buffers.Binary;
using System.Security.Cryptography;
using Geometry;

/// <summary>
/// Cleanup and feature extraction of <c>Scripts/Instances/Deduplicate-Remains-Faster.py</c>
/// (<c>mesh_cleanup</c>, <c>characterize_mesh</c>), computed once per mesh.
/// </summary>
public static class FeatureExtractor
{
    private const double Epsilon = 1.0e-9;
    private const long KeyOffset = 1L << 20;
    private const long KeyBase = 1L << 21;
    private const ulong MixA = 0x9E3779B97F4A7C15UL;
    private const ulong MixB = 0x632BE59BD9B4E019UL;

    public static readonly Vec3[] CubeVertices =
    [
        new(-0.5, -0.5, -0.5),
        new(0.5, -0.5, -0.5),
        new(0.5, 0.5, -0.5),
        new(-0.5, 0.5, -0.5),
        new(-0.5, -0.5, 0.5),
        new(0.5, -0.5, 0.5),
        new(0.5, 0.5, 0.5),
        new(-0.5, 0.5, 0.5),
    ];

    public static readonly int[] CubeTriangles =
    [
        0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4, 1, 2, 6, 1, 6, 5, 2, 3, 7, 2, 7, 6, 3, 0, 4, 3, 4, 7,
    ];

    /// <summary>The unit cube template every plain box collapses to.</summary>
    public static MeshFeatures CanonicalBox(MatchSettings settings)
    {
        var features = Characterize(CubeVertices, CubeTriangles, settings);
        return Copy(features, new Vec3(1, 1, 1));
    }

    private static MeshFeatures Copy(MeshFeatures f, Vec3 canonicalDimensions) =>
        new()
        {
            Vertices = f.Vertices,
            Triangles = f.Triangles,
            Center = f.Center,
            Axes = f.Axes,
            Dimensions = f.Dimensions,
            NormalizedVertices = f.NormalizedVertices,
            NormalizedArea = f.NormalizedArea,
            NormalizedVolume = f.NormalizedVolume,
            BoundaryEdgeCount = f.BoundaryEdgeCount,
            ExactHash = f.ExactHash,
            CanonicalOrientation = f.CanonicalOrientation,
            NearHash = f.NearHash,
            NearCanonicalOrientation = f.NearCanonicalOrientation,
            Samples = f.Samples,
            Grid = f.Grid,
            SortedGrid = f.SortedGrid,
            CanonicalDimensions = canonicalDimensions,
        };

    /// <summary>
    /// Weld, drop degenerate triangles and compact; a fully degenerate mesh is kept unchanged. Vertices
    /// come out in numpy's order (welded groups sorted by the raw bytes of their cell keys), so meshes
    /// written from here list their vertices exactly as the Python stages did.
    /// </summary>
    public static (Vec3[] Vertices, int[] Triangles) Cleanup(Vec3[] vertices, int[] triangles, MatchSettings settings)
    {
        var originalVertices = vertices;
        var originalTriangles = triangles;
        var merged = vertices;
        var mapped = triangles;
        if (settings.MergeDistance > 0 && vertices.Length > 1)
        {
            var groups = QuantizedGroups(vertices, settings.MergeDistance, 0.0, out var count);
            var representatives = GroupMeans(vertices, groups, count);
            var second = NumpyOrderedGroups(representatives, settings.MergeDistance, 0.5, out var finalCount);
            for (var i = 0; i < groups.Length; i++)
                groups[i] = second[groups[i]];
            merged = GroupMeans(originalVertices, groups, finalCount);
            mapped = new int[triangles.Length];
            for (var i = 0; i < triangles.Length; i++)
                mapped[i] = groups[triangles[i]];
        }

        var kept = new List<int>(mapped.Length);
        var degenerate = settings.DegenerateDistance;
        for (var t = 0; t < mapped.Length; t += 3)
        {
            int a = mapped[t], b = mapped[t + 1], c = mapped[t + 2];
            if (a == b || b == c || c == a)
                continue;
            if ((merged[b] - merged[a]).Length <= degenerate || (merged[c] - merged[b]).Length <= degenerate
                || (merged[a] - merged[c]).Length <= degenerate)
                continue;
            kept.Add(a);
            kept.Add(b);
            kept.Add(c);
        }
        if (kept.Count == 0)
            return (originalVertices, originalTriangles);

        var used = kept.ToArray();
        Array.Sort(used);
        var local = new Dictionary<int, int>();
        var compact = new List<Vec3>();
        foreach (var index in used)
        {
            if (local.TryAdd(index, compact.Count))
                compact.Add(merged[index]);
        }
        var result = new int[kept.Count];
        for (var i = 0; i < result.Length; i++)
            result[i] = local[kept[i]];
        return (compact.ToArray(), result);
    }

    private static int[] QuantizedGroups(Vec3[] points, double cell, double offset, out int count)
    {
        var groups = new int[points.Length];
        var keys = new Dictionary<(long, long, long), int>(points.Length);
        for (var i = 0; i < points.Length; i++)
        {
            var key = CellKey(points[i], cell, offset);
            if (!keys.TryGetValue(key, out var group))
                keys[key] = group = keys.Count;
            groups[i] = group;
        }
        count = keys.Count;
        return groups;
    }

    private static (long, long, long) CellKey(Vec3 p, double cell, double offset) =>
        ((long)Math.Floor(p.X / cell + offset), (long)Math.Floor(p.Y / cell + offset), (long)Math.Floor(p.Z / cell + offset));

    /// <summary>
    /// Groups numbered like numpy's <c>unique</c> over the keys viewed as 24 raw bytes: comparing
    /// little-endian bytes in turn is comparing the byte-reversed values as unsigned numbers.
    /// </summary>
    private static int[] NumpyOrderedGroups(Vec3[] points, double cell, double offset, out int count)
    {
        var keys = points.Select(p => CellKey(p, cell, offset)).ToArray();
        var distinct = keys.Distinct().ToArray();
        static ulong Bytes(long value) => BinaryPrimitives.ReverseEndianness((ulong)value);
        Array.Sort(
            distinct,
            (a, b) =>
            {
                var compared = Bytes(a.Item1).CompareTo(Bytes(b.Item1));
                if (compared != 0)
                    return compared;
                compared = Bytes(a.Item2).CompareTo(Bytes(b.Item2));
                return compared != 0 ? compared : Bytes(a.Item3).CompareTo(Bytes(b.Item3));
            }
        );
        var rank = new Dictionary<(long, long, long), int>(distinct.Length);
        for (var i = 0; i < distinct.Length; i++)
            rank[distinct[i]] = i;
        count = distinct.Length;
        return keys.Select(k => rank[k]).ToArray();
    }

    private static Vec3[] GroupMeans(Vec3[] points, int[] groups, int count)
    {
        var sums = new Vec3[count];
        var counts = new int[count];
        for (var i = 0; i < points.Length; i++)
        {
            sums[groups[i]] += points[i];
            counts[groups[i]]++;
        }
        for (var g = 0; g < count; g++)
            sums[g] /= counts[g];
        return sums;
    }

    /// <summary>The fitted, scale-normalized representation of a cleaned mesh.</summary>
    public static MeshFeatures Characterize(Vec3[] vertices, int[] triangles, MatchSettings settings)
    {
        if (vertices.Length < 3)
            throw new ArgumentException("A mesh needs at least three vertices");
        if (triangles.Length == 0 || triangles.Length % 3 != 0)
            throw new ArgumentException("A mesh needs at least one triangle");

        var (center, axes, dimensions) = FitObb(vertices, triangles);
        var normalized = new Vec3[vertices.Length];
        for (var i = 0; i < vertices.Length; i++)
            normalized[i] = Vec3.Divide(axes.TransformRow(vertices[i] - center), dimensions);

        var area = 0.0;
        for (var t = 0; t < triangles.Length; t += 3)
        {
            var a = normalized[triangles[t]];
            var doubled = Vec3.Cross(normalized[triangles[t + 1]] - a, normalized[triangles[t + 2]] - a).Length;
            if (doubled > Epsilon)
                area += doubled * 0.5;
        }

        var (closed, boundary) = EdgeStatistics(triangles, vertices.Length);
        double? volume = null;
        if (closed)
        {
            var mean = Vec3.Zero;
            foreach (var v in normalized)
                mean += v;
            mean /= normalized.Length;
            var sum = 0.0;
            for (var t = 0; t < triangles.Length; t += 3)
            {
                var r0 = normalized[triangles[t]] - mean;
                var r1 = normalized[triangles[t + 1]] - mean;
                var r2 = normalized[triangles[t + 2]] - mean;
                sum += Vec3.Dot(r0, Vec3.Cross(r1 - r0, r2 - r0));
            }
            volume = Math.Abs(sum / 6.0);
        }

        var (exactHash, exactOrientation) = CanonicalHash(normalized, triangles, 6, settings.AllowMirrored);
        string? nearHash = null;
        var nearOrientation = -1;
        if (settings.NearHashPrecision > 0)
            (nearHash, nearOrientation) = CanonicalHash(normalized, triangles, settings.NearHashPrecision, settings.AllowMirrored);

        var samples = DeterministicSamples(normalized, settings.SampleCount);
        var (centers, _) = Orientations.GridTables(settings.GridResolution);
        var grid = DistanceGrid(samples, centers);
        var sortedGrid = (double[])grid.Clone();
        Array.Sort(sortedGrid);
        return new MeshFeatures
        {
            Vertices = vertices,
            Triangles = triangles,
            Center = center,
            Axes = axes,
            Dimensions = dimensions,
            NormalizedVertices = normalized,
            NormalizedArea = area,
            NormalizedVolume = volume,
            BoundaryEdgeCount = boundary,
            ExactHash = exactHash,
            CanonicalOrientation = exactOrientation,
            NearHash = nearHash,
            NearCanonicalOrientation = nearOrientation,
            Samples = samples,
            Grid = grid,
            SortedGrid = sortedGrid,
        };
    }

    /// <summary>Whether every edge is shared by exactly two triangles, and the count of single-use edges.</summary>
    public static (bool Closed, int BoundaryEdges) EdgeStatistics(int[] triangles, int vertexCount)
    {
        var keys = new long[triangles.Length];
        for (var t = 0; t < triangles.Length; t += 3)
        {
            for (var e = 0; e < 3; e++)
            {
                long a = triangles[t + e];
                long b = triangles[t + (e + 1) % 3];
                keys[t + e] = Math.Min(a, b) * vertexCount + Math.Max(a, b);
            }
        }
        Array.Sort(keys);
        var closed = keys.Length > 0;
        var boundary = 0;
        for (var i = 0; i < keys.Length;)
        {
            var j = i + 1;
            while (j < keys.Length && keys[j] == keys[i])
                j++;
            var count = j - i;
            if (count != 2)
                closed = false;
            if (count == 1)
                boundary++;
            i = j;
        }
        return (closed, boundary);
    }

    /// <summary>A minimum-volume fitted centre, right-handed axes and dimensions (<c>_fit_obb</c>).</summary>
    public static (Vec3 Center, Mat3 Axes, Vec3 Dimensions) FitObb(Vec3[] vertices, int[] triangles)
    {
        (double Volume, double[] Ravel, Vec3 Center, Mat3 Frame, Vec3 Dimensions)? best = null;
        foreach (var frame in CandidateFrames(vertices, triangles))
        {
            var min = new Vec3(double.MaxValue, double.MaxValue, double.MaxValue);
            var max = new Vec3(double.MinValue, double.MinValue, double.MinValue);
            foreach (var v in vertices)
            {
                var p = frame.TransformRow(v);
                min = Vec3.Min(min, p);
                max = Vec3.Max(max, p);
            }
            var raw = max - min;
            var dims = new Vec3(
                raw.X > Epsilon ? raw.X : 1.0,
                raw.Y > Epsilon ? raw.Y : 1.0,
                raw.Z > Epsilon ? raw.Z : 1.0
            );
            var volume = Math.Round(dims.X * dims.Y * dims.Z, 12);
            var ravel = frame.Ravel().Select(value => Math.Round(value, 12)).ToArray();
            if (best is null || CompareKey(volume, ravel, best.Value.Volume, best.Value.Ravel) < 0)
            {
                var localCenter = (min + max) * 0.5;
                best = (volume, ravel, frame.Transform(localCenter), frame, dims);
            }
        }
        if (best is null)
            throw new InvalidOperationException("Mesh has no non-degenerate fitted bounding box");
        return (best.Value.Center, best.Value.Frame, best.Value.Dimensions);
    }

    private static int CompareKey(double volume, double[] ravel, double bestVolume, double[] bestRavel)
    {
        var compared = volume.CompareTo(bestVolume);
        if (compared != 0)
            return compared;
        for (var i = 0; i < 9; i++)
        {
            compared = ravel[i].CompareTo(bestRavel[i]);
            if (compared != 0)
                return compared;
        }
        return 0;
    }

    /// <summary>Area-weighted PCA, the identity, and frames built from pairs of prominent face normals.</summary>
    public static List<Mat3> CandidateFrames(Vec3[] vertices, int[] triangles, int maxNormals = 12)
    {
        var centroids = new List<Vec3>();
        var areas = new List<double>();
        var normals = new List<Vec3>();
        for (var t = 0; t < triangles.Length; t += 3)
        {
            var a = vertices[triangles[t]];
            var b = vertices[triangles[t + 1]];
            var c = vertices[triangles[t + 2]];
            var cross = Vec3.Cross(b - a, c - a);
            var doubled = cross.Length;
            if (doubled <= Epsilon)
                continue;
            centroids.Add((a + b + c) / 3.0);
            areas.Add(doubled * 0.5);
            normals.Add(cross / doubled);
        }

        if (areas.Count == 0)
        {
            var mean = Vec3.Zero;
            foreach (var v in vertices)
                mean += v;
            mean /= Math.Max(vertices.Length, 1);
            var covariance = new Mat3(0, 0, 0, 0, 0, 0, 0, 0, 0);
            foreach (var v in vertices)
                covariance += Mat3.Outer(v - mean, v - mean);
            covariance *= 1.0 / Math.Max(vertices.Length, 1);
            return [RightHanded(SymmetricEigen.Decompose(covariance).Vectors), Mat3.Identity];
        }

        var totalArea = 0.0;
        var weighted = Vec3.Zero;
        for (var i = 0; i < areas.Count; i++)
        {
            totalArea += areas[i];
            weighted += centroids[i] * areas[i];
        }
        var centroid = weighted / totalArea;
        var cov = new Mat3(0, 0, 0, 0, 0, 0, 0, 0, 0);
        for (var i = 0; i < areas.Count; i++)
        {
            var d = centroids[i] - centroid;
            cov += Mat3.Outer(d, d) * areas[i];
        }
        cov *= 1.0 / totalArea;
        var frames = new List<Mat3> { RightHanded(SymmetricEigen.Decompose(cov).Vectors), Mat3.Identity };

        var prominent = ProminentNormals(normals, areas, maxNormals);
        for (var i = 0; i < prominent.Count; i++)
        {
            for (var j = i + 1; j < prominent.Count; j++)
            {
                var first = prominent[i];
                var dot = Vec3.Dot(first, prominent[j]);
                if (Math.Abs(dot) > 0.1)
                    continue;
                var projection = prominent[j] - first * dot;
                var length = projection.Length;
                if (length <= Epsilon)
                    continue;
                var second = projection / length;
                var frame = Mat3.FromColumns(first, second, Vec3.Cross(first, second));
                if (frame.Determinant > 0.5)
                    frames.Add(frame);
            }
        }
        return frames;
    }

    private static Mat3 RightHanded(Mat3 axes) => axes.Determinant < 0 ? axes.WithColumn(0, -axes.Column(0)) : axes;

    private static List<Vec3> ProminentNormals(List<Vec3> normals, List<double> areas, int limit)
    {
        const double tolerance = 1.0e-9;
        var clusters = new Dictionary<(long, long, long), (double Area, Vec3 Sum)>();
        for (var i = 0; i < normals.Count; i++)
        {
            var n = normals[i];
            var flip = n.X < -tolerance
                || (Math.Abs(n.X) <= tolerance && n.Y < -tolerance)
                || (Math.Abs(n.X) <= tolerance && Math.Abs(n.Y) <= tolerance && n.Z < 0.0);
            var folded = flip ? -n : n;
            var key = (
                (long)Math.Round(folded.X * 1000.0),
                (long)Math.Round(folded.Y * 1000.0),
                (long)Math.Round(folded.Z * 1000.0)
            );
            clusters.TryGetValue(key, out var cluster);
            clusters[key] = (cluster.Area + areas[i], cluster.Sum + folded * areas[i]);
        }
        var ordered = clusters
            .OrderByDescending(entry => entry.Value.Area)
            .ThenBy(entry => entry.Key)
            .Take(limit * 2);
        var prominent = new List<Vec3>();
        foreach (var (_, (_, sum)) in ordered)
        {
            var length = sum.Length;
            if (length <= Epsilon)
                continue;
            var normal = sum / length;
            if (prominent.Any(known => Math.Abs(Vec3.Dot(normal, known)) >= 0.999))
                continue;
            prominent.Add(normal);
            if (prominent.Count >= limit)
                break;
        }
        return prominent;
    }

    /// <summary>Order-independent triangle-set hash per orientation; the smallest wins (<c>_canonical_hash</c>).</summary>
    public static (string Hash, int Orientation) CanonicalHash(
        Vec3[] normalized,
        int[] triangles,
        int precision,
        bool allowMirrored
    )
    {
        var factor = Math.Pow(10.0, precision);
        var quantized = new long[normalized.Length * 3];
        for (var i = 0; i < normalized.Length; i++)
        {
            for (var axis = 0; axis < 3; axis++)
            {
                var value = (long)Math.Round(normalized[i][axis] * factor);
                quantized[i * 3 + axis] = Math.Clamp(value, -(KeyOffset - 1), KeyOffset - 1);
            }
        }

        var count = Orientations.Count(allowMirrored);
        var keys = new ulong[normalized.Length];
        var mixed = new ulong[triangles.Length / 3];
        var bytes = new byte[mixed.Length * 8];
        string? bestHash = null;
        var bestIndex = -1;
        for (var o = 0; o < count; o++)
        {
            var columns = Orientations.Columns[o];
            for (var i = 0; i < normalized.Length; i++)
            {
                var o0 = quantized[i * 3 + columns[0].Source] * columns[0].Sign + KeyOffset;
                var o1 = quantized[i * 3 + columns[1].Source] * columns[1].Sign + KeyOffset;
                var o2 = quantized[i * 3 + columns[2].Source] * columns[2].Sign + KeyOffset;
                keys[i] = unchecked((ulong)((o0 * KeyBase + o1) * KeyBase + o2));
            }
            for (var t = 0; t < mixed.Length; t++)
            {
                var a = keys[triangles[t * 3]];
                var b = keys[triangles[t * 3 + 1]];
                var c = keys[triangles[t * 3 + 2]];
                if (a > b)
                    (a, b) = (b, a);
                if (b > c)
                    (b, c) = (c, b);
                if (a > b)
                    (a, b) = (b, a);
                unchecked
                {
                    var m = a * MixA;
                    m ^= b + MixB + (m << 6) + (m >> 2);
                    m ^= c + MixA + (m << 6) + (m >> 2);
                    mixed[t] = m;
                }
            }
            Array.Sort(mixed);
            for (var t = 0; t < mixed.Length; t++)
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(t * 8), mixed[t]);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (bestHash is null)
            {
                bestHash = hash;
                bestIndex = o;
                continue;
            }
            var compared = string.CompareOrdinal(hash, bestHash);
            if (compared < 0 || (compared == 0 && Orientations.TupleRank[o] < Orientations.TupleRank[bestIndex]))
            {
                bestHash = hash;
                bestIndex = o;
            }
        }
        return (bestHash!, bestIndex);
    }

    /// <summary>At most <paramref name="count"/> points spread over the x, y, z sort order.</summary>
    public static Vec3[] DeterministicSamples(Vec3[] points, int count)
    {
        if (points.Length <= count)
            return points;
        var order = Enumerable.Range(0, points.Length).ToArray();
        Array.Sort(
            order,
            (left, right) =>
            {
                var a = points[left];
                var b = points[right];
                var compared = a.X.CompareTo(b.X);
                if (compared != 0)
                    return compared;
                compared = a.Y.CompareTo(b.Y);
                if (compared != 0)
                    return compared;
                compared = a.Z.CompareTo(b.Z);
                return compared != 0 ? compared : left.CompareTo(right);
            }
        );
        var samples = new Vec3[count];
        var step = (points.Length - 1) / (double)(count - 1);
        for (var k = 0; k < count; k++)
        {
            var index = k == count - 1 ? points.Length - 1 : (int)(k * step);
            samples[k] = points[order[index]];
        }
        return samples;
    }

    public static double[] DistanceGrid(Vec3[] samples, Vec3[] centers)
    {
        var grid = new double[centers.Length];
        for (var c = 0; c < centers.Length; c++)
        {
            var best = double.MaxValue;
            var center = centers[c];
            foreach (var s in samples)
            {
                var d = (s - center).LengthSquared;
                if (d < best)
                    best = d;
            }
            grid[c] = Math.Sqrt(best);
        }
        return grid;
    }
}
