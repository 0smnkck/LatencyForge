using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using LatencyForge.Broker.Optimizer;
using LatencyForge.Broker.Pci;
using LatencyForge.Broker.Rollback;
using LatencyForge.Broker.Safety;
using LatencyForge.Broker.Scheduling;
using LatencyForge.Broker.Topology;
using LatencyForge.Core.Clock;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;
using LatencyForge.Core.Security;

namespace LatencyForge.Broker.Ipc;

public sealed class BrokerServer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly string _pipeName;
    private readonly Func<uint, string?, bool> _clientAuthorizer;
    private readonly AntiCheatGuard _antiCheatGuard;
    private readonly Win32TopologyService _topologyService;
    private readonly ProcessSchedulerService _schedulerService;
    private readonly TransactionalJournal _journal;
    private readonly InterruptPolicyService _interruptService;
    private readonly WindowsOptimizerService _optimizerService;
    private CancellationTokenSource? _shutdownCts;

    public BrokerServer(
        AntiCheatGuard antiCheatGuard,
        Win32TopologyService topologyService,
        ProcessSchedulerService schedulerService,
        TransactionalJournal journal,
        InterruptPolicyService interruptService,
        WindowsOptimizerService optimizerService,
        string? pipeName = null)
        : this(
            antiCheatGuard,
            topologyService,
            schedulerService,
            journal,
            interruptService,
            optimizerService,
            pipeName,
            clientAuthorizer: null)
    {
    }

    internal BrokerServer(
        AntiCheatGuard antiCheatGuard,
        Win32TopologyService topologyService,
        ProcessSchedulerService schedulerService,
        TransactionalJournal journal,
        InterruptPolicyService interruptService,
        WindowsOptimizerService optimizerService,
        string? pipeName,
        Func<uint, string?, bool>? clientAuthorizer)
    {
        _antiCheatGuard = antiCheatGuard;
        _topologyService = topologyService;
        _schedulerService = schedulerService;
        _journal = journal;
        _interruptService = interruptService;
        _optimizerService = optimizerService;
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? IpcConstants.BrokerPipeName : pipeName;
        _clientAuthorizer = clientAuthorizer
            ?? (static (_, imagePath) => PipeClientAuthenticator.IsAllowedUiClientPath(imagePath, AppContext.BaseDirectory));
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using CancellationTokenSource internalCts = new();
        _shutdownCts = internalCts;
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, internalCts.Token);
        CancellationToken runCt = linkedCts.Token;

        // Verify any PendingReboot transactions if a reboot occurred since last start.
        try
        {
            await _journal.VerifyPendingRebootTransactionsAsync(runCt).ConfigureAwait(false);
        }
        catch
        {
            // Non-fatal on startup.
        }

        while (!runCt.IsCancellationRequested)
        {
            NamedPipeServerStream server = CreateSecuredPipeServer(_pipeName);
            try
            {
                await server.WaitForConnectionAsync(runCt).ConfigureAwait(false);
                if (!PipeClientAuthenticator.TryGetClientProcessIdentity(server.SafePipeHandle, out uint clientPid, out string? clientPath) ||
                    !_clientAuthorizer(clientPid, clientPath))
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                    continue;
                }

                _ = Task.Run(() => HandleClientAsync(server, runCt), runCt);
            }
            catch (OperationCanceledException)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                break;
            }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream stream, CancellationToken ct)
    {
        bool connectionExpertMode = false;
        await using (stream)
        {
            while (stream.IsConnected && !ct.IsCancellationRequested)
            {
                PipeRequest? request;
                try
                {
                    request = await ReadMessageAsync<PipeRequest>(stream, ct).ConfigureAwait(false);
                    if (request is null)
                    {
                        break;
                    }
                }
                catch
                {
                    break;
                }

                (PipeResponse response, bool updatedExpertMode) = await DispatchForConnectionAsync(request, connectionExpertMode, ct).ConfigureAwait(false);
                connectionExpertMode = updatedExpertMode;
                try
                {
                    await WriteMessageAsync(stream, response, ct).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                if (string.Equals(request.Command, "Shutdown", StringComparison.OrdinalIgnoreCase))
                {
                    try { _shutdownCts?.Cancel(); } catch { }
                    break;
                }
            }
        }
    }

    public async Task<PipeResponse> DispatchAsync(PipeRequest request, CancellationToken ct)
    {
        (PipeResponse response, _) = await DispatchForConnectionAsync(request, connectionExpertMode: false, ct).ConfigureAwait(false);
        return response;
    }

    private async Task<(PipeResponse Response, bool ExpertMode)> DispatchForConnectionAsync(
        PipeRequest request,
        bool connectionExpertMode,
        CancellationToken ct)
    {
        try
        {
            object? result;
            switch (request.Command)
            {
                case "SetExpertMode":
                    connectionExpertMode = ParseExpertModeToggle(request.PayloadJson);
                    result = connectionExpertMode;
                    break;
                case "ApplyInterruptPolicy":
                    result = await HandleApplyInterruptPolicyAsync(request.PayloadJson, connectionExpertMode, ct).ConfigureAwait(false);
                    break;
                default:
                    result = request.Command switch
                    {
                        "Ping" => true,
                        "GetTopology" => await _topologyService.GetTopologyAsync(forceRefresh: false, ct).ConfigureAwait(false),
                        "ListPciDevices" => await _interruptService.EnumeratePciDevicesAsync(ct).ConfigureAwait(false),
                        "ResolveDriverToPci" => await HandleResolveDriverToPciAsync(request.PayloadJson, ct).ConfigureAwait(false),
                        "GetAntiCheatStatus" => new
                        {
                            IsProtectedSessionActive = _antiCheatGuard.IsProtectedSessionActive(),
                            ActiveAntiCheats = _antiCheatGuard.GetActiveAntiCheats()
                        },
                        "ListProcesses" => await _schedulerService.EnumerateProcessesAsync(ct).ConfigureAwait(false),
                        "ApplyProcessRule" => await HandleApplyProcessRuleAsync(request.PayloadJson, ct).ConfigureAwait(false),
                        "GetProcessRules" => await _schedulerService.GetRulesAsync(ct).ConfigureAwait(false),
                        "DeleteProcessRule" => await HandleDeleteProcessRuleAsync(request.PayloadJson, ct).ConfigureAwait(false),
                        "ListOptimizerTweaks" => await _optimizerService.GetTweaksAsync(ct).ConfigureAwait(false),
                        "ApplyOptimizerTweak" => await HandleApplyOptimizerTweakAsync(request.PayloadJson, ct).ConfigureAwait(false),
                        "GetPowerPlanSettings" => await _optimizerService.GetPowerPlanSettingsAsync(ct).ConfigureAwait(false),
                        "InspectDriverAges" => await _optimizerService.InspectDriverAgesAsync(ct).ConfigureAwait(false),
                        "RunPreFlightChecks" => await _optimizerService.RunPreFlightChecksAsync(ct).ConfigureAwait(false),
                        "GetSnakeOilCatalog" => _optimizerService.GetSnakeOilCatalog(),
                        "ListRollbackTransactions" => await _journal.ListTransactionsAsync(ct).ConfigureAwait(false),
                        "RollbackTransaction" => await HandleRollbackTransactionAsync(request.PayloadJson, ct).ConfigureAwait(false),
                        "GenerateWinReRecoveryPack" => await HandleGenerateWinRePackAsync(request.PayloadJson, ct).ConfigureAwait(false),
                        "VerifyPendingReboot" => await _journal.VerifyPendingRebootTransactionsAsync(ct).ConfigureAwait(false),
                        "Shutdown" => new { ShuttingDown = true },
                        _ => throw new NotSupportedException($"Unknown Broker command: '{request.Command}'.")
                    };
                    break;
            }

            return (new PipeResponse(
                RequestId: request.RequestId,
                Success: true,
                ErrorCode: null,
                ErrorMessage: null,
                PayloadJson: JsonSerializer.Serialize(result, JsonOptions),
                TimestampQpc: QpcClock.GetTimestamp()), connectionExpertMode);
        }
        catch (Exception ex)
        {
            return (new PipeResponse(
                RequestId: request.RequestId,
                Success: false,
                ErrorCode: ex.GetType().Name,
                ErrorMessage: ex.Message,
                PayloadJson: null,
                TimestampQpc: QpcClock.GetTimestamp()), connectionExpertMode);
        }
    }

    private async Task<IReadOnlyList<DriverToPciCandidate>> HandleResolveDriverToPciAsync(string? payloadJson, CancellationToken ct)
    {
        string driver = ExtractStringPayload(payloadJson, "driverImageName")
            ?? throw new ArgumentException("Missing driverImageName.");
        return await _interruptService.ResolveDriverToPciAsync(driver, ct).ConfigureAwait(false);
    }

    private async Task<RollbackTransaction> HandleApplyInterruptPolicyAsync(
        string? payloadJson,
        bool connectionExpertMode,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            throw new ArgumentException("Missing InterruptPolicyUpdateRequest payload.");
        }

        bool allowGuardrailOverride = false;
        bool requestExpertMode = connectionExpertMode;
        using (JsonDocument doc = JsonDocument.Parse(payloadJson))
        {
            if (TryGetPropertyIgnoreCase(doc.RootElement, "expertModeConfirmed", out JsonElement expEl) && expEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                requestExpertMode = requestExpertMode || expEl.GetBoolean();
            }
            if (TryGetPropertyIgnoreCase(doc.RootElement, "allowGuardrailOverride", out JsonElement ovrEl) && ovrEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                allowGuardrailOverride = ovrEl.GetBoolean();
            }
        }

        InterruptPolicyUpdateRequest req = JsonSerializer.Deserialize<InterruptPolicyUpdateRequest>(payloadJson, JsonOptions)
            ?? throw new ArgumentException("Invalid InterruptPolicyUpdateRequest payload.");
        return await _interruptService.ApplyInterruptPolicyAsync(req, requestExpertMode, allowGuardrailOverride, ct).ConfigureAwait(false);
    }

    private static bool ParseExpertModeToggle(string? payloadJson)
    {
        bool enabled = false;
        if (!string.IsNullOrWhiteSpace(payloadJson))
        {
            using JsonDocument doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.ValueKind == JsonValueKind.True || doc.RootElement.ValueKind == JsonValueKind.False)
            {
                enabled = doc.RootElement.GetBoolean();
            }
            else if (TryGetPropertyIgnoreCase(doc.RootElement, "enabled", out JsonElement el))
            {
                enabled = el.GetBoolean();
            }
        }

        return enabled;
    }

    private async Task<bool> HandleApplyProcessRuleAsync(string? payloadJson, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            throw new ArgumentException("Missing ProcessRule payload.");
        }

        ProcessRule rule = JsonSerializer.Deserialize<ProcessRule>(payloadJson, JsonOptions)
            ?? throw new ArgumentException("Invalid ProcessRule payload.");
        await _schedulerService.UpsertRuleAsync(rule, ct).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> HandleDeleteProcessRuleAsync(string? payloadJson, CancellationToken ct)
    {
        string ruleId = ExtractStringPayload(payloadJson, "ruleId")
            ?? throw new ArgumentException("Missing ruleId.");
        await _schedulerService.DeleteRuleAsync(ruleId, ct).ConfigureAwait(false);
        return true;
    }

    private async Task<RollbackTransaction> HandleApplyOptimizerTweakAsync(string? payloadJson, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            throw new ArgumentException("Missing ApplyOptimizerTweak payload.");
        }

        using JsonDocument doc = JsonDocument.Parse(payloadJson);
        if (!TryGetPropertyIgnoreCase(doc.RootElement, "tweakId", out JsonElement tweakEl) || tweakEl.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException("Missing tweakId.");
        }
        string tweakId = tweakEl.GetString()
            ?? throw new ArgumentException("Missing tweakId.");
        if (!TryGetPropertyIgnoreCase(doc.RootElement, "enable", out JsonElement enableEl) || enableEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new ArgumentException("Missing enable.");
        }
        bool enable = enableEl.GetBoolean();
        return await _optimizerService.ApplyTweakAsync(tweakId, enable, ct).ConfigureAwait(false);
    }

    private async Task<RollbackTransaction> HandleRollbackTransactionAsync(string? payloadJson, CancellationToken ct)
    {
        string txId = ExtractStringPayload(payloadJson, "transactionId")
            ?? throw new ArgumentException("Missing transactionId.");
        return await _journal.RollbackAsync(txId, ct).ConfigureAwait(false);
    }

    private async Task<WinReRecoveryPackResult> HandleGenerateWinRePackAsync(string? payloadJson, CancellationToken ct)
    {
        string? outputDir = ExtractStringPayload(payloadJson, "outputDirectory");
        string? txId = ExtractStringPayload(payloadJson, "transactionId");
        return await _journal.GenerateWinReRecoveryPackAsync(outputDir, txId, ct).ConfigureAwait(false);
    }

    private static string? ExtractStringPayload(string? payloadJson, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(payloadJson);
        if (doc.RootElement.ValueKind == JsonValueKind.String)
        {
            return doc.RootElement.GetString();
        }

        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            TryGetPropertyIgnoreCase(doc.RootElement, propertyName, out JsonElement prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value))
            {
                return true;
            }

            foreach (JsonProperty prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static NamedPipeServerStream CreateSecuredPipeServer(string pipeName)
    {
        var pipeSecurity = new PipeSecurity();

        pipeSecurity.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        pipeSecurity.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier? currentUser = identity.User;
        if (currentUser is not null)
        {
            PipeAccessRights userRights = PipeClientAuthenticator.IsCurrentProcessElevated()
                ? PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize
                : PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize | PipeAccessRights.CreateNewInstance;
            pipeSecurity.AddAccessRule(new PipeAccessRule(
                currentUser,
                userRights,
                AccessControlType.Allow));
        }

        NamedPipeServerStream server = NamedPipeServerStreamAcl.Create(
            pipeName: pipeName,
            direction: PipeDirection.InOut,
            maxNumberOfServerInstances: NamedPipeServerStream.MaxAllowedServerInstances,
            transmissionMode: PipeTransmissionMode.Byte,
            options: PipeOptions.Asynchronous,
            inBufferSize: 65536,
            outBufferSize: 65536,
            pipeSecurity: pipeSecurity);

        CrossIntegritySecurity.TrySetMediumIntegrityLabel(server.SafePipeHandle, out _);
        return server;
    }

    private static async Task<T?> ReadMessageAsync<T>(Stream stream, CancellationToken ct)
    {
        byte[] lenBuf = new byte[4];
        int read = await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false);
        if (read == 0)
        {
            return default;
        }

        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (payloadLen <= 0 || payloadLen > IpcConstants.MaxIpcMessageBytes)
        {
            throw new InvalidDataException($"Invalid IPC message length: {payloadLen}.");
        }

        byte[] payloadBuf = new byte[payloadLen];
        int bodyRead = await ReadExactAsync(stream, payloadBuf, ct).ConfigureAwait(false);
        if (bodyRead < payloadLen)
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(payloadBuf, JsonOptions);
    }

    private static async Task WriteMessageAsync<T>(Stream stream, T message, CancellationToken ct)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return total;
            }
            total += n;
        }
        return total;
    }
}
