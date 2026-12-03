namespace RvmSharp.XRSlicing.Dedup;

using Geometry;

/// <summary>
/// The 24 proper and 24 mirrored signed axis permutations, proper first, each group sorted by its
/// row-major values (<c>_ALL_AXIS_ORIENTATIONS</c>), plus the distance-grid index maps.
/// </summary>
public static class Orientations
{
    public static readonly Mat3[] All;

    /// <summary>Per orientation and output column: the source column of <c>v @ O</c> and its sign.</summary>
    public static readonly (int Source, int Sign)[][] Columns;

    /// <summary>Position of each orientation when all 48 are sorted by their row-major values.</summary>
    public static readonly int[] TupleRank;

    private static readonly Dictionary<int, (Vec3[] Centers, int[][] Permutation)> GridCache = new();

    static Orientations()
    {
        var proper = new List<Mat3>();
        var mirrored = new List<Mat3>();
        int[][] permutations = [[0, 1, 2], [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0]];
        foreach (var permutation in permutations)
        {
            for (var signs = 0; signs < 8; signs++)
            {
                var columns = new Vec3[3];
                for (var column = 0; column < 3; column++)
                {
                    var sign = (signs >> (2 - column) & 1) == 1 ? 1.0 : -1.0;
                    columns[column] = new Vec3(0, 0, 0).With(permutation[column], sign);
                }
                var matrix = Mat3.FromColumns(columns[0], columns[1], columns[2]);
                (matrix.Determinant > 0.5 ? proper : mirrored).Add(matrix);
            }
        }
        proper.Sort(CompareRavel);
        mirrored.Sort(CompareRavel);
        All = [.. proper, .. mirrored];
        Columns = All.Select(ColumnsOf).ToArray();
        var sorted = Enumerable.Range(0, All.Length).OrderBy(i => All[i], Comparer<Mat3>.Create(CompareRavel)).ToArray();
        TupleRank = new int[All.Length];
        for (var rank = 0; rank < sorted.Length; rank++)
            TupleRank[sorted[rank]] = rank;
    }

    public static int Count(bool allowMirrored) => allowMirrored ? All.Length : 24;

    public static int CompareRavel(Mat3 a, Mat3 b)
    {
        var left = a.Ravel();
        var right = b.Ravel();
        for (var i = 0; i < 9; i++)
        {
            var compared = left[i].CompareTo(right[i]);
            if (compared != 0)
                return compared;
        }
        return 0;
    }

    private static (int Source, int Sign)[] ColumnsOf(Mat3 orientation)
    {
        var result = new (int, int)[3];
        for (var column = 0; column < 3; column++)
        {
            var c = orientation.Column(column);
            var source = c.Abs().ArgMax;
            result[column] = (source, (int)Math.Round(c[source]));
        }
        return result;
    }

    /// <summary>Cell centres of the distance grid and, per orientation, the index map of rotated grids.</summary>
    public static (Vec3[] Centers, int[][] Permutation) GridTables(int resolution)
    {
        lock (GridCache)
        {
            if (GridCache.TryGetValue(resolution, out var cached))
                return cached;
            var coordinates = new double[resolution];
            for (var i = 0; i < resolution; i++)
                coordinates[i] = (i + 0.5) / resolution - 0.5;
            var centers = new Vec3[resolution * resolution * resolution];
            for (var i = 0; i < resolution; i++)
            for (var j = 0; j < resolution; j++)
            for (var k = 0; k < resolution; k++)
                centers[(i * resolution + j) * resolution + k] = new Vec3(coordinates[i], coordinates[j], coordinates[k]);
            var permutation = new int[All.Length][];
            for (var o = 0; o < All.Length; o++)
            {
                permutation[o] = new int[centers.Length];
                for (var c = 0; c < centers.Length; c++)
                {
                    var rotated = All[o].Transform(centers[c]);
                    var x = (int)Math.Round((rotated.X + 0.5) * resolution - 0.5);
                    var y = (int)Math.Round((rotated.Y + 0.5) * resolution - 0.5);
                    var z = (int)Math.Round((rotated.Z + 0.5) * resolution - 0.5);
                    permutation[o][c] = (x * resolution + y) * resolution + z;
                }
            }
            return GridCache[resolution] = (centers, permutation);
        }
    }
}
