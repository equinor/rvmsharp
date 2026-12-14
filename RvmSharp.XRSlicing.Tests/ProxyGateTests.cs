namespace RvmSharp.XRSlicing.Tests;

using Geometry;
using NUnit.Framework;
using Proxy;

/// <summary>A stand-in replaces a template only where it is cheaper and looks like it (the ProxyLOD gates).</summary>
[TestFixture]
public class ProxyGateTests
{
    /// <summary>A capped prism around z with <paramref name="sides"/> sides: 4 * sides - 4 triangles.</summary>
    private static (Vec3[] Vertices, int[] Triangles) Prism(int sides, double radius, double length)
    {
        var vertices = new Vec3[2 * sides];
        for (var k = 0; k < sides; k++)
        {
            var theta = 2.0 * Math.PI * k / sides;
            vertices[k] = new Vec3(radius * Math.Cos(theta), radius * Math.Sin(theta), -0.5 * length);
            vertices[sides + k] = new Vec3(radius * Math.Cos(theta), radius * Math.Sin(theta), 0.5 * length);
        }
        var triangles = new List<int>();
        for (var k = 0; k < sides; k++)
        {
            int b0 = k, b1 = (k + 1) % sides, t1 = sides + (k + 1) % sides, t0 = sides + k;
            triangles.AddRange([b0, b1, t1, b0, t1, t0]);
        }
        for (var k = 1; k < sides - 1; k++)
            triangles.AddRange([0, k + 1, k, sides, sides + k, sides + k + 1]);
        return (vertices, triangles.ToArray());
    }

    private static bool IsSelf(ProxyPart[] level) => level.All(part => part.Kind == ProxyPartKind.Self);

    [Test]
    public void FinePipe_BecomesTheSharedCylinder()
    {
        var (vertices, triangles) = Prism(48, 0.1, 2.0);
        var settings = new ProxySettings();

        var ladder = ProxyFitter.Fit(vertices, triangles, settings);

        for (var level = 0; level < ProxyFitter.FittedLevels; level++)
        {
            Assert.That(ladder.Levels[level].Select(part => part.Kind), Is.EqualTo(new[] { ProxyPartKind.Cylinder }), $"L{level + 1}");
            var quality = ProxyQuality.Measure(vertices, triangles, ladder.Obb, ladder.Levels[level], level, settings);
            Assert.That(quality.CostRatio, Is.LessThan(0.5), $"L{level + 1} cost");
            Assert.That(quality.MeanSilhouette, Is.GreaterThan(0.9), $"L{level + 1} silhouette");
            // a pipe this thin is drawn with 6 sides from 15 m on: 13% narrower across its flats
            Assert.That(quality.Size, Is.LessThan(0.15), $"L{level + 1} size");
        }
    }

    [Test]
    public void CheapTemplate_StaysItself_WhereTheStandInCostsMore()
    {
        // 20 triangles: the 12-sided cylinder (44) and the 6-sided one (20) save nothing
        var (vertices, triangles) = Prism(6, 0.1, 0.5);

        var gated = ProxyFitter.Fit(vertices, triangles, new ProxySettings());
        var plain = ProxyFitter.Fit(vertices, triangles, new ProxySettings().WithoutGates());

        Assert.That(IsSelf(gated.Levels[0]) && IsSelf(gated.Levels[1]), "L1 and L2 stay the template");
        Assert.That(gated.Errors[0], Is.EqualTo(0.0));
        Assert.That(plain.Levels.Any(IsSelf), Is.False, "without gates every level is a stand-in");
    }

