using System.Buffers.Binary;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using LatencyForge.Broker.Ipc;
using LatencyForge.Broker.Optimizer;
using LatencyForge.Broker.Pci;
using LatencyForge.Broker.Rollback;
using LatencyForge.Broker.Safety;
using LatencyForge.Broker.Scheduling;
using LatencyForge.Broker.Topology;
using LatencyForge.Collector.Ipc;
using LatencyForge.Core.Clock;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;
using LatencyForge.Core.Security;
using Xunit;

namespace LatencyForge.Tests;

public sealed class EndToEndIpcTests
{
    private static readonly JsonSerializerOptions CamelJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    [Fact]
    public void CrossIntegritySecurity_AppliesMediumIntegrityLabelToNamedPipe()
    {
        string pipeName = $"LatencyForge.Test.Label.{Guid.NewGuid():N}";
        using var server = NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            4096,
            4096,
            new PipeSecurity());

        bool ok = CrossIntegritySecurity.TrySetMediumIntegrityLabel(server.SafePipeHandle, out int err);
        Assert.True(ok, $"TrySetMediumIntegrityLabel failed with Win32 error {err}");
        Assert.Equal(0, err);
    }

    [Fact]
    public void CrossIntegritySecurity_AppliesReadDaclAndMediumLabelToSharedMemory()
    {
        string shmName = $"Local\\LatencyForge.Test.Shm.{Guid.NewGuid():N}";
        using var mmf = MemoryMappedFile.CreateOrOpen(shmName, 4096, MemoryMappedFileAccess.ReadWrite);
        using var identity = WindowsIdentity.GetCurrent();
        Assert.NotNull(identity.User);

        bool ok = CrossIntegritySecurity.TrySetSharedMemoryReadDaclAndMediumLabel(
            mmf.SafeMemoryMappedFileHandle,
            identity.User!.Value,
            out int err);
        Assert.True(ok, $"TrySetSharedMemoryReadDaclAndMediumLabel failed with Win32 error {err}");
        Assert.Equal(0, err);
    }

    [Fact]
    public async Task CollectorHost_EndToEndPipeAndSharedMemoryRoundTrip()
    {
        string testPipeName = $"LatencyForge.Test.Collector.{Guid.NewGuid():N}";
        uint selfPid = (uint)Environment.ProcessId;
        using var host = new CollectorHost(testPipeName, (pid, _) => pid == selfPid);
        host.Start(startIpcServer: true, armFlightRecorder: false);
        try
        {
            await Task.Delay(300);

            // 1. GetHealth over Named Pipe
            PipeResponse healthResp = await SendPipeAsync(testPipeName, "GetHealth", null);
            Assert.True(healthResp.Success, healthResp.ErrorMessage);
            var health = JsonSerializer.Deserialize<CollectorSelfHealth>(healthResp.PayloadJson!, CamelJson);
            Assert.NotNull(health);
            Assert.True(health!.IsRunning);

            // 2. Start session over Named Pipe (camelCase payload)
            PipeResponse startResp = await SendPipeAsync(
                testPipeName,
                "Start",
                new { targetProcessId = (uint?)null, targetProcessName = (string?)null });
            Assert.True(startResp.Success, startResp.ErrorMessage);

            // 3. GetSnapshot over Named Pipe
            PipeResponse snapResp = await SendPipeAsync(testPipeName, "GetSnapshot", null);
            Assert.True(snapResp.Success, snapResp.ErrorMessage);
            var pipeSnap = JsonSerializer.Deserialize<SessionSnapshot>(snapResp.PayloadJson!, CamelJson);
            Assert.NotNull(pipeSnap);
            Assert.True(pipeSnap!.Health.IsRunning);

            // 4. Shared Memory seqlock read check
            string shmName = string.IsNullOrEmpty(host.ActiveShmName)
                ? IpcConstants.LocalTelemetryShmName
                : host.ActiveShmName;
            using var mmf = MemoryMappedFile.OpenExisting(shmName, MemoryMappedFileRights.Read);
            using var accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            accessor.Read(0, out SharedTelemetryHeader header);
            Assert.Equal(SharedTelemetryHeader.MagicValue, header.Magic);
            Assert.True(header.PayloadLength > 0);
            Assert.Equal(0, header.WriteSequence & 1);

            byte[] payload = new byte[header.PayloadLength];
            accessor.ReadArray(header.PayloadOffset, payload, 0, payload.Length);
            var shmSnap = JsonSerializer.Deserialize<SessionSnapshot>(payload, CamelJson);
            Assert.NotNull(shmSnap);
            Assert.True(shmSnap!.Health.IsRunning);

            // 5. Arm / Status / Disarm FlightRecorder round-trip
            PipeResponse armResp = await SendPipeAsync(
                testPipeName,
                "ArmFlightRecorder",
                new { dpcThresholdUs = 1200.0 });
            Assert.True(armResp.Success, armResp.ErrorMessage);

            PipeResponse statusArmedResp = await SendPipeAsync(
                testPipeName,
                "GetFlightRecorderStatus",
                null);
            Assert.True(statusArmedResp.Success, statusArmedResp.ErrorMessage);
            using (var statusDoc = JsonDocument.Parse(statusArmedResp.PayloadJson!))
            {
                Assert.True(statusDoc.RootElement.GetProperty("isArmed").GetBoolean());
            }

            PipeResponse disarmResp = await SendPipeAsync(
                testPipeName,
                "DisarmFlightRecorder",
                null);
            Assert.True(disarmResp.Success, disarmResp.ErrorMessage);

            PipeResponse statusDisarmedResp = await SendPipeAsync(
                testPipeName,
                "GetFlightRecorderStatus",
                null);
            Assert.True(statusDisarmedResp.Success, statusDisarmedResp.ErrorMessage);
            using (var statusDoc = JsonDocument.Parse(statusDisarmedResp.PayloadJson!))
            {
                Assert.False(statusDoc.RootElement.GetProperty("isArmed").GetBoolean());
            }

            // 6. TriggerBlackBox over Named Pipe
            PipeResponse bbResp = await SendPipeAsync(
                testPipeName,
                "TriggerBlackBox",
                new { notes = "e2e-test" });
            Assert.True(bbResp.Success, bbResp.ErrorMessage);
            var bundle = JsonSerializer.Deserialize<FlightRecorderBundle>(bbResp.PayloadJson!, CamelJson);
            Assert.NotNull(bundle);

            // 7. Stop over Named Pipe
            PipeResponse stopResp = await SendPipeAsync(testPipeName, "Stop", null);
            Assert.True(stopResp.Success, stopResp.ErrorMessage);
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public async Task BrokerServer_HandlesReadOnlyCommandsAndBothJsonCasings()
    {
        string testPipeName = $"LatencyForge.Test.Broker.{Guid.NewGuid():N}";
        string tempDir = Path.Combine(Path.GetTempPath(), $"lf_broker_e2e_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var guard = new AntiCheatGuard();
            var topology = new Win32TopologyService();
            var journal = new TransactionalJournal(tempDir);
            var scheduler = new ProcessSchedulerService(guard, topology, Path.Combine(tempDir, "rules.json"));
            var interrupt = new InterruptPolicyService(journal, guard, expertModeConfirmed: false);
            var optimizer = new WindowsOptimizerService(journal, guard);
            uint selfPid = (uint)Environment.ProcessId;
            var server = new BrokerServer(guard, topology, scheduler, journal, interrupt, optimizer, testPipeName, (pid, _) => pid == selfPid);

            using var cts = new CancellationTokenSource();
            Task serverTask = Task.Run(() => server.RunAsync(cts.Token));
            await Task.Delay(250);

            try
            {
                string[] simpleCommands =
                [
                    "Ping",
                    "GetTopology",
                    "ListPciDevices",
                    "ListOptimizerTweaks",
                    "InspectDriverAges",
                    "GetPowerPlanSettings",
                    "RunPreFlightChecks",
                    "ListRollbackTransactions"
                ];

                foreach (string cmd in simpleCommands)
                {
                    PipeResponse resp = await SendPipeAsync(testPipeName, cmd, null);
                    Assert.True(resp.Success, $"Broker command '{cmd}' failed: {resp.ErrorMessage}");
                    Assert.False(string.IsNullOrWhiteSpace(resp.PayloadJson));
                }

                // camelCase payload
                PipeResponse camelResolve = await SendPipeAsync(
                    testPipeName,
                    "ResolveDriverToPci",
                    new { driverImageName = "nvlddmkm.sys" });
                Assert.True(camelResolve.Success, camelResolve.ErrorMessage);

                // PascalCase payload
                PipeResponse pascalResolve = await SendPipeAsync(
                    testPipeName,
                    "ResolveDriverToPci",
                    new { DriverImageName = "nvlddmkm.sys" });
                Assert.True(pascalResolve.Success, pascalResolve.ErrorMessage);

                // Toggle expert mode with PascalCase Enabled
                PipeResponse expPascal = await SendPipeAsync(
                    testPipeName,
                    "SetExpertMode",
                    new { Enabled = true });
                Assert.True(expPascal.Success, expPascal.ErrorMessage);
                Assert.Equal("true", expPascal.PayloadJson);

                // Clean Shutdown command exits RunAsync promptly
                PipeResponse shutdownResp = await SendPipeAsync(testPipeName, "Shutdown", null);
                Assert.True(shutdownResp.Success, shutdownResp.ErrorMessage);
                Task completed = await Task.WhenAny(serverTask, Task.Delay(3000));
                Assert.Same(serverTask, completed);
            }
            finally
            {
                cts.Cancel();
                await Task.WhenAny(serverTask, Task.Delay(2000));
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task BrokerServer_RejectsUnauthorizedPipeClient()
    {
        string testPipeName = $"LatencyForge.Test.Broker.Deny.{Guid.NewGuid():N}";
        string tempDir = Path.Combine(Path.GetTempPath(), $"lf_broker_deny_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var guard = new AntiCheatGuard();
            var topology = new Win32TopologyService();
            var journal = new TransactionalJournal(tempDir);
            var scheduler = new ProcessSchedulerService(guard, topology, Path.Combine(tempDir, "rules.json"));
            var interrupt = new InterruptPolicyService(journal, guard, expertModeConfirmed: false);
            var optimizer = new WindowsOptimizerService(journal, guard);
            var server = new BrokerServer(guard, topology, scheduler, journal, interrupt, optimizer, testPipeName, (_, _) => false);

            using var cts = new CancellationTokenSource();
            Task serverTask = Task.Run(() => server.RunAsync(cts.Token));
            await Task.Delay(250);

            try
            {
                await Assert.ThrowsAnyAsync<IOException>(() => SendPipeAsync(testPipeName, "Ping", null));
            }
            finally
            {
                cts.Cancel();
                await Task.WhenAny(serverTask, Task.Delay(2000));
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CollectorHost_RejectsUnauthorizedPipeClient()
    {
        string testPipeName = $"LatencyForge.Test.Collector.Deny.{Guid.NewGuid():N}";
        using var host = new CollectorHost(testPipeName, (_, _) => false);
        host.Start(startIpcServer: true, armFlightRecorder: false);
        try
        {
            await Task.Delay(250);
            await Assert.ThrowsAnyAsync<IOException>(() => SendPipeAsync(testPipeName, "GetHealth", null));
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public void PipeClientAuthenticator_AllowsOnlyExpectedUiPaths()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string brokerReleaseDir = Path.Combine(repoRoot, "src", "LatencyForge.Broker", "bin", "Release", "net10.0-windows");
        string uiReleaseExe = Path.Combine(repoRoot, "src", "LatencyForge.UI", "bin", "Release", "net10.0-windows", "LatencyForge.UI.exe");
        string uiX64ReleaseExe = Path.Combine(repoRoot, "src", "LatencyForge.UI", "bin", "x64", "Release", "net10.0-windows", "LatencyForge.UI.exe");
        string colocatedDir = Path.Combine(Path.GetTempPath(), "LF_Colocated");
        string colocatedUi = Path.Combine(colocatedDir, "LatencyForge.UI.exe");

        Assert.True(PipeClientAuthenticator.IsAllowedUiClientPath(colocatedUi, colocatedDir));
        Assert.True(PipeClientAuthenticator.IsAllowedUiClientPath(uiReleaseExe, brokerReleaseDir));
        Assert.True(PipeClientAuthenticator.IsAllowedUiClientPath(uiX64ReleaseExe, brokerReleaseDir));

        Assert.False(PipeClientAuthenticator.IsAllowedUiClientPath(@"C:\Temp\LatencyForge.UI.exe", brokerReleaseDir));
        Assert.False(PipeClientAuthenticator.IsAllowedUiClientPath(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", brokerReleaseDir));
        Assert.False(PipeClientAuthenticator.IsAllowedUiClientPath(@"\\server\share\LatencyForge.UI.exe", brokerReleaseDir));
        Assert.False(PipeClientAuthenticator.IsAllowedUiClientPath(Path.Combine(colocatedDir, "..", "Evil", "LatencyForge.UI.exe"), colocatedDir));
        Assert.False(PipeClientAuthenticator.IsAllowedUiClientPath(null, brokerReleaseDir));
    }

    [Fact]
    public void SiblingExecutables_ExistRelativeToUiReleaseOutput()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string uiExe = Path.Combine(repoRoot, "src", "LatencyForge.UI", "bin", "Release", "net10.0-windows", "LatencyForge.UI.exe");
        string collectorExe = Path.Combine(repoRoot, "src", "LatencyForge.Collector", "bin", "Release", "net10.0-windows", "LatencyForge.Collector.exe");
        string brokerExe = Path.Combine(repoRoot, "src", "LatencyForge.Broker", "bin", "Release", "net10.0-windows", "LatencyForge.Broker.exe");

        Assert.True(File.Exists(uiExe), $"Missing UI exe: {uiExe}");
        Assert.True(File.Exists(collectorExe), $"Missing Collector exe: {collectorExe}");
        Assert.True(File.Exists(brokerExe), $"Missing Broker exe: {brokerExe}");
    }

    private static async Task<PipeResponse> SendPipeAsync(string pipeName, string command, object? payload)
    {
        using var pipe = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            PipeOptions.Asynchronous,
            TokenImpersonationLevel.None,
            HandleInheritability.None);
        await pipe.ConnectAsync(3000);

        var req = new PipeRequest(
            Guid.NewGuid().ToString("N"),
            command,
            payload is null ? null : JsonSerializer.Serialize(payload),
            QpcClock.GetTimestamp());

        byte[] reqBytes = JsonSerializer.SerializeToUtf8Bytes(req, CamelJson);
        byte[] lenBuf = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, reqBytes.Length);
        await pipe.WriteAsync(lenBuf);
        await pipe.WriteAsync(reqBytes);
        await pipe.FlushAsync();

        await ReadExactAsync(pipe, lenBuf);
        int respLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        byte[] respBytes = new byte[respLen];
        await ReadExactAsync(pipe, respBytes);

        return JsonSerializer.Deserialize<PipeResponse>(respBytes, CamelJson)!;
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset));
            if (n == 0) throw new EndOfStreamException("Unexpected end of pipe stream.");
            offset += n;
        }
    }
}
