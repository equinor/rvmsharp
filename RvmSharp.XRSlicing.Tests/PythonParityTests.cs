namespace RvmSharp.XRSlicing.Tests;

using Dedup;
using Deform;
using Geometry;
using IO;
using NUnit.Framework;

/// <summary>
/// Reference values come from the Python stages (Deduplicate-Remains-Faster.py mesh_cleanup,
/// deformable_templates._variant_id and format(value, ".9g")), run with Blender's Python.
/// </summary>
[TestFixture]
public class PythonParityTests
{
    [TestCase(0.1, "0.1")]
    [TestCase(1.0 / 3.0, "0.333333333")]
    [TestCase(12345.6789012, "12345.6789")]
    [TestCase(-2.5e-5, "-2.5e-05")]
    [TestCase(1e-10, "1e-10")]
    [TestCase(3.0, "3")]
    [TestCase(123456789012.0, "1.23456789e+11")]
    [TestCase(-0.0, "-0")]
    public void Format_MatchesPythonG9(double value, string expected)
    {
        Assert.That(CompactCsv.Format(value), Is.EqualTo(expected));
    }

    [Test]
    public void Cleanup_WeldsAndOrdersVerticesLikeNumpyUnique()
    {
        Vec3[] vertices =
        [
            new(0.5, -0.25, 0.0),
            new(-0.5, -0.25, 0.0),
            new(-0.5, 0.25, 0.0),
            new(0.5, 0.25, 0.0),
            new(0.50000004, 0.25, 0.0),
            new(-0.5, 0.25, -1.0),
        ];
        int[] triangles = [0, 1, 2, 0, 2, 3, 2, 4, 3, 1, 5, 2];

        var (cleaned, cleanedTriangles) = FeatureExtractor.Cleanup(
            vertices,
            triangles,
            new MatchSettings { MergeDistance = 1e-4, DegenerateDistance = 1e-6 }
        );

        // numpy sorts the cell keys by their raw little-endian bytes, so negative x comes first
        Vec3[] expected =
        [
            new(-0.5, -0.25, 0.0),
            new(-0.5, 0.25, 0.0),
            new(-0.5, 0.25, -1.0),
            new(0.5, -0.25, 0.0),
            new(0.50000002, 0.25, 0.0),
        ];
        Assert.That(cleaned, Has.Length.EqualTo(expected.Length));
        for (var i = 0; i < expected.Length; i++)
            Assert.That((cleaned[i] - expected[i]).Length, Is.LessThan(1e-12), $"vertex {i}");
        Assert.That(cleanedTriangles, Is.EqualTo(new[] { 3, 0, 1, 3, 1, 4, 0, 2, 1 }));
    }

    [TestCase("cube", 4, 2, "v-880dfda4664a0a6fd25f166a40e3e3e2")]
    [TestCase("prism", 12, 0, "v-75ec40b4994ab00836bd7b73a38a1197")]
    public void VariantId_MatchesPython(string kind, int segments, int caps, string expected)
    {
        var variant = Enumerable.Range(0, 32).Select(i => i * 0.125 - 1.0).ToArray();
        Assert.That(DeformableTemplates.VariantId(kind, segments, caps, variant), Is.EqualTo(expected));
    }
}
