namespace RvmSharp.XRSlicing;

using System.Diagnostics;
using System.Globalization;
using CommandLine;
using Dedup;
using IO;
using Proxy;

[Verb("bench-proxy", HelpText = "Fit ProxyLOD ladders for one template-library OBJ and compare with a Python proxy-shapes.csv.")]
internal sealed class BenchProxyOptions
{
    [Option("obj", Required = true)]
    public string Obj { get; init; } = "";

    [Option("reference", HelpText = "Python <batch>.proxy-shapes.csv to compare with.")]
    public string? Reference { get; init; }

    [Option("single-thread-sample", Default = 300)]
    public int SingleThreadSample { get; init; }
}

[Verb("audit-proxy", HelpText = "Fit ProxyLOD ladders for template libraries and measure them against the templates: cost, silhouette and size, weighted by use.")]
internal sealed class AuditProxyOptions
{
    [Option("library", Required = true, Separator = ';', HelpText = "Folders with *.deduplicated.obj template libraries (e.g. 3_XRSlicing_Optimized).")]
    public IEnumerable<string> Libraries { get; init; } = [];

    [Option("templates", HelpText = "The sectorJob's templates.csv: limits the audit to templates placed as meshes and weights them by useCount.")]
    public string? Templates { get; init; }

    [Option('o', "output", HelpText = "Folder for proxy-audit.json, proxy-audit.csv and the pictures.")]
    public string? Output { get; init; }

    [Option("pictures", Default = 40)]
    public int Pictures { get; init; }

    [Option('t', "threads", Default = 0)]
    public int Threads { get; init; }

    [Option("proxy-budgets", Default = "8,3")]
    public string ProxyBudgets { get; init; } = "";

    [Option("proxy-overfill", Default = "1.0,0.5")]
    public string ProxyOverfill { get; init; } = "";

    [Option("proxy-max-cost", Default = 0.5, HelpText = "A stand-in may draw at most this share of the template's triangles, else the level stays the template; 0 = off.")]
    public double ProxyMaxCost { get; init; }

    [Option("proxy-min-silhouette", Default = "0.8,0.7,0.5", HelpText = "Per level L1,L2,L3: least silhouette shared with the template (mean of seven views); 0 = off.")]
    public string ProxyMinSilhouette { get; init; } = "";

    [Option("proxy-max-size-error", Default = 0.15, HelpText = "Most a stand-in's extent may differ from the template's along an OBB axis; 0 = off.")]
    public double ProxyMaxSizeError { get; init; }

    [Option("proxy-plane-min-fill", Default = 0.0, HelpText = "A level may be one plane only when the template covers at least this share of its OBB face; else the multi-part fit or the template. 0 = off.")]
    public double ProxyPlaneMinFill { get; init; }

    [Option("proxy-plane-max-gap", Default = 0.0, HelpText = "Refuse a plane or profile-prism stand-in (or a part of a multi-part fit) whose footprint holds an empty disc of radius above this fraction of the template diagonal. 0 = off.")]
    public double ProxyPlaneMaxGap { get; init; }

    [Option("proxy-prism-min-fill", Default = 0.0, HelpText = "Reject a profile prism stand-in that outgrows the template's bounds or that the template covers less than this share of. 0 = off.")]
    public double ProxyPrismMinFill { get; init; }

    [Option("proxy-prism-max-gap", Default = 0.0, HelpText = "Gap limit for profile-prism stand-ins only (fraction of the template diagonal). 0 = unset: prisms use --proxy-plane-max-gap.")]
    public double ProxyPrismMaxGap { get; init; }

    [Option("no-proxy-profiles", Default = false, HelpText = "Measure without profile prism stand-ins (boxes, cylinders and the template only).")]
    public bool NoProxyProfiles { get; init; }

    [Option("no-gates", Default = false, HelpText = "Measure the plain fit: every level is the fitted stand-in.")]
    public bool NoGates { get; init; }

    [Option("deformables", Default = false, HelpText = "Also fit deformable primitives (profile prism, lathe, loft) and report what they would add as stand-ins and as template replacements.")]
    public bool Deformables { get; init; }
}