    [Test]
    public void EveryLevel_PassesItsGates_OrStaysTheTemplate()
    {
        var settings = new ProxySettings();
        // a U-shaped bracket of three slabs, with 16-sided studs on it: heavy enough for stand-ins to pay off
        var vertices = new List<Vec3>();
        var triangles = new List<int>();
        void Add((Vec3[] Vertices, int[] Triangles) mesh, Func<Vec3, Vec3> place)
        {
            var offset = vertices.Count;
            vertices.AddRange(mesh.Vertices.Select(place));
            triangles.AddRange(mesh.Triangles.Select(index => offset + index));
        }
        var slab = Prism(4, Math.Sqrt(0.5), 1.0);
        Add(slab, v => new Vec3(v.X * 1.0, v.Y * 0.4, v.Z * 0.05));
        Add(slab, v => new Vec3(v.X * 0.05 - 0.5, v.Y * 0.4, v.Z * 0.5 + 0.25));
        Add(slab, v => new Vec3(v.X * 0.05 + 0.5, v.Y * 0.4, v.Z * 0.5 + 0.25));
        for (var stud = 0; stud < 4; stud++)
        {
            var x = -0.3 + 0.2 * stud;
            Add(Prism(16, 0.03, 0.1), v => new Vec3(v.X + x, v.Y, v.Z + 0.07));
        }

        var ladder = ProxyFitter.Fit(vertices.ToArray(), triangles.ToArray(), settings);

        var sawStandIn = false;
        for (var level = 0; level < ProxyFitter.FittedLevels; level++)
        {
            if (IsSelf(ladder.Levels[level]))
            {
                Assert.That(sawStandIn, Is.False, $"L{level + 1} goes back to the template after a stand-in");
                continue;
            }
            sawStandIn = true;
            var quality = ProxyQuality.Measure(vertices.ToArray(), triangles.ToArray(), ladder.Obb, ladder.Levels[level], level, settings);
            Assert.That(quality.Passes(level, settings), $"L{level + 1}: {quality}");
        }
        Assert.That(ladder.Errors, Is.Ordered);
    }

    [TestCase(32)]
    [TestCase(10)]
    public void OpenTube_IsAFullCylinderForTheHlod(int sides)
    {
        // a shell course without ends, as a vessel's: the fit keeps its bore open, the HLOD wants it closed. Ten sides leave
        // some of the sixteen directions the round test looks in without a corner.
        var (prism, _) = Prism(sides, 0.5, 1.0);
        var triangles = new List<int>();
        for (var k = 0; k < sides; k++)
        {
            int b0 = k, b1 = (k + 1) % sides, t1 = sides + (k + 1) % sides, t0 = sides + k;
            triangles.AddRange([b0, b1, t1, b0, t1, t0]);
        }
        var settings = new ProxySettings();
        var obb = new Affine(Mat3.Diagonal(new Vec3(1.0, 1.0, 1.0)), Vec3.Zero);
        var slabs = new[] { new ProxyPart(ProxyPartKind.Box, new Affine(Mat3.Diagonal(new Vec3(0.06, 0.9, 1.0)), new Vec3(0.47, 0, 0))) };

        var solids = ProxyFitter.HlodSolids(prism, triangles.ToArray(), obb, slabs, settings);

        Assert.That(solids, Is.Not.Null);
        Assert.That(solids!.Select(part => part.Kind), Is.EqualTo(new[] { ProxyPartKind.Cylinder }));
        Assert.That(solids[0].Matrix.Linear.Column(2).Length, Is.EqualTo(1.0).Within(1e-9), "along the tube's axis");
    }

