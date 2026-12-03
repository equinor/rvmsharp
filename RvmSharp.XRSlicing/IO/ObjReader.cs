namespace RvmSharp.XRSlicing.IO;

using System.Globalization;
using Geometry;

/// <summary>One named object of an OBJ file, in RVM axes.</summary>
public sealed record ObjObject(string Name, TriMesh Mesh);

/// <summary>
/// Reads OBJ template libraries as the Python stages do (<c>_parse_obj</c>): one object per <c>o</c>
/// line, faces fan-triangulated, every object compacted to the vertices it uses, and the file axes
/// <c>(x, y, z)</c> turned back into RVM axes <c>(x, -z, y)</c>.
/// </summary>
public static class ObjReader
{
    public static Vec3 ObjToRvm(Vec3 v) => new(v.X, -v.Z, v.Y);

    public static Vec3 RvmToObj(Vec3 v) => new(v.X, v.Z, -v.Y);

    /// <summary>Objects with faces, plus the names of objects declared without faces.</summary>
    public static (List<ObjObject> Objects, List<string> EmptyObjects) Read(string path)
    {
        var vertices = new List<Vec3>(1 << 16);
        var objects = new List<ObjObject>();
        var empty = new List<string>();
        string? name = null;
        var faces = new List<int>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Finish()
        {
            if (name == null)
                return;
            if (!seen.Add(name))
                throw new InvalidDataException($"OBJ contains duplicate object name '{name}': {path}");
            if (faces.Count == 0)
            {
                empty.Add(name);
                return;
            }
            objects.Add(new ObjObject(name, Compact(vertices, faces)));
            faces.Clear();
        }

        foreach (var line in File.ReadLines(path))
        {
            if (line.Length < 2)
                continue;
            if (line[0] == 'v' && line[1] == ' ')
            {
                vertices.Add(ObjToRvm(ParseVector(line.AsSpan(2))));
            }
            else if (line[0] == 'f' && line[1] == ' ')
            {
                name ??= "unnamed";
                AddFace(line.AsSpan(2), vertices.Count, faces, path);
            }
            else if (line[0] == 'o' && line[1] == ' ')
            {
                Finish();
                name = line[2..].Trim();
            }
        }
        Finish();
        return (objects, empty);
    }

    internal static Vec3 ParseVector(ReadOnlySpan<char> text)
    {
        Span<double> values = stackalloc double[3];
        var count = 0;
        foreach (var range in text.Split(' '))
        {
            var token = text[range];
            if (token.IsEmpty)
                continue;
            if (count == 3)
                break;
            values[count++] = double.Parse(token, NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        if (count < 3)
            throw new InvalidDataException($"Invalid vector line: '{text}'");
        return new Vec3(values[0], values[1], values[2]);
    }

    private static void AddFace(ReadOnlySpan<char> text, int vertexCount, List<int> faces, string path)
    {
        Span<int> corners = stackalloc int[64];
        var count = 0;
        foreach (var range in text.Split(' '))
        {
            var token = text[range];
            if (token.IsEmpty)
                continue;
            var slash = token.IndexOf('/');
            if (slash >= 0)
                token = token[..slash];
            var index = int.Parse(token, NumberStyles.Integer, CultureInfo.InvariantCulture);
            index = index < 0 ? vertexCount + index : index - 1;
            if (index < 0 || index >= vertexCount)
                throw new InvalidDataException($"Face index outside vertex range in {path}");
            if (count == corners.Length)
                throw new InvalidDataException($"Face with more than {corners.Length} corners in {path}");
            corners[count++] = index;
        }
        for (var i = 2; i < count; i++)
        {
            faces.Add(corners[0]);
            faces.Add(corners[i - 1]);
            faces.Add(corners[i]);
        }
    }

    /// <summary>The object's own vertices in ascending global order, like numpy <c>unique</c>.</summary>
    private static TriMesh Compact(List<Vec3> vertices, List<int> faces)
    {
        var used = faces.ToArray();
        Array.Sort(used);
        var local = new Dictionary<int, int>(used.Length);
        var ordered = new List<Vec3>();
        foreach (var index in used)
        {
            if (local.TryAdd(index, ordered.Count))
                ordered.Add(vertices[index]);
        }
        var triangles = new int[faces.Count];
        for (var i = 0; i < faces.Count; i++)
            triangles[i] = local[faces[i]];
        return new TriMesh(ordered.ToArray(), triangles);
    }
}
