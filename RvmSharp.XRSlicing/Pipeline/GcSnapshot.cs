namespace RvmSharp.XRSlicing.Pipeline;

/// <summary>Garbage collector counters at one moment; <see cref="Since"/> describes what a phase cost. Log lines only.</summary>
public readonly record struct GcSnapshot(int Gen0, int Gen1, int Gen2, TimeSpan Pause, long Allocated)
{
    public static GcSnapshot Take() =>
        new(GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalPauseDuration(), GC.GetTotalAllocatedBytes());

    public string Since(GcSnapshot start) =>
        $"GC gen0/1/2 {Gen0 - start.Gen0:N0}/{Gen1 - start.Gen1:N0}/{Gen2 - start.Gen2:N0}, pause {(Pause - start.Pause).TotalSeconds:F1}s, allocated {(Allocated - start.Allocated) / 1048576.0:N0} MB";
}
