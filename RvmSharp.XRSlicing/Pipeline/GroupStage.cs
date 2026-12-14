namespace RvmSharp.XRSlicing.Pipeline;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Deform;
using Geometry;
using IO;
using Proxy;

/// <summary>What to do with placements that belong together (see <see cref="GroupStage"/>).</summary>
public sealed record GroupSettings
{
    /// <summary>Pieces the converter split one primitive into (beams, box sets) get one stand-in for the whole primitive.</summary>
    public bool Beams { get; init; } = true;

    /// <summary>Folder with the converter's <c>&lt;source&gt;.jsonl</c> metadata: placements are grouped by their <c>Tag</c>. Null: no tag groups.</summary>
    public string? Metadata { get; init; }

    /// <summary>Drop a stand-in that sticks out of its tag's real silhouette while the others cover its template.</summary>
    public bool TagFilter { get; init; } = true;

    /// <summary>Also fit one stand-in set per tag group (split in cells of <see cref="TagCellSize"/>) and report what it would save. Nothing is written for it.</summary>
    public bool EvaluateTagProxies { get; init; }

    public double TagCellSize { get; init; } = 6.0;

    /// <summary>A group stand-in takes a level when it draws this share fewer triangles than its members' stand-ins.</summary>
    public double MinSaving { get; init; } = 0.1;

    /// <summary>The nearest distance (m) each fitted level is seen from; with <see cref="Allowance"/> the size that matters there.</summary>
    public double[] LevelDistances { get; init; } = [15.0, 30.0, 60.0];

    /// <summary>The size (as a share of the distance) below which a difference is not worth acting on.</summary>
    public double Allowance { get; init; } = 0.025;

    /// <summary>A stand-in is out of place when this share of its picture lies outside the tag's templates (and the area is at least the allowance squared)...</summary>
    public double OvershootShare { get; init; } = 0.1;

    /// <summary>...and it is dropped when the other stand-ins of the tag cover this share of its template.</summary>
    public double Covered { get; init; } = 0.9;

    public int MaxGroupMembers { get; init; } = 5000;

    public int MaxGroupTriangles { get; init; } = 40_000;

    /// <summary>
    /// Leave out the stand-ins of placements that lie inside a shell of their own tag: a cylinder or box (a vessel,
    /// a cabinet) at least <see cref="EnvelopeMinSize"/> across. Baffles and internals then no longer stick out of
    /// the vessel at a distance; up close the templates are drawn as before.
    /// </summary>
    public bool Envelopes { get; init; } = true;

    public double EnvelopeMinSize { get; init; } = 1.0;

    /// <summary>How far (m) outside the shell a placement may reach and still count as inside.</summary>
    public double EnvelopeTolerance { get; init; } = 0.02;
}

/// <summary>One stand-in set for several placements, in world space. The owner draws it; the other members draw nothing at its levels.</summary>
public sealed record ProxyGroup(string Id, string Owner, List<string> Members, ProxyPart[]?[] Levels, double[] Errors);

public sealed class GroupResult
{
    public List<ProxyGroup> Groups { get; } = [];

    /// <summary>Placements whose own stand-in is left out at some levels (bit 0 = L1).</summary>
    public List<(string InstanceId, int DropMask)> Drops { get; } = [];

    public Dictionary<string, object?> Report { get; } = [];
}

/// <summary>
/// Stand-ins are fitted per template, which goes wrong where placements only make sense together:
/// a beam the converter split into flanges and web is three boxes where one would do, and equipment
/// whose inner parts have loose stand-ins disappears behind them. This stage looks at placements in
/// world space: it fits one stand-in for each split primitive, and within a tag it drops stand-ins that
/// stick out of the tag's real silhouette.
/// </summary>
public static partial class GroupStage
{
    private sealed record Member(int Row, string InstanceId, FinalTemplate Template, string Variant, Affine World, ProxyLadder? Ladder);

    private sealed class Context
    {
        public required SourceSet Sources { get; init; }
        public required DedupResult Dedup { get; init; }
        public required CollapseResult Collapse { get; init; }
        public required Dictionary<(string, string), ProxyLadder> Ladders { get; init; }
        public required ProxySettings Proxy { get; init; }
        public required GroupSettings Settings { get; init; }

        public Member Resolve(int row, string instanceId)
        {
            var placements = Sources.Placements;
            var t = Dedup.RowTemplate[row];
            var matrix = placements.Matrix[row] * Dedup.RowTransform[row];
            var output = Dedup.Templates[t];
            var variant = "";
            if (Collapse.Plans.TryGetValue(t, out var plan))
            {
                matrix *= plan.Frame;
                output = Dedup.Templates[plan.OutputTemplate];
                variant = plan.VariantId;
            }
            if (output.IsUnitCube)
                matrix = Decomposition.ProperBox(matrix);
            Ladders.TryGetValue((output.Id, variant), out var ladder);
            return new Member(row, instanceId, output, variant, matrix, ladder);
        }

        /// <summary>The member's own mesh, template-local.</summary>
        public (Vec3[] Vertices, int[] Triangles) Mesh(Member member)
        {
            if (member.Variant.Length == 0 || !Collapse.Variants.TryGetValue(member.Variant, out var fit))
                return (member.Template.Vertices, member.Template.Triangles);
            return (DeformableTemplates.Deform(fit.Kind, fit.Segments, fit.Variant), DeformableTemplates.CanonicalMesh(fit.Kind, fit.Segments, fit.Caps).Triangles);
        }

        /// <summary>What the member draws at a fitted level, template-local, and its triangles.</summary>
        public (Vec3[] Vertices, int[] Triangles, int Drawn) StandIn(Member member, int level)
        {
            var mesh = Mesh(member);
            if (member.Ladder == null || member.Ladder.Levels[level].All(part => part.Kind == ProxyPartKind.Self))
                return (mesh.Vertices, mesh.Triangles, mesh.Triangles.Length / 3);
            var parts = member.Ladder.Levels[level];
            var (vertices, triangles) = ProxyQuality.LevelMesh(parts, level, Proxy);
            return (vertices, triangles, ProxyQuality.LevelTriangles(parts, level, mesh.Triangles.Length / 3, Proxy));
        }
    }

