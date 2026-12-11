namespace RvmSharp.XRSlicing.Pipeline;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Dedup;
using Geometry;
using IO;
using Proxy;

public enum RunPhase
{
    /// <summary>Everything in one pass, fitting deformable templates on the deduplicated meshes.</summary>
    All,

    /// <summary>Load and deduplicate; write the template library (the optimiser's input) and the state file.</summary>
    Library,

    /// <summary>After the optimiser: collapse deformable templates and fit ProxyLOD on the optimised meshes, then write the placements.</summary>
    Finish,
}

public sealed record RunSettings
{
    public RunPhase Phase { get; init; } = RunPhase.All;

    public required IReadOnlyList<string> Inputs { get; init; }

    public string? FacetCatalog { get; init; }

    /// <summary>Folder with the converter's <c>&lt;source&gt;.jsonl</c> metadata, for library template sidecars and tag groups.</summary>
    public string? Metadata { get; init; }

    public required string Output { get; init; }

    /// <summary>Finish phase: the library phase's output (state file and unoptimised library).</summary>
    public string? Library { get; init; }

    /// <summary>Finish phase: the optimiser's output; templates missing there come from <see cref="Library"/>.</summary>
    public string? Optimized { get; init; }

    public string Group { get; init; } = "all";

    public int MinBatches { get; init; } = 64;

    public bool CleanOutput { get; init; } = true;

    public int Threads { get; init; } = Environment.ProcessorCount;

    public MatchSettings Match { get; init; } = new();

    public CollapseSettings? Collapse { get; init; } = new();

    /// <summary>All phase: how a template is prepared for the deformable fit, <c>raw</c> or <c>tidy</c>.</summary>
    public string FitCleanup { get; init; } = "raw";

    public ProxySettings? Proxy { get; init; } = new();

    /// <summary>Stand-ins for placements that belong together (<see cref="GroupStage"/>); null leaves every placement on its own.</summary>
    public GroupSettings? Groups { get; init; } = new();
}

