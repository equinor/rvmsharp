namespace RvmSharp.XRSlicing.Proxy;

/// <summary>ProxyLOD fit settings; names and defaults follow <c>ProxySettings</c> in <c>Scripts/Shared/proxy_lod.py</c>.</summary>
public sealed record ProxySettings
{
    /// <summary>Most parts at L1 and L2; L3 is always one part.</summary>
    public int[] Budgets { get; init; } = [8, 3];

    /// <summary>
    /// Most parts of the solids written for the HLOD fit of a template that stays itself at L2 (never drawn), when
    /// its L1 fit used its whole budget: a large sparse template (escape route markings over a deck) is then a set
    /// of strips instead of a few plates over it.
    /// </summary>
    public int SolidsBudget { get; init; } = 24;

    /// <summary>
    /// The HLOD solids of a bent sheet-like template (a curved flange bar, a bent plate) are a few thin boxes, each
    /// oriented to its own piece of the sheet (<see cref="SheetSolids"/>), instead of boxes aligned to the OBB.
    /// </summary>
    public bool SheetSolids { get; init; }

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

    /// <summary>The sectorJob's <c>planeFractions</c> for L1..L3: thinner boxes are drawn as planes (4 triangles).</summary>
    public double[] PlaneFractions { get; init; } = [0.05, 0.1, 0.2];

    /// <summary>Pixels along the longest side of a silhouette view (<see cref="ProxyQuality"/>).</summary>
    public int SilhouetteResolution { get; init; } = 48;

    /// <summary>
    /// A level's stand-in must draw at most this share of the template's triangles; otherwise the level
    /// takes the next coarser level's parts when those pass, or stays the template itself (a <c>self</c>
    /// part, drawn with the template's own mesh LODs). 0 turns the gate off.
    /// </summary>
    public double MaxCostRatio { get; init; } = 0.5;

    /// <summary>
    /// A stand-in sharing at least <see cref="CloseSilhouette"/> of the silhouette may draw up to this share of
    /// the template's triangles instead (a pipe drawn as the shared cylinder). Never below <see cref="MaxCostRatio"/>.
    /// </summary>
    public double MaxCloseCostRatio { get; init; } = 0.8;

    public double CloseSilhouette { get; init; } = 0.93;

    /// <summary>
    /// Per level (L1..L3): the least silhouette the stand-in must share with the template, averaged over
    /// seven views (<see cref="LevelQuality.MeanSilhouette"/>). 0 turns the gate off.
    /// </summary>
    public double[] MinSilhouette { get; init; } = [0.8, 0.7, 0.5];

    /// <summary>The most a stand-in's extent may differ from the template's along an OBB axis (<see cref="LevelQuality.Size"/>). 0 turns the gate off.</summary>
    public double MaxSizeError { get; init; } = 0.15;

    /// <summary>
    /// The nearest distance (m) each fitted level is seen from (the sectorJob's <c>minDistances</c>), its
    /// <c>pixelsPerRadian</c> and half its <c>maxPixelError</c>: a cylinder part is drawn with 6, 12 or 24 sides, the
    /// fewest whose facets stay within the pixel error there (<see cref="ProxyQuality.CylinderSides"/>), for a
    /// placement of scale 1. The sectorJob makes the same choice per placement.
    /// </summary>
    public double[] LevelDistances { get; init; } = [15.0, 30.0, 60.0];

    public double PixelsPerRadian { get; init; } = 1200.0;

    public double SidesPixelError { get; init; } = 2.0;

    /// <summary>
    /// The most a stand-in may add to the template's silhouette in its worst view (as a share of the template's area
    /// there), once the added area is larger than (<see cref="Allowance"/> x the level's distance) squared, for a
    /// placement of scale 1. Small parts are not held to it: what they add cannot be seen. 0 turns the gate off.
    /// </summary>
    public double MaxAdded { get; init; } = 0.25;

    /// <summary>The size, as a share of the distance, below which a difference is not worth acting on.</summary>
    public double Allowance { get; init; } = 0.025;

    /// <summary>
    /// How the template's largest placement stretches its three axes (many templates are unit shapes sized by their
    /// placements, a pipe much more along its length than across): sizes that are judged against a distance
    /// (<see cref="MaxAdded"/>, the cylinder's sides) are measured as that placement shows them.
    /// </summary>
    public double[] PlacementScale { get; init; } = [1.0, 1.0, 1.0];

    /// <summary>What a placement of <see cref="PlacementScale"/> makes of an area seen along a direction (template space, unit length).</summary>
    public double AreaScale(Geometry.Vec3 direction)
    {
        double x = PlacementScale[0], y = PlacementScale[1], z = PlacementScale[2];
        return x * y * z * Math.Sqrt(Math.Pow(direction.X / x, 2.0) + Math.Pow(direction.Y / y, 2.0) + Math.Pow(direction.Z / z, 2.0));
    }

