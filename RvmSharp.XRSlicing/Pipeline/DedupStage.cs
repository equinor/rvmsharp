namespace RvmSharp.XRSlicing.Pipeline;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Dedup;
using Geometry;

/// <summary>A template of the deduplicated library, in its fitted (template-local) frame.</summary>
public sealed class FinalTemplate
{
    public required string Id { get; init; }

    public required Vec3[] Vertices { get; init; }

    public required int[] Triangles { get; init; }

    /// <summary>Half extents written as localMin/localMax of its placements.</summary>
    public required Vec3 HalfExtents { get; init; }

    public bool IsUnitCube { get; init; }
}

public sealed class DedupResult
{
    public List<FinalTemplate> Templates { get; } = [];

    /// <summary>Per placement row: index into <see cref="Templates"/>.</summary>
    public required int[] RowTemplate { get; init; }

    /// <summary>Per placement row: map from final template-local space to the row's source template space.</summary>
    public required Affine[] RowTransform { get; init; }

    public required string Summary { get; init; }
}

/// <summary>
/// The two remains-join deduplication passes of the Python pipeline in one process: per discipline,
/// then across disciplines on the first pass's templates, then plain boxes to the unit cube.
/// Features are computed once per mesh.
/// </summary>
public static class DedupStage
{
    private sealed record Assignment(int Rep, Mat3 Orientation);

