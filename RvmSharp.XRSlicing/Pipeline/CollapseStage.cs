namespace RvmSharp.XRSlicing.Pipeline;

using System.Collections.Concurrent;
using System.Diagnostics;
using Deform;
using Geometry;

public sealed record CollapseSettings
{
    /// <summary>World-space fit tolerance per placement, metres.</summary>
    public double MaxDistance { get; init; } = 0.0125;

    /// <summary>... or this share of the placement's world diagonal, if smaller.</summary>
    public double DimensionFraction { get; init; } = 0.01;

    /// <summary>Shape classes to collapse: cube, prism (capped) and pipe (open).</summary>
    public IReadOnlySet<string> Classes { get; init; } = new HashSet<string> { "cube", "prism", "pipe" };

    /// <summary>Templates placed more often keep their mesh; 0 means no limit.</summary>
    public int MaxTemplateUses { get; init; }

    public FitSettings Fit { get; init; } = new();
}

/// <summary>How the placements of one collapsed template are rewritten.</summary>
public sealed record CollapsePlan(int OutputTemplate, string VariantId, Affine Frame, Vec3 LocalMin, Vec3 LocalMax, bool Box);

public sealed class CollapseResult
{
    /// <summary>By final template index.</summary>
    public Dictionary<int, CollapsePlan> Plans { get; } = [];

    /// <summary>Variant id to its fit, for the variant table and the variants' ProxyLOD ladders.</summary>
    public SortedDictionary<string, DeformFit> Variants { get; } = new(StringComparer.Ordinal);

    public string Report { get; set; } = "";
}

