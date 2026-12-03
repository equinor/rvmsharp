namespace RvmSharp.XRSlicing.Dedup;

using System.Diagnostics;
using Geometry;

/// <summary>A mesh to deduplicate: an input template (by its id) and its features.</summary>
public sealed record DedupSource(string Name, MeshFeatures Features);

/// <summary>A template and the sources it stands in for, each with its orientation onto it.</summary>
public sealed class TemplateFamily(DedupSource representative)
{
    public DedupSource Representative { get; set; } = representative;

    public List<(DedupSource Source, ShapeMatch Match)> Members { get; } = [];
}

public sealed record GroupingStatistics(
    int Sources,
    int Families,
    int ExactMatches,
    int NearMatches,
    int DetailedComparisons,
    int MirroredPlacements,
    TimeSpan Elapsed
);

/// <summary>
/// Greedy grouping of <c>_group_sources</c>: exact hash, then near hash, then a vertex-count window of
/// earlier families filtered by counts, area, volume and the sorted distance grid, and finally the
/// nearest few candidates matched in detail. The first source of a family is its representative.
/// </summary>
public static class TemplateGrouper
{
    private const double GridSlack = 1.0e-7;

    public static (List<TemplateFamily> Families, GroupingStatistics Statistics) Group(
        IReadOnlyList<DedupSource> sources,
        MatchSettings settings
    )
    {
        var timer = Stopwatch.StartNew();
        var ordered = sources
            .OrderBy(s => s.Features.VertexCount)
            .ThenBy(s => s.Features.TriangleCount)
            .ThenBy(s => s.Features.IsExactBox ? 0 : 1)
            .ThenBy(s => s.Features.ExactHash, StringComparer.Ordinal)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToList();

        var families = new List<TemplateFamily>();
        var exact = new Dictionary<string, (int Family, DedupSource Anchor, ShapeMatch Match)>(StringComparer.Ordinal);
        var near = new Dictionary<string, (int Family, DedupSource Anchor, ShapeMatch Match)>(StringComparer.Ordinal);
        var familyVertexCounts = new List<int>();
        int exactMatches = 0, nearMatches = 0, comparisons = 0;

        void Register(DedupSource source, int family, ShapeMatch match)
        {
            exact.TryAdd(source.Features.ExactHash, (family, source, match));
            if (source.Features.NearHash != null)
                near.TryAdd(source.Features.NearHash, (family, source, match));
        }

        var candidates = new List<(double Mean, int Family)>();
        foreach (var source in ordered)
        {
            var features = source.Features;
            if (exact.TryGetValue(features.ExactHash, out var hit))
            {
                var orientation = Orientations.All[features.CanonicalOrientation]
                    * Orientations.All[hit.Anchor.Features.CanonicalOrientation].Transpose()
                    * hit.Match.Orientation;
                families[hit.Family].Members.Add((source, new ShapeMatch(orientation, 0, 0)));
                exactMatches++;
                continue;
            }
            if (features.NearHash != null && near.TryGetValue(features.NearHash, out var nearHit))
            {
                var orientation = Orientations.All[features.NearCanonicalOrientation]
                    * Orientations.All[nearHit.Anchor.Features.NearCanonicalOrientation].Transpose()
                    * nearHit.Match.Orientation;
                var error = Math.Pow(10.0, -settings.NearHashPrecision);
                var match = new ShapeMatch(orientation, error, error);
                families[nearHit.Family].Members.Add((source, match));
                Register(source, nearHit.Family, match);
                nearMatches++;
                continue;
            }

            Query(features, families, familyVertexCounts, settings, candidates);
            (int Family, ShapeMatch Match)? accepted = null;
            foreach (var (_, family) in candidates)
            {
                comparisons++;
                var match = ShapeMatcher.Match(families[family].Representative.Features, features, settings);
                if (match is { } m)
                {
                    accepted = (family, m);
                    break;
                }
            }
            if (accepted is { } a)
            {
                families[a.Family].Members.Add((source, a.Match));
                Register(source, a.Family, a.Match);
            }
            else
            {
                var family = new TemplateFamily(source);
                family.Members.Add((source, ShapeMatch.Identity));
                families.Add(family);
                familyVertexCounts.Add(features.VertexCount);
                Register(source, families.Count - 1, ShapeMatch.Identity);
            }
        }

        var mirrored = families.Sum(f => f.Members.Count(m => m.Match.Orientation.Determinant < 0));
        return (
            families,
            new GroupingStatistics(sources.Count, families.Count, exactMatches, nearMatches, comparisons, mirrored, timer.Elapsed)
        );
    }