    [Test]
    public void DishedHead_IsACylinderForTheHlod_NotACrossOfBoxes()
    {
        // a shallow dome on z = 0, 2 m across and 0.4 m high
        var vertices = new List<Vec3> { new(0, 0, 0.4) };
        const int sides = 24, rings = 4;
        for (var ring = 1; ring <= rings; ring++)
        {
            var r = (double)ring / rings;
            for (var k = 0; k < sides; k++)
            {
                var theta = 2.0 * Math.PI * k / sides;
                vertices.Add(new Vec3(r * Math.Cos(theta), r * Math.Sin(theta), 0.4 * (1.0 - r * r)));
            }
        }
        var triangles = new List<int>();
        for (var k = 0; k < sides; k++)
            triangles.AddRange([0, 1 + k, 1 + (k + 1) % sides]);
        for (var ring = 1; ring < rings; ring++)
        for (var k = 0; k < sides; k++)
        {
            int a = 1 + (ring - 1) * sides + k, b = 1 + (ring - 1) * sides + (k + 1) % sides, c = a + sides, d = b + sides;
            triangles.AddRange([a, c, d, a, d, b]);
        }
        var settings = new ProxySettings();
        var obb = new Affine(Mat3.Diagonal(new Vec3(2.0, 2.0, 0.4)), new Vec3(0, 0, 0.2));
        var cross = new[]
        {
            new ProxyPart(ProxyPartKind.Box, new Affine(Mat3.Diagonal(new Vec3(2.0, 0.6, 0.2)), new Vec3(0, 0, 0.1))),
            new ProxyPart(ProxyPartKind.Box, new Affine(Mat3.Diagonal(new Vec3(0.6, 2.0, 0.2)), new Vec3(0, 0, 0.1))),
        };

        var solids = ProxyFitter.HlodSolids(vertices.ToArray(), triangles.ToArray(), obb, cross, settings);

        Assert.That(solids!.Select(part => part.Kind), Is.EqualTo(new[] { ProxyPartKind.Cylinder }));
    }

    [Test]
    public void Box_HasNoRoundSolid()
    {
        var (vertices, triangles) = Prism(4, Math.Sqrt(0.5), 1.0);
        var obb = new Affine(Mat3.Diagonal(new Vec3(1.0, 1.0, 1.0)), Vec3.Zero);

        Assert.That(ProxyFitter.RoundSolid(vertices, triangles, obb, out _), Is.Null);
    }

    [Test]
    public void Angle_BecomesOneProfilePrism()
    {
        // an L-shaped extrusion, its walls split along the length: 104 triangles
        (double X, double Y)[] outline = [(0.1, 0.1), (0.1, 0.6), (0, 0.6), (0, 0), (1, 0), (1, 0.1)];
        const int segments = 8;
        var n = outline.Length;
        var vertices = new List<Vec3>();
        for (var ring = 0; ring <= segments; ring++)
            vertices.AddRange(outline.Select(p => new Vec3(p.X, p.Y, 2.0 * ring / segments)));
        var triangles = new List<int>();
        for (var ring = 0; ring < segments; ring++)
        for (var k = 0; k < n; k++)
        {
            int a = ring * n + k, b = ring * n + (k + 1) % n, c = a + n, d = b + n;
            triangles.AddRange([a, b, d, a, d, c]);
        }
        // the outline is a fan from its inner corner
        var top = segments * n;
        for (var k = 1; k < n - 1; k++)
            triangles.AddRange([0, k + 1, k, top, top + k, top + k + 1]);
        var settings = new ProxySettings();

        var ladder = ProxyFitter.Fit(vertices.ToArray(), triangles.ToArray(), settings);
        var plain = ProxyFitter.Fit(vertices.ToArray(), triangles.ToArray(), settings with { ProfileStandIns = false });

        Assert.That(ladder.Levels[0].Select(part => part.KindName), Is.EqualTo(new[] { "t-deform-prism-6" }));
        var quality = ProxyQuality.Measure(vertices.ToArray(), triangles.ToArray(), ladder.Obb, ladder.Levels[0], 0, settings);
        Assert.That(quality.Triangles, Is.EqualTo(20));
        Assert.That(quality.MeanSilhouette, Is.GreaterThan(0.95));
        Assert.That(quality.Size, Is.LessThan(0.02));
        Assert.That(ladder.Errors[0], Is.LessThan(0.02));
        // the variant stays inside the canonical mesh's bounds, which the instance's bounds come from
        var variant = ladder.Levels[0][0].Variant!;
        var (low, high) = Deform.DeformableTemplates.CanonicalBounds("prism", 6);
        foreach (var v in Deform.DeformableTemplates.Deform("prism", 6, variant.Variant))
        {
            Assert.That(v.X, Is.InRange(low.X - 1e-6, high.X + 1e-6));
            Assert.That(v.Y, Is.InRange(low.Y - 1e-6, high.Y + 1e-6));
            Assert.That(v.Z, Is.InRange(-0.5 - 1e-6, 0.5 + 1e-6));
        }
        Assert.That(plain.Levels.SelectMany(level => level).Any(part => part.Kind == ProxyPartKind.Deform), Is.False);
    }

