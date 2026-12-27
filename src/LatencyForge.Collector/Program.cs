using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using LatencyForge.Collector.Etw;
using LatencyForge.Collector.Ipc;
using LatencyForge.Core.Clock;
using LatencyForge.Core.Models;
using LatencyForge.Core.Security;

namespace LatencyForge.Collector;

internal static class Program
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task<int> Main(string[] args)
    {
        ConsoleHelper.AttachParentConsoleIfInteractiveCli(isHeadless: HasFlag(args, "--headless"));

        if (args.Length == 0 || HasFlag(args, "--help") || HasFlag(args, "-h"))
        {
            PrintUsage();
            return 0;
        }

        if (HasFlag(args, "--self-test"))
        {
            return await RunSelfTestAsync().ConfigureAwait(false);
        }

        if (TryGetArgValue(args, "--record-seconds", out string? secStr))
        {
            int seconds = int.TryParse(secStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) && s > 0 ? s : 5;
            TryGetArgValue(args, "--out", out string? outPath);
            uint? pid = TryGetUIntArg(args, "--pid");
            TryGetArgValue(args, "--process", out string? procName);
            return await RunRecordModeAsync(seconds, outPath, pid, procName).ConfigureAwait(false);
        }

        if (HasFlag(args, "--headless"))
        {
            bool arm = HasFlag(args, "--arm-flight-recorder");
            uint? pid = TryGetUIntArg(args, "--pid");
            TryGetArgValue(args, "--process", out string? procName);
            return await RunHeadlessModeAsync(arm, pid, procName).ConfigureAwait(false);
        }

        Console.Error.WriteLine($"Unknown arguments: {string.Join(' ', args)}");
        PrintUsage();
        return 1;
    }

    private static async Task<int> RunSelfTestAsync()
    {
        var sw = Stopwatch.StartNew();

        // 1. SPSC ring buffer synthetic throughput & zero-drop check
        int ringItems = 16_384;
        int ringRead = 0;
        using (var testRing = new UnmanagedSpscRingBuffer(16_384))
        {
            for (int i = 0; i < ringItems; i++)
            {
                RawKernelSample sample = new()
                {
                    Kind = KernelEventKind.Dpc,
                    CpuIndex = (ushort)(i & 7),
                    StartQpc = i * 100L,
                    EndQpc = i * 100L + 50L,
                    RoutineOrBase = 0xFFFF_F800_0001_0000UL
                };
                testRing.TryWrite(in sample);
            }

            while (testRing.TryRead(out _))
            {
                ringRead++;
            }

            if (ringRead != ringItems || testRing.DropCount != 0)
            {
                Console.Error.WriteLine($"SPSC self-test failed: read={ringRead}, expected={ringItems}, drops={testRing.DropCount}");
                return 2;
            }
        }

        // 2. KernelModuleMap Win11 24H2 NULL filter & nested ISR-in-DPC union subtraction check
        var map = new KernelModuleMap();
        map.RegisterLoad(0, 4096, "null_poison.sys", 1); // Must be ignored
        map.RegisterLoad(0xFFFF_F800_1000_0000UL, 0x10000, @"\SystemRoot\System32\drivers\nvlddmkm.sys", 10);
        map.RegisterLoad(0xFFFF_F800_2000_0000UL, 0x10000, @"\SystemRoot\System32\drivers\dxgkrnl.sys", 10);

        var agg = new DpcIsrAggregator(map);
        long t0 = QpcClock.MicrosecondsToQpc(1000);
        // Nested ISR [140, 150) inside Outer ISR [120, 170) inside DPC [100, 200) -> exclusive DPC MUST be 50 us, NOT 40 us!
        agg.ProcessSample(new RawKernelSample
        {
            Kind = KernelEventKind.Isr,
            CpuIndex = 0,
            StartQpc = t0 + QpcClock.MicrosecondsToQpc(140),
            EndQpc = t0 + QpcClock.MicrosecondsToQpc(150),
            RoutineOrBase = 0xFFFF_F800_2000_0100UL
        });
        agg.ProcessSample(new RawKernelSample
        {
            Kind = KernelEventKind.Isr,
            CpuIndex = 0,
            StartQpc = t0 + QpcClock.MicrosecondsToQpc(120),
            EndQpc = t0 + QpcClock.MicrosecondsToQpc(170),
            RoutineOrBase = 0xFFFF_F800_2000_0100UL
        });
        agg.ProcessSample(new RawKernelSample
        {
            Kind = KernelEventKind.Dpc,
            CpuIndex = 0,
            StartQpc = t0 + QpcClock.MicrosecondsToQpc(100),
            EndQpc = t0 + QpcClock.MicrosecondsToQpc(200),
            RoutineOrBase = 0xFFFF_F800_1000_0500UL
        });

        var (drivers, _, _, _) = agg.BuildStatsSnapshot();
        DriverLatencyStats? nvDriver = drivers.FirstOrDefault(static d => d.DriverName.Equals("nvlddmkm.sys", StringComparison.OrdinalIgnoreCase));
        bool nestedMathOk = nvDriver != null && Math.Abs(nvDriver.MaxDpcUs - 50.0) < 2.0;

        // 3. Probe real subsystems (PresentMon, NVML, EventLog, kernel module seed, SHM) safely for ~1.5s
        using var host = new CollectorHost();
        host.Start(startIpcServer: true, armFlightRecorder: false);
        await Task.Delay(1500).ConfigureAwait(false);
        CollectorSelfHealth health = host.BuildHealth();
        int seededModules = host.ModuleMap.ActiveCount;
        host.Stop();

        sw.Stop();

        var summary = new
        {
            Status = nestedMathOk ? "OK" : "DEGRADED",
            ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            SpscRingVerified = ringRead == ringItems,
            NestedIsrUnionSubtractionVerified = nestedMathOk,
            NestedDpcExclusiveUs = nvDriver != null ? Math.Round(nvDriver.MaxDpcUs, 2) : -1,
            SeededKernelModules = seededModules,
            PresentMonStatus = host.PresentMon.Status.ToString(),
            PresentMonApiVersion = host.PresentMon.ApiVersionString,
            PresentMonDll = host.PresentMon.LoadedDllPath,
            NvmlAvailable = host.Nvml.IsAvailable,
            EventLogActive = host.EventLog.IsActive,
            SharedMemoryName = host.ActiveShmName,
            Health = health
        };

        Console.WriteLine(JsonSerializer.Serialize(summary, PrettyJson));
        return nestedMathOk ? 0 : 3;
    }

    private static async Task<int> RunHeadlessModeAsync(bool armFlightRecorder, uint? pid, string? procName)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        using var host = new CollectorHost();
        host.Start(startIpcServer: true, armFlightRecorder: armFlightRecorder, targetPid: pid, targetProcessName: procName);

        Console.WriteLine($"LatencyForge.Collector headless running (Elevated={host.IsElevated}, ETW={host.Etw.IsActive}, PresentMon={host.PresentMon.Status}, SHM={host.ActiveShmName}).");
        await host.RunUntilCancelledAsync(cts.Token).ConfigureAwait(false);
        host.Stop();
        return 0;
    }

    private static async Task<int> RunRecordModeAsync(int seconds, string? outPath, uint? pid, string? procName)
    {
        using var host = new CollectorHost();
        host.Start(startIpcServer: false, armFlightRecorder: false, targetPid: pid, targetProcessName: procName);

        await Task.Delay(TimeSpan.FromSeconds(seconds)).ConfigureAwait(false);
        SessionSnapshot snapshot = host.BuildSnapshot();
        host.Stop();

        string json = JsonSerializer.Serialize(snapshot, PrettyJson);
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(outPath, json).ConfigureAwait(false);
            Console.WriteLine($"Recorded {snapshot.DurationSeconds:F1}s -> {outPath} (ETW={snapshot.Health.EtwSessionActive}, Drivers={snapshot.DriverStats.Count}, Events={snapshot.Health.EventsProcessedTotal}, Drops={snapshot.Health.EventsDroppedTotal})");
        }
        else
        {
            Console.WriteLine(json);
        }

        return 0;
    }

    private static bool HasFlag(string[] args, string flag) =>
        args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    private static bool TryGetArgValue(string[] args, string key, out string? value)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
            {
                value = args[i + 1];
                return true;
            }
        }
        value = null;
        return false;
    }

    private static uint? TryGetUIntArg(string[] args, string key) =>
        TryGetArgValue(args, key, out string? s) && uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint v)
            ? v
            : null;

    private static void PrintUsage()
    {
        Console.WriteLine("LatencyForge.Collector");
        Console.WriteLine("  --self-test                                  Run safe synthetic & read-only telemetry probe");
        Console.WriteLine("  --headless [--arm-flight-recorder] [--pid N] Run IPC Named Pipe + Shared Memory host");
        Console.WriteLine("  --record-seconds N [--out path] [--pid N]    Record live telemetry for N seconds");
    }
}