[Verb("bench-dedup", HelpText = "Deduplicate one template-library OBJ in memory and report timings (prototype gate).")]
internal sealed class BenchDedupOptions
{
    [Option("obj", Required = true, HelpText = "Template library OBJ (e.g. a joined *.remains.obj batch).")]
    public string Obj { get; init; } = "";

    [Option("allow-mirrored", Default = true)]
    public bool AllowMirrored { get; init; }

    [Option("single-thread-sample", Default = 1500, HelpText = "Meshes characterized on one thread for the per-core rate.")]
    public int SingleThreadSample { get; init; }

    [Option("ids-output", HelpText = "Optional text file receiving the output template ids, one per line.")]
    public string? IdsOutput { get; init; }
}

[Verb("run", isDefault: true, HelpText = "Deduplicate, collapse deformable templates and build ProxyLOD ladders for rvmConvert outputs in one pass.")]
internal sealed class RunOptions
{
    [Option('i', "input", Required = true, Separator = ';', HelpText = "Folders with *.rvm-instances.csv sources (rvmConvert or FBX-native outputs).")]
    public IEnumerable<string> Inputs { get; init; } = [];

    [Option("facet-catalog", HelpText = "Facet catalog folder of the rvmConvert run.")]
    public string? FacetCatalog { get; init; }

    [Option('o', "output", Required = true)]
    public string Output { get; init; } = "";

    [Option("phase", Default = "all", HelpText = "all (one pass), library (deduplicate and write the optimiser's input), or finish (after the optimiser).")]
    public string Phase { get; init; } = "all";

    [Option("library", HelpText = "Finish phase: the library phase's output folder.")]
    public string? Library { get; init; }

    [Option("optimized", HelpText = "Finish phase: the optimiser's output folder.")]
    public string? Optimized { get; init; }

    [Option("group", Default = "all", HelpText = "Output name prefix: <group>.batchNNNN.deduplicated.*")]
    public string Group { get; init; } = "all";

    [Option("min-batches", Default = 64, HelpText = "Library batches, for the optimiser's parallel workers.")]
    public int MinBatches { get; init; }

    [Option("keep-output", Default = false, HelpText = "Do not clear the output folder first.")]
    public bool KeepOutput { get; init; }

    [Option('t', "threads", Default = 0, HelpText = "Worker threads; 0 uses every core.")]
    public int Threads { get; init; }

    // deduplication (names as in Deduplicate-Remains-Faster.py)
    [Option("vertex-count-fraction", Default = 0.04)]
    public double VertexCountFraction { get; init; }

    [Option("triangle-count-fraction", Default = 0.04)]
    public double TriangleCountFraction { get; init; }

    [Option("sample-count", Default = 768)]
    public int SampleCount { get; init; }

    [Option("max-distance", Default = 0.0125)]
    public double MaxDistance { get; init; }

    [Option("percentile-distance", Default = 0.006)]
    public double PercentileDistance { get; init; }

    [Option("distance-percentile", Default = 95.0)]
    public double DistancePercentile { get; init; }

    [Option("area-fraction", Default = 0.08)]
    public double AreaFraction { get; init; }

    [Option("volume-fraction", Default = 0.10)]
    public double VolumeFraction { get; init; }

    [Option("extrusion-min-aspect", Default = 1.0)]
    public double ExtrusionMinAspect { get; init; }

    [Option("extrusion-end-tolerance", Default = 1.0e-4)]
    public double ExtrusionEndTolerance { get; init; }

    [Option("grid-resolution", Default = 8)]
    public int GridResolution { get; init; }

    [Option("fine-candidates", Default = 8)]
    public int FineCandidates { get; init; }

    [Option("near-hash-precision", Default = 3)]
    public int NearHashPrecision { get; init; }

    [Option("allow-mirrored", Default = false, HelpText = "Accepted for compatibility with the Python args; mirrored matches are on unless --no-mirrored.")]
    public bool AllowMirroredFlag { get; init; }

    [Option("no-mirrored", Default = false, HelpText = "Do not match templates through mirrored orientations.")]
    public bool NoMirrored { get; init; }

