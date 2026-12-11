namespace RvmSharp.XRSlicing.Tests;

using Deform;
using Geometry;
using NUnit.Framework;

[TestFixture]
public class DeformableFitTests
{
    private static readonly Affine Placement = new(RotationZ(0.3) * RotationX(-0.7), new Vec3(4.0, -2.0, 1.5));

    [Test]
    public void FitTemplate_TaperedHexahedron_RoundTripsToItsGeometry()
    {
        var (cube, triangles) = DeformableTemplates.CanonicalMesh("cube");
        // a trapezoid: the top face is narrower in x and shifted in y
        var vertices = cube.Select(v =>
                Placement.Apply(new Vec3(v.X * (v.Z > 0 ? 0.6 : 1.4), v.Y * 0.8 + (v.Z > 0 ? 0.1 : 0.0), v.Z * 2.0))
            )
            .ToArray();

        var fit = DeformableTemplates.FitTemplate(vertices, triangles, new FitSettings());

        Assert.That(fit.Kind, Is.EqualTo("cube"));
        AssertSameGeometry(fit, vertices);
    }

    [Test]
    public void FitTemplate_HexagonalPrism_RoundTripsToItsGeometry()
    {
        var (prism, triangles) = DeformableTemplates.CanonicalMesh("prism", 6, 2);
        var vertices = prism.Select(v => Placement.Apply(new Vec3(v.X * 0.25, v.Y * 0.25, v.Z * 3.0))).ToArray();

        var fit = DeformableTemplates.FitTemplate(vertices, triangles, new FitSettings());

        Assert.That((fit.Kind, fit.Segments, fit.Caps), Is.EqualTo(("prism", 6, 2)));
        AssertSameGeometry(fit, vertices);
    }

    [Test]
    public void FitTemplate_HighSegmentCylinder_CapsToCylinderMaxSides()
    {
        const double radius = 0.4;
        const double height = 2.5;
        var (prism, triangles) = DeformableTemplates.CanonicalMesh("prism", 45, 2);
        var vertices = prism.Select(v => Placement.Apply(new Vec3(v.X * radius, v.Y * radius, v.Z * height))).ToArray();

        var fit = DeformableTemplates.FitTemplate(vertices, triangles, new FitSettings { CylinderMaxSides = 12 });

        Assert.That((fit.Kind, fit.Segments, fit.Caps, fit.TemplateId), Is.EqualTo(("prism", 12, 2, "t-deform-prism-12")));
        Assert.That(fit.Error, Is.LessThan(1e-5));
        Assert.That(fit.Variant[30], Is.EqualTo(1.0)); // smooth normals preserved from 45-sided source
        Assert.That(fit.Variant[31], Is.EqualTo(DeformableTemplates.ModeEllipse));
        var deformed = DeformableTemplates.Deform(fit.Kind, fit.Segments, fit.Variant).Select(fit.Frame.Apply).ToArray();
        Assert.That(deformed.Length, Is.EqualTo(24));
        var inv = Placement.Linear.Inverse();
        foreach (var p in deformed)
        {
            var local = inv.Transform(p - Placement.Translation);
            Assert.That(Math.Sqrt(local.X * local.X + local.Y * local.Y), Is.EqualTo(radius).Within(1e-5));
            Assert.That(Math.Abs(local.Z), Is.EqualTo(0.5 * height).Within(1e-5));
        }
    }

    [Test]
    public void FitTemplate_HighSegmentPipe_CapsToCylinderMaxSides()
    {
        var (pipe, triangles) = DeformableTemplates.CanonicalMesh("prism", 45, 0);
        var vertices = pipe.Select(v => Placement.Apply(new Vec3(v.X * 0.3, v.Y * 0.3, v.Z * 1.8))).ToArray();

        var fit = DeformableTemplates.FitTemplate(vertices, triangles, new FitSettings { CylinderMaxSides = 12 });

        Assert.That((fit.Kind, fit.Segments, fit.Caps, fit.TemplateId), Is.EqualTo(("prism", 12, 0, "t-deform-pipe-12")));
        Assert.That(fit.Error, Is.LessThan(1e-5));
        Assert.That(fit.Variant[30], Is.EqualTo(1.0));
        var (_, outTris) = DeformableTemplates.CanonicalMesh(fit.Kind, fit.Segments, fit.Caps);
        Assert.That(outTris.Length / 3, Is.EqualTo(24));
    }

    [Test]
    public void FitTemplate_NonCircularProfile_NotCappedByCylinderMaxSides()
    {
        // 6-vertex L-shaped profile (star-shaped from vertex 0): must stay ModeProfile at 6 sides even with CylinderMaxSides = 5.
        var ring = new[]
        {
            new Vec3(0.0, 0.0, 0.0),
            new Vec3(1.0, 0.0, 0.0),
            new Vec3(1.0, 0.2, 0.0),
            new Vec3(0.2, 0.2, 0.0),
            new Vec3(0.2, 1.0, 0.0),
            new Vec3(0.0, 1.0, 0.0),
        };
        var n = ring.Length;
        var (_, triangles) = DeformableTemplates.CanonicalMesh("prism", n, 2);
        var vertices = new Vec3[2 * n];
        for (var k = 0; k < n; k++)
        {
            vertices[k] = Placement.Apply(new Vec3(ring[k].X, ring[k].Y, -0.5));
            vertices[n + k] = Placement.Apply(new Vec3(ring[k].X, ring[k].Y, 0.5));
        }

        var fit = DeformableTemplates.FitTemplate(vertices, triangles, new FitSettings { CylinderMaxSides = 5 });

        Assert.That(fit.Variant[31], Is.EqualTo(DeformableTemplates.ModeProfile));
        Assert.That(fit.Segments, Is.EqualTo(6));
        AssertSameGeometry(fit, vertices);
    }