/// <summary>
/// Port of <c>Scripts/Instances/Collapse-Deformable-Templates.py</c> over the whole library: hexahedra
/// and round prisms become variants of shared canonical meshes when the fit holds within the world
/// tolerance of every placement.
/// </summary>
public static class CollapseStage
{
    /// <summary>
    /// Collapses into <paramref name="dedup"/>: canonical templates (<c>t-deform-*</c>) are added to its
    /// template list, and so is the unit cube when a plain box is found and none exists yet.
    /// <paramref name="fitMesh"/> gives the mesh a template is fitted on (option C passes a cleaned copy).
    /// </summary>
    public static CollapseResult Run(
        SourceSet sources,
        DedupResult dedup,
        CollapseSettings settings,
        Func<int, (Vec3[] Vertices, int[] Triangles)> fitMesh,
        int threads,
        Action<string> log
    )
    {
        var timer = Stopwatch.StartNew();
        var options = new ParallelOptions { MaxDegreeOfParallelism = threads };
        var templateCount = dedup.Templates.Count;
        var fits = new DeformFit?[templateCount];
        var rejections = new ConcurrentDictionary<string, int>();
        Parallel.For(
            0,
            templateCount,
            options,
            t =>
            {
                var template = dedup.Templates[t];
                if (template.IsUnitCube || DeformableTemplates.ParseTemplateId(template.Id) != null)
                    return;
                var (vertices, triangles) = fitMesh(t);
                if (vertices.Length > settings.Fit.MaxRawVertices)
                    return;
                try
                {
                    var fit = DeformableTemplates.FitTemplate(vertices, triangles, settings.Fit);
                    if (!double.IsFinite(fit.Error) || fit.Variant.Any(v => !double.IsFinite(v)))
                    {
                        rejections.AddOrUpdate("numerical", 1, (_, c) => c + 1);
                        return;
                    }
                    if (!settings.Classes.Contains(ClassOf(fit)))
                    {
                        rejections.AddOrUpdate("class-disabled", 1, (_, c) => c + 1);
                        return;
                    }
                    fits[t] = fit;
                }
                catch (FitRejected rejected)
                {
                    rejections.AddOrUpdate(rejected.Reason, 1, (_, c) => c + 1);
                }
                catch (InvalidOperationException)
                {
                    rejections.AddOrUpdate("numerical", 1, (_, c) => c + 1);
                }
            }
        );
        var fitSeconds = timer.Elapsed.TotalSeconds;

        // worst stretch / tolerance over every placement of each fitted template
        var placements = sources.Placements;
        var factors = new double[templateCount];
        var uses = new int[templateCount];
        var rowFactor = new double[placements.Count];
        Parallel.For(
            0,
            placements.Count,
            options,
            row =>
            {
                var t = dedup.RowTemplate[row];
                if (fits[t] == null)
                    return;
                var linear = placements.Matrix[row].Linear * dedup.RowTransform[row].Linear;
                var stretch = Math.Sqrt(linear.Ravel().Sum(v => v * v));
                var tolerance = Math.Max(Math.Min(settings.MaxDistance, settings.DimensionFraction * placements.WorldDiagonal[row]), 1.0e-9);
                rowFactor[row] = stretch / tolerance;
            }
        );
        for (var row = 0; row < placements.Count; row++)
        {
            var t = dedup.RowTemplate[row];
            if (fits[t] == null)
                continue;
            uses[t]++;
            factors[t] = Math.Max(factors[t], rowFactor[row]);
        }

        var result = new CollapseResult();
        var unitCube = dedup.Templates.FindIndex(t => t.IsUnitCube);
        var canonicalIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        int CanonicalTemplate(string id)
        {
            if (canonicalIndex.TryGetValue(id, out var index))
                return index;
            var (kind, segments, caps) = DeformableTemplates.ParseTemplateId(id)!.Value;
            var (vertices, triangles) = DeformableTemplates.CanonicalMesh(kind, segments, caps);
            var (low, high) = DeformableTemplates.CanonicalBounds(kind, segments);
            dedup.Templates.Add(new FinalTemplate { Id = id, Vertices = vertices, Triangles = triangles, HalfExtents = (high - low) * 0.5 });
            return canonicalIndex[id] = dedup.Templates.Count - 1;
        }

        var summary = new SortedDictionary<string, (int Templates, int Placements)>(StringComparer.Ordinal);
        var worstShare = 0.0;
        for (var t = 0; t < templateCount; t++)
        {
            var fit = fits[t];
            if (fit == null)
                continue;
            if (uses[t] == 0)
            {
                Count(rejections, "unplaced");
                continue;
            }
            if (settings.MaxTemplateUses > 0 && uses[t] > settings.MaxTemplateUses)
            {
                Count(rejections, "too-many-uses");
                continue;
            }
            var share = fit.Error * factors[t];
            if (share > 1.0)
            {
                Count(rejections, "tolerance");
                continue;
            }
            worstShare = Math.Max(worstShare, share);
            if (fit.IsBox)
            {
                if (unitCube < 0)
                {
                    dedup.Templates.Add(new FinalTemplate
                    {
                        Id = Dedup.FeatureExtractor.CanonicalBox(new Dedup.MatchSettings()).TemplateId,
                        Vertices = Dedup.FeatureExtractor.CubeVertices,
                        Triangles = Dedup.FeatureExtractor.CubeTriangles,
                        HalfExtents = new Vec3(0.5, 0.5, 0.5),
                        IsUnitCube = true,
                    });
                    unitCube = dedup.Templates.Count - 1;
                }
                result.Plans[t] = new CollapsePlan(unitCube, "", fit.Frame, new Vec3(-0.5, -0.5, -0.5), new Vec3(0.5, 0.5, 0.5), true);
                Tally(summary, "box", uses[t]);
                continue;
            }
            var (low, high) = DeformableTemplates.CanonicalBounds(fit.Kind, fit.Segments);
            result.Plans[t] = new CollapsePlan(CanonicalTemplate(fit.TemplateId), fit.VariantId, fit.Frame, low, high, false);
            result.Variants.TryAdd(fit.VariantId, fit);
            Tally(summary, fit.TemplateId, uses[t]);
        }

        result.Report =
            $"collapsed {result.Plans.Count:N0} of {templateCount:N0} template(s) ({summary.Values.Sum(v => v.Placements):N0} placements, "
            + $"{result.Variants.Count:N0} variants) in {timer.Elapsed.TotalSeconds:F1}s (fit {fitSeconds:F1}s); worst tolerance share {worstShare:F3}; "
            + "rejections: " + string.Join(", ", rejections.OrderByDescending(r => r.Value).Select(r => $"{r.Key} {r.Value}"));
        log("  " + result.Report);
        return result;
    }

    private static void Count(ConcurrentDictionary<string, int> counts, string key) => counts.AddOrUpdate(key, 1, (_, c) => c + 1);

    private static void Tally(SortedDictionary<string, (int Templates, int Placements)> summary, string key, int placements)
    {
        summary.TryGetValue(key, out var current);
        summary[key] = (current.Templates + 1, current.Placements + placements);
    }

    public static string ClassOf(DeformFit fit) => fit.Kind == "cube" ? "cube" : fit.Caps == 0 ? "pipe" : "prism";
}
