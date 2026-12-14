namespace RvmSharp.XRSlicing.Pipeline;

using System.Collections.Concurrent;
using System.Diagnostics;
using Deform;
using Geometry;
using Proxy;

public sealed class ProxyResult
{
    /// <summary>(templateId, variantId, ladder) in output order.</summary>
    public List<(string TemplateId, string VariantId, ProxyLadder Ladder)> Ladders { get; } = [];

    public string Report { get; set; } = "";
}

/// <summary>
/// ProxyLOD ladders of <c>Scripts/Instances/Build-Proxy-LODs.py</c>: one per template kept as a mesh,
/// one per deformable variant (its L1 is the variant itself), and the exact ladder of the unit cube.
/// </summary>
public static class ProxyStage
{
    public static ProxyResult Run(
        DedupResult dedup,
        CollapseResult collapse,
        ProxySettings settings,
        int threads,
        Action<string> log,
        SourceSet? sources = null
    )
    {
        var timer = Stopwatch.StartNew();
        // How each template's (or variant's) largest placement stretches its axes: many are unit shapes sized by their placements.
        var templateScale = new double[dedup.Templates.Count][];
        var variantScale = new Dictionary<string, double[]>(StringComparer.Ordinal);
        if (sources != null)
        {
            static double[] Stretch(Affine m) => [m.Linear.Column(0).Length, m.Linear.Column(1).Length, m.Linear.Column(2).Length];
            static bool Larger(double[] a, double[]? b) => b == null || a.Max() > b.Max();
            for (var row = 0; row < sources.Placements.Count; row++)
            {
                var t = dedup.RowTemplate[row];
                var matrix = sources.Placements.Matrix[row] * dedup.RowTransform[row];
                if (collapse.Plans.TryGetValue(t, out var plan))
                {
                    if (plan.VariantId.Length == 0)
                        continue;
                    var stretch = Stretch(matrix * plan.Frame);
                    if (Larger(stretch, variantScale.GetValueOrDefault(plan.VariantId)))
                        variantScale[plan.VariantId] = stretch;
                    continue;
                }
                var own = Stretch(matrix);
                if (Larger(own, templateScale[t]))
                    templateScale[t] = own;
            }
        }
        ProxySettings Scaled(double[]? scale) =>
            scale != null && scale.All(value => value > 1.0e-9 && double.IsFinite(value)) ? settings with { PlacementScale = scale } : settings;
        var jobs = new List<(string TemplateId, string VariantId, int Weight, Func<ProxyLadder> Fit)>();
        for (var t = 0; t < dedup.Templates.Count; t++)
        {
            var template = dedup.Templates[t];
            if (collapse.Plans.ContainsKey(t) || DeformableTemplates.ParseTemplateId(template.Id) != null || template.Triangles.Length == 0)
                continue;
            if (template.IsUnitCube)
            {
                jobs.Add((template.Id, "", 0, ProxyFitter.UnitCubeLadder));
                continue;
            }
            var scaled = Scaled(templateScale[t]);
            jobs.Add((template.Id, "", template.Triangles.Length, () => FitOrFallback(template.Vertices, template.Triangles, scaled, 0)));
        }
        foreach (var (variantId, fit) in collapse.Variants)
        {
            var vertices = DeformableTemplates.Deform(fit.Kind, fit.Segments, fit.Variant);
            var (_, triangles) = DeformableTemplates.CanonicalMesh(fit.Kind, fit.Segments, fit.Caps);
            var scaled = Scaled(variantScale.GetValueOrDefault(variantId));
            // seen from 15 m on, a variant is judged like any template: a capped round prism becomes the shared cylinder
            jobs.Add((fit.TemplateId, variantId, triangles.Length, () => FitOrFallback(vertices, triangles, scaled, settings.HasGates ? 0 : 1)));
        }

        var ladders = new ProxyLadder[jobs.Count];
        ProxyGateStats.Reset();
        // heavy templates first, so no single slow fit is left for the end
        var order = Enumerable.Range(0, jobs.Count).OrderByDescending(i => jobs[i].Weight).ToArray();
        var gcStart = GcSnapshot.Take();
        Parallel.ForEach(
            Partitioner.Create(order, loadBalance: true),
            new ParallelOptions { MaxDegreeOfParallelism = threads },
            i => ladders[i] = jobs[i].Fit()
        );
        log($"  ProxyLOD fits: {jobs.Count:N0} in {timer.Elapsed.TotalSeconds:F1}s since stage start; {GcSnapshot.Take().Since(gcStart)}");
        var result = new ProxyResult();
        for (var i = 0; i < jobs.Count; i++)
            result.Ladders.Add((jobs[i].TemplateId, jobs[i].VariantId, ladders[i]));
        // canonical meshes only stand-ins use are written with the other shared templates
        var deformParts = ladders.SelectMany(l => l.Levels).SelectMany(level => level).Where(part => part.Variant != null).ToArray();
        AddCanonical(dedup, deformParts);
        var levels = Enumerable.Range(0, ProxyFitter.FittedLevels).Select(level =>
        {
            var errors = ladders.Select(l => l.Errors[level]).ToArray();
            var mean = ladders.Average(l => (double)l.PartCounts[level]);
            var self = ladders.Count(l => l.Levels[level].All(part => part.Kind == ProxyPartKind.Self));
            return $"L{level + 1} {mean:F2} parts, {self:N0} kept as the template, p95 {(errors.Length > 0 ? ProxyFitter.Quantile(errors, 0.95) : 0):G3} m";
        });
        var profiles = deformParts.Select(part => part.Variant!.VariantId).Distinct(StringComparer.Ordinal).Count();
        result.Report = $"ProxyLOD: {jobs.Count:N0} shape(s) in {timer.Elapsed.TotalSeconds:F1}s; " + string.Join(", ", levels)
            + (settings.ProfileStandIns ? $"; {profiles:N0} profile prism variant(s)" : "");
        var gates = ProxyGateStats.Summary(settings);
        if (gates.Length > 0)
            result.Report += "; " + gates;
        log("  " + result.Report);
        return result;
    }

