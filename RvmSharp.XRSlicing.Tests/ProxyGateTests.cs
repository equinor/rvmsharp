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
}