/// <summary>Runs load, deduplication, deformable collapse, ProxyLOD and output in one or two processes.</summary>
public static class Runner
{
    public static int Run(RunSettings settings, Action<string> log)
    {
        var total = Stopwatch.StartNew();
        var timings = new Dictionary<string, double>();
        void Phase(string name, Action action)
        {
            var timer = Stopwatch.StartNew();
            log(name + "...");
            action();
            timings[name] = Math.Round(timer.Elapsed.TotalSeconds, 2);
            log($"{name}: {timer.Elapsed.TotalSeconds:F1}s");
        }

        settings.Match.Validate();
        settings.Proxy?.Validate();
        if (settings.Phase == RunPhase.Finish && (settings.Library == null || settings.Optimized == null))
            throw new ArgumentException("The finish phase needs the library and optimized folders");

        SourceSet sources = null!;
        DedupResult dedup = null!;
        var collapse = new CollapseResult();
        ProxyResult? proxy = null;
        int[] batchOf = [];
        var report = new Dictionary<string, object?>();

        Phase("Load", () => sources = SourceLoader.Load(settings.Inputs, settings.FacetCatalog, settings.Threads, log));
        if (settings.Phase == RunPhase.Finish)
            Phase("Read library", () => (dedup, batchOf) = ReadLibrary(settings, sources, log));
        else
            Phase("Deduplicate", () => dedup = DedupStage.Run(sources, settings.Match, settings.Threads, log));

        if (settings.Phase == RunPhase.Library)
        {
            Phase(
                "Write library",
                () =>
                {
                    OutputWriter.PrepareFolder(settings.Output, settings.CleanOutput);
                    batchOf = OutputWriter.AssignBatches(dedup, null, settings.MinBatches);
                    var written = OutputWriter.WriteLibraries(settings.Output, settings.Group, dedup, batchOf, _ => true, settings.Threads);
                    OutputWriter.WriteTemplateSidecars(settings.Output, settings.Group, sources, dedup, batchOf, settings.Metadata ?? settings.Groups?.Metadata, settings.Threads, log);
                    new PipelineState
                    {
                        RunId = sources.RunId,
                        RowSignature = PipelineState.Signature(sources.Placements),
                        Templates = dedup.Templates.Select((t, i) => (t.Id, t.HalfExtents, t.IsUnitCube, batchOf[i])).ToList(),
                        RowTemplate = dedup.RowTemplate,
                        RowTransform = dedup.RowTransform,
                    }.Save(Path.Combine(settings.Output, PipelineState.FileName));
                    log($"  wrote {batchOf.Max() + 1} library batch(es) with {written:N0} template(s) and the state file");
                }
            );
        }
        else
        {
            if (settings.Collapse != null)
            {
                var fitMesh = FitMesh(dedup, settings.Phase == RunPhase.Finish ? "raw" : settings.FitCleanup);
                Phase("Collapse deformable templates", () => collapse = CollapseStage.Run(sources, dedup, settings.Collapse, fitMesh, settings.Threads, log));
            }
            if (settings.Proxy != null)
                Phase("Build ProxyLOD ladders", () => proxy = ProxyStage.Run(dedup, collapse, settings.Proxy, settings.Threads, log, sources));
            GroupResult? groups = null;
            if (proxy != null && settings.Groups != null && settings.Proxy!.HasGates)
            {
                Phase("Group stand-ins", () => groups = GroupStage.Run(sources, dedup, collapse, proxy, settings.Proxy, settings.Groups, settings.Threads, log));
                ProxyStage.AddCanonical(dedup, groups!.Groups.SelectMany(g => g.Levels).Where(level => level != null).SelectMany(level => level!));
                report["groups"] = groups.Report;
            }
            Phase(
                "Write",
                () =>
                {
                    OutputWriter.PrepareFolder(settings.Output, settings.CleanOutput);
                    if (settings.Phase == RunPhase.All)
                    {
                        batchOf = OutputWriter.AssignBatches(dedup, collapse, settings.MinBatches);
                        OutputWriter.WriteLibraries(settings.Output, settings.Group, dedup, batchOf, t => !collapse.Plans.ContainsKey(t), settings.Threads);
                    }
                    OutputWriter.WritePlacements(settings.Output, settings.Group, sources, dedup, collapse, batchOf, settings.Threads);
                    OutputWriter.WriteShared(settings.Output, dedup, batchOf, collapse, proxy, groups);
                    log($"  wrote {batchOf.Max() + 1} placement batch(es) and the shared tables to {settings.Output}");
                }
            );
            report["placedTriangles"] = PlacedTriangles(sources, dedup, collapse);
        }

        report["generator"] = "RvmSharp.XRSlicing";
        report["phase"] = settings.Phase.ToString();
        report["runId"] = sources.RunId;
        report["inputs"] = settings.Inputs;
        report["facetCatalog"] = settings.FacetCatalog;
        report["library"] = settings.Library;
        report["optimized"] = settings.Optimized;
        report["placements"] = sources.Placements.Count;
        report["unresolvedRows"] = sources.UnresolvedRows;
        report["sourceTemplates"] = sources.Templates.Count;
        report["templates"] = dedup.Templates.Count;
        report["deduplication"] = dedup.Summary;
        report["collapse"] = collapse.Report;
        report["proxy"] = proxy?.Report;
        report["settings"] = new { settings.Match, settings.Collapse, settings.Proxy, settings.MinBatches, settings.FitCleanup };
        report["timingsSeconds"] = timings;
        report["elapsedSeconds"] = Math.Round(total.Elapsed.TotalSeconds, 2);
        File.WriteAllText(
            Path.Combine(settings.Output, $"xrslicing-{settings.Phase.ToString().ToLowerInvariant()}-report.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true })
        );
        log($"Done in {total.Elapsed.TotalSeconds:F1}s");
        return 0;
    }

    /// <summary>The deduplicated templates of the library phase, with the optimiser's meshes where it wrote them.</summary>
    private static (DedupResult Dedup, int[] BatchOf) ReadLibrary(RunSettings settings, SourceSet sources, Action<string> log)
    {
        var state = PipelineState.Load(Path.Combine(settings.Library!, PipelineState.FileName));
        if (state.RunId != sources.RunId)
            throw new InvalidDataException($"The library was built from run {state.RunId}, the inputs are run {sources.RunId}");
        if (state.RowTemplate.Length != sources.Placements.Count || state.RowSignature != PipelineState.Signature(sources.Placements))
            throw new InvalidDataException("The inputs' placements differ from the ones the library was built from; rerun the library phase");

        var wanted = new HashSet<string>(state.Templates.Select(t => t.Id), StringComparer.Ordinal);
        var meshes = new ConcurrentDictionary<string, TriMesh>(StringComparer.Ordinal);
        var optimized = ReadFolder(settings.Optimized!, wanted, meshes, settings.Threads);
        var rest = new HashSet<string>(wanted.Where(id => !meshes.ContainsKey(id)), StringComparer.Ordinal);
        var fallback = ReadFolder(settings.Library!, rest, meshes, settings.Threads);
        var missing = wanted.Where(id => !meshes.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            throw new InvalidDataException($"{missing.Count} template(s) of the state file are in neither library folder, e.g. {missing[0]}");
        log($"  {optimized:N0} optimised template(s), {fallback:N0} from the unoptimised library");

        var result = new DedupResult
        {
            RowTemplate = state.RowTemplate,
            RowTransform = state.RowTransform,
            Summary = $"{state.Templates.Count:N0} template(s) from the library phase",
        };
        foreach (var (id, half, unitCube, _) in state.Templates)
        {
            var mesh = meshes[id];
            result.Templates.Add(new FinalTemplate { Id = id, Vertices = mesh.Vertices, Triangles = mesh.Triangles, HalfExtents = half, IsUnitCube = unitCube });
        }
        return (result, state.Templates.Select(t => t.Batch).ToArray());
    }

    private static int ReadFolder(string folder, HashSet<string> wanted, ConcurrentDictionary<string, TriMesh> meshes, int threads)
    {
        if (wanted.Count == 0)
            return 0;
        var count = 0;
        Parallel.ForEach(
            Directory.GetFiles(folder, "*.deduplicated.obj"),
            new ParallelOptions { MaxDegreeOfParallelism = threads },
            file =>
            {
                var (objects, empty) = ObjReader.Read(file);
                var found = objects.Select(o => (o.Name, o.Mesh)).Concat(empty.Select(name => (Name: name, Mesh: new TriMesh([], []))));
                foreach (var (name, mesh) in found)
                {
                    var id = name.StartsWith("template_", StringComparison.Ordinal) ? name[9..] : name;
                    if (wanted.Contains(id) && meshes.TryAdd(id, mesh))
                        Interlocked.Increment(ref count);
                }
            }
        );
        return count;
    }

    private static object PlacedTriangles(SourceSet sources, DedupResult dedup, CollapseResult collapse)
    {
        long library = 0, output = 0, deformable = 0;
        for (var row = 0; row < sources.Placements.Count; row++)
        {
            var t = dedup.RowTemplate[row];
            library += dedup.Templates[t].Triangles.Length / 3;
            if (collapse.Plans.TryGetValue(t, out var plan))
            {
                output += dedup.Templates[plan.OutputTemplate].Triangles.Length / 3;
                if (!plan.Box)
                    deformable++;
            }
            else
            {
                output += dedup.Templates[t].Triangles.Length / 3;
            }
        }
        return new { beforeCollapse = library, afterCollapse = output, deformablePlacements = deformable };
    }

    private static Func<int, (Vec3[] Vertices, int[] Triangles)> FitMesh(DedupResult dedup, string cleanup) =>
        cleanup switch
        {
            "raw" => t => (dedup.Templates[t].Vertices, dedup.Templates[t].Triangles),
            "tidy" => t => Deform.FitCleanup.Tidy(dedup.Templates[t].Vertices, dedup.Templates[t].Triangles),
            _ => throw new ArgumentException("fit cleanup must be raw or tidy: " + cleanup),
        };
}
