namespace RvmSharp.XRSlicing.Proxy;

/// <summary>ProxyLOD fit settings; names and defaults follow <c>ProxySettings</c> in <c>Scripts/Shared/proxy_lod.py</c>.</summary>
public sealed record ProxySettings
{
    /// <summary>Most parts at L1 and L2; L3 is always one part.</summary>
    public int[] Budgets { get; init; } = [8, 3];

    /// <summary>Weight of the empty cells a part adds, at L1 and L2.</summary>
    public double[] Overfill { get; init; } = [1.0, 0.5];

    /// <summary>Grid cells along the OBB's longest side.</summary>
    public int Resolution { get; init; } = 32;

    /// <summary>Grid cells along every other side that is not flat.</summary>
    public int MinCells { get; init; } = 8;

    /// <summary>Layer occupancy needed to grow a candidate box.</summary>
    public double[] Fills { get; init; } = [0.5, 0.8, 0.97];

    public int Seeds { get; init; } = 48;

    /// <summary>Share of the occupied cells a further part must add.</summary>
    public double MinGain { get; init; } = 0.02;

    /// <summary>98th-percentile normalized radius of a cylinder.</summary>
    public double CylinderRadius { get; init; } = 1.1;

    /// <summary>Of 16 angular bins, how many need a sample near the rim.</summary>
    public int CylinderBins { get; init; } = 14;

    public int MaxSamples { get; init; } = 150_000;

    public int ErrorSamples { get; init; } = 8_000;

    public int PartSamples { get; init; } = 256;

    public void Validate()
    {
        if (Budgets.Length != ProxyFitter.FittedLevels - 1 || Overfill.Length != ProxyFitter.FittedLevels - 1)
            throw new ArgumentException("budgets and overfill take two values (L1, L2)");
        if (Budgets.Min() < 1)
            throw new ArgumentException("budgets must be at least 1");
        if (Resolution < 1 || MinCells < 1 || Seeds < 1)
            throw new ArgumentException("resolution, min cells and seeds must be positive");
    }
}