    private static void AddBox(List<Vec3> vertices, List<int> triangles, Vec3 low, Vec3 high)
    {
        var offset = vertices.Count;
        for (var i = 0; i < 8; i++)
            vertices.Add(new Vec3((i & 1) == 0 ? low.X : high.X, (i & 2) == 0 ? low.Y : high.Y, (i & 4) == 0 ? low.Z : high.Z));
        int[] cube = [0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6, 0, 1, 5, 0, 5, 4, 2, 6, 7, 2, 7, 3, 0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5];
        triangles.AddRange(cube.Select(index => offset + index));
    }

    /// <summary>A 4 x 3 m plate 0.02 m thick; with <paramref name="opening"/> a hole of half its area (four boxes around it).</summary>
    private static (Vec3[] Vertices, int[] Triangles) Plate(bool opening)
    {
        var vertices = new List<Vec3>();
        var triangles = new List<int>();
        const double t = 0.01;
        if (!opening)
        {
            AddBox(vertices, triangles, new Vec3(-2, -1.5, -t), new Vec3(2, 1.5, t));
            return (vertices.ToArray(), triangles.ToArray());
        }
        // the hole is 2.83 x 2.12 m: half of the plate
        AddBox(vertices, triangles, new Vec3(-2, -1.5, -t), new Vec3(2, -1.06, t));
        AddBox(vertices, triangles, new Vec3(-2, 1.06, -t), new Vec3(2, 1.5, t));
        AddBox(vertices, triangles, new Vec3(-2, -1.06, -t), new Vec3(-1.415, 1.06, t));
        AddBox(vertices, triangles, new Vec3(1.415, -1.06, -t), new Vec3(2, 1.06, t));
        return (vertices.ToArray(), triangles.ToArray());
    }

    private static bool HasPlane(ProxyLadder ladder, ProxySettings settings) =>
        Enumerable.Range(0, ProxyFitter.FittedLevels).Any(level => ProxyQuality.IsPlane(ladder.Levels[level], level, settings));

    /// <summary>A 10 x 10 m plate 0.02 m thick made of 0.5 m cells, with a round opening of radius 2.1 m (0.15 of the diagonal; 14 % of the area).</summary>
    private static (Vec3[] Vertices, int[] Triangles) PlateWithRoundOpening()
    {
        var vertices = new List<Vec3>();
        var triangles = new List<int>();
        for (var i = 0; i < 20; i++)
        {
            for (var j = 0; j < 20; j++)
            {
                double x = -5 + i * 0.5, y = -5 + j * 0.5;
                if (Math.Sqrt((x + 0.25) * (x + 0.25) + (y + 0.25) * (y + 0.25)) < 2.1)
                    continue;
                AddBox(vertices, triangles, new Vec3(x, y, -0.01), new Vec3(x + 0.5, y + 0.5, 0.01));
            }
        }
        return (vertices.ToArray(), triangles.ToArray());
    }

