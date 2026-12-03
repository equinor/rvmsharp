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
        Action<string> log
    )
    {
        var timer = Stopwatch.StartNew();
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
            jobs.Add((template.Id, "", template.Triangles.Length, () => FitOrFallback(template.Vertices, template.Triangles, settings, 0)));
        }
        foreach (var (variantId, fit) in collapse.Variants)
        {
            var vertices = DeformableTemplates.Deform(fit.Kind, fit.Segments, fit.Variant);
            var (_, triangles) = DeformableTemplates.CanonicalMesh(fit.Kind, fit.Segments, fit.Caps);
            jobs.Add((fit.TemplateId, variantId, triangles.Length, () => FitOrFallback(vertices, triangles, settings, 1)));
        }

        var ladders = new ProxyLadder[jobs.Count];
        // heavy templates first, so no single slow fit is left for the end
        var order = Enumerable.Range(0, jobs.Count).OrderByDescending(i => jobs[i].Weight).ToArray();
        Parallel.ForEach(
            Partitioner.Create(order, loadBalance: true),
            new ParallelOptions { MaxDegreeOfParallelism = threads },
            i => ladders[i] = jobs[i].Fit()
        );
        var result = new ProxyResult();
        for (var i = 0; i < jobs.Count; i++)
            result.Ladders.Add((jobs[i].TemplateId, jobs[i].VariantId, ladders[i]));
        var levels = Enumerable.Range(0, ProxyFitter.FittedLevels).Select(level =>
        {
            var errors = ladders.Select(l => l.Errors[level]).ToArray();
            var mean = ladders.Average(l => (double)l.PartCounts[level]);
            return $"L{level + 1} {mean:F2} parts, p95 {(errors.Length > 0 ? ProxyFitter.Quantile(errors, 0.95) : 0):G3} m";
        });
        result.Report = $"ProxyLOD: {jobs.Count:N0} shape(s) in {timer.Elapsed.TotalSeconds:F1}s; " + string.Join(", ", levels);
        log("  " + result.Report);
        return result;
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