    /// <summary>
    /// Ranked candidate families (<c>_FamilyIndex.query</c>). Families are created in ascending vertex
    /// count, so only those from the lowest count within the vertex fraction onwards can pass.
    /// </summary>
    private static void Query(
        MeshFeatures features,
        List<TemplateFamily> families,
        List<int> familyVertexCounts,
        MatchSettings settings,
        List<(double Mean, int Family)> result
    )
    {
        result.Clear();
        var lowest = (int)Math.Ceiling(features.VertexCount * (1.0 - settings.VertexCountFraction)) - 1;
        var start = LowerBound(familyVertexCounts, lowest);
        var limit = settings.MaxDistance + GridSlack;
        for (var f = start; f < families.Count; f++)
        {
            var other = families[f].Representative.Features;
            if (ShapeMatcher.RelativeDifference(other.VertexCount, features.VertexCount) > settings.VertexCountFraction)
                continue;
            if (ShapeMatcher.RelativeDifference(other.TriangleCount, features.TriangleCount) > settings.TriangleCountFraction)
                continue;
            if (ShapeMatcher.RelativeDifference(other.NormalizedArea, features.NormalizedArea) > settings.AreaFraction)
                continue;
            if (features.NormalizedVolume is { } volume && other.NormalizedVolume is { } otherVolume
                && ShapeMatcher.RelativeDifference(otherVolume, volume) > settings.VolumeFraction)
                continue;
            var sum = 0.0;
            var allowed = true;
            for (var k = 0; k < features.SortedGrid.Length; k++)
            {
                var difference = Math.Abs(other.SortedGrid[k] - features.SortedGrid[k]);
                if (difference > limit)
                {
                    allowed = false;
                    break;
                }
                sum += difference;
            }
            if (allowed)
                result.Add((sum / features.SortedGrid.Length, f));
        }
        result.Sort();
        if (result.Count > settings.FineCandidates)
            result.RemoveRange(settings.FineCandidates, result.Count - settings.FineCandidates);
    }

    private static int LowerBound(List<int> sorted, int value)
    {
        int low = 0, high = sorted.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (sorted[middle] < value)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    /// <summary>Every plain-box family becomes one unit cube, scaled to each box by its placement.</summary>
    public static List<TemplateFamily> CanonicalizeBoxes(List<TemplateFamily> families, MatchSettings settings)
    {
        var boxes = families.Where(f => f.Representative.Features.IsPlainBox).ToList();
        if (boxes.Count == 0)
            return families;
        var canonical = FeatureExtractor.CanonicalBox(settings);
        var merged = new TemplateFamily(new DedupSource("template_" + canonical.TemplateId, canonical));
        foreach (var box in boxes)
            merged.Members.AddRange(box.Members);
        var result = new List<TemplateFamily>();
        foreach (var family in families)
        {
            if (ReferenceEquals(family, boxes[0]))
                result.Add(merged);
            else if (!family.Representative.Features.IsPlainBox)
                result.Add(family);
        }
        return result;
    }

    /// <summary>The long axis, when every vertex lies on one of two equally populated end planes.</summary>
    public static int? ExtrusionAxis(MeshFeatures features, MatchSettings settings)
    {
        var dimensions = features.Dimensions;
        var axis = dimensions.ArgMax;
        var crossSum = dimensions.X + dimensions.Y + dimensions.Z - dimensions[axis];
        if (dimensions[axis] <= settings.ExtrusionMinAspect * crossSum)
            return null;
        int atMinimum = 0, atMaximum = 0;
        foreach (var v in features.NormalizedVertices)
        {
            var coordinate = v[axis];
            var low = Math.Abs(coordinate + 0.5) <= settings.ExtrusionEndTolerance;
            var high = Math.Abs(coordinate - 0.5) <= settings.ExtrusionEndTolerance;
            if (!low && !high)
                return null;
            if (low)
                atMinimum++;
            if (high)
                atMaximum++;
        }
        if (atMinimum != atMaximum || atMinimum == 0)
            return null;
        return axis;
    }

    /// <summary>Output dimensions; proven extrusions are written one metre long.</summary>
    public static Vec3 TemplateDimensions(MeshFeatures features, MatchSettings settings)
    {
        if (features.CanonicalDimensions is { } canonical)
            return canonical;
        var axis = ExtrusionAxis(features, settings);
        return axis is { } a ? features.Dimensions.With(a, 1.0) : features.Dimensions;
    }

    /// <summary>Centred fitted vertices in the output dimensions.</summary>
    public static Vec3[] TemplateLocalVertices(MeshFeatures features, MatchSettings settings)
    {
        var dimensions = TemplateDimensions(features, settings);
        return features.NormalizedVertices.Select(v => Vec3.Scale(v, dimensions)).ToArray();
    }

    /// <summary>Linear part and translation of the map from template-local space to the source's space.</summary>
    public static (Mat3 Linear, Vec3 Translation) TemplateToSource(
        MeshFeatures template,
        MeshFeatures source,
        Mat3 orientation,
        MatchSettings settings
    )
    {
        var templateDimensions = TemplateDimensions(template, settings);
        var linear = source.Axes * Mat3.Diagonal(source.Dimensions) * orientation
            * Mat3.Diagonal(new Vec3(1.0 / templateDimensions.X, 1.0 / templateDimensions.Y, 1.0 / templateDimensions.Z));
        return (linear, source.Center);
    }
}