    [Test]
    public void PlaneMaxGap_RefusesAPlaneOverALargeOpening_WhateverItsShareOfTheArea()
    {
        var settings = new ProxySettings { MaxAdded = 0.0, MinSilhouette = [0.0, 0.0, 0.0], MaxCostRatio = 0.0, PlaneMinFill = 0.8 };
        var (vertices, triangles) = PlateWithRoundOpening();
        var (solidVertices, solidTriangles) = Plate(opening: false);

        var open = ProxyFitter.Fit(vertices, triangles, settings);
        var tight = ProxyFitter.Fit(vertices, triangles, settings with { PlaneMaxGap = 0.05 });
        var loose = ProxyFitter.Fit(vertices, triangles, settings with { PlaneMaxGap = 0.2 });
        var solid = ProxyFitter.Fit(solidVertices, solidTriangles, settings with { PlaneMaxGap = 0.05 });

        Assert.That(ProxyQuality.FaceFill(vertices, triangles, open.Obb, null, 0, settings), Is.GreaterThan(0.8), "the fill gate alone passes it");
        var gap = ProxyQuality.FaceGap(vertices, triangles, open.Obb, null, 0, settings) / ProxyQuality.Diagonal(vertices, triangles);
        Assert.That(gap, Is.InRange(0.10, 0.18), "the largest empty disc is about the opening's radius");
        Assert.That(HasPlane(open, settings), "the fill gate keeps the plane");
        Assert.That(HasPlane(tight, settings), Is.False, "gap 0.05 refuses it");
        Assert.That(HasPlane(loose, settings), "gap 0.2 keeps it");
        Assert.That(HasPlane(solid, settings), "a solid plate stays a plane");
        Assert.That(ProxyQuality.FaceGap(solidVertices, solidTriangles, solid.Obb, null, 0, settings), Is.LessThan(0.2));
    }

    [Test]
    public void PlaneMinFill_RefusesAPlaneOverAnOpening_AndKeepsOneOverASolidPlate()
    {
        // the stand-in's silhouette is not what this test is about: only the plane gate is
        var settings = new ProxySettings { MaxAdded = 0.0, MinSilhouette = [0.0, 0.0, 0.0], MaxCostRatio = 0.0 };
        var (frameVertices, frameTriangles) = Plate(opening: true);
        var (solidVertices, solidTriangles) = Plate(opening: false);

        var framePlain = ProxyFitter.Fit(frameVertices, frameTriangles, settings);
        var frameGated = ProxyFitter.Fit(frameVertices, frameTriangles, settings with { PlaneMinFill = 0.8 });
        var solidGated = ProxyFitter.Fit(solidVertices, solidTriangles, settings with { PlaneMinFill = 0.8 });

        Assert.That(HasPlane(framePlain, settings), "without the gate the plate with an opening is drawn as a plane");
        Assert.That(HasPlane(frameGated, settings with { PlaneMinFill = 0.8 }), Is.False, "the plane would close the opening");
        Assert.That(HasPlane(solidGated, settings), "a solid plate stays a plane");
        Assert.That(
            ProxyQuality.FaceFill(frameVertices, frameTriangles, frameGated.Obb, null, 0, settings),
            Is.InRange(0.45, 0.6),
            "the template covers about half of its face"
        );
        Assert.That(ProxyQuality.FaceFill(solidVertices, solidTriangles, solidGated.Obb, null, 0, settings), Is.GreaterThan(0.95));
    }

    [Test]
    public void HasGates_IsTrueWhenAnyFillOrGapOptionIsSet()
    {
        var none = new ProxySettings { MaxCostRatio = 0.0, MaxSizeError = 0.0, MinSilhouette = [0.0, 0.0, 0.0] };
        Assert.That(none.HasGates, Is.False);
        Assert.That((none with { PlaneMinFill = 0.8 }).HasGates, Is.True);
        Assert.That((none with { PlaneMaxGap = 0.05 }).HasGates, Is.True);
        Assert.That((none with { PrismMinFill = 0.5 }).HasGates, Is.True);
        Assert.That((none with { PlaneMinFill = 0.8, PlaneMaxGap = 0.05, PrismMinFill = 0.5 }).WithoutGates().HasGates, Is.False);
    }

