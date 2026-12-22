namespace RvmSharp.Operations;

using System;
using System.Numerics;
using Primitives;

public static class RvmPrimitiveExtensions
{
    /// <summary>
    /// Copies and transforms vertex positions and normals into new buffers without changing the source geometry.
    /// Transformed normals are normalized to unit length; zero normals remain zero.
    /// </summary>
    /// <param name="group">The source facet group.</param>
    /// <param name="matrix">The vertex transform; normals use its inverse transpose.</param>
    public static RvmFacetGroup TransformVertexData(this RvmFacetGroup group, Matrix4x4 matrix) =>
        group.TransformVertexData(matrix, normalizeNormals: true);

    public static RvmFacetGroup TransformVertexData(this RvmFacetGroup group, Matrix4x4 matrix, bool normalizeNormals)
    {
        // The inverse transpose keeps normals perpendicular to the surface under non-uniform scaling.
        if (!Matrix4x4.Invert(matrix, out var matrixInverted))
        {
            throw new ArgumentException("Matrix cannot be inverted, to adjust normals we need to invert input matrix");
        }
        var matrixInvertedTransposed = Matrix4x4.Transpose(matrixInverted);
        // Count first so the transformed group needs only three exactly sized arrays.
        // Copying the views alone would still alias the original geometry; rebuild them over fresh buffers.
        var contourCount = 0;
        var vectorCount = 0;
        foreach (var polygon in group.Polygons)
        {
            contourCount = checked(contourCount + polygon.Contours.Count);
            foreach (var contour in polygon.Contours)
                vectorCount = checked(vectorCount + contour.VertexCount + contour.Normals.Count);
        }

        var data = new Vector3[vectorCount];
        // Manually constructed groups can mix shared and per-vertex normals.
        RvmFacetGroup.ContourBuffer? sharedNormals = null;
        RvmFacetGroup.ContourBuffer? vertexNormals = null;
        var contours = new RvmFacetGroup.RvmContour[contourCount];
        var polygons = new RvmFacetGroup.RvmPolygon[group.Polygons.Length];
        var contourIndex = 0;
        var offset = 0;
        for (var polygonIndex = 0; polygonIndex < polygons.Length; polygonIndex++)
        {
            var polygon = group.Polygons[polygonIndex];
            var firstContour = contourIndex;
            foreach (var contour in polygon.Contours)
            {
                var firstVertex = offset;
                foreach (var position in contour.Positions)
                    data[offset++] = Vector3.Transform(position, matrix);

                var normals = contour.Normals;
                foreach (var normal in normals)
                {
                    var transformedNormal = Vector3.TransformNormal(normal, matrixInvertedTransposed);
                    // Scaling changes normal lengths; restore unit length without turning zero normals into NaN.
                    data[offset++] =
                        normalizeNormals && transformedNormal != Vector3.Zero
                            ? Vector3.Normalize(transformedNormal)
                            : transformedNormal;
                }

                var buffer =
                    normals.Count == 1
                        ? sharedNormals ??= new RvmFacetGroup.ContourBuffer(data, OneNormalPerContour: true)
                        : vertexNormals ??= new RvmFacetGroup.ContourBuffer(data, OneNormalPerContour: false);
                contours[contourIndex++] = new RvmFacetGroup.RvmContour(buffer, firstVertex, contour.VertexCount);
            }

            polygons[polygonIndex] = new RvmFacetGroup.RvmPolygon(
                new ArraySegment<RvmFacetGroup.RvmContour>(contours, firstContour, polygon.Contours.Count)
            );
        }

        return group with
        {
            Polygons = polygons,
        };
    }
}