    public bool AllowMirrored => !NoMirrored;

    [Option("merge-distance", Default = 1.0e-4)]
    public double MergeDistance { get; init; }

    [Option("degenerate-distance", Default = 1.0e-6)]
    public double DegenerateDistance { get; init; }

    // deformable collapse (names as in Collapse-Deformable-Templates.py)
    [Option("no-collapse", Default = false)]
    public bool NoCollapse { get; init; }

    [Option("collapse-max-distance", Default = 0.0125)]
    public double CollapseMaxDistance { get; init; }

    [Option("collapse-dimension-fraction", Default = 0.01)]
    public double CollapseDimensionFraction { get; init; }

    [Option("collapse-classes", Default = "cube,prism,pipe")]
    public string CollapseClasses { get; init; } = "";

    [Option("collapse-max-template-uses", Default = 0)]
    public int CollapseMaxTemplateUses { get; init; }

    [Option("collapse-cylinder-max-sides", Default = 0, HelpText = "Cap round (ellipse) deformable prism/pipe canonicals to at most this many sides (0 = no cap).")]
    public int CollapseCylinderMaxSides { get; init; }

    [Option("collapse-ellipse-ids", Default = false, HelpText = "Give ellipse-mode deformable prism/pipe fits separate canonical IDs (t-deform-cyl-N, t-deform-cyl1-N, t-deform-tube-N).")]
    public bool CollapseEllipseIds { get; init; }

    [Option("fit-cleanup", Default = "raw", HelpText = "raw, or tidy: fit deformable templates on a copy with flat regions re-triangulated.")]
    public string FitCleanup { get; init; } = "raw";

    // ProxyLOD (names as in Build-Proxy-LODs.py)
    [Option("no-proxy", Default = false)]
    public bool NoProxy { get; init; }

    [Option("proxy-budgets", Default = "8,3")]
    public string ProxyBudgets { get; init; } = "";

    [Option("proxy-solids-budget", Default = 24, HelpText = "Most boxes of the HLOD solids of a template that stays itself at L2, when its L1 fit used its whole budget.")]
    public int ProxySolidsBudget { get; init; }

    [Option("proxy-sheet-solids", Default = false, HelpText = "HLOD solids of a bent sheet-like template (a curved flange bar, a bent plate) follow the bend: a few thin boxes, each oriented to its own piece, instead of boxes aligned to the template's OBB.")]
    public bool ProxySheetSolids { get; init; }

    [Option("proxy-overfill", Default = "1.0,0.5")]
    public string ProxyOverfill { get; init; } = "";

    [Option("proxy-resolution", Default = 32)]
    public int ProxyResolution { get; init; }

    [Option("proxy-min-cells", Default = 8)]
    public int ProxyMinCells { get; init; }

    [Option("proxy-seeds", Default = 48)]
    public int ProxySeeds { get; init; }

    [Option("proxy-min-gain", Default = 0.02)]
    public double ProxyMinGain { get; init; }

    [Option("proxy-cylinder-radius", Default = 1.1)]
    public double ProxyCylinderRadius { get; init; }

    [Option("proxy-max-samples", Default = 150_000)]
    public int ProxyMaxSamples { get; init; }

    [Option("proxy-error-samples", Default = 8_000)]
    public int ProxyErrorSamples { get; init; }

    [Option("proxy-max-cost", Default = 0.5, HelpText = "A level's stand-in may draw at most this share of the template's triangles; otherwise the level stays the template itself (drawn with its mesh LODs). 0 = off.")]
    public double ProxyMaxCost { get; init; }

    [Option("proxy-min-silhouette", Default = "0.8,0.7,0.5", HelpText = "Per level L1,L2,L3: least silhouette a stand-in must share with the template (mean of seven views). 0 = off.")]
    public string ProxyMinSilhouette { get; init; } = "";

    [Option("proxy-max-size-error", Default = 0.15, HelpText = "Most a stand-in's extent may differ from the template's along an OBB axis. 0 = off.")]
    public double ProxyMaxSizeError { get; init; }

