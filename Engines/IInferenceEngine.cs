namespace DSHLauncher;

/// <summary>What an engine can and cannot do; the UI and orchestrator adapt to this instead of testing for specific engines.</summary>
internal sealed record EngineCapabilities(
    string ModelSource,
    bool HasEmbeddedMonitor,
    bool LauncherDefinesArguments,
    bool SupportsRestartWhenOwned,
    bool BindsConfigurableAddress);

/// <summary>Everything an engine needs for one launch. Created by the orchestrator; engines never reach for globals.</summary>
internal sealed class EngineContext
{
    public required LauncherOptions Options { get; init; }
    public required LaunchRequest Request { get; init; }
    public required ProcessSupervisor Supervisor { get; init; }
    public required Action<string> Status { get; init; }
    /// <summary>Environment variables for DSH with any secret: references already resolved.</summary>
    public required IReadOnlyDictionary<string, string> Environment { get; init; }
    public SecretStore? Secrets { get; init; }
}

/// <summary>The outcome of starting (or deciding to reuse) an inference server.</summary>
internal sealed record EngineStartResult
{
    public required string ServedModelId { get; init; }
    public required string BaseUrl { get; init; }
    public string HostAndPort { get; init; } = "";
    public string ApiKey { get; init; } = "";
    public bool StartedByLauncher { get; init; }
    public bool Reused { get; init; }
    public string InferenceLog { get; init; } = "";
    public string StdoutLog { get; init; } = "";
    public string StderrLog { get; init; } = "";
    public ManagedProcess? Process { get; init; }
    public ExposureAssessment Exposure { get; init; } = new(ExposureKind.Loopback, "127.0.0.1", ["127.0.0.1"]);
    public IReadOnlyList<string> Notes { get; init; } = [];
    /// <summary>For Strata: the model ID the profile resolves to, checked against /v1/models during verification.</summary>
    public string? ExpectedModelId { get; init; }
    public string StrataExecutable { get; init; } = "";
    public string StrataDirectory { get; init; } = "";
    public string StrataProfileDirectory { get; init; } = "";
}

internal sealed record EngineHealth(bool Alive, bool Ready, string Detail);

/// <summary>
/// An inference backend. The orchestrator drives every engine through the same five steps and contains no
/// llama.cpp- or Strata-specific logic; adding a backend means adding one implementation and registering it.
/// </summary>
internal interface IInferenceEngine
{
    InferenceEngine Id { get; }
    string Name { get; }
    EngineCapabilities Capabilities { get; }

    /// <summary>Checks prerequisites and policy (paths, arguments, network exposure) without starting anything.</summary>
    Task ValidateAsync(EngineContext context, CancellationToken cancellationToken);

    /// <summary>Starts the server, or decides to reuse a healthy one. Returns as soon as the process is launched.</summary>
    Task<EngineStartResult> StartAsync(EngineContext context, CancellationToken cancellationToken);

    /// <summary>Waits until the server is healthy and serves the expected model. Returns the result with any identity learned.</summary>
    Task<EngineStartResult> VerifyAsync(EngineContext context, EngineStartResult started, CancellationToken cancellationToken);

    Task<EngineHealth> GetHealthAsync(EngineStartResult started, CancellationToken cancellationToken);

    /// <summary>Stops the server if (and only if) this launcher owns it.</summary>
    Task StopAsync(EngineContext context, EngineStartResult started, CancellationToken cancellationToken);
}

internal sealed record EngineDescriptor(InferenceEngine Id, string DisplayName, string Description, string Badge, Func<IInferenceEngine> Factory);

/// <summary>The set of engines the launcher can drive. The engine-selection screen is built from this list.</summary>
internal static class EngineRegistry
{
    private static readonly List<EngineDescriptor> Descriptors =
    [
        new(InferenceEngine.LlamaCpp, "llama.cpp", "Direct GGUF model file with custom llama-server arguments", "GGUF", () => new LlamaEngine()),
        new(InferenceEngine.Strata, "Strata Terminal", "Saved Strata serving profile with embedded interactive monitor", "PROFILES", () => new StrataEngine())
    ];

    public static IReadOnlyList<EngineDescriptor> All => Descriptors;

    public static EngineDescriptor Get(InferenceEngine id) =>
        Descriptors.FirstOrDefault(d => d.Id == id) ?? throw new NotSupportedException($"No inference engine is registered for {id}.");

    public static IInferenceEngine Create(InferenceEngine id) => Get(id).Factory();

    /// <summary>Registers an additional engine (replaces an existing registration for the same ID).</summary>
    public static void Register(EngineDescriptor descriptor)
    {
        Descriptors.RemoveAll(d => d.Id == descriptor.Id);
        Descriptors.Add(descriptor);
    }
}
