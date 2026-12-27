using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.CsProj;
using BenchmarkDotNet.Toolchains.DotNetCli;

namespace LatencyForge.Benchmarks;

internal static class Program
{
    public static void Main(string[] args)
    {
        var net10WinToolchain = CsProjCoreToolchain.From(
            new NetCoreAppSettings(
                targetFrameworkMoniker: "net10.0-windows",
                runtimeFrameworkVersion: null,
                name: ".NET 10.0-windows"));

        var config = ManualConfig.Create(DefaultConfig.Instance)
            .WithArtifactsPath(Path.Combine(Path.GetTempPath(), "LatencyForge_Benchmarks"))
            .AddJob(Job.ShortRun
                .WithToolchain(net10WinToolchain)
                .WithPowerPlan(PowerPlan.UserPowerPlan));

        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
    }
}
