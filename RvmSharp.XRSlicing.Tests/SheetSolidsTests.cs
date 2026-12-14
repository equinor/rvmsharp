namespace RvmSharp.XRSlicing.Tests;

using Geometry;
using NUnit.Framework;
using Proxy;

/// <summary>A bent sheet's HLOD solids follow the bend (SheetSolids); a flat plate or a beam keeps its plain fit.</summary>
[TestFixture]
public class SheetSolidsTests
{
    /// <summary>A closed ribbon on a circular arc in the xy plane: 4 corners per section, the end sections capped.</summary>
    private static (Vec3[] Vertices, int[] Triangles) Ribbon(double radius, double arcLength, double width, double thickness, int segments)
    {
        var angle = arcLength / radius;
        var vertices = new List<Vec3>();
        for (var s = 0; s <= segments; s++)
        {
            var phi = -0.5 * angle + angle * s / segments;
            Vec3 At(double r, double z) => new(r * Math.Sin(phi), r * Math.Cos(phi) - radius, z);
            vertices.AddRange([At(radius - 0.5 * thickness, -0.5 * width), At(radius + 0.5 * thickness, -0.5 * width), At(radius + 0.5 * thickness, 0.5 * width), At(radius - 0.5 * thickness, 0.5 * width)]);
        }
        var triangles = new List<int>();
        for (var s = 0; s < segments; s++)
        for (var k = 0; k < 4; k++)
        {
            int a = 4 * s + k, b = 4 * s + (k + 1) % 4, c = 4 * (s + 1) + k, d = 4 * (s + 1) + (k + 1) % 4;
            triangles.AddRange([a, b, d, a, d, c]);
        }
        triangles.AddRange([0, 1, 2, 0, 2, 3]);
        triangles.AddRange([4 * segments, 4 * segments + 2, 4 * segments + 1, 4 * segments, 4 * segments + 3, 4 * segments + 2]);
        return (vertices.ToArray(), triangles.ToArray());
    }

    /// <summary>An axis-aligned box mesh (12 triangles) of the given size and centre.</summary>
    private static (Vec3[] Vertices, int[] Triangles) Cuboid(Vec3 size, Vec3 centre)
    {
        var vertices = new Vec3[8];
        for (var i = 0; i < 8; i++)
            vertices[i] = centre + new Vec3(((i & 1) - 0.5) * size.X, (((i >> 1) & 1) - 0.5) * size.Y, (((i >> 2) & 1) - 0.5) * size.Z);
        int[] triangles =
        [
            0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6,
            0, 1, 5, 0, 5, 4, 2, 6, 7, 2, 7, 3,
            0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5,
        ];
        return (vertices, triangles);
    }

    private static Affine ObbOf(Vec3[] vertices)
    {
        var low = vertices.Aggregate(Vec3.Min);
        var high = vertices.Aggregate(Vec3.Max);
        return new Affine(Mat3.Diagonal(high - low), (low + high) * 0.5);
    }

    private static (Vec3[] Vertices, int[] Triangles, Affine Obb, ProxyPart[] Plain) RibbonCase()
    {
        var (vertices, triangles) = Ribbon(4.0, 4.3, 0.42, 0.02, 17);
        var obb = ObbOf(vertices);
        return (vertices, triangles, obb, [new ProxyPart(ProxyPartKind.Box, obb)]);
    }

    private static double DistanceToBox(Vec3 point, Affine box)
    {
        var local = box.Linear.Inverse().Transform(point - box.Translation);
        var size = new[] { box.Linear.Column(0).Length, box.Linear.Column(1).Length, box.Linear.Column(2).Length };
        var sum = 0.0;
        for (var axis = 0; axis < 3; axis++)
        {
            var outside = Math.Max(Math.Abs(local[axis]) - 0.5, 0.0) * size[axis];
            sum += outside * outside;
        }
        return Math.Sqrt(sum);
    }

    [Test]
    public void BentRibbon_GetsThinBoxesThatFollowTheBend()
    {
        var (vertices, triangles, obb, plain) = RibbonCase();
        var settings = new ProxySettings { SheetSolids = true };
        var axis = obb.Linear.Column(0) / obb.Linear.Column(0).Length;
        var (t0, t1) = (-obb.Linear.Column(0).Length * 0.5, obb.Linear.Column(0).Length * 0.5);
        foreach (var n in Enumerable.Range(2, 23))
            TestContext.Out.WriteLine($"r({n}) = {SheetSolids.Slabs(vertices, triangles, obb.Translation, axis, t0, t1, n).Thickness:F4}");

        var boxes = SheetSolids.Fit(vertices, triangles, obb, plain, settings);

        Assert.That(boxes, Is.Not.Null);
        Assert.That(boxes!.Length, Is.InRange(2, 24));
        foreach (var box in boxes)
        {
            var thickness = Math.Min(box.Matrix.Linear.Column(0).Length, Math.Min(box.Matrix.Linear.Column(1).Length, box.Matrix.Linear.Column(2).Length));
            Assert.That(thickness, Is.LessThanOrEqualTo(0.05));
        }
        foreach (var vertex in vertices)
            Assert.That(boxes.Min(box => DistanceToBox(vertex, box.Matrix)), Is.LessThanOrEqualTo(0.03));
    }

    [Test]
    public void FlatPlate_KeepsItsPlainFit()
    {
        var (vertices, triangles) = Cuboid(new Vec3(2.0, 1.0, 0.02), Vec3.Zero);
        var obb = ObbOf(vertices);

        Assert.That(SheetSolids.Fit(vertices, triangles, obb, [new ProxyPart(ProxyPartKind.Box, obb)], new ProxySettings { SheetSolids = true }), Is.Null);
    }

    [Test]
    public void StraightIBeam_KeepsItsPlainFit()
    {
        var parts = new[]
        {
            (Size: new Vec3(3.0, 0.2, 0.02), Centre: new Vec3(0, 0, 0.09)),
            (Size: new Vec3(3.0, 0.2, 0.02), Centre: new Vec3(0, 0, -0.09)),
            (Size: new Vec3(3.0, 0.02, 0.16), Centre: Vec3.Zero),
        };
        var vertices = new List<Vec3>();
        var triangles = new List<int>();
        foreach (var part in parts)
        {
            var mesh = Cuboid(part.Size, part.Centre);
            triangles.AddRange(mesh.Triangles.Select(index => vertices.Count + index));
            vertices.AddRange(mesh.Vertices);
        }
        var plain = parts.Select(part => new ProxyPart(ProxyPartKind.Box, new Affine(Mat3.Diagonal(part.Size), part.Centre))).ToArray();

        Assert.That(SheetSolids.Fit(vertices.ToArray(), triangles.ToArray(), ObbOf(vertices.ToArray()), plain, new ProxySettings { SheetSolids = true }), Is.Null);
    }

    [Test]
    public void OptionOff_HlodSolidsStayThePlainFit_AndOnTakesTheSheetBoxes()
    {
        var (vertices, triangles, obb, plain) = RibbonCase();

        var off = ProxyFitter.HlodSolids(vertices, triangles, obb, plain, new ProxySettings());
        var on = ProxyFitter.HlodSolids(vertices, triangles, obb, plain, new ProxySettings { SheetSolids = true });

        Assert.That(off, Is.SameAs(plain));
        Assert.That(on, Is.Not.SameAs(plain));
        Assert.That(on!.Length, Is.GreaterThan(1));
    }
}
