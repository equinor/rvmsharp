namespace RvmSharp.XRSlicing.Dedup;

/// <summary>
/// Shape comparison thresholds in normalized OBB space; names and defaults follow <c>MatchSettings</c>
/// in <c>Scripts/Instances/Deduplicate-Remains-Faster.py</c>. Only the settings the template-library
/// mode uses are carried over (primitive and beam replacement stay off in that mode).
/// </summary>
public sealed record MatchSettings
{
    public double VertexCountFraction { get; init; } = 0.04;

    public double TriangleCountFraction { get; init; } = 0.04;

    public int SampleCount { get; init; } = 768;

    public double MaxDistance { get; init; } = 0.0125;

    public double PercentileDistance { get; init; } = 0.006;

    public double DistancePercentile { get; init; } = 95.0;

    public double AreaFraction { get; init; } = 0.08;

    public double VolumeFraction { get; init; } = 0.10;

    public double ExtrusionMinAspect { get; init; } = 1.0;

    public double ExtrusionEndTolerance { get; init; } = 1.0e-4;

    public int GridResolution { get; init; } = 8;

    public int FineCandidates { get; init; } = 8;

    /// <summary>Decimals of the noise-tolerant near hash; 0 disables that tier.</summary>
    public int NearHashPrecision { get; init; } = 3;

    /// <summary>Also accept reflections; placements then carry one negative scale axis.</summary>
    public bool AllowMirrored { get; init; }

    /// <summary>Vertex weld distance of the cleanup before feature extraction, metres.</summary>
    public double MergeDistance { get; init; } = 1.0e-4;

    /// <summary>Triangles with an edge at most this long are dropped by the cleanup, metres.</summary>
    public double DegenerateDistance { get; init; } = 1.0e-6;

    public void Validate()
    {
        if (SampleCount < 3)
            throw new ArgumentException("sample count must be at least 3");
        if (GridResolution < 2)
            throw new ArgumentException("grid resolution must be at least 2");
        if (FineCandidates < 1)
            throw new ArgumentException("fine candidates must be at least 1");
        if (NearHashPrecision is < 0 or >= 6)
            throw new ArgumentException("near hash precision must be in [0, 5]");
        if (MergeDistance < 0 || DegenerateDistance < 0)
            throw new ArgumentException("cleanup distances must be non-negative");
    }
}
