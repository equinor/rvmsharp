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
