using System.Text.Json;
using LatencyForge.Broker.Ipc;
using LatencyForge.Broker.Optimizer;
using LatencyForge.Broker.Pci;
using LatencyForge.Broker.Rollback;
using LatencyForge.Broker.Safety;
using LatencyForge.Broker.Scheduling;
using LatencyForge.Broker.Topology;
using LatencyForge.Core.Security;

namespace LatencyForge.Broker;

internal static class Program
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true
    };

    public static async Task<int> Main(string[] args)
    {
        bool isHeadless = args.Length == 0 || args.Any(a => a.Equals("--headless", StringComparison.OrdinalIgnoreCase));
        ConsoleHelper.AttachParentConsoleIfInteractiveCli(isHeadless);

        var antiCheatGuard = new AntiCheatGuard();
        var topologyService = new Win32TopologyService();
        var journal = new TransactionalJournal();
        var schedulerService = new ProcessSchedulerService(antiCheatGuard, topologyService);
        var interruptService = new InterruptPolicyService(journal, antiCheatGuard, expertModeConfirmed: false);
        var optimizerService = new WindowsOptimizerService(journal, antiCheatGuard);

        if (args.Any(a => a.Equals("--dump-topology", StringComparison.OrdinalIgnoreCase)))
        {
            var topo = await topologyService.GetTopologyAsync(forceRefresh: true).ConfigureAwait(false);
            Console.WriteLine(JsonSerializer.Serialize(topo, PrettyJson));
            return 0;
        }

        if (args.Any(a => a.Equals("--dump-pci", StringComparison.OrdinalIgnoreCase)))
        {
            var pci = await interruptService.EnumeratePciDevicesAsync().ConfigureAwait(false);
            Console.WriteLine(JsonSerializer.Serialize(pci, PrettyJson));
            return 0;
        }

        if (args.Any(a => a.Equals("--dump-tweaks", StringComparison.OrdinalIgnoreCase)))
        {
            var tweaks = await optimizerService.GetTweaksAsync().ConfigureAwait(false);
            Console.WriteLine(JsonSerializer.Serialize(tweaks, PrettyJson));
            return 0;
        }

        if (args.Any(a => a.Equals("--dump-power", StringComparison.OrdinalIgnoreCase)))
        {
            var power = await optimizerService.GetPowerPlanSettingsAsync().ConfigureAwait(false);
            Console.WriteLine(JsonSerializer.Serialize(power, PrettyJson));
            return 0;
        }

        if (args.Any(a => a.Equals("--dump-preflight", StringComparison.OrdinalIgnoreCase)))
        {
            var checks = await optimizerService.RunPreFlightChecksAsync().ConfigureAwait(false);
            Console.WriteLine(JsonSerializer.Serialize(checks, PrettyJson));
            return 0;
        }

        if (args.Any(a => a.Equals("--dump-drivers", StringComparison.OrdinalIgnoreCase)))
        {
            var drivers = await optimizerService.InspectDriverAgesAsync().ConfigureAwait(false);
            Console.WriteLine(JsonSerializer.Serialize(drivers, PrettyJson));
            return 0;
        }

        if (args.Any(a => a.Equals("--headless", StringComparison.OrdinalIgnoreCase)) || args.Length == 0)
        {
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            var server = new BrokerServer(
                antiCheatGuard,
                topologyService,
                schedulerService,
                journal,
                interruptService,
                optimizerService);

            await server.RunAsync(cts.Token).ConfigureAwait(false);
            return 0;
        }

        Console.Error.WriteLine("Usage: LatencyForge.Broker [--headless | --dump-topology | --dump-pci | --dump-tweaks | --dump-power | --dump-preflight | --dump-drivers]");
        return 1;
    }
}