    [Option("proxy-plane-min-fill", Default = 0.0, HelpText = "A level may be one plane (a thin box over the OBB face) only when the template covers at least this share of the face; else the finer multi-part fit, else the template. 0 = off.")]
    public double ProxyPlaneMinFill { get; init; }

    [Option("proxy-plane-max-gap", Default = 0.0, HelpText = "Refuse a plane or profile-prism stand-in (or a part of a multi-part fit) whose footprint holds an empty disc of radius above this fraction of the template diagonal. 0 = off.")]
    public double ProxyPlaneMaxGap { get; init; }

    [Option("proxy-prism-min-fill", Default = 0.0, HelpText = "Reject a profile prism stand-in whose outline sticks out of the template's bounds, or whose area the template covers less than this share of; the level falls back to what it would be without the prism. 0 = off.")]
    public double ProxyPrismMinFill { get; init; }

    [Option("proxy-prism-max-gap", Default = 0.0, HelpText = "Gap limit for profile-prism stand-ins only (fraction of the template diagonal), seen along the prism's thinnest extent. 0 = unset: prisms use --proxy-plane-max-gap.")]
    public double ProxyPrismMaxGap { get; init; }

    [Option("no-proxy-profiles", Default = false, HelpText = "Do not use profile prisms (variants of t-deform-prism-N: an outline extruded along an axis) as stand-ins; levels are boxes, cylinders or the template itself.")]
    public bool NoProxyProfiles { get; init; }

    [Option("no-proxy-groups", Default = false, HelpText = "Do not look at placements together: no single stand-in for a primitive the converter split (beams), no tag silhouette filter.")]
    public bool NoProxyGroups { get; init; }

    [Option("metadata", HelpText = "Folder with the converter's <source>.jsonl metadata, for tag groups. Default: 0_Metadata beside the first input folder.")]
    public string? Metadata { get; init; }

    [Option("no-tag-filter", Default = false, HelpText = "Keep stand-ins that stick out of their tag's silhouette.")]
    public bool NoTagFilter { get; init; }

    [Option("evaluate-tag-proxies", Default = false, HelpText = "Also fit one stand-in set per tag (in cells) and report what it would save; nothing is written for it.")]
    public bool EvaluateTagProxies { get; init; }

    [Option("no-envelopes", Default = false, HelpText = "Keep the stand-ins of placements that lie inside a vessel or cabinet of their own tag.")]
    public bool NoEnvelopes { get; init; }
}

internal static class Program
{
    private static int Main(string[] args) =>
        Parser
            .Default.ParseArguments<RunOptions, BenchDedupOptions, BenchProxyOptions, AuditProxyOptions>(args)
            .MapResult(
                (RunOptions options) => Run(options),
                (BenchDedupOptions options) => Benchmarks.BenchDedup(options),
                (BenchProxyOptions options) => Benchmarks.BenchProxy(options),
                (AuditProxyOptions options) => Audit(options),
                _ => 1
            );

    private static int Audit(AuditProxyOptions options)
    {
        var settings = new ProxySettings
        {
            Budgets = Numbers(options.ProxyBudgets).Select(v => (int)v).ToArray(),
            Overfill = Numbers(options.ProxyOverfill),
            MaxCostRatio = options.ProxyMaxCost,
            MinSilhouette = Numbers(options.ProxyMinSilhouette),
            MaxSizeError = options.ProxyMaxSizeError,
            ProfileStandIns = !options.NoProxyProfiles,
            PlaneMinFill = options.ProxyPlaneMinFill,
            PlaneMaxGap = options.ProxyPlaneMaxGap,
            PrismMinFill = options.ProxyPrismMinFill,
            PrismMaxGap = options.ProxyPrismMaxGap > 0.0 ? options.ProxyPrismMaxGap : null,
        };
        if (options.NoGates)
            settings = settings.WithoutGates();
        var started = Stopwatch.StartNew();
        return ProxyAudit.Run(
            new ProxyAudit.Options
            {
                Libraries = options.Libraries.ToList(),
                Templates = options.Templates,
                Output = options.Output,
                Pictures = options.Pictures,
                Threads = options.Threads > 0 ? options.Threads : Environment.ProcessorCount,
                Deformables = options.Deformables,
            },
            settings,
            message => Console.WriteLine($"[{started.Elapsed:mm\\:ss}] {message}")
        );
    }

