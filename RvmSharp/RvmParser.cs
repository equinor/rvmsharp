namespace RvmSharp;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using Containers;
using Operations;
using Primitives;
#if DOTNET7_0_OR_GREATER
#else
using System;
// ReSharper disable once RedundantUsingDirective -- Used for StreamExtensions.ReadExactly
using Utils;
#endif

public static class RvmParser
{
    /// <summary>
    /// These are the known bytes we have seen in v4 nodes. We have no documentation on what the data represents.
    /// Add docs to the code if you find out what the data represents.
    /// </summary>
    // csharpier-ignore -- Dont reformat
    private static readonly byte[][] KnownV4Bytes = new byte[][]
    {
        [
            0x00, 0x00, 0x00, 0x00, 0x78, 0xB5, 0x8C, 0x52, 0x44, 0x15, 0xAF, 0x1D, 0x78, 0xB5, 0x8C, 0x46, 0x44, 0x15,
            0xAF, 0x1D, 0x78, 0xB5, 0x8C, 0x61, 0x44, 0x15, 0xAF, 0x1D
        ],
        [
            0x00, 0x00, 0x00, 0x00, 0x45, 0x6D, 0x20, 0x76, 0x42, 0xBB, 0x77, 0xCF, 0x50, 0x49, 0xB8, 0x02, 0x40, 0xFF,
            0xFB, 0x4C, 0xFF, 0xDB, 0x9D, 0xB8, 0x40, 0xDA, 0x01, 0x9B
        ],
        [
            0x00, 0x00, 0x00, 0x00, 0x2F, 0x1E, 0x55, 0x56, 0x40, 0xF7, 0x81, 0x05, 0xC5, 0x0A, 0x09, 0x8F, 0x43, 0x43,
            0x09, 0xDF, 0xFF, 0x9C, 0xB1, 0x9D, 0x40, 0xDC, 0xE2, 0xD5
        ],
        [
            0x00, 0x00, 0x00, 0x00, 0x48, 0xD5, 0x3D, 0xA5, 0x42, 0xBB, 0x79, 0xAE, 0xE6, 0x02, 0x39, 0x76, 0x40, 0xF7,
            0x63, 0xA6, 0xEB, 0x56, 0xBD, 0xD3, 0x40, 0xDA, 0x01, 0x39
        ],
        [
            0x00, 0x00, 0x00, 0x00, 0x2C, 0x9A, 0xEB, 0x9A, 0x42, 0xBE, 0x90, 0xD6, 0x04, 0x18, 0x93, 0x74, 0x40, 0xF7,
            0x34, 0xE0, 0xC6, 0x69, 0x8E, 0x42, 0x40, 0xD9, 0x5F, 0x3B
        ]
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadUint(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (stream.Read(bytes) != bytes.Length)
            throw new IOException("Unexpected end of stream");
        if (BitConverter.IsLittleEndian)
            bytes.Reverse();

        return BitConverter.ToUInt32(bytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ReadFloat(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (stream.Read(bytes) != bytes.Length)
            throw new IOException("Unexpected end of stream");
        if (BitConverter.IsLittleEndian)
            bytes.Reverse();
        return BitConverter.ToSingle(bytes);
    }

    private static string ReadChunkHeader(
        Stream stream,
        string nameForDebugging,
        out uint nextHeaderOffset,
        out uint dunno
    )
    {
        var builder = new StringBuilder();
        Span<byte> bytes = stackalloc byte[4];
        for (int i = 0; i < 4; i++)
        {
            var read = stream.Read(bytes);
            if (read < bytes.Length)
                throw new IOException("Unexpected end of stream");
            if (bytes[0] != 0 || bytes[1] != 0 || bytes[2] != 0)
                throw new InvalidDataException(
                    $"Unexpected data in header at position {("0x" + (stream.Position - read).ToString("x8"))} when parsing node \"{nameForDebugging}\""
                );
            builder.Append((char)bytes[3]);
        }

        nextHeaderOffset = ReadUint(stream);
        dunno = ReadUint(stream);
        return builder.ToString();
    }

    private static Vector3 ReadVector3(Stream stream)
    {
        var x = ReadFloat(stream);
        var y = ReadFloat(stream);
        var z = ReadFloat(stream);
        return new Vector3(x, y, z);
    }

    private static string ReadString(Stream stream)
    {
        var length = 4 * ReadUint(stream);
        var bytes = new byte[length];
        var read = stream.Read(bytes, 0, (int)length);
        if (read < length)
            throw new IOException($"Unexpected end of stream, expected {length} bytes, but got {read}");
        int end;
        for (end = 0; end < bytes.Length; end++)
        {
            if (bytes[end] == 0)
                break;
        }

        return Encoding.UTF8.GetString(bytes, 0, end);
    }

    private static (uint version, string project, string name) ReadModelParameters(Stream stream)
    {
        var version = ReadUint(stream);
        var project = ReadString(stream);
        var name = ReadString(stream);
        return (version, project, name);
    }

    private static RvmPrimitive ReadPrimitive(Stream stream, bool useFirstNormalPerContour, bool hasOpacity = false)
    {
        var version = ReadUint(stream);
        var kind = (RvmPrimitiveKind)ReadUint(stream);

        // some chunk types as obstruction or insulation have transparency
        // we need to treat them in order to process the rest of the stream,
        // but the opacity itself is not used in any way right now
        if (hasOpacity)
        {
            // ReSharper disable once UnusedVariable --
            var unusedOpacity = ReadUint(stream);
        }
        // csharpier-ignore -- Keep matrix formatting
        var matrix = new Matrix4x4(ReadFloat(stream), ReadFloat(stream), ReadFloat(stream), 0,
            ReadFloat(stream), ReadFloat(stream), ReadFloat(stream), 0,
            ReadFloat(stream), ReadFloat(stream), ReadFloat(stream), 0,
            ReadFloat(stream), ReadFloat(stream), ReadFloat(stream), 1);

        var bBoxLocal = new RvmBoundingBox(Min: ReadVector3(stream), Max: ReadVector3(stream));

        RvmPrimitive primitive;
        switch (kind)
        {
            case RvmPrimitiveKind.Pyramid:
            {
                var bottomX = ReadFloat(stream);
                var bottomY = ReadFloat(stream);
                var topX = ReadFloat(stream);
                var topY = ReadFloat(stream);
                var offsetX = ReadFloat(stream);
                var offsetY = ReadFloat(stream);
                var height = ReadFloat(stream);
                primitive = new RvmPyramid(
                    version,
                    matrix,
                    bBoxLocal,
                    bottomX,
                    bottomY,
                    topX,
                    topY,
                    offsetX,
                    offsetY,
                    height
                );
                break;
            }
            case RvmPrimitiveKind.Box:
                var lengthX = ReadFloat(stream);
                var lengthY = ReadFloat(stream);
                var lengthZ = ReadFloat(stream);
                primitive = new RvmBox(version, matrix, bBoxLocal, lengthX, lengthY, lengthZ);
                break;
            case RvmPrimitiveKind.RectangularTorus:
            {
                var radiusInner = ReadFloat(stream);
                var radiusOuter = ReadFloat(stream);
                var height = ReadFloat(stream);
                var angle = ReadFloat(stream);
                primitive = new RvmRectangularTorus(
                    version,
                    matrix,
                    bBoxLocal,
                    radiusInner,
                    radiusOuter,
                    height,
                    angle
                );
                break;
            }
            case RvmPrimitiveKind.CircularTorus:
            {
                var offset = ReadFloat(stream);
                var radius = ReadFloat(stream);
                var angle = ReadFloat(stream);
                primitive = new RvmCircularTorus(version, matrix, bBoxLocal, offset, radius, angle);
                break;
            }
            case RvmPrimitiveKind.EllipticalDish:
            {
                var baseRadius = ReadFloat(stream);
                var height = ReadFloat(stream);
                primitive = new RvmEllipticalDish(version, matrix, bBoxLocal, baseRadius, height);
                break;
            }
            case RvmPrimitiveKind.SphericalDish:
            {
                var baseRadius = ReadFloat(stream);
                var height = ReadFloat(stream);
                primitive = new RvmSphericalDish(version, matrix, bBoxLocal, baseRadius, height);
                break;
            }
            case RvmPrimitiveKind.Snout:
            {
                var radiusBottom = ReadFloat(stream);
                var radiusTop = ReadFloat(stream);
                var height = ReadFloat(stream);
                var offsetX = ReadFloat(stream);
                var offsetY = ReadFloat(stream);
                var bottomShearX = ReadFloat(stream);
                var bottomShearY = ReadFloat(stream);
                var topShearX = ReadFloat(stream);
                var topShearY = ReadFloat(stream);
                primitive = new RvmSnout(
                    version,
                    matrix,
                    bBoxLocal,
                    radiusBottom,
                    radiusTop,
                    height,
                    offsetX,
                    offsetY,
                    bottomShearX,
                    bottomShearY,
                    topShearX,
                    topShearY
                );
                break;
            }
            case RvmPrimitiveKind.Cylinder:
            {
                var radius = ReadFloat(stream);
                var height = ReadFloat(stream);
                primitive = new RvmCylinder(version, matrix, bBoxLocal, radius, height);
                break;
            }
            case RvmPrimitiveKind.Sphere:
                var diameter = ReadFloat(stream);
                primitive = new RvmSphere(version, matrix, bBoxLocal, diameter);
                break;
            case RvmPrimitiveKind.Line:
                var a = ReadFloat(stream);
                var b = ReadFloat(stream);
                primitive = new RvmLine(version, matrix, bBoxLocal, a, b);
                break;
            case RvmPrimitiveKind.FacetGroup:
                primitive = new RvmFacetGroup(
                    version,
                    matrix,
                    bBoxLocal,
                    ReadFacetGroupPolygons(stream, useFirstNormalPerContour)
                );
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unexpected Kind");
        }

        return primitive;
        // transform bb to world?
    }

    private static RvmFacetGroup.RvmPolygon[] ReadFacetGroupPolygons(Stream stream, bool useFirstNormalPerContour)
    {
        // Reads the polygons, contours, and vertices for a facet group from the stream into an optimized
        // structure suitable for efficient access and shared buffers.

        var polygonCount = ReadUint(stream);
        var polygonRanges = new (int FirstContour, int ContourCount)[polygonCount];

        // Contour sizes are interleaved with the data, so the total size isn't known upfront.
        var contourRanges = new List<(int FirstVertex, int VertexCount)>();
        var data = new List<Vector3>();
        for (var polygonIndex = 0; polygonIndex < polygonCount; polygonIndex++)
        {
            var contourCount = checked((int)ReadUint(stream));
            polygonRanges[polygonIndex] = (contourRanges.Count, contourCount);

            for (var contourIndex = 0; contourIndex < contourCount; contourIndex++)
            {
                var vertexCount = checked((int)ReadUint(stream));
                if (data.Count == 0 && vertexCount > 0)
                    data.Capacity = checked(vertexCount + (useFirstNormalPerContour ? 1 : vertexCount));

                var firstPosition = data.Count;
                contourRanges.Add((firstPosition, vertexCount));

                // Reserve the positions so we can append normals directly as we read the interleaved pairs.
                for (var i = 0; i < vertexCount; i++)
                    data.Add(default);

                for (var vertexIndex = 0; vertexIndex < vertexCount; vertexIndex++)
                {
                    data[firstPosition + vertexIndex] = ReadVector3(stream);
                    var normal = ReadVector3(stream);
                    if (!useFirstNormalPerContour || vertexIndex == 0)
                        data.Add(normal);
                }
            }
        }

        var contours = new RvmFacetGroup.RvmContour[contourRanges.Count];
        var buffer = new RvmFacetGroup.ContourBuffer(data.ToArray(), useFirstNormalPerContour);
        for (var i = 0; i < contours.Length; i++)
        {
            var (offset, count) = contourRanges[i];
            contours[i] = new RvmFacetGroup.RvmContour(buffer, offset, count);
        }

        // Sorting improves facet matching (~10% for Huldra) without changing the geometry.
        // OrderBy/ThenBy preserve file order for ties. Only polygon views move; contour order and holes stay intact.
        return polygonRanges
            .Select(range => new RvmFacetGroup.RvmPolygon(
                new ArraySegment<RvmFacetGroup.RvmContour>(contours, range.FirstContour, range.ContourCount)
            ))
            .OrderBy(polygon => polygon.Contours.Count)
            .ThenBy(polygon => polygon.Contours.Sum(contour => contour.VertexCount))
            .ToArray();
    }

    private static RvmNode ReadCntb(Stream stream, bool useFirstNormalPerContour)
    {
        var version = ReadUint(stream);
        GuardKnownVersion(version);
        var name = ReadString(stream);

        const float mmToM = 0.001f;
        var translation = new Vector3(ReadFloat(stream) * mmToM, ReadFloat(stream) * mmToM, ReadFloat(stream) * mmToM);

        var materialId = ReadUint(stream);
        if (version == 3)
        {
            Span<byte> bytes = stackalloc byte[4];
            stream.ReadExactly(bytes);
            // Ignore the bytes for now.
            // Byte 1 may be transparency
            // byte 2 may be a type identifier
            // Byte 3 and 4 are always 0 in the known data with version 3
        }
        else if (version == 4)
        {
            Console.WriteLine("--- Node with name " + name + " was a v4 node"); // TODO: Remove me when we have more controll of the v4 nodes. Currently may be related to "ARCHIV 1, but not known"
            Span<byte> bytes = stackalloc byte[4 * 7];
            stream.ReadExactly(bytes);

            var bytesArray = bytes.ToArray();

            if (!IsKnownVersion4Node(bytesArray))
            {
                Console.Error.WriteLine(
                    "New bytes in version 4 cntb. Was: "
                        + String.Join(",", bytesArray.Select(x => "0x" + x.ToString("X")).ToArray())
                        + "\n Please update the C# code to allow the new values. This error only exists to try to decipher the values in the v4 format."
                );
            }
        }

        var group = new RvmNode(version, name, translation, materialId);

        uint unusedNextHeaderOffset;
        uint dontKnowWhatThisValueDoes;

        var id = ReadChunkHeader(stream, name, out unusedNextHeaderOffset, out dontKnowWhatThisValueDoes);
        while (id != "CNTE")
        {
            switch (id)
            {
                case "CNTB":
                    group.AddChild(ReadCntb(stream, useFirstNormalPerContour));
                    break;
                case "PRIM":
                    var primitive = ReadPrimitive(stream, useFirstNormalPerContour);
                    if (Matrix4x4Helpers.MatrixContainsInfiniteValue(primitive.Matrix))
                    {
                        // This handles an issue on Oseberg where some models contained infite values. Not seen elsewhere.
                        Console.WriteLine(
                            "Invalid matrix found for primitive of " + name + ". " + " Discarding this primitive"
                        );
                    }
                    else
                    {
                        group.AddChild(primitive);
                    }

                    break;
                // types OBST (obstacle) and INSU (insulation) chunks were previously also throwing
                // a NotImplementedException causing the building process to terminate
                // now the corresponding stream is consumed, but they are skipped (not added to the scene)
                //
                // in order to add them to the scene, the primitive type needs to be extended as follows:
                // -- add a field for storing the type of the chunk (primitive, obstacle, insulation)
                // -- add a field for storing opacity if this should be supported by rendering
                case "OBST":
                    ReadPrimitive(stream, useFirstNormalPerContour, hasOpacity: true);
                    Console.WriteLine("Encountered OBST chunk, skipping.");
                    break;
                case "INSU":
                    ReadPrimitive(stream, useFirstNormalPerContour, hasOpacity: true);
                    Console.WriteLine("Encountered INSU chunk, skipping.");
                    break;
                default:
                    throw new NotImplementedException($"Unknown chunk: {id}");
            }

            id = ReadChunkHeader(stream, name, out unusedNextHeaderOffset, out dontKnowWhatThisValueDoes);
        }

        if (id == "CNTE")
        {
            // ReSharper disable once UnusedVariable
            var endVersion = ReadUint(stream);
        }

        return group;
    }

    private static bool IsKnownVersion4Node(byte[] bytesArray)
    {
        return KnownV4Bytes.Any(x => x.SequenceEqual(bytesArray));
    }

    private static RvmColor ReadColor(Stream stream)
    {
        var colorKind = ReadUint(stream);
        var colorIndex = ReadUint(stream);
        var color = ReadUint(stream);
        // TODO: Is it correct to discard the alpha byte of the color?
        var rgb = ((byte)((color) >> 24 & 0xff), (byte)((color) >> 16 & 0xff), (byte)((color) >> 8 & 0xff));
        return new RvmColor(colorKind, colorIndex, rgb);
    }

    private static RvmFile.RvmHeader ReadHead(Stream stream)
    {
        var version = ReadUint(stream);
        var info = ReadString(stream);
        var note = ReadString(stream);
        var date = ReadString(stream);
        var user = ReadString(stream);
        var encoding = (version >= 2) ? ReadString(stream) : "";

        return new RvmFile.RvmHeader(version, info, note, date, user, encoding);
    }

    public static RvmFile ReadRvm(Stream stream) => ReadRvm(stream, useFirstNormalPerContour: false);

    /// <summary>
    /// When useFirstNormalPerContour is true, retain only the normal needed for tessellation.
    /// Do not use this for exports that require per-vertex shading normals.
    /// </summary>
    public static RvmFile ReadRvm(Stream stream, bool useFirstNormalPerContour)
    {
        uint len,
            dunno;

        var head = ReadChunkHeader(stream, "HEADER", out len, out dunno);
        if (head != "HEAD")
            throw new IOException($"Expected HEAD, found {head}");
        var header = ReadHead(stream);
        var modl = ReadChunkHeader(stream, "MODL", out len, out dunno);
        if (modl != "MODL")
            throw new IOException($"Expected MODL, found {modl}");
        var modelParameters = ReadModelParameters(stream);
        var modelChildren = new List<RvmNode>();
        var modelPrimitives = new List<RvmPrimitive>();
        var modelColors = new List<RvmColor>();

        var chunk = ReadChunkHeader(stream, "CHUNK HEADER", out len, out dunno);
        while (chunk != "END:")
        {
            switch (chunk)
            {
                case "CNTB":
                    modelChildren.Add(ReadCntb(stream, useFirstNormalPerContour));
                    break;
                case "PRIM":
                    modelPrimitives.Add(ReadPrimitive(stream, useFirstNormalPerContour));
                    break;
                case "COLR":
                    modelColors.Add(ReadColor(stream));
                    break;
                default:
                    throw new NotImplementedException($"Unknown chunk: {chunk}");
            }

            chunk = ReadChunkHeader(stream, "CHUNK", out len, out dunno);
        }

        return new RvmFile(
            header,
            new RvmModel(
                modelParameters.version,
                modelParameters.project,
                modelParameters.name,
                modelChildren,
                modelPrimitives,
                modelColors
            )
        );
    }

    /// <summary>
    /// Ensure the input version is known. If not throw an error!
    /// This is done to avoid parsing unknown versions without handling them explicitly
    /// </summary>
    private static void GuardKnownVersion(uint version)
    {
        switch (version)
        {
            case 1 or 2 or 3 or 4:
                return;
            default:
                throw new Exception(
                    "Got node with version "
                        + version
                        + ". This is untested. Edit the C# code to allow this node, and update the C# code when the version is handled ok!"
                );
        }
    }
}