    [GeneratedRegex("\"NativePrimitiveSourceInstanceId\":\"([^\"]+)\"")]
    private static partial Regex SourceInstance();

    public static GroupResult Run(
        SourceSet sources,
        DedupResult dedup,
        CollapseResult collapse,
        ProxyResult proxy,
        ProxySettings proxySettings,
        GroupSettings settings,
        int threads,
        Action<string> log
    )
    {
        var timer = Stopwatch.StartNew();
        var result = new GroupResult();
        var context = new Context
        {
            Sources = sources,
            Dedup = dedup,
            Collapse = collapse,
            Ladders = proxy.Ladders.ToDictionary(l => (l.TemplateId, l.VariantId), l => l.Ladder),
            Proxy = proxySettings,
            Settings = settings,
        };
        var placements = sources.Placements;
        var tags = settings.Metadata != null && (settings.TagFilter || settings.EvaluateTagProxies || settings.Envelopes) ? TagIndex.Read(settings.Metadata, sources, threads, log) : null;

        // 1. keys per row: the primitive it was split from, and its tag
        var phase = Stopwatch.StartNew();
        var beamKeys = new Dictionary<(int File, string Source), List<(int Row, string Id)>>();
        var tagKeys = new Dictionary<(int File, int Tag), List<(int Row, string Id)>>();
        Span<Range> scratch = stackalloc Range[CompactCsv.Columns.Length + 1];
        for (var row = 0; row < placements.Count; row++)
        {
            var line = placements.Line(row);
            CompactCsv.Split(line, scratch);
            var attributes = line[scratch[CompactCsv.ProcessingAttributes]];
            var needsId = false;
            string? source = null;
            if (settings.Beams && attributes.Length > 4)
            {
                var match = SourceInstance().Match(CompactCsv.Text(attributes));
                if (match.Success)
                {
                    source = match.Groups[1].Value;
                    needsId = true;
                }
            }
            var tag = -1;
            if (tags != null && source == null)
            {
                tag = tags.Find(placements.File[row], line[scratch[CompactCsv.SourceObjectId]]);
                needsId |= tag >= 0;
            }
            if (!needsId)
                continue;
            var id = CompactCsv.Text(line[scratch[CompactCsv.InstanceId]]);
            if (source != null)
                Add(beamKeys, (placements.File[row], source), (row, id));
            else
                Add(tagKeys, (placements.File[row], tag), (row, id));
        }

        log($"  group key pass: {phase.Elapsed.TotalSeconds:F1}s ({placements.Count:N0} rows, {beamKeys.Count:N0} split primitives, {tagKeys.Count:N0} tag cells)");

        // 2. split primitives: one stand-in per primitive
        var options = new ParallelOptions { MaxDegreeOfParallelism = threads };
        phase.Restart();
        var beamGroups = beamKeys.Where(g => g.Value.Count >= 2).OrderBy(g => g.Value[0].Id, StringComparer.Ordinal).ToArray();
        var fitted = new (ProxyGroup? Group, long[] Before, long[] After)[beamGroups.Length];
        var fitTicks = new long[beamGroups.Length];
        var fitTriangles = new int[beamGroups.Length];
        var gcStart = GcSnapshot.Take();
        var forWatch = Stopwatch.StartNew();
        Parallel.For(0, beamGroups.Length, options, i =>
        {
            var start = Stopwatch.GetTimestamp();
            var members = beamGroups[i].Value.Select(m => context.Resolve(m.Row, m.Id)).ToArray();
            fitted[i] = FitGroup(context, members);
            fitTicks[i] = Stopwatch.GetTimestamp() - start;
            fitTriangles[i] = LastGroupTriangles;
        });
        var forWall = forWatch.Elapsed.TotalSeconds;
        LogFitStats(log, beamGroups.Select(g => g.Value.Count).ToArray(), fitTriangles, fitTicks, forWall, beamGroups.Select(g => g.Value[0].Id).ToArray());
        log($"  group fits: group+sort+stats overhead {phase.Elapsed.TotalSeconds - forWall:F1}s, Parallel.For {forWall:F1}s; {GcSnapshot.Take().Since(gcStart)}");
        phase.Restart();
        var beamBefore = new long[ProxyFitter.FittedLevels];
        var beamAfter = new long[ProxyFitter.FittedLevels];
        var beamActive = new int[ProxyFitter.FittedLevels];
        foreach (var (group, before, after) in fitted)
        {
            for (var level = 0; level < ProxyFitter.FittedLevels; level++)
            {
                beamBefore[level] += before[level];
                beamAfter[level] += after[level];
                beamActive[level] += group?.Levels[level] != null ? 1 : 0;
            }
            if (group != null)
                result.Groups.Add(group);
        }
        log($"  group merge: {phase.Elapsed.TotalSeconds:F1}s");
        if (settings.Beams)
        {
            log(
                $"  split primitives: {beamGroups.Length:N0} of {beamGroups.Sum(g => (long)g.Value.Count):N0} piece(s); one stand-in for "
                    + string.Join(", ", Enumerable.Range(0, ProxyFitter.FittedLevels).Select(l => $"L{l + 1} {beamActive[l]:N0} ({beamBefore[l]:N0} -> {beamAfter[l]:N0} triangles)"))
            );
            result.Report["splitPrimitives"] = new
            {
                groups = beamGroups.Length,
                pieces = beamGroups.Sum(g => (long)g.Value.Count),
                levels = Enumerable.Range(0, ProxyFitter.FittedLevels).Select(l => new { level = l + 1, groupsUsed = beamActive[l], trianglesBefore = beamBefore[l], trianglesAfter = beamAfter[l] }),
            };
        }

        // 3. tags: stand-ins that stick out of the tag's silhouette
        if (tags != null)
        {
            var tagGroups = tagKeys.Where(g => g.Value.Count >= 2).OrderBy(g => g.Value[0].Id, StringComparer.Ordinal).ToArray();
            log($"  tags: {tagGroups.Length:N0} with several placements ({tagGroups.Sum(g => (long)g.Value.Count):N0} placements), largest {tagGroups.Select(g => g.Value.Count).DefaultIfEmpty().Max():N0}");
            if (settings.TagFilter)
            {
                var drops = new ConcurrentBag<(string Id, int Mask)>();
                var offenders = new int[ProxyFitter.FittedLevels];
                var uncovered = new int[ProxyFitter.FittedLevels];
                var removed = new long[ProxyFitter.FittedLevels];
                var skipped = 0;
                var worst = new ConcurrentBag<(double Area, string Tag, string Id, int Level)>();
                Parallel.For(0, tagGroups.Length, options, i =>
                {
                    if (tagGroups[i].Value.Count > settings.MaxGroupMembers)
                    {
                        Interlocked.Increment(ref skipped);
                        return;
                    }
                    var members = tagGroups[i].Value.Select(m => context.Resolve(m.Row, m.Id)).ToArray();
                    var masks = new int[members.Length];
                    for (var level = 0; level < ProxyFitter.FittedLevels; level++)
                    {
                        foreach (var (index, covered, area, triangles) in Offenders(context, members, level))
                        {
                            Interlocked.Increment(ref offenders[level]);
                            worst.Add((area, tags.Name(tagGroups[i].Key.Tag) + (covered ? "" : " (kept)"), members[index].InstanceId, level + 1));
                            if (!covered)
                            {
                                Interlocked.Increment(ref uncovered[level]);
                                continue;
                            }
                            masks[index] |= 1 << level;
                            Interlocked.Add(ref removed[level], triangles);
                        }
                    }
                    for (var m = 0; m < members.Length; m++)
                    {
                        if (masks[m] != 0)
                            drops.Add((members[m].InstanceId, masks[m]));
                    }
                });
                result.Drops.AddRange(drops.OrderBy(d => d.Id, StringComparer.Ordinal));
                log(
                    "  stand-ins out of their tag's silhouette: "
                        + string.Join(", ", Enumerable.Range(0, ProxyFitter.FittedLevels).Select(l => $"L{l + 1} {offenders[l]:N0} ({offenders[l] - uncovered[l]:N0} dropped, {removed[l]:N0} triangles; {uncovered[l]:N0} kept, nothing else covers them)"))
                        + (skipped > 0 ? $"; {skipped:N0} tag(s) with more than {settings.MaxGroupMembers:N0} placements not judged" : "")
                );
                result.Report["tagFilter"] = new
                {
                    tags = tagGroups.Length,
                    tagsNotJudged = skipped,
                    levels = Enumerable.Range(0, ProxyFitter.FittedLevels).Select(l => new { level = l + 1, outOfPlace = offenders[l], dropped = offenders[l] - uncovered[l], keptUncovered = uncovered[l], trianglesRemoved = removed[l] }),
                    largest = worst.OrderByDescending(w => w.Area).Take(40).Select(w => new { tag = w.Tag, instanceId = w.Id, level = w.Level, areaOutside = Math.Round(w.Area, 3) }),
                };
            }
            if (settings.EvaluateTagProxies)
                result.Report["tagProxies"] = EvaluateTags(context, tagGroups.Select(g => g.Value).ToArray(), options, log);
            if (settings.Envelopes)
            {
                // 4. shells: what lies inside a vessel or cabinet of its own tag draws nothing at the stand-in levels
                var inside = new ConcurrentBag<(string Id, string Tag, string Shell, int Triangles, string Discipline)>();
                var shells = 0;
                Parallel.For(0, tagGroups.Length, options, i =>
                {
                    if (tagGroups[i].Value.Count > settings.MaxGroupMembers)
                        return;
                    var members = tagGroups[i].Value.Select(m => context.Resolve(m.Row, m.Id)).ToArray();
                    var found = Enclosed(context, members);
                    if (found.Count == 0)
                        return;
                    Interlocked.Add(ref shells, found.Select(f => f.Shell).Distinct().Count());
                    var discipline = CompactCsv.Text(DisciplineOf(placements, members[0].Row));
                    foreach (var (index, shell) in found)
                        inside.Add((members[index].InstanceId, tags.Name(tagGroups[i].Key.Tag), members[shell].InstanceId, context.Mesh(members[index]).Triangles.Length / 3, discipline));
                });
                var all = (1 << ProxyFitter.FittedLevels) - 1;
                var masks = result.Drops.ToDictionary(d => d.InstanceId, d => d.DropMask, StringComparer.Ordinal);
                foreach (var item in inside)
                    masks[item.Id] = all;
                result.Drops.Clear();
                result.Drops.AddRange(masks.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => (d.Key, d.Value)));
                log($"  inside a shell of their tag: {inside.Count:N0} placement(s) ({inside.Sum(e => (long)e.Triangles):N0} triangles) in {shells:N0} shell(s); no stand-ins for them");
                result.Report["envelopes"] = new
                {
                    shells,
                    enclosedPlacements = inside.Count,
                    enclosedTriangles = inside.Sum(e => (long)e.Triangles),
                    byDiscipline = inside.GroupBy(e => e.Discipline).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => new { placements = g.Count(), triangles = g.Sum(e => (long)e.Triangles) }),
                    largest = inside.GroupBy(e => (e.Tag, e.Shell)).OrderByDescending(g => g.Sum(e => (long)e.Triangles)).Take(20).Select(g => new { tag = g.Key.Tag, shell = g.Key.Shell, placements = g.Count(), triangles = g.Sum(e => (long)e.Triangles) }),
                };
            }
        }
        log($"  groups in {timer.Elapsed.TotalSeconds:F1}s");
        return result;
    }

    private static ReadOnlySpan<byte> DisciplineOf(PlacementStore placements, int row)
    {
        Span<Range> scratch = stackalloc Range[CompactCsv.Columns.Length + 1];
        var line = placements.Line(row);
        CompactCsv.Split(line, scratch);
        return line[scratch[CompactCsv.Discipline]];
    }

    /// <summary>
    /// Members that lie inside a shell among them, with the shell. A shell is a member whose mesh is a cylinder
    /// (every vertex on a round surface about one axis of its box, or on a wall up to 15% of the radius inside it)
    /// or the unit cube, at least <see cref="GroupSettings.EnvelopeMinSize"/> across in every direction. Round
    /// shells on one axis with the same radius, end to end, and the round heads that close them, are one vessel:
    /// what reaches from one course into the next or into a head is inside too. A member is inside when all its
    /// vertices are, within the tolerance; a shell is never inside another of the same size, nor in its vessel.
    /// </summary>
    private static List<(int Index, int Shell)> Enclosed(Context context, Member[] members)
    {
        var settings = context.Settings;
        var found = new List<(int, int)>();
        var worlds = new Vec3[]?[members.Length];
        Vec3[] World(int m) => worlds[m] ??= context.Mesh(members[m]).Vertices.Select(members[m].World.Apply).ToArray();

        // shells: unit shape (cube, or cylinder of radius 0.5 about z) to world
        var shells = new List<(int Member, Mat3 Inverse, Vec3 Centre, Vec3 Size, bool Round, double Volume, HashSet<int>? Parts)>();
        // round members (shells and heads) as world cylinders: axis, centre, radius, half length
        var rounds = new List<(int Member, Vec3 Axis, Vec3 Centre, double Radius, double Half, bool Shell)>();
        for (var m = 0; m < members.Length; m++)
        {
            var ladder = members[m].Ladder;
            if (ladder == null)
                continue;
            var box = members[m].World * ladder.Obb;
            var size = new Vec3(box.Linear.Column(0).Length, box.Linear.Column(1).Length, box.Linear.Column(2).Length);
            if (Math.Abs(box.Linear.Determinant) < 1.0e-12)
                continue;
            var large = Math.Min(size.X, Math.Min(size.Y, size.Z)) >= settings.EnvelopeMinSize;
            var inverse = box.Linear.Inverse();
            if (members[m].Template.IsUnitCube)
            {
                if (large)
                    shells.Add((m, inverse, box.Translation, size, false, size.X * size.Y * size.Z, null));
                continue;
            }
            var vertices = World(m);
            if (vertices.Length < 12)
                continue;
            // shells and heads of a vessel are at least the minimum size across; a lone shell in every direction
            var across = new[] { size.X, size.Y, size.Z }.Order().ElementAt(1);
            var added = false;
            for (var axis = 0; axis < 3 && across >= settings.EnvelopeMinSize; axis++)
            {
                int u = (axis + 1) % 3, v = (axis + 2) % 3;
                if (Math.Abs(size[u] - size[v]) > 0.03 * Math.Max(size[u], size[v]) || size[u] < settings.EnvelopeMinSize)
                    continue;
                var round = true;
                foreach (var vertex in vertices)
                {
                    var local = inverse.Transform(vertex - box.Translation);
                    var radius = Math.Sqrt(local[u] * local[u] + local[v] * local[v]);
                    // a many-sided prism's corners are on the circle (or on the inner wall); cap centres are on the axis
                    if ((radius > 0.53 || radius < 0.425) && radius > 0.03)
                    {
                        round = false;
                        break;
                    }
                }
                if (!round)
                    continue;
                // unit cylinder about z: permute the box's axes so that `axis` is last
                var turned = Mat3.FromColumns(box.Linear.Column(u), box.Linear.Column(v), box.Linear.Column(axis));
                if (large)
                    shells.Add((m, turned.Inverse(), box.Translation, new Vec3(size[u], size[v], size[axis]), true, Math.PI / 4.0 * size[u] * size[v] * size[axis], null));
                rounds.Add((m, Unit(box.Linear.Column(axis)), box.Translation, 0.25 * (size[u] + size[v]), 0.5 * size[axis], true));
                added = true;
                break;
            }
            // a head (a dish, a cone) that may close a shell: round about one axis, inside its cylinder
            if (!added && across >= settings.EnvelopeMinSize
                && ProxyFitter.RoundSolid(context.Mesh(members[m]).Vertices, context.Mesh(members[m]).Triangles, ladder.Obb, out _) is { } head)
            {
                var world = members[m].World * head.Matrix;
                var a = world.Linear.Column(0).Length;
                var b = world.Linear.Column(1).Length;
                if (Math.Abs(a - b) <= 0.03 * Math.Max(a, b))
                    rounds.Add((m, Unit(world.Linear.Column(2)), world.Translation, 0.25 * (a + b), 0.5 * world.Linear.Column(2).Length, false));
            }
        }
        shells.AddRange(Vessels(rounds, settings.EnvelopeTolerance));
        if (shells.Count == 0)
            return found;
        var isShell = shells.Where(s => s.Parts == null).ToDictionary(s => s.Member, s => s.Volume);
        for (var m = 0; m < members.Length; m++)
        {
            foreach (var shell in shells)
            {
                if (shell.Member == m || shell.Parts?.Contains(m) == true || (isShell.TryGetValue(m, out var volume) && volume >= 0.5 * shell.Volume))
                    continue;
                var tolerance = Vec3.Divide(new Vec3(settings.EnvelopeTolerance, settings.EnvelopeTolerance, settings.EnvelopeTolerance), shell.Size);
                var inside = true;
                foreach (var vertex in World(m))
                {
                    var local = shell.Inverse.Transform(vertex - shell.Centre);
                    if (Math.Abs(local.Z) > 0.5 + tolerance.Z
                        || (shell.Round
                            ? Math.Sqrt(local.X * local.X + local.Y * local.Y) > 0.5 + Math.Max(tolerance.X, tolerance.Y)
                            : Math.Abs(local.X) > 0.5 + tolerance.X || Math.Abs(local.Y) > 0.5 + tolerance.Y))
                    {
                        inside = false;
                        break;
                    }
                }
                if (inside)
                {
                    found.Add((m, shell.Member));
                    break;
                }
            }
        }
        return found;
    }

    private static Vec3 Unit(Vec3 v) => v / Math.Max(v.Length, 1.0e-300);

    /// <summary>
    /// Vessels: round shells and heads on one axis, with one radius (3%), end to end (within the tolerance), as one
    /// cylinder per run that holds at least two of them and a shell. Its parts are never inside it.
    /// </summary>
    internal static IEnumerable<(int Member, Mat3 Inverse, Vec3 Centre, Vec3 Size, bool Round, double Volume, HashSet<int>? Parts)> Vessels(
        List<(int Member, Vec3 Axis, Vec3 Centre, double Radius, double Half, bool Shell)> rounds,
        double tolerance
    )
    {
        if (rounds.Count(r => r.Shell) == 0 || rounds.Count < 2)
            yield break;
        // groups on one axis with one radius
        var group = Enumerable.Range(0, rounds.Count).ToArray();
        int Find(int i) => group[i] == i ? i : group[i] = Find(group[i]);
        for (var i = 0; i < rounds.Count; i++)
        for (var j = i + 1; j < rounds.Count; j++)
        {
            var (a, b) = (rounds[i], rounds[j]);
            if (Math.Abs(Vec3.Dot(a.Axis, b.Axis)) < 0.999 || Math.Abs(a.Radius - b.Radius) > 0.03 * Math.Max(a.Radius, b.Radius))
                continue;
            var offset = b.Centre - a.Centre;
            var off = offset - a.Axis * Vec3.Dot(offset, a.Axis);
            if (off.Length > 0.02 * a.Radius + tolerance)
                continue;
            group[Find(i)] = Find(j);
        }
        foreach (var members in Enumerable.Range(0, rounds.Count).GroupBy(Find).Select(g => g.ToArray()))
        {
            if (members.Length < 2 || !members.Any(i => rounds[i].Shell))
                continue;
            var lead = members.Where(i => rounds[i].Shell).MaxBy(i => rounds[i].Half);
            var axis = rounds[lead].Axis;
            var origin = rounds[lead].Centre;
            var spans = members
                .Select(i => (Index: i, Low: Vec3.Dot(rounds[i].Centre - origin, axis) - rounds[i].Half, High: Vec3.Dot(rounds[i].Centre - origin, axis) + rounds[i].Half))
                .OrderBy(s => s.Low)
                .ToList();
            var run = new List<(int Index, double Low, double High)>();
            IEnumerable<(int, Mat3, Vec3, Vec3, bool, double, HashSet<int>?)> Close()
            {
                if (run.Count >= 2 && run.Any(s => rounds[s.Index].Shell))
                {
                    var low = run.Min(s => s.Low);
                    var high = run.Max(s => s.High);
                    var radius = run.Max(s => rounds[s.Index].Radius);
                    var u = Unit(Vec3.Cross(axis, Math.Abs(axis.X) < 0.9 ? new Vec3(1, 0, 0) : new Vec3(0, 1, 0)));
                    var v = Vec3.Cross(axis, u);
                    var linear = Mat3.FromColumns(u * (2.0 * radius), v * (2.0 * radius), axis * (high - low));
                    var shell = run.Where(s => rounds[s.Index].Shell).MaxBy(s => rounds[s.Index].Half).Index;
                    yield return (
                        rounds[shell].Member,
                        linear.Inverse(),
                        origin + axis * (0.5 * (low + high)),
                        new Vec3(2.0 * radius, 2.0 * radius, high - low),
                        true,
                        Math.PI * radius * radius * (high - low),
                        run.Select(s => rounds[s.Index].Member).ToHashSet()
                    );
                }
                run.Clear();
            }
            foreach (var span in spans)
            {
                if (run.Count > 0 && span.Low > run.Max(s => s.High) + tolerance)
                    foreach (var vessel in Close())
                        yield return vessel;
                run.Add(span);
            }
            foreach (var vessel in Close())
                yield return vessel;
        }
    }

    private static void Add<TKey>(Dictionary<TKey, List<(int, string)>> map, TKey key, (int, string) value)
        where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = [];
        list.Add(value);
    }

    /// <summary>Triangles of the group <see cref="FitGroup"/> last handled on this thread (instrumentation only).</summary>
    [ThreadStatic]
    private static int LastGroupTriangles;

    private static void LogFitStats(Action<string> log, int[] members, int[] groupTriangles, long[] ticks, double wallSeconds, string[] ids)
    {
        var n = ticks.Length;
        if (n == 0)
            return;
        var toMs = 1000.0 / Stopwatch.Frequency;
        var threadSeconds = ticks.Sum() / (double)Stopwatch.Frequency;
        var sorted = (long[])ticks.Clone();
        Array.Sort(sorted);
        var limits = new[] { 24, 100, 1000, 10000, int.MaxValue };
        var names = new[] { "<=24", "<=100", "<=1k", "<=10k", ">10k" };
        var count = new long[limits.Length];
        var sum = new long[limits.Length];
        for (var i = 0; i < n; i++)
        {
            var b = 0;
            while (groupTriangles[i] > limits[b])
                b++;
            count[b]++;
            sum[b] += ticks[i];
        }
        log($"  group fits: {n:N0} group(s), {threadSeconds:F0} thread-s in {wallSeconds:F1}s wall ({threadSeconds / Math.Max(wallSeconds, 1e-9):F1}x), median {sorted[n / 2] * toMs:F2} ms");
        log("  group fit mean ms by triangles: " + string.Join(", ", names.Select((name, b) => $"{name} {(count[b] > 0 ? sum[b] * toMs / count[b] : 0):F2} (n={count[b]:N0})")));
        var top = Enumerable.Range(0, n).OrderByDescending(i => ticks[i]).Take(10).Select(i => $"{ticks[i] * toMs:F0} ms/{groupTriangles[i]:N0} tri/{members[i]:N0} members ({ids[i]})");
        log("  group fits slowest: " + string.Join("; ", top));
    }

    /// <summary>
    /// One ladder for the members together. A level is used where the fit passed its gates and draws fewer
    /// triangles than the members' own stand-ins. Before/After: triangles per level without and with it.
    /// </summary>
    private static (ProxyGroup? Group, long[] Before, long[] After) FitGroup(Context context, Member[] members)
    {
        var before = new long[ProxyFitter.FittedLevels];
        for (var level = 0; level < ProxyFitter.FittedLevels; level++)
            before[level] = members.Sum(m => (long)context.StandIn(m, level).Drawn);
        var after = (long[])before.Clone();
        var vertices = new List<Vec3>();
        var triangles = new List<int>();
        foreach (var member in members)
        {
            var mesh = context.Mesh(member);
            var offset = vertices.Count;
            vertices.AddRange(mesh.Vertices.Select(member.World.Apply));
            triangles.AddRange(mesh.Triangles.Select(index => offset + index));
        }
        LastGroupTriangles = triangles.Count / 3;
        if (triangles.Count == 0 || triangles.Count / 3 > context.Settings.MaxGroupTriangles)
            return (null, before, after);
        // fitted around the group's centre, so world coordinates cost no precision
        var centre = vertices.Aggregate(Vec3.Zero, (sum, v) => sum + v) / vertices.Count;
        var local = vertices.Select(v => v - centre).ToArray();
        ProxyLadder ladder;
        try
        {
            ladder = ProxyFitter.Fit(local, triangles.ToArray(), context.Proxy);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IndexOutOfRangeException)
        {
            return (null, before, after);
        }
        var levels = new ProxyPart[]?[ProxyFitter.FittedLevels];
        var used = false;
        for (var level = 0; level < ProxyFitter.FittedLevels; level++)
        {
            var parts = ladder.Levels[level];
            if (parts.Any(part => part.Kind == ProxyPartKind.Self) || parts.Any(part => !part.Matrix.RowVector12().All(double.IsFinite)))
                continue;
            long drawn = ProxyQuality.LevelTriangles(parts, level, triangles.Count / 3, context.Proxy);
            if (drawn > before[level] * (1.0 - context.Settings.MinSaving))
                continue;
            levels[level] = parts.Select(part => part with { Matrix = new Affine(part.Matrix.Linear, part.Matrix.Translation + centre) }).ToArray();
            after[level] = drawn;
            used = true;
        }
        if (!used)
            return (null, before, after);
        var owner = members.MinBy(m => m.InstanceId, StringComparer.Ordinal)!;
        return (new ProxyGroup(owner.InstanceId, owner.InstanceId, members.Select(m => m.InstanceId).ToList(), levels, ladder.Errors), before, after);
    }

    private const int WindowPixels = 64;

    /// <summary>
    /// Members whose stand-in at the level sticks out of the tag's templates: in a window around the stand-in,
    /// seen along each world axis, the area it covers that no template of the tag covers. Covered: the other
    /// members' stand-ins (those not out of place themselves) cover its template, so leaving it out opens no hole.
    /// </summary>
    private static List<(int Index, bool Covered, double Area, int Triangles)> Offenders(Context context, Member[] members, int level)
    {
        var settings = context.Settings;
        var found = new List<(int, bool, double, int)>();
        var minimum = Math.Pow(settings.Allowance * settings.LevelDistances[Math.Min(level, settings.LevelDistances.Length - 1)], 2.0);
        // world meshes of templates and stand-ins, built when first needed
        var templates = new (Vec3[] V, int[] T, Vec3 Low, Vec3 High)?[members.Length];
        var standIns = new (Vec3[] V, int[] T, Vec3 Low, Vec3 High, int Drawn, bool Self)?[members.Length];
        (Vec3[] V, int[] T, Vec3 Low, Vec3 High) Template(int m)
        {
            if (templates[m] is { } cached)
                return cached;
            var mesh = context.Mesh(members[m]);
            var world = mesh.Vertices.Select(members[m].World.Apply).ToArray();
            var (low, high) = Bounds(world);
            templates[m] = (world, mesh.Triangles, low, high);
            return templates[m]!.Value;
        }
        (Vec3[] V, int[] T, Vec3 Low, Vec3 High, int Drawn, bool Self) StandIn(int m)
        {
            if (standIns[m] is { } cached)
                return cached;
            var self = members[m].Ladder == null || members[m].Ladder!.Levels[level].All(part => part.Kind == ProxyPartKind.Self);
            var mesh = context.StandIn(members[m], level);
            var world = mesh.Vertices.Select(members[m].World.Apply).ToArray();
            var (low, high) = Bounds(world);
            standIns[m] = (world, mesh.Triangles, low, high, mesh.Drawn, self);
            return standIns[m]!.Value;
        }

        // candidates: stand-ins large enough to matter at the level's distance
        var candidates = new List<int>();
        for (var m = 0; m < members.Length; m++)
        {
            var standIn = StandIn(m);
            if (standIn.Self || standIn.T.Length == 0)
                continue;
            var size = standIn.High - standIn.Low;
            double[] sides = [size.X, size.Y, size.Z];
            Array.Sort(sides);
            if (sides[1] * sides[2] >= minimum)
                candidates.Add(m);
        }
        if (candidates.Count == 0)
            return found;
        var outOfPlace = new bool[members.Length];
        var areas = new double[members.Length];
        var mask = new byte[(WindowPixels + 2) * (WindowPixels + 2)];
        foreach (var pass in new[] { 0, 1 })
        {
            foreach (var m in candidates)
            {
                if (pass == 1 && !outOfPlace[m])
                    continue;
                var standIn = StandIn(m);
                var template = Template(m);
                double worstShare = 0.0, worstArea = 0.0, leastCovered = 1.0;
                for (var axis = 0; axis < 3; axis++)
                {
                    int u = (axis + 1) % 3, v = (axis + 2) % 3;
                    double lowU = standIn.Low[u], lowV = standIn.Low[v];
                    var extent = Math.Max(standIn.High[u] - lowU, standIn.High[v] - lowV);
                    if (!(extent > 1.0e-9))
                        continue;
                    var scale = WindowPixels / extent;
                    var width = Math.Clamp((int)Math.Ceiling((standIn.High[u] - lowU) * scale), 1, WindowPixels) + 2;
                    var height = Math.Clamp((int)Math.Ceiling((standIn.High[v] - lowV) * scale), 1, WindowPixels) + 2;
                    Array.Clear(mask, 0, width * height);
                    // bit 1: the stand-in; 2: templates of the tag (pass 0) or this template (pass 1); 4: other stand-ins kept
                    Draw(mask, 1, width, height, standIn.V, standIn.T, u, v, lowU, lowV, scale);
                    if (pass == 1)
                        Draw(mask, 2, width, height, template.V, template.T, u, v, lowU, lowV, scale);
                    for (var other = 0; other < members.Length; other++)
                    {
                        if (pass == 0)
                        {
                            var t = Template(other);
                            if (Overlaps(t.Low, t.High, standIn.Low, standIn.High, u, v))
                                Draw(mask, 2, width, height, t.V, t.T, u, v, lowU, lowV, scale);
                        }
                        else if (other != m && !outOfPlace[other])
                        {
                            var s = StandIn(other);
                            if (Overlaps(s.Low, s.High, template.Low, template.High, u, v))
                                Draw(mask, 4, width, height, s.V, s.T, u, v, lowU, lowV, scale);
                        }
                    }
                    int own = 0, outside = 0, templatePixels = 0, coveredPixels = 0;
                    // the border row and column collect what is clamped from outside the window: not counted
                    for (var y = 1; y < height - 1; y++)
                    for (var x = 1; x < width - 1; x++)
                    {
                        var value = mask[y * width + x];
                        if ((value & 1) != 0)
                        {
                            own++;
                            if ((value & 2) == 0)
                                outside++;
                        }
                        if (pass == 1 && (value & 2) != 0)
                        {
                            templatePixels++;
                            if ((value & 4) != 0)
                                coveredPixels++;
                        }
                    }
                    if (pass == 0 && own > 0)
                    {
                        worstShare = Math.Max(worstShare, outside / (double)own);
                        worstArea = Math.Max(worstArea, outside / (scale * scale));
                    }
                    if (pass == 1 && templatePixels > 0)
                        leastCovered = Math.Min(leastCovered, coveredPixels / (double)templatePixels);
                }
                if (pass == 0)
                {
                    outOfPlace[m] = worstShare >= settings.OvershootShare && worstArea >= minimum;
                    areas[m] = worstArea;
                }
                else
                {
                    found.Add((m, leastCovered >= settings.Covered, areas[m], standIn.Drawn));
                }
            }
        }
        return found;
    }

    private static (Vec3 Low, Vec3 High) Bounds(Vec3[] vertices)
    {
        var low = new Vec3(double.MaxValue, double.MaxValue, double.MaxValue);
        var high = new Vec3(double.MinValue, double.MinValue, double.MinValue);
        foreach (var v in vertices)
        {
            low = Vec3.Min(low, v);
            high = Vec3.Max(high, v);
        }
        return (low, high);
    }

    private static bool Overlaps(Vec3 lowA, Vec3 highA, Vec3 lowB, Vec3 highB, int u, int v) =>
        lowA[u] <= highB[u] && highA[u] >= lowB[u] && lowA[v] <= highB[v] && highA[v] >= lowB[v];

    private static void Draw(byte[] mask, byte bit, int width, int height, Vec3[] vertices, int[] triangles, int u, int v, double lowU, double lowV, double scale)
    {
        var us = new double[vertices.Length];
        var vs = new double[vertices.Length];
        for (var i = 0; i < vertices.Length; i++)
        {
            us[i] = vertices[i][u];
            vs[i] = vertices[i][v];
        }
        ProxyQuality.Raster(mask, bit, width, height, us, vs, triangles, lowU, lowV, scale);
    }

    /// <summary>What one stand-in set per tag (split in cells) would draw against the members' own stand-ins, by discipline.</summary>
    private static object EvaluateTags(Context context, List<(int Row, string Id)>[] tagGroups, ParallelOptions options, Action<string> log)
    {
        var placements = context.Sources.Placements;
        var cell = context.Settings.TagCellSize;
        var cells = new List<(string Discipline, (int Row, string Id)[] Members)>();
        foreach (var group in tagGroups)
        {
            var discipline = placements.FileDisciplines[placements.File[group[0].Row]];
            foreach (var part in group.GroupBy(m =>
            {
                var p = placements.Matrix[m.Row].Translation;
                return ((int)Math.Floor(p.X / cell), (int)Math.Floor(p.Y / cell), (int)Math.Floor(p.Z / cell));
            }))
            {
                if (part.Count() >= 2)
                    cells.Add((discipline, part.ToArray()));
            }
        }
        var results = new (long[] Before, long[] After, bool[] Used, int Members)[cells.Count];
        Parallel.For(0, cells.Count, options, i =>
        {
            var members = cells[i].Members.Select(m => context.Resolve(m.Row, m.Id)).ToArray();
            var (group, before, after) = FitGroup(context, members);
            results[i] = (before, after, Enumerable.Range(0, ProxyFitter.FittedLevels).Select(l => group?.Levels[l] != null).ToArray(), members.Length);
        });
        var rows = new List<object>();
        log($"  tag stand-ins (evaluation only, cells of {cell:G3} m): {cells.Count:N0} group(s)");
        foreach (var discipline in cells.Select((c, i) => (c.Discipline, i)).GroupBy(c => c.Discipline).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var indices = discipline.Select(c => c.i).ToArray();
            var levels = Enumerable.Range(0, ProxyFitter.FittedLevels).Select(l => new
            {
                level = l + 1,
                groupsUsed = indices.Count(i => results[i].Used[l]),
                instancesBefore = indices.Where(i => results[i].Used[l]).Sum(i => (long)results[i].Members),
                trianglesBefore = indices.Sum(i => results[i].Before[l]),
                trianglesAfter = indices.Sum(i => results[i].After[l]),
            }).ToArray();
            log(
                $"    {discipline.Key,-6} {indices.Length,7:N0} group(s), {indices.Sum(i => (long)results[i].Members),8:N0} placements: "
                    + string.Join(", ", levels.Select(l => $"L{l.level} {l.groupsUsed:N0} used, {l.trianglesBefore / 1e6:F2}M -> {l.trianglesAfter / 1e6:F2}M triangles"))
            );
            rows.Add(new { discipline = discipline.Key, groups = indices.Length, placements = indices.Sum(i => (long)results[i].Members), levels });
        }
        return new { cellSize = cell, groups = cells.Count, disciplines = rows };
    }
}

