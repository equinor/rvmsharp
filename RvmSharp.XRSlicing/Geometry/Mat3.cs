namespace RvmSharp.XRSlicing.Geometry;

using System.Runtime.CompilerServices;

/// <summary>
/// Double-precision 3x3 matrix, element <c>[row, column]</c>. Column-vector convention:
/// <c>M * v</c>; <see cref="TransformRow"/> gives numpy's row-vector <c>v @ M</c>.
/// </summary>
public readonly record struct Mat3(
    double M00,
    double M01,
    double M02,
    double M10,
    double M11,
    double M12,
    double M20,
    double M21,
    double M22
)
{
    public static Mat3 Identity { get; } = new(1, 0, 0, 0, 1, 0, 0, 0, 1);

    public static Mat3 FromColumns(Vec3 c0, Vec3 c1, Vec3 c2) =>
        new(c0.X, c1.X, c2.X, c0.Y, c1.Y, c2.Y, c0.Z, c1.Z, c2.Z);

    public static Mat3 Diagonal(Vec3 d) => new(d.X, 0, 0, 0, d.Y, 0, 0, 0, d.Z);

    public double this[int row, int column] =>
        (row * 3 + column) switch
        {
            0 => M00,
            1 => M01,
            2 => M02,
            3 => M10,
            4 => M11,
            5 => M12,
            6 => M20,
            7 => M21,
            8 => M22,
            _ => throw new ArgumentOutOfRangeException(nameof(row)),
        };

    public Vec3 Column(int column) =>
        column switch
        {
            0 => new(M00, M10, M20),
            1 => new(M01, M11, M21),
            2 => new(M02, M12, M22),
            _ => throw new ArgumentOutOfRangeException(nameof(column)),
        };

    public Mat3 WithColumn(int column, Vec3 value) =>
        column switch
        {
            0 => FromColumns(value, Column(1), Column(2)),
            1 => FromColumns(Column(0), value, Column(2)),
            2 => FromColumns(Column(0), Column(1), value),
            _ => throw new ArgumentOutOfRangeException(nameof(column)),
        };

    public Mat3 Transpose() => new(M00, M10, M20, M01, M11, M21, M02, M12, M22);

    public double Determinant =>
        M00 * (M11 * M22 - M12 * M21) - M01 * (M10 * M22 - M12 * M20) + M02 * (M10 * M21 - M11 * M20);

    /// <summary>Row-major values, numpy's <c>ravel()</c> order.</summary>
    public double[] Ravel() => [M00, M01, M02, M10, M11, M12, M20, M21, M22];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vec3 Transform(Vec3 v) =>
        new(
            M00 * v.X + M01 * v.Y + M02 * v.Z,
            M10 * v.X + M11 * v.Y + M12 * v.Z,
            M20 * v.X + M21 * v.Y + M22 * v.Z
        );

    /// <summary>numpy <c>v @ M</c>: the components of v along the columns of M.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vec3 TransformRow(Vec3 v) =>
        new(
            v.X * M00 + v.Y * M10 + v.Z * M20,
            v.X * M01 + v.Y * M11 + v.Z * M21,
            v.X * M02 + v.Y * M12 + v.Z * M22
        );

    public static Mat3 operator *(Mat3 a, Mat3 b) =>
        new(
            a.M00 * b.M00 + a.M01 * b.M10 + a.M02 * b.M20,
            a.M00 * b.M01 + a.M01 * b.M11 + a.M02 * b.M21,
            a.M00 * b.M02 + a.M01 * b.M12 + a.M02 * b.M22,
            a.M10 * b.M00 + a.M11 * b.M10 + a.M12 * b.M20,
            a.M10 * b.M01 + a.M11 * b.M11 + a.M12 * b.M21,
            a.M10 * b.M02 + a.M11 * b.M12 + a.M12 * b.M22,
            a.M20 * b.M00 + a.M21 * b.M10 + a.M22 * b.M20,
            a.M20 * b.M01 + a.M21 * b.M11 + a.M22 * b.M21,
            a.M20 * b.M02 + a.M21 * b.M12 + a.M22 * b.M22
        );

    public static Mat3 operator *(Mat3 a, double s) =>
        new(a.M00 * s, a.M01 * s, a.M02 * s, a.M10 * s, a.M11 * s, a.M12 * s, a.M20 * s, a.M21 * s, a.M22 * s);

    public static Mat3 operator +(Mat3 a, Mat3 b) =>
        new(
            a.M00 + b.M00,
            a.M01 + b.M01,
            a.M02 + b.M02,
            a.M10 + b.M10,
            a.M11 + b.M11,
            a.M12 + b.M12,
            a.M20 + b.M20,
            a.M21 + b.M21,
            a.M22 + b.M22
        );

    public static Mat3 Outer(Vec3 a, Vec3 b) =>
        new(a.X * b.X, a.X * b.Y, a.X * b.Z, a.Y * b.X, a.Y * b.Y, a.Y * b.Z, a.Z * b.X, a.Z * b.Y, a.Z * b.Z);

    /// <summary>Inverse; throws when singular.</summary>
    public Mat3 Inverse()
    {
        var det = Determinant;
        if (Math.Abs(det) < 1e-300)
            throw new InvalidOperationException("Singular matrix");
        var inv = 1.0 / det;
        return new(
            (M11 * M22 - M12 * M21) * inv,
            (M02 * M21 - M01 * M22) * inv,
            (M01 * M12 - M02 * M11) * inv,
            (M12 * M20 - M10 * M22) * inv,
            (M00 * M22 - M02 * M20) * inv,
            (M02 * M10 - M00 * M12) * inv,
            (M10 * M21 - M11 * M20) * inv,
            (M01 * M20 - M00 * M21) * inv,
            (M00 * M11 - M01 * M10) * inv
        );
    }
}