    private static double[] Numbers(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => double.Parse(value, CultureInfo.InvariantCulture))
            .ToArray();

    /// <summary>The metadata folder given, else <c>0_Metadata</c> beside the first input folder when it exists.</summary>
    private static string? Metadata(RunOptions options)
    {
        if (!string.IsNullOrEmpty(options.Metadata))
            return options.Metadata;
        var first = options.Inputs.FirstOrDefault();
        var parent = first == null ? null : Path.GetDirectoryName(Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var guess = parent == null ? null : Path.Combine(parent, "0_Metadata");
        return guess != null && Directory.Exists(guess) ? guess : null;
    }

    private static int Run(RunOptions options)
    {
        var threads = options.Threads > 0 ? options.Threads : Environment.ProcessorCount;
        var metadata = Metadata(options);
        var settings = new Pipeline.RunSettings
        {
            Phase = Enum.Parse<Pipeline.RunPhase>(options.Phase, ignoreCase: true),
            Library = options.Library,
            Optimized = options.Optimized,
            Inputs = options.Inputs.ToList(),
            FacetCatalog = options.FacetCatalog,
            Metadata = metadata,
            Output = options.Output,
            Group = options.Group,
            MinBatches = options.MinBatches,
            CleanOutput = !options.KeepOutput,
            Threads = threads,
            FitCleanup = options.FitCleanup,
            Match = new MatchSettings
            {
                VertexCountFraction = options.VertexCountFraction,
                TriangleCountFraction = options.TriangleCountFraction,
                SampleCount = options.SampleCount,
                MaxDistance = options.MaxDistance,
                PercentileDistance = options.PercentileDistance,
                DistancePercentile = options.DistancePercentile,
                AreaFraction = options.AreaFraction,
                VolumeFraction = options.VolumeFraction,
                ExtrusionMinAspect = options.ExtrusionMinAspect,
                ExtrusionEndTolerance = options.ExtrusionEndTolerance,
                GridResolution = options.GridResolution,
                FineCandidates = options.FineCandidates,
                NearHashPrecision = options.NearHashPrecision,
                AllowMirrored = options.AllowMirrored,
                MergeDistance = options.MergeDistance,
                DegenerateDistance = options.DegenerateDistance,
            },
            Collapse = options.NoCollapse
                ? null
                : new Pipeline.CollapseSettings
                {
                    MaxDistance = options.CollapseMaxDistance,
                    DimensionFraction = options.CollapseDimensionFraction,
                    Classes = options.CollapseClasses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(),
                    MaxTemplateUses = options.CollapseMaxTemplateUses,
                    Fit = new Deform.FitSettings
                    {
                        CylinderMaxSides = options.CollapseCylinderMaxSides,
                        EllipseCylinderIds = options.CollapseEllipseIds,
                    },
                },
            Groups = options.NoProxyGroups
                ? null
                : new Pipeline.GroupSettings
                {
                    Metadata = metadata,
                    TagFilter = !options.NoTagFilter,
                    EvaluateTagProxies = options.EvaluateTagProxies,
                    Envelopes = !options.NoEnvelopes,
                },
            Proxy = options.NoProxy
                ? null
                : new ProxySettings
                {
                    Budgets = Numbers(options.ProxyBudgets).Select(v => (int)v).ToArray(),
                    SolidsBudget = options.ProxySolidsBudget,
                    SheetSolids = options.ProxySheetSolids,
                    Overfill = Numbers(options.ProxyOverfill),
                    Resolution = options.ProxyResolution,
                    MinCells = options.ProxyMinCells,
                    Seeds = options.ProxySeeds,
                    MinGain = options.ProxyMinGain,
                    CylinderRadius = options.ProxyCylinderRadius,
                    MaxSamples = options.ProxyMaxSamples,
                    ErrorSamples = options.ProxyErrorSamples,
                    MaxCostRatio = options.ProxyMaxCost,
                    MinSilhouette = Numbers(options.ProxyMinSilhouette),
                    MaxSizeError = options.ProxyMaxSizeError,
                    ProfileStandIns = !options.NoProxyProfiles,
                    PlaneMinFill = options.ProxyPlaneMinFill,
                    PlaneMaxGap = options.ProxyPlaneMaxGap,
                    PrismMinFill = options.ProxyPrismMinFill,
                    PrismMaxGap = options.ProxyPrismMaxGap > 0.0 ? options.ProxyPrismMaxGap : null,
                },
        };
        var started = Stopwatch.StartNew();
        return Pipeline.Runner.Run(settings, message => Console.WriteLine($"[{started.Elapsed:mm\\:ss}] {message}"));
    }
}

internal static class Benchmarks
{