    [Test]
    public void PrismGapTooLarge_RefusesAPrismOverARoundOpening()
    {
        var (vertices, triangles) = PlateWithRoundOpening();
        var (solidVertices, solidTriangles) = Plate(opening: false);
        var candidates = ShapeFits.Candidates(vertices, triangles, variantsOnly: true).Where(c => c.Variant != null).ToList();
        var solidCandidate = ShapeFits.Candidates(solidVertices, solidTriangles, variantsOnly: true).FirstOrDefault(c => c.Variant != null);
        Assert.That(candidates, Is.Not.Empty, "the plate has a profile prism fit");
        Assert.That(solidCandidate, Is.Not.Null, "the solid plate has a profile prism fit");

        // the prism of the outer outline: the candidate with the largest footprint
        var outer = candidates.OrderBy(c => ProxyFitter.PrismGapTooLarge(vertices, triangles, c, 0.05) ? 0 : 1).First();
        Assert.That(ProxyFitter.PrismGapTooLarge(vertices, triangles, outer, 0.05), Is.True, "gap 0.05 refuses it");
        Assert.That(ProxyFitter.PrismGapTooLarge(vertices, triangles, outer, 0.2), Is.False, "gap 0.2 keeps it");
        Assert.That(ProxyFitter.PrismGapTooLarge(solidVertices, solidTriangles, solidCandidate!, 0.05), Is.False, "a solid plate's prism stays");
    }

    [Test]
    public void PrismGapTooLarge_RefusesAnEdgeOnSlabOverAPlateWithAnOpening()
    {
        // 10 x 10 m plate, 0.02 m thick, round opening: the 12-tri slab with u = thickness (z), w = x, extruded along y
        var (vertices, triangles) = PlateWithRoundOpening();
        var slab = Slab(new Vec3(0, 0, 1), 0.02, new Vec3(1, 0, 0), 10.0, new Vec3(0, 1, 0), 10.0);

        Assert.That(ProxyFitter.PrismGapTooLarge(vertices, triangles, slab, 0.05), Is.True, "seen along the thinnest extent the opening is empty");
        Assert.That(ProxyFitter.PrismGapTooLarge(vertices, triangles, slab, 0.2), Is.False, "gap 0.2 keeps it");

        // the old projection (along the extrusion axis y, plate edge-on) sees no gap at all: the old test returned false
        var oldGap = ProxyQuality.ProjectedGap(vertices, triangles, new Vec3(0, 0, 0), new Vec3(0, 0, 0.02), new Vec3(10, 0, 0), slab.Vertices, slab.Triangles);
        Assert.That(oldGap, Is.LessThan(0.05 * ProxyQuality.Diagonal(vertices, triangles)), "before the change: not refused");
    }

    [Test]
    public void PrismGap_OfAPrismExtrudedThroughTheThickness_IsTheOldProjectionsValue()
    {
        var (vertices, triangles) = PlateWithRoundOpening();
        // u = x, w = y, extruded along z (the thinnest extent): the axis is already the thinnest
        var prism = Slab(new Vec3(1, 0, 0), 10.0, new Vec3(0, 1, 0), 10.0, new Vec3(0, 0, 1), 0.02);

        var gap = ProxyFitter.PrismGap(vertices, triangles, prism);
        var oldGap = ProxyQuality.ProjectedGap(vertices, triangles, new Vec3(0, 0, 0), new Vec3(10, 0, 0), new Vec3(0, 10, 0), prism.Vertices, prism.Triangles);

        Assert.That(oldGap, Is.GreaterThan(0.0));
        Assert.That(gap, Is.EqualTo(oldGap));
    }

