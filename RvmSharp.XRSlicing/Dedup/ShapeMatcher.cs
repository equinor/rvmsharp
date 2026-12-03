namespace RvmSharp.XRSlicing.Dedup;

using Geometry;

/// <summary>An accepted normalized orientation (<c>source @ O ~ representative</c>) and its surface error.</summary>
public readonly record struct ShapeMatch(Mat3 Orientation, double MaximumDistance, double PercentileDistance)
{
    public static ShapeMatch Identity => new(Mat3.Identity, 0, 0);
}

/// <summary>Shape comparison of <c>match_shapes</c> in the Python dedup core.</summary>
public static class ShapeMatcher
{
    private const double Epsilon = 1.0e-9;
    private const double GridSlack = 1.0e-7;

    public static double RelativeDifference(double first, double second)
    {
        var denominator = Math.Max(Math.Max(Math.Abs(first), Math.Abs(second)), Epsilon);
        return Math.Abs(first - second) / denominator;
    }

    /// <summary>Rejects clearly different meshes before any point-distance work.</summary>
    public static bool CoarseCandidate(MeshFeatures first, MeshFeatures second, MatchSettings settings)
    {
        if (RelativeDifference(first.VertexCount, second.VertexCount) > settings.VertexCountFraction)
            return false;
        if (RelativeDifference(first.TriangleCount, second.TriangleCount) > settings.TriangleCountFraction)
            return false;
        if (RelativeDifference(first.NormalizedArea, second.NormalizedArea) > settings.AreaFraction)
            return false;
        if (first.NormalizedVolume is { } a && second.NormalizedVolume is { } b
            && RelativeDifference(a, b) > settings.VolumeFraction)
            return false;
        return true;
    }

    /// <summary>Rotation plus independent OBB-axis scaling; reflections only when allowed.</summary>
    public static ShapeMatch? Match(MeshFeatures first, MeshFeatures second, MatchSettings settings)
    {
        if (!CoarseCandidate(first, second, settings))
            return null;
        foreach (var index in RankedOrientations(first, second, settings.MaxDistance, settings.AllowMirrored))
        {
            var orientation = Orientations.All[index];
            var result = MatchOrientation(
                first.Samples,
                second.Samples,
                orientation,
                settings.MaxDistance,
                settings.DistancePercentile
            );
            if (result is { } r && r.Percentile <= settings.PercentileDistance)
                return new ShapeMatch(orientation, r.Maximum, r.Percentile);
        }
        return null;
    }

    /// <summary>Orientations whose grid difference permits a match, nearest first.</summary>
    public static List<int> RankedOrientations(MeshFeatures first, MeshFeatures second, double maxDistance, bool allowMirrored)
    {
        var count = Orientations.Count(allowMirrored);
        var ranked = new List<(double Mean, int Index)>(count);
        if (first.Grid.Length != second.Grid.Length)
            return Enumerable.Range(0, count).ToList();
        var resolution = (int)Math.Round(Math.Cbrt(first.Grid.Length));
        var (_, permutation) = Orientations.GridTables(resolution);
        var limit = maxDistance + GridSlack;
        for (var o = 0; o < count; o++)
        {
            var map = permutation[o];
            var sum = 0.0;
            var allowed = true;
            for (var k = 0; k < map.Length; k++)
            {
                var difference = Math.Abs(first.Grid[k] - second.Grid[map[k]]);
                if (difference > limit)
                {
                    allowed = false;
                    break;
                }
                sum += difference;
            }
            if (allowed)
                ranked.Add((sum / map.Length, o));
        }
        ranked.Sort();
        return ranked.Select(entry => entry.Index).ToList();
    }

    /// <summary>(max, percentile) of the symmetric nearest distances, or null past <paramref name="maxDistance"/>.</summary>
    public static (double Maximum, double Percentile)? MatchOrientation(
        Vec3[] first,
        Vec3[] second,
        Mat3 orientation,
        double maxDistance,
        double percentile
    )
    {
        var oriented = new Vec3[second.Length];
        for (var i = 0; i < second.Length; i++)
            oriented[i] = orientation.TransformRow(second[i]);
        var combined = new double[first.Length + oriented.Length];
        if (!NearestDistances(first, oriented, maxDistance, combined.AsSpan(0, first.Length)))
            return null;
        if (!NearestDistances(oriented, first, maxDistance, combined.AsSpan(first.Length)))
            return null;
        var maximum = 0.0;
        foreach (var d in combined)
            maximum = Math.Max(maximum, d);
        return (maximum, Percentile(combined, percentile));
    }

    /// <summary>Nearest point distances; false as soon as one exceeds <paramref name="abortAbove"/>.</summary>
    public static bool NearestDistances(Vec3[] from, Vec3[] to, double abortAbove, Span<double> result)
    {
        var limit = abortAbove * abortAbove;
        for (var i = 0; i < from.Length; i++)
        {
            var p = from[i];
            var best = double.MaxValue;
            foreach (var q in to)
            {
                var dx = p.X - q.X;
                var dy = p.Y - q.Y;
                var dz = p.Z - q.Z;
                var d = dx * dx + dy * dy + dz * dz;
                if (d < best)
                    best = d;
            }
            if (best > limit)
                return false;
            result[i] = Math.Sqrt(best);
        }
        return true;
    }

    /// <summary>numpy's default (linear) percentile; sorts <paramref name="values"/> in place.</summary>
    public static double Percentile(double[] values, double percentile)
    {
        Array.Sort(values);
        var rank = percentile / 100.0 * (values.Length - 1);
        var low = (int)Math.Floor(rank);
        var high = Math.Min(low + 1, values.Length - 1);
        return values[low] + (values[high] - values[low]) * (rank - low);
    }
}