    /// <summary>The length a placement of <see cref="PlacementScale"/> gives a template-space vector.</summary>
    public double ScaledLength(Geometry.Vec3 vector) =>
        new Geometry.Vec3(vector.X * PlacementScale[0], vector.Y * PlacementScale[1], vector.Z * PlacementScale[2]).Length;

    public bool HasGates => MaxCostRatio > 0.0 || MaxSizeError > 0.0 || MinSilhouette.Any(value => value > 0.0)
        || PlaneMinFill > 0.0 || PlaneMaxGap > 0.0 || PrismMinFill > 0.0 || PrismMaxGap > 0.0;

    /// <summary>
    /// A level may be drawn as one profile prism (an outline extruded along an OBB axis, a variant of the
    /// deformable <c>t-deform-prism-N</c>) when that passes the gates and is cheaper. Needs the gates.
    /// </summary>
    public bool ProfileStandIns { get; init; } = true;

    /// <summary>The share of a level's triangles a profile prism must save to take the level.</summary>
    public double ProfileMinSaving { get; init; } = 0.1;

    /// <summary>
    /// A level may be drawn as one plane (a single thin box over the OBB face) only when the template covers at least
    /// this share of the face (64 x 64 raster along the thin axis); otherwise the multi-part fit or the template is
    /// used. 0 = off.
    /// </summary>
    public double PlaneMinFill { get; init; }

    /// <summary>
    /// A plane (or a part of a multi-part fit) is refused when the largest empty disc the template leaves inside its
    /// footprint (64 x 64 raster) has a radius above this fraction of the template's bounding-box diagonal, however
    /// small the opening is as a share of the area. 0 = off.
    /// </summary>
    public double PlaneMaxGap { get; init; }

    /// <summary>
    /// The gap limit of profile prisms, same unit as <see cref="PlaneMaxGap"/>. Null (or 0) = unset: prisms use
    /// <see cref="PlaneMaxGap"/>. Plane gates ignore it.
    /// </summary>
    public double? PrismMaxGap { get; init; }

    /// <summary>The prism gap limit in effect: <see cref="PrismMaxGap"/> when set, else <see cref="PlaneMaxGap"/>. 0 = off.</summary>
    public double PrismGapLimit => PrismMaxGap is > 0.0 ? PrismMaxGap.Value : PlaneMaxGap;

    /// <summary>
    /// A profile prism stand-in is rejected when its outline sticks out of the template's local bounds by more than
    /// max(0.02 m, 2 % of the diagonal), or when the template covers less than this share of the outline's area. 0 = off.
    /// </summary>
    public double PrismMinFill { get; init; }

    /// <summary>The fit of <c>proxy_lod.py</c>: every level is the fitted stand-in, whatever it costs.</summary>
    public ProxySettings WithoutGates() => this with { MaxCostRatio = 0.0, MaxSizeError = 0.0, MinSilhouette = [0.0, 0.0, 0.0], MaxAdded = 0.0, PlaneMinFill = 0.0, PlaneMaxGap = 0.0, PrismMaxGap = null, PrismMinFill = 0.0 };

    public void Validate()
    {
        if (Budgets.Length != ProxyFitter.FittedLevels - 1 || Overfill.Length != ProxyFitter.FittedLevels - 1)
            throw new ArgumentException("budgets and overfill take two values (L1, L2)");
        if (Budgets.Min() < 1)
            throw new ArgumentException("budgets must be at least 1");
        if (Resolution < 1 || MinCells < 1 || Seeds < 1)
            throw new ArgumentException("resolution, min cells and seeds must be positive");
        if (MinSilhouette.Length != ProxyFitter.FittedLevels || MinSilhouette.Any(value => value < 0.0 || value > 1.0))
            throw new ArgumentException("min silhouette takes three values in 0..1 (L1, L2, L3)");
        if (MaxCostRatio < 0.0 || MaxSizeError < 0.0)
            throw new ArgumentException("max cost ratio and max size error must not be negative");
        if (PlaneMinFill is < 0.0 or > 1.0 || PrismMinFill is < 0.0 or > 1.0)
            throw new ArgumentException("plane and prism min fill take a value in 0..1");
        if (PlaneMaxGap is < 0.0 or > 1.0)
            throw new ArgumentException("plane max gap takes a value in 0..1");
        if (PrismMaxGap is < 0.0 or > 1.0)
            throw new ArgumentException("prism max gap takes a value in 0..1");
    }
}