    [Test]
    public void PrismMaxGap_TakesPrecedenceOverPlaneMaxGap_ForPrismsOnly()
    {
        var none = new ProxySettings { MaxAdded = 0.0, MinSilhouette = [0.0, 0.0, 0.0], MaxCostRatio = 0.0 };
        Assert.That(none.PrismGapLimit, Is.EqualTo(0.0), "neither set: the prism gap test is off");
        Assert.That((none with { PlaneMaxGap = 0.2 }).PrismGapLimit, Is.EqualTo(0.2), "plane gap is the prism default");
        Assert.That((none with { PlaneMaxGap = 0.2, PrismMaxGap = 0.05 }).PrismGapLimit, Is.EqualTo(0.05));
        Assert.That((none with { PrismMaxGap = 0.05 }).PrismGapLimit, Is.EqualTo(0.05));
        Assert.That((none with { PrismMaxGap = 0.05 }).HasGates, Is.True);
        Assert.That((none with { PrismMaxGap = 0.05 }).WithoutGates().PrismGapLimit, Is.EqualTo(0.0));

        var (vertices, triangles) = Plate(opening: true);
        var gated = none;
        bool HasPrism(ProxySettings settings) => ProxyFitter.Fit(vertices, triangles, settings).Levels.SelectMany(level => level).Any(part => part.Kind == ProxyPartKind.Deform);
        Assert.That(HasPrism(gated), "no gap option: the plate with an opening is drawn as a prism");
        Assert.That(HasPrism(gated with { PlaneMaxGap = 0.4 }), "loose plane gap keeps the prism");
        Assert.That(HasPrism(gated with { PlaneMaxGap = 0.05 }), Is.False, "plane gap 0.05 refuses it");
        Assert.That(HasPrism(gated with { PlaneMaxGap = 0.4, PrismMaxGap = 0.05 }), Is.False, "the prism gap overrides the loose plane gap");
        Assert.That(HasPrism(gated with { PlaneMaxGap = 0.05, PrismMaxGap = 0.4 }), "a loose prism gap overrides the tight plane gap");
        Assert.That(HasPrism(gated with { PrismMaxGap = 0.05 }), Is.False, "the prism gap alone gates prisms");
    }

    /// <summary>A hand-made 12-triangle box candidate; frame columns u, w, n (unit directions) scaled by their lengths, centred on the origin.</summary>
    private static ShapeFit Slab(Vec3 u, double lengthU, Vec3 w, double lengthW, Vec3 n, double lengthN)
    {
        var frame = new Affine(Mat3.FromColumns(u * lengthU, w * lengthW, n * lengthN), Vec3.Zero);
        var vertices = new List<Vec3>();
        var triangles = new List<int>();
        AddBox(vertices, triangles, new Vec3(-0.5, -0.5, -0.5), new Vec3(0.5, 0.5, 0.5));
        var corners = vertices.Select(frame.Apply).ToArray();
        var fit = new Deform.DeformFit("prism", 4, 2, "t-deform-prism-4", frame, new double[32], "test", 0.0, false);
        return new ShapeFit(ShapeKind.Profile, true, 2, 4, corners, triangles.ToArray()) { Variant = fit };
    }

    [Test]
    public void FinerStandInCopyable_RefusesAPlaneOverAnOpening_AndKeepsAnOpenFit()
    {
        var settings = new ProxySettings { MaxAdded = 0.0, MinSilhouette = [0.0, 0.0, 0.0], MaxCostRatio = 0.0, PlaneMinFill = 0.8 };
        var (vertices, triangles) = PlateWithRoundOpening();
        var open = ProxyFitter.Fit(vertices, triangles, settings);
        var planeLevel = Enumerable.Range(0, ProxyFitter.FittedLevels).First(level => ProxyQuality.IsPlane(open.Levels[level], level, settings));
        var plane = open.Levels[planeLevel];
        ProxyPart[][] levels = [plane, plane, plane];
        var tight = settings with { PlaneMaxGap = 0.05 };
        var loose = settings with { PlaneMaxGap = 0.2 };
        var level = Math.Max(planeLevel, 1);
        Assert.That(ProxyQuality.IsPlane(plane, level, settings), "the copied part is a plane at the coarser level");

        ProxyGateStats.Reset();
        Assert.That(ProxyFitter.FinerStandInCopyable(vertices, triangles, open.Obb, levels, level, loose), Is.True);
        Assert.That(ProxyFitter.FinerStandInCopyable(vertices, triangles, open.Obb, levels, level, tight), Is.False, "the gap gate refuses the copy");
        Assert.That(ProxyGateStats.CopiesRefusedAt(level), Is.EqualTo(1));
        Assert.That(ProxyGateStats.Summary(tight), Does.Contain("copies refused"));
        ProxyGateStats.Reset();
    }