    [Test]
    public void FitTemplate_EllipseCylinderIds_AssignsCylIdsToEllipseAndKeepsPrismIdsForProfile()
    {
        var settings = new FitSettings { CylinderMaxSides = 12, EllipseCylinderIds = true };

        // 2-cap, 1-cap, 0-cap ellipse fits (including N > 12 capped to 12) get cyl / cyl1 / tube IDs.
        foreach (var (sourceN, caps, expectedId) in new[]
        {
            (45, 2, "t-deform-cyl-12"),
            (10, 1, "t-deform-cyl1-10"),
            (45, 0, "t-deform-tube-12"),
        })
        {
            var (mesh, tris) = DeformableTemplates.CanonicalMesh("prism", sourceN, caps);
            var verts = mesh.Select(v => Placement.Apply(new Vec3(v.X * 0.3, v.Y * 0.3, v.Z * 2.0))).ToArray();
            var fit = DeformableTemplates.FitTemplate(verts, tris, settings);

            Assert.That(fit.Variant[31], Is.EqualTo(DeformableTemplates.ModeEllipse));
            Assert.That(fit.TemplateId, Is.EqualTo(expectedId));
            var parsedCyl = DeformableTemplates.ParseTemplateId(fit.TemplateId);
            var parsedPrism = DeformableTemplates.ParseTemplateId(DeformableTemplates.PrismTemplateId(fit.Segments, caps));
            Assert.That(parsedCyl, Is.EqualTo(parsedPrism));
            var (cylVerts, cylTris) = DeformableTemplates.CanonicalMesh(parsedCyl!.Value.Kind, parsedCyl.Value.Segments, parsedCyl.Value.Caps);
            var (prismVerts, prismTris) = DeformableTemplates.CanonicalMesh(parsedPrism!.Value.Kind, parsedPrism.Value.Segments, parsedPrism.Value.Caps);
            Assert.That(cylVerts, Is.EqualTo(prismVerts));
            Assert.That(cylTris, Is.EqualTo(prismTris));
        }

        // Profile-mode fit keeps t-deform-prism-N even with EllipseCylinderIds = true.
        var ring = new[]
        {
            new Vec3(0.0, 0.0, 0.0),
            new Vec3(1.0, 0.0, 0.0),
            new Vec3(1.0, 0.2, 0.0),
            new Vec3(0.2, 0.2, 0.0),
            new Vec3(0.2, 1.0, 0.0),
            new Vec3(0.0, 1.0, 0.0),
        };
        var n = ring.Length;
        var (_, profileTris) = DeformableTemplates.CanonicalMesh("prism", n, 2);
        var profileVerts = new Vec3[2 * n];
        for (var k = 0; k < n; k++)
        {
            profileVerts[k] = Placement.Apply(new Vec3(ring[k].X, ring[k].Y, -0.5));
            profileVerts[n + k] = Placement.Apply(new Vec3(ring[k].X, ring[k].Y, 0.5));
        }

        var profileFit = DeformableTemplates.FitTemplate(profileVerts, profileTris, settings);
        Assert.That(profileFit.Variant[31], Is.EqualTo(DeformableTemplates.ModeProfile));
        Assert.That(profileFit.TemplateId, Is.EqualTo("t-deform-prism-6"));
        AssertSameGeometry(profileFit, profileVerts);
    }

    /// <summary>The fitted variant, deformed like the shader does and placed by the fit's frame, gives every input vertex back.</summary>
    private static void AssertSameGeometry(DeformFit fit, Vec3[] vertices)
    {
        var deformed = DeformableTemplates.Deform(fit.Kind, fit.Segments, fit.Variant).Select(fit.Frame.Apply).ToArray();
        foreach (var vertex in vertices)
            Assert.That(deformed.Min(d => (d - vertex).Length), Is.LessThan(1e-5), $"vertex {vertex}");
        foreach (var vertex in deformed)
            Assert.That(vertices.Min(v => (v - vertex).Length), Is.LessThan(1e-5), $"deformed vertex {vertex}");
    }

    private static Mat3 RotationZ(double angle) =>
        new(Math.Cos(angle), -Math.Sin(angle), 0, Math.Sin(angle), Math.Cos(angle), 0, 0, 0, 1);

    private static Mat3 RotationX(double angle) =>
        new(1, 0, 0, 0, Math.Cos(angle), -Math.Sin(angle), 0, Math.Sin(angle), Math.Cos(angle));
}
