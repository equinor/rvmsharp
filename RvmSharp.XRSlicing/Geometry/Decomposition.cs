namespace RvmSharp.XRSlicing.Geometry;

/// <summary>Translation, rotation and scale of a column-vector affine map, as the Python stages decompose it.</summary>
public static class Decomposition
{
    /// <summary>
    /// (translation, quaternion XYZW with w &gt;= 0, scale), or null with shear or a zero axis. A
    /// reflection becomes a negative x scale.
    /// </summary>
    public static (Vec3 Translation, (double X, double Y, double Z, double W) Rotation, Vec3 Scale)? Decompose(Affine matrix)
    {
        var linear = matrix.Linear;
        var scale = new Vec3(linear.Column(0).Length, linear.Column(1).Length, linear.Column(2).Length);
        if (scale.X <= 1.0e-9 || scale.Y <= 1.0e-9 || scale.Z <= 1.0e-9)
            return null;
        if (linear.Determinant < 0.0)
            scale = scale with { X = -scale.X };
        var r = Mat3.FromColumns(linear.Column(0) / scale.X, linear.Column(1) / scale.Y, linear.Column(2) / scale.Z);
        if (r.Determinant < 0.0)
            return null;
        var gram = r.Transpose() * r;
        for (var i = 0; i < 3; i++)
        for (var j = 0; j < 3; j++)
        {
            var expected = i == j ? 1.0 : 0.0;
            if (Math.Abs(gram[i, j] - expected) > 1.0e-5 + 1.0e-5 * Math.Abs(expected))
                return null;
        }
        return (matrix.Translation, Quaternion(r), scale);
    }

    /// <summary>A proper rotation as a unit quaternion XYZW with w &gt;= 0.</summary>
    public static (double X, double Y, double Z, double W) Quaternion(Mat3 r)
    {
        double x, y, z, w;
        var trace = r.M00 + r.M11 + r.M22;
        if (trace > 0.0)
        {
            var s = Math.Sqrt(trace + 1.0) * 2.0;
            x = (r.M21 - r.M12) / s;
            y = (r.M02 - r.M20) / s;
            z = (r.M10 - r.M01) / s;
            w = 0.25 * s;
        }
        else if (r.M00 >= r.M11 && r.M00 >= r.M22)
        {
            var s = Math.Sqrt(1.0 + r.M00 - r.M11 - r.M22) * 2.0;
            x = 0.25 * s;
            y = (r.M01 + r.M10) / s;
            z = (r.M02 + r.M20) / s;
            w = (r.M21 - r.M12) / s;
        }
        else if (r.M11 >= r.M22)
        {
            var s = Math.Sqrt(1.0 + r.M11 - r.M00 - r.M22) * 2.0;
            x = (r.M01 + r.M10) / s;
            y = 0.25 * s;
            z = (r.M12 + r.M21) / s;
            w = (r.M02 - r.M20) / s;
        }
        else
        {
            var s = Math.Sqrt(1.0 + r.M22 - r.M00 - r.M11) * 2.0;
            x = (r.M02 + r.M20) / s;
            y = (r.M12 + r.M21) / s;
            z = 0.25 * s;
            w = (r.M10 - r.M01) / s;
        }
        var norm = Math.Sqrt(x * x + y * y + z * z + w * w);
        x /= norm;
        y /= norm;
        z /= norm;
        w /= norm;
        return w < 0.0 ? (-x, -y, -z, -w) : (x, y, z, w);
    }

    /// <summary>Mirrored unit-cube placements as rotations: the cube is symmetric in its local x.</summary>
    public static Affine ProperBox(Affine matrix) =>
        matrix.Linear.Determinant < 0.0 ? matrix with { Linear = matrix.Linear.WithColumn(0, -matrix.Linear.Column(0)) } : matrix;
}