    internal static int BenchProxy(BenchProxyOptions options)
    {
        // the Python reference has no gates
        var settings = new ProxySettings().WithoutGates();
        settings.Validate();
        var (objects, _) = ObjReader.Read(options.Obj);
        var templates = objects
            .Select(o => (Id: o.Name.StartsWith("template_", StringComparison.Ordinal) ? o.Name[9..] : o.Name, o.Mesh))
            .Where(o => !o.Id.StartsWith("t-deform-", StringComparison.Ordinal))
            .ToList();
        Console.WriteLine($"Read {templates.Count} templates");

        ProxyLadder FitOne((string Id, Geometry.TriMesh Mesh) template)
        {
            var mesh = template.Mesh;
            if (IsUnitCube(mesh))
                return ProxyFitter.UnitCubeLadder();
            try
            {
                return ProxyFitter.Fit(mesh.Vertices, mesh.Triangles, settings);
            }
            catch (ArgumentException)
            {
                return ProxyFitter.Fallback(mesh.Vertices);
            }
        }

        var sample = Math.Min(options.SingleThreadSample, templates.Count);
        for (var i = 0; i < Math.Min(50, sample); i++)
            FitOne(templates[i]);
        var timer = Stopwatch.StartNew();
        for (var i = 0; i < sample; i++)
            FitOne(templates[i]);
        Console.WriteLine($"Single thread: {timer.Elapsed.TotalMilliseconds / Math.Max(sample, 1):F2} ms per template over {sample}");

        timer.Restart();
        var gen2 = GC.CollectionCount(2);
        var pause = GC.GetTotalPauseDuration();
        var ladders = new ProxyLadder[templates.Count];
        Parallel.For(0, templates.Count, i => ladders[i] = FitOne(templates[i]));
        Console.WriteLine(
            $"Parallel: {templates.Count} templates in {timer.Elapsed.TotalSeconds:F2}s "
                + $"(gen2 GCs {GC.CollectionCount(2) - gen2}, GC pause {(GC.GetTotalPauseDuration() - pause).TotalSeconds:F2}s, "
                + $"{Environment.ProcessorCount} threads, server GC {System.Runtime.GCSettings.IsServerGC})"
        );

        var ours = templates.Select((t, i) => (t.Id, Ladder: ladders[i])).ToDictionary(x => x.Id, x => x.Ladder);
        if (options.Reference != null)
        {
            var lines = File.ReadAllLines(options.Reference);
            var header = lines[0].Split(',');
            int Column(string name) => Array.IndexOf(header, name);
            var reference = new Dictionary<string, (double[] Errors, int[] Parts)>();
            foreach (var line in lines.Skip(1))
            {
                var fields = line.Split(',');
                if (fields[1].Length > 0)
                    continue;
                int[] levelNumbers = [1, 2, 3];
                reference[fields[0]] = (
                    levelNumbers.Select(l => double.Parse(fields[Column($"errorL{l}")], CultureInfo.InvariantCulture)).ToArray(),
                    levelNumbers.Select(l => int.Parse(fields[Column($"partsL{l}")], CultureInfo.InvariantCulture)).ToArray()
                );
            }
            var common = ours.Keys.Where(reference.ContainsKey).ToList();
            Console.WriteLine($"Compared {common.Count} templates with the reference");
            for (var level = 0; level < ProxyFitter.FittedLevels; level++)
            {
                var a = common.Select(id => ours[id].Errors[level]).ToArray();
                var b = common.Select(id => reference[id].Errors[level]).ToArray();
                var pa = common.Average(id => (double)ours[id].PartCounts[level]);
                var pb = common.Average(id => (double)reference[id].Parts[level]);
                var samePartCount = common.Count(id => ours[id].PartCounts[level] == reference[id].Parts[level]);
                Console.WriteLine(
                    $"L{level + 1}: error p50 {ProxyFitter.Quantile((double[])a.Clone(), 0.5):G4} vs {ProxyFitter.Quantile((double[])b.Clone(), 0.5):G4}, "
                        + $"p95 {ProxyFitter.Quantile((double[])a.Clone(), 0.95):G4} vs {ProxyFitter.Quantile((double[])b.Clone(), 0.95):G4}, "
                        + $"mean parts {pa:F3} vs {pb:F3}, same part count {samePartCount * 100.0 / common.Count:F1}%"
                );
            }
        }
        return 0;
    }

