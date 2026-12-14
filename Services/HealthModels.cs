namespace DSHLauncher;

internal enum HealthState { Unknown, Healthy, Degraded, Unhealthy, Stopped, Skipped }

internal sealed record ComponentHealth(string Name, HealthState State, string Detail, long? LatencyMs = null)
{
    public static ComponentHealth Unknown(string name) => new(name, HealthState.Unknown, "not checked yet");
}

/// <summary>CPU/memory of one managed process.</summary>
internal sealed record ProcessResourceSample(string Role, int Pid, long WorkingSetBytes, long PrivateBytes, double CpuPercent, bool Alive);

internal sealed record GpuSample(string Name, double? UtilizationPercent, double? VramUsedMb, double? VramTotalMb, double? TemperatureC, string Source)
{
    public double? VramPercent => VramUsedMb.HasValue && VramTotalMb is > 0 ? VramUsedMb * 100.0 / VramTotalMb : null;
}

/// <summary>
/// One consistent reading of the whole system. Liveness answers "is it running?" (process alive and answering HTTP);
/// readiness answers "can it serve?" (health says ok AND the expected model is advertised, optionally a real generation worked).
/// </summary>
internal sealed record HealthSnapshot(
    DateTime Time,
    ComponentHealth InferenceLiveness,
    ComponentHealth InferenceReadiness,
    ComponentHealth Dsh,
    ComponentHealth DshProcess,
    ComponentHealth Searxng,
    IReadOnlyList<ProcessResourceSample> Processes,
    IReadOnlyList<GpuSample> Gpus,
    GenerationProbeResult? LastProbe,
    DateTime? LastProbeTime)
{
    public static HealthSnapshot Empty { get; } = new(DateTime.MinValue,
        ComponentHealth.Unknown("Inference (liveness)"), ComponentHealth.Unknown("Inference (readiness)"),
        ComponentHealth.Unknown("DSH Web"), ComponentHealth.Unknown("DSH process"), ComponentHealth.Unknown("SearXNG"), [], [], null, null);

    public bool InferenceUsable => InferenceReadiness.State == HealthState.Healthy;
}
