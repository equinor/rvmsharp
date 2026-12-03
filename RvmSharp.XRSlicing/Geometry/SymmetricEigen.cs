namespace RvmSharp.XRSlicing.Geometry;

/// <summary>Eigen-decomposition of a symmetric 3x3 matrix (cyclic Jacobi), like numpy <c>eigh</c>.</summary>
public static class SymmetricEigen
{
    /// <summary>Eigenvalues ascending; the matching unit eigenvectors are the columns of the result.</summary>
    public static (Vec3 Values, Mat3 Vectors) Decompose(Mat3 m)
    {
        Span<double> a = [m.M00, m.M01, m.M02, m.M10, m.M11, m.M12, m.M20, m.M21, m.M22];
        Span<double> v = [1, 0, 0, 0, 1, 0, 0, 0, 1];
        for (var sweep = 0; sweep < 64; sweep++)
        {
            var off = a[1] * a[1] + a[2] * a[2] + a[5] * a[5];
            var scale = a[0] * a[0] + a[4] * a[4] + a[8] * a[8] + off;
            if (off <= 1e-30 * Math.Max(scale, 1e-300))
                break;
            Rotate(a, v, 0, 1);
            Rotate(a, v, 0, 2);
            Rotate(a, v, 1, 2);
        }

        var values = new[] { a[0], a[4], a[8] };
        var order = new[] { 0, 1, 2 };
        Array.Sort(order, (left, right) => values[left].CompareTo(values[right]));
        var columns = new Vec3[3];
        for (var i = 0; i < 3; i++)
        {
            var c = order[i];
            columns[i] = new Vec3(v[c], v[3 + c], v[6 + c]);
        }
        return (
            new Vec3(values[order[0]], values[order[1]], values[order[2]]),
            Mat3.FromColumns(columns[0], columns[1], columns[2])
        );
    }

    private static void Rotate(Span<double> a, Span<double> v, int p, int q)
    {
        var apq = a[p * 3 + q];
        if (apq == 0.0)
            return;
        var app = a[p * 3 + p];
        var aqq = a[q * 3 + q];
        var theta = (aqq - app) / (2.0 * apq);
        var t = theta == 0.0 ? 1.0 : Math.Sign(theta) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1.0));
        var c = 1.0 / Math.Sqrt(t * t + 1.0);
        var s = t * c;
        for (var k = 0; k < 3; k++)
        {
            var akp = a[k * 3 + p];
            var akq = a[k * 3 + q];
            a[k * 3 + p] = c * akp - s * akq;
            a[k * 3 + q] = s * akp + c * akq;
        }
        for (var k = 0; k < 3; k++)
        {
            var apk = a[p * 3 + k];
            var aqk = a[q * 3 + k];
            a[p * 3 + k] = c * apk - s * aqk;
            a[q * 3 + k] = s * apk + c * aqk;
        }
        for (var k = 0; k < 3; k++)
        {
            var vkp = v[k * 3 + p];
            var vkq = v[k * 3 + q];
            v[k * 3 + p] = c * vkp - s * vkq;
            v[k * 3 + q] = s * vkp + c * vkq;
        }
    }
}