/// <summary>Tag of each placed object, from the converter's metadata (<c>&lt;source&gt;.jsonl</c>: nodes with attributes, objects with their node).</summary>
public sealed class TagIndex
{
    private readonly Dictionary<int, Dictionary<long, int>> _objects = [];
    private readonly List<string> _names = [];
    private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);

    public string Name(int tag) => _names[tag];

    /// <summary>The tag of a source object of a placement file, else -1.</summary>
    public int Find(int file, ReadOnlySpan<byte> sourceObjectId)
    {
        if (!_objects.TryGetValue(file, out var objects))
            return -1;
        long id = 0;
        foreach (var c in sourceObjectId)
        {
            if (c is < (byte)'0' or > (byte)'9')
                return -1;
            id = id * 10 + (c - '0');
        }
        return objects.TryGetValue(id, out var tag) ? tag : -1;
    }

    public static TagIndex Read(string folder, SourceSet sources, int threads, Action<string> log)
    {
        var timer = Stopwatch.StartNew();
        var index = new TagIndex();
        var names = sources.Placements.FileNames;
        var files = new (int File, string Path)[names.Count];
        for (var file = 0; file < names.Count; file++)
        {
            var name = Path.GetFileName(names[file]);
            var dot = name.IndexOf('.');
            files[file] = (file, Path.Combine(folder, (dot < 0 ? name : name[..dot]) + ".jsonl"));
        }
        var parsed = new (Dictionary<long, string> Objects, bool Found)[files.Length];
        Parallel.For(0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
        {
            if (!File.Exists(files[i].Path))
                return;
            var nodeTags = new Dictionary<long, string>();
            var objects = new Dictionary<long, string>();
            foreach (var line in File.ReadLines(files[i].Path, Encoding.UTF8))
            {
                if (line.StartsWith("{\"recordType\":\"node\"", StringComparison.Ordinal))
                {
                    var tag = Value(line, "\"Tag\":\"");
                    if (tag.Length > 0 && Number(line, "\"nodeId\":") is { } node)
                        nodeTags[node] = tag;
                }
                else if (line.StartsWith("{\"recordType\":\"object\"", StringComparison.Ordinal))
                {
                    if (Number(line, "\"sourceObjectId\":\"") is { } id && Number(line, "\"nodeId\":") is { } node && nodeTags.TryGetValue(node, out var tag))
                        objects[id] = tag;
                }
            }
            parsed[i] = (objects, true);
        });
        var read = 0;
        long tagged = 0;
        for (var i = 0; i < files.Length; i++)
        {
            if (!parsed[i].Found)
                continue;
            read++;
            var map = new Dictionary<long, int>(parsed[i].Objects.Count);
            foreach (var (id, tag) in parsed[i].Objects)
            {
                if (!index._ids.TryGetValue(tag, out var tagIndex))
                {
                    index._ids[tag] = tagIndex = index._names.Count;
                    index._names.Add(tag);
                }
                map[id] = tagIndex;
            }
            tagged += map.Count;
            index._objects[files[i].File] = map;
        }
        log($"  metadata: {read:N0} of {files.Length:N0} source(s), {tagged:N0} tagged object(s), {index._names.Count:N0} tag(s) in {timer.Elapsed.TotalSeconds:F1}s");
        return index;
    }

    private static string Value(string line, string key)
    {
        var start = line.IndexOf(key, StringComparison.Ordinal);
        if (start < 0)
            return "";
        start += key.Length;
        var end = line.IndexOf('"', start);
        return end < 0 ? "" : line[start..end];
    }

    private static long? Number(string line, string key)
    {
        var start = line.IndexOf(key, StringComparison.Ordinal);
        if (start < 0)
            return null;
        start += key.Length;
        long value = 0;
        var digits = 0;
        for (var i = start; i < line.Length && char.IsAsciiDigit(line[i]); i++, digits++)
            value = value * 10 + (line[i] - '0');
        return digits > 0 ? value : null;
    }
}
