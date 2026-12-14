namespace RvmSharp.XRSlicing.Proxy;

/// <summary>Counts of the plane and prism fill gates (<see cref="ProxySettings.PlaneMinFill"/>, <see cref="ProxySettings.PrismMinFill"/>), for the log.</summary>
public static class ProxyGateStats
{
    private static readonly long[] PlanesRefused = new long[ProxyFitter.FittedLevels];
    private static readonly long[] PlanesReplaced = new long[ProxyFitter.FittedLevels];
    private static long _prismsRejected;
    private static long _prismGapsRejected;
    private static long _sheetTemplates;
    private static long _sheetBoxesBefore;
    private static long _sheetBoxesAfter;
    private static readonly long[] CopiesRefused = new long[ProxyFitter.FittedLevels];

    public static void Reset()
    {
        for (var level = 0; level < ProxyFitter.FittedLevels; level++)
        {
            Interlocked.Exchange(ref PlanesRefused[level], 0);
            Interlocked.Exchange(ref PlanesReplaced[level], 0);
            Interlocked.Exchange(ref CopiesRefused[level], 0);
        }
        Interlocked.Exchange(ref _prismsRejected, 0);
        Interlocked.Exchange(ref _prismGapsRejected, 0);
        Interlocked.Exchange(ref _sheetTemplates, 0);
        Interlocked.Exchange(ref _sheetBoxesBefore, 0);
        Interlocked.Exchange(ref _sheetBoxesAfter, 0);
    }

    /// <summary>A template whose HLOD solids became sheet slabs, with the boxes of the plain fit and of the slabs.</summary>
    internal static void SheetSolidsTaken(int before, int after)
    {
        Interlocked.Increment(ref _sheetTemplates);
        Interlocked.Add(ref _sheetBoxesBefore, before);
        Interlocked.Add(ref _sheetBoxesAfter, after);
    }

    public static long SheetTemplates => Interlocked.Read(ref _sheetTemplates);

    /// <summary>A level that would have copied the finer level's stand-in but the plane tests refused the copy.</summary>
    internal static void CopyRefused(int level) => Interlocked.Increment(ref CopiesRefused[level]);

    internal static void PrismGapRejected() => Interlocked.Increment(ref _prismGapsRejected);

    public static long PrismGapsRejected => Interlocked.Read(ref _prismGapsRejected);

    public static long CopiesRefusedAt(int level) => Interlocked.Read(ref CopiesRefused[level]);

    internal static void PlaneRefused(int level) => Interlocked.Increment(ref PlanesRefused[level]);

    /// <summary>A refused plane level that took a finer multi-part fit instead.</summary>
    internal static void PlaneReplaced(int level) => Interlocked.Increment(ref PlanesReplaced[level]);

    internal static void PrismRejected() => Interlocked.Increment(ref _prismsRejected);

    public static long PrismsRejected => Interlocked.Read(ref _prismsRejected);

    public static string Summary(ProxySettings settings)
    {
        var parts = new List<string>();
        if (settings.PlaneMinFill > 0.0 || settings.PlaneMaxGap > 0.0)
            parts.Add(
                "planes refused ("
                    + (settings.PlaneMinFill > 0.0 ? "fill < " + settings.PlaneMinFill.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : "")
                    + (settings.PlaneMinFill > 0.0 && settings.PlaneMaxGap > 0.0 ? " or " : "")
                    + (settings.PlaneMaxGap > 0.0 ? "gap > " + settings.PlaneMaxGap.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " diag" : "")
                    + ") "
                    + string.Join(", ", Enumerable.Range(0, ProxyFitter.FittedLevels).Select(l => $"L{l + 1} {Interlocked.Read(ref PlanesRefused[l]):N0} ({Interlocked.Read(ref PlanesReplaced[l]):N0} took a multi-part fit)"))
            );
        if (settings.PlaneMinFill > 0.0 || settings.PlaneMaxGap > 0.0)
            parts.Add("copies refused " + string.Join(", ", Enumerable.Range(0, ProxyFitter.FittedLevels).Select(l => $"L{l + 1} {CopiesRefusedAt(l):N0}")));
        if (settings.PrismMinFill > 0.0 || settings.PrismGapLimit > 0.0)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var reasons = new List<string>();
            if (settings.PrismMinFill > 0.0)
                reasons.Add("fill < " + settings.PrismMinFill.ToString("0.##", inv));
            if (settings.PrismGapLimit > 0.0)
                reasons.Add("gap > " + settings.PrismGapLimit.ToString("0.###", inv));
            parts.Add($"prisms refused ({string.Join(" or ", reasons)} diag) {PrismsRejected + PrismGapsRejected:N0} (fill or bounds {PrismsRejected:N0}, gap {PrismGapsRejected:N0})");
        }
        if (settings.SheetSolids)
            parts.Add($"sheet solids: {SheetTemplates:N0} templates, boxes {Interlocked.Read(ref _sheetBoxesBefore):N0} -> {Interlocked.Read(ref _sheetBoxesAfter):N0}");
        return string.Join("; ", parts);
    }
}
