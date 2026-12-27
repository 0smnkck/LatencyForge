namespace LatencyForge.Core.Contracts;

public static class IpcConstants
{
    public const string CollectorPipeName = "LatencyForge.Collector.Pipe";
    public const string BrokerPipeName = "LatencyForge.Broker.Pipe";

    public const string GlobalTelemetryShmName = @"Global\LatencyForge.Telemetry.Shm";
    public const string LocalTelemetryShmName = @"Local\LatencyForge.Telemetry.Shm";
    public const int DefaultTelemetryShmBytes = 4 * 1024 * 1024; // 4 MiB

    public const int DefaultPipeConnectTimeoutMs = 3_000;
    public const int DefaultPipeReadTimeoutMs = 10_000;
    public const int MaxIpcMessageBytes = 16 * 1024 * 1024;

    public static string DefaultDataDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "LatencyForge");

    public static string DefaultRollbackDirectory => Path.Combine(DefaultDataDirectory, "Rollback");
    public static string DefaultBundlesDirectory => Path.Combine(DefaultDataDirectory, "Bundles");
    public static string DefaultRulesFilePath => Path.Combine(DefaultDataDirectory, "process-rules.json");
}