    /// <summary>Adds the canonical deformable meshes the parts use to the shared templates, where missing.</summary>
    public static void AddCanonical(DedupResult dedup, IEnumerable<ProxyPart> parts)
    {
        var known = dedup.Templates.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var fit in parts.Where(part => part.Variant != null).Select(part => part.Variant!))
        {
            if (!known.Add(fit.TemplateId))
                continue;
            var (vertices, triangles) = DeformableTemplates.CanonicalMesh(fit.Kind, fit.Segments, fit.Caps);
            var (low, high) = DeformableTemplates.CanonicalBounds(fit.Kind, fit.Segments);
            dedup.Templates.Add(new FinalTemplate { Id = fit.TemplateId, Vertices = vertices, Triangles = triangles, HalfExtents = (high - low) * 0.5 });
        }
    }

    private static ProxyLadder FitOrFallback(Vec3[] vertices, int[] triangles, ProxySettings settings, int selfLevels)
    {
        try
        {
            var ladder = ProxyFitter.Fit(vertices, triangles, settings, selfLevels);
            if (Finite(ladder))
                return ladder;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IndexOutOfRangeException)
        {
            // fall through to the bounding box
        }
        var used = triangles.Distinct().Select(i => vertices[i]).ToArray();
        return ProxyFitter.Fallback(used);
    }

    private static bool Finite(ProxyLadder ladder) =>
        ladder.Errors.All(double.IsFinite)
        && ladder.ErrorsMax.All(double.IsFinite)
        && ladder.Obb.RowVector12().All(double.IsFinite)
        && ladder.Levels.All(level => level.All(part => part.Matrix.RowVector12().All(double.IsFinite)));
}
