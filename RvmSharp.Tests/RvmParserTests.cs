namespace RvmSharp.Tests;

using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Numerics;
using NUnit.Framework;
using RvmSharp.Primitives;
using RvmSharp.Tessellation;

[TestFixture]
public class RvmParserTests
{
    [Test]
    public void CanReadBasicRvmFile()
    {
        using var rvmFile = TestFileHelpers.GetTestfile(TestFileHelpers.BasicRvmTestFile);

        var rvm = RvmParser.ReadRvm(rvmFile);

        Assert.That(rvm, Is.Not.Null);
        Assert.That(rvm.Header.Date, Is.EqualTo("Mon Dec 28 16:55:23 2020"));
        Assert.That(rvm.Header.Encoding, Is.EqualTo("Unicode UTF-8"));
        Assert.That(
            rvm.Header.Info,
            Is.EqualTo("AVEVA Everything3D Design Mk2.1.0.25[Z21025-12]  (WINDOWS-NT 6.3)  (25 Feb 2020 : 17:59)")
        );
        Assert.That(rvm.Header.Note, Is.EqualTo("Level 1 to 6"));
        Assert.That(rvm.Header.User, Is.EqualTo("f_pdmsbatch@WS3208"));
        Assert.That(rvm.Header.Version, Is.EqualTo(2));

        rvm.AttachAttributes(TestFileHelpers.BasicTxtAttTestFile);
    }

    private static MemoryStream CreateFacetGroupStream(bool varyingNormals = false)
    {
        var stream = new MemoryStream();

        void WriteUint(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            stream.Write(bytes);
        }

        void WriteFloat(float value) => WriteUint(BitConverter.SingleToUInt32Bits(value));

        void WriteChunk(string name)
        {
            foreach (var character in name)
                WriteUint(character);
            WriteUint(0);
            WriteUint(0);
        }

        WriteChunk("HEAD");
        WriteUint(1);
        for (var field = 0; field < 4; field++)
            WriteUint(0);
        WriteChunk("MODL");
        WriteUint(1);
        WriteUint(0);
        WriteUint(0);
        WriteChunk("CNTB");
        WriteUint(1);
        for (var field = 0; field < 5; field++)
            WriteUint(0);
        WriteChunk("PRIM");
        WriteUint(1);
        WriteUint((uint)RvmPrimitiveKind.FacetGroup);
        foreach (var component in new float[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 })
            WriteFloat(component);
        for (var component = 0; component < 6; component++)
            WriteFloat(0);

        int[][] polygonContourSizes =
        [
            [3, 0],
            [4],
            [3],
            [],
            [3],
            [0],
        ];
        Vector2[] contourVertices = [new(0, 0), new(3, 0), new(3, 3), new(0, 3)];
        WriteUint((uint)polygonContourSizes.Length);
        for (var polygonIndex = 0; polygonIndex < polygonContourSizes.Length; polygonIndex++)
        {
            var contourSizes = polygonContourSizes[polygonIndex];
            WriteUint((uint)contourSizes.Length);
            foreach (var vertexCount in contourSizes)
            {
                WriteUint((uint)vertexCount);
                for (var vertexIndex = 0; vertexIndex < vertexCount; vertexIndex++)
                {
                    var vertex = contourVertices[vertexIndex];
                    WriteFloat(polygonIndex * 10 + vertex.X);
                    WriteFloat(vertex.Y);
                    WriteFloat(0);
                    WriteFloat(0);
                    WriteFloat(0);
                    WriteFloat(varyingNormals && vertexIndex != 0 ? -1 : 1);
                }
            }
        }

        WriteChunk("CNTE");
        WriteUint(1);
        WriteChunk("END:");
        stream.Position = 0;
        return stream;
    }

    [Test]
    public void ReadRvm_WhenKeepingOnlyContourNormals_PreservesPositionsAndTriangleWinding()
    {
        using var stream = CreateFacetGroupStream(varyingNormals: true);
        var full = (RvmFacetGroup)RvmParser.ReadRvm(stream).Model.Children.Single().Children.Single();
        stream.Position = 0;
        var compact = (RvmFacetGroup)
            RvmParser.ReadRvm(stream, useFirstNormalPerContour: true).Model.Children.Single().Children.Single();

        Assert.That(full.Polygons[2].Contours[0].Normals[1], Is.EqualTo(-Vector3.UnitZ));
        Assert.That(compact.Polygons[2].Contours[0].Normals, Is.EqualTo(new[] { Vector3.UnitZ }));
        Assert.That(compact.Polygons[1].Contours[0].Normals, Is.Empty);
        Assert.That(
            compact.CalculateBoundingBoxFromVertexPositions(),
            Is.EqualTo(full.CalculateBoundingBoxFromVertexPositions())
        );
        var original = TessellatorBridge.Tessellate(full, 0)!;
        var reduced = TessellatorBridge.Tessellate(compact, 0)!;
        Assert.That(reduced.Vertices, Is.EqualTo(original.Vertices));
        Assert.That(reduced.Triangles, Is.Not.Empty.And.EqualTo(original.Triangles));
    }

    [Test]
    public void FacetGroupsShareBuffersAndPreserveStablePolygonOrdering()
    {
        using var stream = CreateFacetGroupStream();
        var model = RvmParser.ReadRvm(stream).Model;
        var facetGroup = (RvmFacetGroup)model.Children.Single().Children.Single();
        var polygons = facetGroup.Polygons;
        var contours = polygons.SelectMany(polygon => polygon.Contours).ToArray();

        Assert.That(polygons.Select(polygon => polygon.Contours.Count), Is.EqualTo(new[] { 0, 1, 1, 1, 1, 2 }));
        Assert.That(contours.Select(contour => contour.Positions.Count), Is.EqualTo(new[] { 0, 3, 3, 4, 3, 0 }));
        Assert.That(
            contours.Where(contour => contour.VertexCount > 0).Select(contour => contour.Positions[0].X),
            Is.EqualTo(new float[] { 20, 40, 10, 0 })
        );
        foreach (var polygon in polygons)
            Assert.That(polygon.Contours.Array, Is.SameAs(polygons[0].Contours.Array));
        foreach (var contour in contours)
            Assert.That(contour.Positions.Array, Is.SameAs(contours[0].Positions.Array));
        Assert.That(contours.SelectMany(contour => contour.Normals), Is.All.EqualTo(Vector3.UnitZ));
        foreach (var contour in contours.Where(contour => contour.VertexCount > 0))
        {
            var vertices = contour.Positions;
            Assert.That(contour.Normals.Count, Is.EqualTo(vertices.Count));
            Assert.That(contour.Normals.Array, Is.SameAs(vertices.Array));
            Assert.That(Vector3.Cross(vertices[1] - vertices[0], vertices[2] - vertices[0]).Z, Is.GreaterThan(0));
        }
        Assert.That(
            facetGroup.CalculateBoundingBoxFromVertexPositions(),
            Is.EqualTo(new RvmBoundingBox(Vector3.Zero, new Vector3(43, 3, 0)))
        );
        Assert.That(stream.Position, Is.EqualTo(stream.Length));
    }
}