    private static bool IsUnitCube(Geometry.TriMesh mesh) =>
        mesh.Vertices.Length == 8
        && mesh.TriangleCount == 12
        && mesh.Vertices.All(v => Math.Abs(Math.Abs(v.X) - 0.5) <= 1e-6 && Math.Abs(Math.Abs(v.Y) - 0.5) <= 1e-6 && Math.Abs(Math.Abs(v.Z) - 0.5) <= 1e-6)
        && mesh.Vertices.Distinct().Count() == 8;

    internal static int BenchDedup(BenchDedupOptions options)
    {
        var settings = new MatchSettings { AllowMirrored = options.AllowMirrored };
        settings.Validate();

        var timer = Stopwatch.StartNew();
        var (objects, empty) = ObjReader.Read(options.Obj);
        var readSeconds = timer.Elapsed.TotalSeconds;
        Console.WriteLine($"Read {objects.Count} objects ({empty.Count} empty) in {readSeconds:F2}s");

        var sample = Math.Min(options.SingleThreadSample, objects.Count);
        for (var i = 0; i < sample; i++)
            Characterize(objects[i], settings);
        timer.Restart();
        for (var i = 0; i < sample; i++)
            Characterize(objects[i], settings);
        var perMeshMs = timer.Elapsed.TotalMilliseconds / Math.Max(sample, 1);
        Console.WriteLine($"Single thread: {perMeshMs:F3} ms per mesh over {sample} meshes");

        timer.Restart();
        var sources = new DedupSource[objects.Count];
        Parallel.For(0, objects.Count, i => sources[i] = Characterize(objects[i], settings));
        var featureSeconds = timer.Elapsed.TotalSeconds;
        Console.WriteLine($"Parallel features: {objects.Count} meshes in {featureSeconds:F2}s");

        var (families, statistics) = TemplateGrouper.Group(sources, settings);
        families = TemplateGrouper.CanonicalizeBoxes(families, settings);
        Console.WriteLine(
            $"Grouped {statistics.Sources} sources into {statistics.Families} templates "
                + $"({families.Count} after box canonicalization) in {statistics.Elapsed.TotalSeconds:F2}s; "
                + $"{statistics.ExactMatches} exact, {statistics.NearMatches} near, "
                + $"{statistics.DetailedComparisons} detailed comparisons, {statistics.MirroredPlacements} mirrored"
        );
        if (options.IdsOutput != null)
        {
            File.WriteAllLines(
                options.IdsOutput,
                families.Select(f => f.Representative.Features.TemplateId).Order(StringComparer.Ordinal)
            );
        }
        return 0;
    }

    private static DedupSource Characterize(ObjObject obj, MatchSettings settings)
    {
        var (vertices, triangles) = FeatureExtractor.Cleanup(obj.Mesh.Vertices, obj.Mesh.Triangles, settings);
        return new DedupSource(obj.Name, FeatureExtractor.Characterize(vertices, triangles, settings));
    }
}