    [Test]
    public void FillOptionsOff_LeaveTheLadderUnchanged()
    {
        var (vertices, triangles) = Plate(opening: true);
        var settings = new ProxySettings { MaxAdded = 0.0, MinSilhouette = [0.0, 0.0, 0.0], MaxCostRatio = 0.0 };

        var today = ProxyFitter.Fit(vertices, triangles, settings);
        var off = ProxyFitter.Fit(vertices, triangles, settings with { PlaneMinFill = 0.0, PrismMinFill = 0.0 });

        for (var level = 0; level < ProxyFitter.FittedLevels; level++)
        {
            Assert.That(off.Levels[level].Select(part => part.Kind), Is.EqualTo(today.Levels[level].Select(part => part.Kind)));
            Assert.That(
                off.Levels[level].SelectMany(part => part.Matrix.RowVector12()),
                Is.EqualTo(today.Levels[level].SelectMany(part => part.Matrix.RowVector12()))
            );
        }
        Assert.That(off.Errors, Is.EqualTo(today.Errors));
    }

    [Test]
    public void PrismMinFill_RejectsAPrismOverAnOpening()
    {
        // the outline of a plate with a hole is its outer edge: a prism over it fills the hole
        var settings = new ProxySettings { MaxAdded = 0.0, MinSilhouette = [0.0, 0.0, 0.0], MaxCostRatio = 0.0 };
        var (vertices, triangles) = Plate(opening: true);
        bool HasPrism(ProxyLadder ladder) => ladder.Levels.SelectMany(level => level).Any(part => part.Kind == ProxyPartKind.Deform);

        var off = ProxyFitter.Fit(vertices, triangles, settings);
        var gated = ProxyFitter.Fit(vertices, triangles, settings with { PrismMinFill = 0.8 });

        Assert.That(HasPrism(off), "without the gate the plate with an opening is drawn as a prism");
        Assert.That(HasPrism(gated), Is.False, "half of the prism's outline is empty");
    }

    [Test]
    public void PrismMinFill_RejectsAPrismThatOutgrowsTheTemplate()
    {
        var (vertices, triangles) = Plate(opening: false);
        var bigger = vertices.Select(v => new Vec3(v.X * 1.5, v.Y, v.Z)).ToArray();
        var candidate = ShapeFits.Candidates(bigger, triangles, variantsOnly: true).FirstOrDefault(c => c.Variant != null);
        Assert.That(candidate, Is.Not.Null, "the plate has a profile prism fit");

        Assert.That(ProxyFitter.PrismTooLoose(vertices, triangles, candidate!, 0.5), Is.True, "outline 1.5 x wider than the template");
        Assert.That(ProxyFitter.PrismTooLoose(bigger, triangles, candidate!, 0.5), Is.False, "the same prism over its own template");
    }

    [Test]
    public void PrismMinFill_KeepsASolidAngle()
    {
        (double X, double Y)[] outline = [(0.1, 0.1), (0.1, 0.6), (0, 0.6), (0, 0), (1, 0), (1, 0.1)];
        const int segments = 8;
        var n = outline.Length;
        var vertices = new List<Vec3>();
        for (var ring = 0; ring <= segments; ring++)
            vertices.AddRange(outline.Select(p => new Vec3(p.X, p.Y, 2.0 * ring / segments)));
        var triangles = new List<int>();
        for (var ring = 0; ring < segments; ring++)
        for (var k = 0; k < n; k++)
        {
            int a = ring * n + k, b = ring * n + (k + 1) % n, c = a + n, d = b + n;
            triangles.AddRange([a, b, d, a, d, c]);
        }
        var top = segments * n;
        for (var k = 1; k < n - 1; k++)
            triangles.AddRange([0, k + 1, k, top, top + k, top + k + 1]);

        var ladder = ProxyFitter.Fit(vertices.ToArray(), triangles.ToArray(), new ProxySettings { PrismMinFill = 0.5 });

        Assert.That(ladder.Levels[0].Select(part => part.KindName), Is.EqualTo(new[] { "t-deform-prism-6" }));
    }
}