    public static DedupResult Run(SourceSet sources, MatchSettings settings, int threads, Action<string> log)
    {
        var timer = Stopwatch.StartNew();
        var placements = sources.Placements;
        var options = new ParallelOptions { MaxDegreeOfParallelism = threads };

        // 1. features of every source template, once
        var features = new MeshFeatures?[sources.Templates.Count];
        Parallel.For(0, features.Length, options, i => features[i] = Characterize(sources.Templates[i].Mesh.Vertices, sources.Templates[i].Mesh.Triangles, settings));
        var failed = features.Count(f => f == null);
        log($"  features of {features.Length:N0} template(s) in {timer.Elapsed.TotalSeconds:F1}s{(failed > 0 ? $" ({failed} degenerate, kept unchanged)" : "")}");

        // 2. first pass per discipline
        var disciplines = placements.FileDisciplines.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var disciplineIndex = disciplines.Select((d, i) => (d, i)).ToDictionary(x => x.d, x => x.i, StringComparer.Ordinal);
        var used = disciplines.Select(_ => new SortedSet<int>()).ToArray();
        var rowDiscipline = new int[placements.Count];
        for (var row = 0; row < placements.Count; row++)
        {
            var d = disciplineIndex[placements.FileDisciplines[placements.File[row]]];
            rowDiscipline[row] = d;
            used[d].Add(placements.Template[row]);
        }
        var firstPass = new Dictionary<int, Assignment>[disciplines.Count];
        var firstFamilies = new int[disciplines.Count];
        var passTimer = Stopwatch.StartNew();
        Parallel.For(
            0,
            disciplines.Count,
            options,
            d =>
            {
                var groupSources = used[d].Where(t => features[t] != null).Select(t => new DedupSource(t.ToString(), features[t]!)).ToList();
                var (families, _) = TemplateGrouper.Group(groupSources, settings);
                var assignments = new Dictionary<int, Assignment>();
                foreach (var family in families)
                {
                    var rep = int.Parse(family.Representative.Name);
                    foreach (var (source, match) in family.Members)
                        assignments[int.Parse(source.Name)] = new Assignment(rep, match.Orientation);
                }
                firstPass[d] = assignments;
                firstFamilies[d] = families.Count;
            }
        );
        log($"  first pass: {used.Sum(u => u.Count):N0} discipline template(s) -> {firstFamilies.Sum():N0} in {disciplines.Count} discipline(s), {passTimer.Elapsed.TotalSeconds:F1}s");
        log("    " + string.Join(", ", disciplines.Select((name, d) => $"{name} {used[d].Count:N0}->{firstFamilies[d]:N0}")));

        // 3. second pass across disciplines, on the first pass's templates in their output frame
        passTimer.Restart();
        var reps = firstPass.SelectMany(a => a.Values.Select(v => v.Rep)).Distinct().Order().ToArray();
        var repLocal = new ConcurrentDictionary<int, (Vec3[] Vertices, int[] Triangles, MeshFeatures? Features)>();
        Parallel.ForEach(
            reps,
            options,
            rep =>
            {
                var f = features[rep]!;
                // the Python stages handed templates to the second pass as OBJ text with nine significant digits
                var local = TemplateGrouper.TemplateLocalVertices(f, settings).Select(Round9).ToArray();
                repLocal[rep] = (local, f.Triangles, Characterize(local, f.Triangles, settings));
            }
        );
        var secondSources = reps.Where(r => repLocal[r].Features != null)
            .Select(r => new DedupSource(r.ToString(), repLocal[r].Features!))
            .ToList();
        var (secondFamilies, statistics) = TemplateGrouper.Group(secondSources, settings);
        secondFamilies = TemplateGrouper.CanonicalizeBoxes(secondFamilies, settings);
        log(
            $"  second pass: {secondSources.Count:N0} template(s) -> {secondFamilies.Count:N0} in {passTimer.Elapsed.TotalSeconds:F1}s "
                + $"({statistics.ExactMatches:N0} exact, {statistics.NearMatches:N0} near, {statistics.DetailedComparisons:N0} detailed comparisons, "
                + $"{statistics.MirroredPlacements:N0} mirrored)"
        );

        // 4. final templates and the map from each first-pass template to its final template
        var templates = new List<FinalTemplate>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var secondPass = new Dictionary<int, (int Final, Affine Map)>();
        foreach (var family in secondFamilies)
        {
            var finalFeatures = family.Representative.Features;
            var id = finalFeatures.TemplateId;
            if (!ids.Add(id))
                throw new InvalidOperationException("Duplicate output template id " + id);
            var final = templates.Count;
            templates.Add(new FinalTemplate
            {
                Id = id,
                Vertices = TemplateGrouper.TemplateLocalVertices(finalFeatures, settings),
                Triangles = finalFeatures.Triangles,
                HalfExtents = TemplateGrouper.TemplateDimensions(finalFeatures, settings) * 0.5,
                IsUnitCube = finalFeatures.IsPlainBox,
            });
            foreach (var (source, match) in family.Members)
            {
                var (linear, translation) = TemplateGrouper.TemplateToSource(finalFeatures, source.Features, match.Orientation, settings);
                secondPass[int.Parse(source.Name)] = (final, new Affine(linear, translation));
            }
        }
        // templates that could not be characterized are written unchanged
        var passthrough = new Dictionary<int, int>();
        int Passthrough(int sourceTemplate)
        {
            if (passthrough.TryGetValue(sourceTemplate, out var index))
                return index;
            var mesh = sources.Templates[sourceTemplate].Mesh;
            var (min, max) = mesh.Bounds();
            var centre = (min + max) * 0.5;
            var id = sources.Templates[sourceTemplate].Id;
            while (!ids.Add(id))
                id += "-kept";
            templates.Add(new FinalTemplate
            {
                Id = id,
                Vertices = mesh.Vertices.Select(v => v - centre).ToArray(),
                Triangles = mesh.Triangles,
                HalfExtents = (max - min) * 0.5,
            });
            return passthrough[sourceTemplate] = templates.Count - 1;
        }

        // 5. per placement: final template and the composed map (first pass after second pass)
        var rowTemplate = new int[placements.Count];
        var rowTransform = new Affine[placements.Count];
        var composed = new Dictionary<(int Discipline, int Template), (int Final, Affine Map)>();
        for (var row = 0; row < placements.Count; row++)
        {
            var key = (rowDiscipline[row], placements.Template[row]);
            if (!composed.TryGetValue(key, out var result))
            {
                var t = key.Item2;
                if (features[t] == null)
                {
                    var (min, max) = sources.Templates[t].Mesh.Bounds();
                    result = (Passthrough(t), new Affine(Mat3.Identity, (min + max) * 0.5));
                }
                else
                {
                    var first = firstPass[key.Item1][t];
                    var (firstLinear, firstTranslation) = TemplateGrouper.TemplateToSource(features[first.Rep]!, features[t]!, first.Orientation, settings);
                    var firstMap = new Affine(firstLinear, firstTranslation);
                    if (repLocal[first.Rep].Features == null)
                        throw new InvalidOperationException("A first-pass template could not be characterized in its output frame");
                    var (final, secondMap) = secondPass[first.Rep];
                    result = (final, firstMap * secondMap);
                }
                composed[key] = result;
            }
            rowTemplate[row] = result.Final;
            rowTransform[row] = result.Map;
        }

        var summary = $"{sources.Templates.Count:N0} source template(s) -> {templates.Count:N0} template(s) in {timer.Elapsed.TotalSeconds:F1}s";
        log("  " + summary);
        return new DedupResult { RowTemplate = rowTemplate, RowTransform = rowTransform, Summary = summary }.With(templates);
    }

    private static DedupResult With(this DedupResult result, List<FinalTemplate> templates)
    {
        result.Templates.AddRange(templates);
        return result;
    }

    private static Vec3 Round9(Vec3 v) =>
        new(double.Parse(IO.CompactCsv.Format(v.X), CultureInfo.InvariantCulture), double.Parse(IO.CompactCsv.Format(v.Y), CultureInfo.InvariantCulture), double.Parse(IO.CompactCsv.Format(v.Z), CultureInfo.InvariantCulture));

    private static MeshFeatures? Characterize(Vec3[] vertices, int[] triangles, MatchSettings settings)
    {
        try
        {
            var (cleanVertices, cleanTriangles) = FeatureExtractor.Cleanup(vertices, triangles, settings);
            return FeatureExtractor.Characterize(cleanVertices, cleanTriangles, settings);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }
}
