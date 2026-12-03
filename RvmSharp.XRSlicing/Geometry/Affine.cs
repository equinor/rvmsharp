namespace RvmSharp.XRSlicing.Geometry;

/// <summary>Column-vector affine map <c>p -> Linear * p + Translation</c> (a 4x4 with last row 0 0 0 1).</summary>
public readonly record struct Affine(Mat3 Linear, Vec3 Translation)
{
    public static Affine Identity => new(Mat3.Identity, Vec3.Zero);

    public Vec3 Apply(Vec3 p) => Linear.Transform(p) + Translation;

    public static Affine operator *(Affine a, Affine b) =>
        new(a.Linear * b.Linear, a.Linear.Transform(b.Translation) + a.Translation);

    /// <summary>
    /// The 12 values <c>m11..m13, m21..m23, m31..m33, m41..m43</c> of the row-vector form, as the sector
    /// pages and proxy tables store them: each row is the image of a basis vector, then the translation.
    /// </summary>
    public double[] RowVector12()
    {
        var c0 = Linear.Column(0);
        var c1 = Linear.Column(1);
        var c2 = Linear.Column(2);
        return [c0.X, c0.Y, c0.Z, c1.X, c1.Y, c1.Z, c2.X, c2.Y, c2.Z, Translation.X, Translation.Y, Translation.Z];
    }
}
