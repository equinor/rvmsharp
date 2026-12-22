namespace CadRevealRvmProvider.Tests.Primitives.Instancing;

using System.Numerics;
using CadRevealComposer.Utils;
using Operations;
using RvmSharp.Operations;
using RvmSharp.Primitives;
using Utils;

[TestFixture]
public class RvmFacetGroupMatcherTests
{
    [Test]
    public void TransformVertexDataNormalizesNormalsAndPreservesZeroNormals()
    {
        var sourceNormal = new Vector3(1, 1, 0);
        RvmFacetGroup.RvmContour[] contours =
        [
            new([Vector3.One, Vector3.Zero], [sourceNormal, Vector3.Zero]),
            new([Vector3.UnitX, Vector3.UnitY], [sourceNormal]),
        ];
        var group = new RvmFacetGroup(
            1,
            Matrix4x4.Identity,
            new RvmBoundingBox(Vector3.Zero, Vector3.One),
            [new RvmFacetGroup.RvmPolygon(contours)]
        );

        var transformed = group.TransformVertexData(Matrix4x4.CreateScale(2, 3, 4));
        var result = transformed.Polygons[0].Contours[0];

        var expectedNormal = Vector3.Normalize(new Vector3(1f / 2, 1f / 3, 0));
        Assert.That(Vector3.Distance(result.Normals[0], expectedNormal), Is.LessThan(0.00001f));
        Assert.That(result.Normals[0].Length(), Is.EqualTo(1).Within(0.00001f));
        Assert.That(result.Positions[0], Is.EqualTo(new Vector3(2, 3, 4)));
        Assert.That(result.Normals[1], Is.EqualTo(Vector3.Zero));
        var shared = transformed.Polygons[0].Contours[1];
        Assert.That(shared.Normals, Has.Count.EqualTo(1));
        Assert.That(shared.Normals[0], Is.EqualTo(result.Normals[0]));
        Assert.That(shared.Positions[1], Is.EqualTo(new Vector3(0, 3, 0)));
        Assert.That(contours[0].Normals[0], Is.EqualTo(sourceNormal));
    }

    [Test]
    public void GetTransform()
    {
        var isMatch = AlgebraUtils.GetTransform(
            Vector3.UnitX,
            Vector3.UnitY,
            Vector3.UnitZ,
            Vector3.One,
            Vector3.UnitX,
            Vector3.UnitY,
            Vector3.UnitZ,
            Vector3.One,
            out var transform
        );

        Assert.That(isMatch, Is.True, "Could not match.");
        Assert.That(Matrix4x4.Identity, Is.EqualTo(transform));
    }

    [Test]
    public void MatchRotation()
    {
        var r = new Random(0);
        for (int i = 0; i < 1000; i++)
        {
            var meshA = TestSampleLoader.LoadTestJson<RvmFacetGroup>("simple_group.json");

            var eulers = RandomVector(r, 0, MathF.PI);
            var scale = RandomVector(r, 0.1f, 5.1f);
            var q = Quaternion.CreateFromYawPitchRoll(eulers.X, eulers.Y, eulers.Z);

            var mr = Matrix4x4.CreateFromQuaternion(q);
            var ms = Matrix4x4.CreateScale(scale);
            var mt = Matrix4x4.CreateTranslation(Vector3.Zero);
            var ma = ms * mr * mt;

            var meshB = meshA.TransformVertexData(ma);

            var isMatch = RvmFacetGroupMatcher.Match(meshA, meshB, out Matrix4x4 _);
            Assert.That(isMatch, Is.True, "Could not match.");
        }
    }

    [Test]
    public void RotationPrecisionTest()
    {
        var meshA = TestSampleLoader.LoadTestJson<RvmFacetGroup>("simple_group.json");

        // these parameters fail on low precision in dot product on from-to rotation
        var eulers = new Vector3(3.044467f, 2.8217556f, 1.6506897f);
        var scale = new Vector3(2.1362286f, 4.620028f, 3.2072587f);

        var position = new Vector3(0, 0, 0);
        var q = Quaternion.CreateFromYawPitchRoll(eulers.X, eulers.Y, eulers.Z);

        var mr = Matrix4x4.CreateFromQuaternion(q);
        var ms = Matrix4x4.CreateScale(scale);
        var mt = Matrix4x4.CreateTranslation(position);
        var ma = ms * mr * mt;

        var meshB = meshA.TransformVertexData(ma);

        var isMatch = RvmFacetGroupMatcher.Match(meshA, meshB, out Matrix4x4 _);
        Assert.That(isMatch, Is.True, "Could not match.");
    }

    private static Vector3 RandomVector(Random r, float minComponentValue, float maxComponentValue)
    {
        float Rf() => r.NextSingle() * (maxComponentValue - minComponentValue) + minComponentValue;
        return new Vector3(Rf(), Rf(), Rf());
    }
}
