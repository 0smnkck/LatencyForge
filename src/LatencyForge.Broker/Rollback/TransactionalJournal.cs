using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using System.Text;
using System.Text.Json;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;
using Microsoft.Win32;

namespace LatencyForge.Broker.Rollback;

public sealed record WinReRecoveryPackResult(
    string OutputDirectory,
    string RegFilePath,
    string PowerShellScriptPath,
    string ReadmePath,
    int OperationCount);

public sealed class TransactionalJournal : IRollbackJournal
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _baseDirectory;
    private readonly SemaphoreSlim _ioGate = new(1, 1);

    public TransactionalJournal(string? baseDirectory = null)
    {
        _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? IpcConstants.DefaultRollbackDirectory
            : baseDirectory;
        Directory.CreateDirectory(_baseDirectory);
    }

    public string BaseDirectory => _baseDirectory;

    public async Task<RollbackTransaction> BeginTransactionAsync(
        string title,
        string initiatedBy,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(initiatedBy);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string txId = $"tx_{now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
        var tx = new RollbackTransaction(
            TransactionId: txId,
            CreatedAtUtc: now,
            UpdatedAtUtc: now,
            Title: title,
            InitiatedBy: initiatedBy,
            State: RollbackState.Prepared,
            Operations: [],
            ErrorMessage: null);

        await SaveTransactionAtomicAsync(tx, ct).ConfigureAwait(false);
        return tx;
    }

    public async Task<RollbackTransaction> RecordOperationAsync(
        string transactionId,
        RollbackOperation operation,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);
        ArgumentNullException.ThrowIfNull(operation);

        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RollbackTransaction tx = await LoadTransactionUnlockedAsync(transactionId, ct).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Rollback transaction '{transactionId}' not found.");

            var updatedOps = new List<RollbackOperation>(tx.Operations.Count + 1);
            updatedOps.AddRange(tx.Operations);
            updatedOps.Add(operation);

            RollbackTransaction updated = tx with
            {
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                Operations = updatedOps
            };

            await WriteTransactionFileUnlockedAsync(updated, ct).ConfigureAwait(false);
            return updated;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task<RollbackTransaction> TransitionStateAsync(
        string transactionId,
        RollbackState newState,
        string? errorMessage = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);

        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RollbackTransaction tx = await LoadTransactionUnlockedAsync(transactionId, ct).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Rollback transaction '{transactionId}' not found.");

            ValidateStateTransition(tx.State, newState);

            RollbackTransaction updated = tx with
            {
                State = newState,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                ErrorMessage = errorMessage ?? tx.ErrorMessage
            };

            await WriteTransactionFileUnlockedAsync(updated, ct).ConfigureAwait(false);
            return updated;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task<RollbackTransaction?> GetTransactionAsync(string transactionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return null;
        }

        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await LoadTransactionUnlockedAsync(transactionId, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task<IReadOnlyList<RollbackTransaction>> ListTransactionsAsync(CancellationToken ct = default)
    {
        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(_baseDirectory))
            {
                return [];
            }

            var results = new List<RollbackTransaction>();
            foreach (string path in Directory.EnumerateFiles(_baseDirectory, "tx_*.json"))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
                    RollbackTransaction? tx = JsonSerializer.Deserialize<RollbackTransaction>(json, JsonOptions);
                    if (tx is not null)
                    {
                        results.Add(tx);
                    }
                }
                catch (JsonException)
                {
                    // Skip corrupted partial files without breaking listing.
                }
            }

            results.Sort((a, b) => b.CreatedAtUtc.CompareTo(a.CreatedAtUtc));
            return results;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task<RollbackTransaction> RollbackAsync(string transactionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);

        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RollbackTransaction tx = await LoadTransactionUnlockedAsync(transactionId, ct).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Rollback transaction '{transactionId}' not found.");

            if (tx.State == RollbackState.RolledBack)
            {
                return tx;
            }

            var errors = new List<string>();

            // Reverse-order idempotent restore preserves concurrent unrelated values.
            for (int i = tx.Operations.Count - 1; i >= 0; i--)
            {
                ct.ThrowIfCancellationRequested();
                RollbackOperation op = tx.Operations[i];
                try
                {
                    if (op.BeforeRegistry is not null)
                    {
                        RestoreRegistrySnapshot(op.BeforeRegistry);
                    }
                    else if (string.Equals(op.OperationType, "PowerPlanValue", StringComparison.OrdinalIgnoreCase) &&
                             !string.IsNullOrWhiteSpace(op.BeforePayloadJson))
                    {
                        await RestorePowerPlanPayloadAsync(op.BeforePayloadJson, ct).ConfigureAwait(false);
                    }
                    else if (string.Equals(op.OperationType, "PowerPlanExport", StringComparison.OrdinalIgnoreCase) &&
                             !string.IsNullOrWhiteSpace(op.BeforePayloadJson))
                    {
                        await RestorePowerPlanExportAsync(op.BeforePayloadJson, ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"Op[{op.OperationId}] {op.TargetIdentifier}: {ex.Message}");
                }
            }

            if (errors.Count > 0)
            {
                // Keep a retryable non-RolledBack state on partial failure so rollback can be retried.
                string combinedError = string.Join(" | ", errors);
                RollbackTransaction failedTx = tx with
                {
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                    ErrorMessage = combinedError
                };
                await WriteTransactionFileUnlockedAsync(failedTx, ct).ConfigureAwait(false);
                return failedTx;
            }

            RollbackTransaction rolledBackTx = tx with
            {
                State = RollbackState.RolledBack,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                ErrorMessage = null
            };
            await WriteTransactionFileUnlockedAsync(rolledBackTx, ct).ConfigureAwait(false);
            return rolledBackTx;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    /// <summary>
    /// Captures a registry value's existence, kind, raw bytes, and optional SDDL DACL without taking ownership.
    /// </summary>
    public static (RegistryValueSnapshot Snapshot, string? DaclSddl) CaptureRegistrySnapshot(
        RegistryHive hive,
        string subKeyPath,
        string valueName,
        bool captureAcl = true)
    {
        string hiveName = FormatHive(hive);
        using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using RegistryKey? key = baseKey.OpenSubKey(subKeyPath, writable: false);

        if (key is null)
        {
            return (new RegistryValueSnapshot(
                Hive: hiveName,
                SubKeyPath: subKeyPath,
                ValueName: valueName,
                ValueKind: nameof(RegistryValueKind.None),
                RawValueBase64: null,
                DisplayValue: null,
                ExistedBefore: false), null);
        }

        string? daclSddl = null;
        if (captureAcl)
        {
            try
            {
                RegistrySecurity security = key.GetAccessControl(AccessControlSections.Access);
                daclSddl = security.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            }
            catch
            {
                // Never take ownership or escalate privileges if DACL read is denied.
            }
        }

        object? rawVal = key.GetValue(valueName, defaultValue: null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (rawVal is null)
        {
            return (new RegistryValueSnapshot(
                Hive: hiveName,
                SubKeyPath: subKeyPath,
                ValueName: valueName,
                ValueKind: nameof(RegistryValueKind.None),
                RawValueBase64: null,
                DisplayValue: null,
                ExistedBefore: false), daclSddl);
        }

        RegistryValueKind kind = key.GetValueKind(valueName);
        byte[] encoded = EncodeRegistryValue(rawVal, kind);
        string display = FormatDisplayValue(rawVal, kind);

        return (new RegistryValueSnapshot(
            Hive: hiveName,
            SubKeyPath: subKeyPath,
            ValueName: valueName,
            ValueKind: kind.ToString(),
            RawValueBase64: Convert.ToBase64String(encoded),
            DisplayValue: display,
            ExistedBefore: true), daclSddl);
    }

    /// <summary>
    /// Executes a WAL-protected registry value write: captures before-state, persists Prepared WAL first,
    /// writes the registry value, and records the operation.
    /// </summary>
    public async Task<RollbackOperation> WriteRegistryValueTransactionalAsync(
        string transactionId,
        RegistryHive hive,
        string subKeyPath,
        string valueName,
        object? newValue,
        RegistryValueKind newKind,
        string description,
        bool requiresReboot,
        CancellationToken ct = default)
    {
        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RollbackTransaction tx = await LoadTransactionUnlockedAsync(transactionId, ct).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Rollback transaction '{transactionId}' not found.");

            (RegistryValueSnapshot beforeSnap, string? daclSddl) = CaptureRegistrySnapshot(hive, subKeyPath, valueName, captureAcl: true);

            RegistryValueSnapshot afterSnap = newValue is null
                ? new RegistryValueSnapshot(
                    Hive: FormatHive(hive),
                    SubKeyPath: subKeyPath,
                    ValueName: valueName,
                    ValueKind: nameof(RegistryValueKind.None),
                    RawValueBase64: null,
                    DisplayValue: null,
                    ExistedBefore: false)
                : new RegistryValueSnapshot(
                    Hive: FormatHive(hive),
                    SubKeyPath: subKeyPath,
                    ValueName: valueName,
                    ValueKind: newKind.ToString(),
                    RawValueBase64: Convert.ToBase64String(EncodeRegistryValue(newValue, newKind)),
                    DisplayValue: FormatDisplayValue(newValue, newKind),
                    ExistedBefore: true);

            string? beforeMeta = daclSddl is not null
                ? JsonSerializer.Serialize(new { daclSddl })
                : null;

            var op = new RollbackOperation(
                OperationId: $"op_{Guid.NewGuid().ToString("N")[..10]}",
                OperationType: newValue is null ? "RegistryDelete" : "RegistrySet",
                TargetIdentifier: $"{FormatHive(hive)}\\{subKeyPath}\\{valueName}",
                Description: description,
                BeforeRegistry: beforeSnap,
                AfterRegistry: afterSnap,
                BeforePayloadJson: beforeMeta,
                AfterPayloadJson: null,
                RequiresReboot: requiresReboot,
                ExecutedAtUtc: DateTimeOffset.UtcNow);

            // WAL-first invariant: persist the rollback operation BEFORE mutating the registry, serialized under _ioGate.
            var updatedOps = new List<RollbackOperation>(tx.Operations.Count + 1);
            updatedOps.AddRange(tx.Operations);
            updatedOps.Add(op);
            RollbackTransaction updatedTx = tx with
            {
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                Operations = updatedOps
            };
            await WriteTransactionFileUnlockedAsync(updatedTx, ct).ConfigureAwait(false);

            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            if (newValue is null)
            {
                using RegistryKey? existingKey = baseKey.OpenSubKey(subKeyPath, writable: true);
                existingKey?.DeleteValue(valueName, throwOnMissingValue: false);
            }
            else
            {
                using RegistryKey key = baseKey.CreateSubKey(subKeyPath, writable: true);
                key.SetValue(valueName, newValue, newKind);
            }

            return op;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public static void RestoreRegistrySnapshot(RegistryValueSnapshot snapshot)
    {
        RegistryHive hive = ParseHive(snapshot.Hive);
        using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);

        if (!snapshot.ExistedBefore)
        {
            using RegistryKey? key = baseKey.OpenSubKey(snapshot.SubKeyPath, writable: true);
            key?.DeleteValue(snapshot.ValueName, throwOnMissingValue: false);
            return;
        }

        using RegistryKey targetKey = baseKey.CreateSubKey(snapshot.SubKeyPath, writable: true);
        if (!Enum.TryParse(snapshot.ValueKind, ignoreCase: true, out RegistryValueKind kind))
        {
            kind = RegistryValueKind.Unknown;
        }

        byte[] rawBytes = string.IsNullOrEmpty(snapshot.RawValueBase64)
            ? []
            : Convert.FromBase64String(snapshot.RawValueBase64);
        object decoded = DecodeRegistryValue(rawBytes, kind);
        targetKey.SetValue(snapshot.ValueName, decoded, kind);
    }

    /// <summary>
    /// Verifies PendingReboot transactions after a reboot by checking whether recorded after-states are present.
    /// </summary>
    public async Task<IReadOnlyList<RollbackTransaction>> VerifyPendingRebootTransactionsAsync(CancellationToken ct = default)
    {
        DateTimeOffset lastBootUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        IReadOnlyList<RollbackTransaction> all = await ListTransactionsAsync(ct).ConfigureAwait(false);
        var verified = new List<RollbackTransaction>();

        foreach (RollbackTransaction tx in all)
        {
            if (tx.State != RollbackState.PendingReboot)
            {
                continue;
            }

            if (lastBootUtc <= tx.UpdatedAtUtc)
            {
                // System has not rebooted since this transaction was applied.
                continue;
            }

            bool allMatch = true;
            foreach (RollbackOperation op in tx.Operations)
            {
                if (op.AfterRegistry is null)
                {
                    continue;
                }

                RegistryHive hive = ParseHive(op.AfterRegistry.Hive);
                (RegistryValueSnapshot current, _) = CaptureRegistrySnapshot(
                    hive,
                    op.AfterRegistry.SubKeyPath,
                    op.AfterRegistry.ValueName,
                    captureAcl: false);

                if (current.ExistedBefore != op.AfterRegistry.ExistedBefore ||
                    !string.Equals(current.ValueKind, op.AfterRegistry.ValueKind, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(current.RawValueBase64, op.AfterRegistry.RawValueBase64, StringComparison.Ordinal))
                {
                    allMatch = false;
                    break;
                }
            }

            if (allMatch)
            {
                RollbackTransaction updated = await TransitionStateAsync(
                    tx.TransactionId,
                    RollbackState.Verified,
                    null,
                    ct).ConfigureAwait(false);

                verified.Add(updated);
            }
            else
            {
                // Do not transition to Verified when post-reboot state drifted; record error while keeping PendingReboot.
                await TransitionStateAsync(
                    tx.TransactionId,
                    RollbackState.PendingReboot,
                    "Post-reboot verification detected drift from expected registry kind/value.",
                    ct).ConfigureAwait(false);
            }
        }

        return verified;
    }

    /// <summary>
    /// Exports a Windows power scheme to a .pow backup file via powercfg.
    /// </summary>
    public static async Task<string> ExportPowerSchemeAsync(Guid schemeGuid, string outputPowPath, CancellationToken ct = default)
    {
        string? dir = Path.GetDirectoryName(outputPowPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        (int exitCode, string _, string stderr) = await RunPowerCfgAsync(
            $"/export \"{outputPowPath}\" {schemeGuid:D}", ct).ConfigureAwait(false);

        if (exitCode != 0)
        {
            throw new InvalidOperationException($"powercfg /export failed (exit {exitCode}): {stderr.Trim()}");
        }

        return outputPowPath;
    }

    /// <summary>
    /// Imports a Windows power scheme backup .pow file via powercfg.
    /// </summary>
    public static async Task ImportPowerSchemeAsync(string powPath, Guid? targetSchemeGuid = null, CancellationToken ct = default)
    {
        if (!File.Exists(powPath))
        {
            throw new FileNotFoundException("Power plan backup file not found.", powPath);
        }

        string args = targetSchemeGuid.HasValue
            ? $"/import \"{powPath}\" {targetSchemeGuid.Value:D}"
            : $"/import \"{powPath}\"";

        (int exitCode, string _, string stderr) = await RunPowerCfgAsync(args, ct).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"powercfg /import failed (exit {exitCode}): {stderr.Trim()}");
        }
    }

    /// <summary>
    /// Generates a standalone Safe Mode / WinRE Recovery Pack (.reg + .ps1 + README_WINRE_RECOVERY.md).
    /// </summary>
    public async Task<WinReRecoveryPackResult> GenerateWinReRecoveryPackAsync(
        string? outputDirectory = null,
        string? transactionId = null,
        CancellationToken ct = default)
    {
        string rawTargetDir = string.IsNullOrWhiteSpace(outputDirectory)
            ? Path.Combine(_baseDirectory, $"WinRE_Recovery_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}")
            : outputDirectory;
        string targetDir = ValidateAndNormalizeRecoveryDirectory(rawTargetDir);
        Directory.CreateDirectory(targetDir);
        if ((File.GetAttributes(targetDir) & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException($"Recovery output directory must not be a reparse point: '{targetDir}'.");
        }

        IReadOnlyList<RollbackTransaction> sourceTxs;
        if (!string.IsNullOrWhiteSpace(transactionId))
        {
            RollbackTransaction? single = await GetTransactionAsync(transactionId, ct).ConfigureAwait(false);
            sourceTxs = single is not null ? [single] : [];
        }
        else
        {
            IReadOnlyList<RollbackTransaction> all = await ListTransactionsAsync(ct).ConfigureAwait(false);
            sourceTxs = all.Where(t => t.State != RollbackState.RolledBack).ToList();
        }

        var regOps = new List<RollbackOperation>();
        foreach (RollbackTransaction tx in sourceTxs)
        {
            for (int i = tx.Operations.Count - 1; i >= 0; i--)
            {
                if (tx.Operations[i].BeforeRegistry is not null)
                {
                    regOps.Add(tx.Operations[i]);
                }
            }
        }

        string regPath = Path.Combine(targetDir, "LatencyForge_Restore.reg");
        string ps1Path = Path.Combine(targetDir, "LatencyForge_WinRE_Restore.ps1");
        string readmePath = Path.Combine(targetDir, "README_WINRE_RECOVERY.md");

        string regContent = BuildRegRestoreFile(regOps);
        string ps1Content = BuildWinRePowerShellScript(regOps);
        string readmeContent = BuildWinReReadme(regOps.Count);

        await WriteTextCreateNewAsync(regPath, regContent, Encoding.Unicode, ct).ConfigureAwait(false);
        await WriteTextCreateNewAsync(ps1Path, ps1Content, Encoding.UTF8, ct).ConfigureAwait(false);
        await WriteTextCreateNewAsync(readmePath, readmeContent, Encoding.UTF8, ct).ConfigureAwait(false);

        return new WinReRecoveryPackResult(targetDir, regPath, ps1Path, readmePath, regOps.Count);
    }

    private string ValidateAndNormalizeRecoveryDirectory(string outputDirectory)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("Recovery output directory must not be empty.", nameof(outputDirectory));
        }

        if (outputDirectory.StartsWith(@"\\", StringComparison.Ordinal) ||
            outputDirectory.StartsWith("//", StringComparison.Ordinal))
        {
            throw new ArgumentException("UNC and device paths are not permitted for recovery pack output.", nameof(outputDirectory));
        }

        if (outputDirectory.Length < 3 ||
            !char.IsAsciiLetter(outputDirectory[0]) ||
            outputDirectory[1] != ':' ||
            (outputDirectory[2] != '\\' && outputDirectory[2] != '/'))
        {
            throw new ArgumentException("Recovery output directory must be a fully qualified local drive path (e.g., C:\\...).", nameof(outputDirectory));
        }

        if (outputDirectory.IndexOf(':', 2) >= 0)
        {
            throw new ArgumentException("Alternate data streams are not permitted in recovery output path.", nameof(outputDirectory));
        }

        string remainder = outputDirectory[3..];
        string[] segments = remainder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in segments)
        {
            if (segment is "." or ".." || segment.EndsWith('.') || char.IsWhiteSpace(segment[^1]))
            {
                throw new ArgumentException($"Invalid path segment '{segment}' in recovery output directory.", nameof(outputDirectory));
            }
        }

        string baseRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_baseDirectory));
        string targetFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputDirectory));

        string requiredPrefix = baseRoot + Path.DirectorySeparatorChar;
        if (!targetFull.StartsWith(requiredPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException($"Recovery output directory must be strictly inside '{baseRoot}'.");
        }

        if (File.Exists(targetFull))
        {
            throw new ArgumentException($"Recovery output path already exists as a file: '{targetFull}'.", nameof(outputDirectory));
        }

        // Walk every existing component from drive root down to targetFull and reject reparse points (symlinks/junctions).
        string rootPrefix = Path.GetPathRoot(targetFull)
            ?? throw new ArgumentException("Unable to determine drive root for recovery output directory.", nameof(outputDirectory));
        string current = Path.TrimEndingDirectorySeparator(rootPrefix);
        string relative = targetFull[rootPrefix.Length..];
        string[] walkSegments = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

        foreach (string seg in walkSegments)
        {
            current = Path.Combine(current, seg);
            FileAttributes attrs;
            try
            {
                if (!Directory.Exists(current) && !File.Exists(current))
                {
                    break;
                }

                attrs = File.GetAttributes(current);
            }
            catch (FileNotFoundException)
            {
                break;
            }
            catch (DirectoryNotFoundException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new UnauthorizedAccessException($"Unable to safely inspect path component '{current}'.", ex);
            }

            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException($"Reparse point (symlink/junction) detected in recovery output path: '{current}'.");
            }
        }

        return targetFull;
    }

    private async Task SaveTransactionAtomicAsync(RollbackTransaction tx, CancellationToken ct)
    {
        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteTransactionFileUnlockedAsync(tx, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private async Task WriteTransactionFileUnlockedAsync(RollbackTransaction tx, CancellationToken ct)
    {
        Directory.CreateDirectory(_baseDirectory);
        string finalPath = GetTransactionPath(tx.TransactionId);
        string tempPath = finalPath + ".tmp";
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(tx, JsonOptions));

        await using (var fs = new FileStream(
            tempPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            FileOptions.WriteThrough | FileOptions.Asynchronous))
        {
            await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
            await fs.FlushAsync(ct).ConfigureAwait(false);
        }

        File.Move(tempPath, finalPath, overwrite: true);
    }

    private static async Task WriteTextCreateNewAsync(string path, string content, Encoding encoding, CancellationToken ct)
    {
        byte[] preamble = encoding.GetPreamble();
        byte[] body = encoding.GetBytes(content);

        await using var fs = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            FileOptions.WriteThrough | FileOptions.Asynchronous);

        if (preamble.Length > 0)
        {
            await fs.WriteAsync(preamble, ct).ConfigureAwait(false);
        }
        await fs.WriteAsync(body, ct).ConfigureAwait(false);
        await fs.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task<RollbackTransaction?> LoadTransactionUnlockedAsync(string transactionId, CancellationToken ct)
    {
        string path = GetTransactionPath(transactionId);
        if (!File.Exists(path))
        {
            return null;
        }

        string json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<RollbackTransaction>(json, JsonOptions);
    }

    private string GetTransactionPath(string transactionId)
    {
        string safeId = Path.GetFileName(transactionId);
        return Path.Combine(_baseDirectory, $"{safeId}.json");
    }

    private static void ValidateStateTransition(RollbackState current, RollbackState next)
    {
        if (current == next)
        {
            return;
        }

        bool valid = (current, next) switch
        {
            (RollbackState.Prepared, RollbackState.Applied or RollbackState.PendingReboot or RollbackState.RolledBack) => true,
            (RollbackState.Applied, RollbackState.PendingReboot or RollbackState.Verified or RollbackState.Committed or RollbackState.RolledBack) => true,
            (RollbackState.PendingReboot, RollbackState.Verified or RollbackState.Committed or RollbackState.RolledBack) => true,
            (RollbackState.Verified, RollbackState.Committed or RollbackState.RolledBack) => true,
            (RollbackState.Committed, RollbackState.RolledBack) => true,
            _ => false
        };

        if (!valid)
        {
            throw new InvalidOperationException($"Invalid rollback state transition: {current} -> {next}.");
        }
    }

    private static async Task RestorePowerPlanPayloadAsync(string payloadJson, CancellationToken ct)
    {
        using JsonDocument doc = JsonDocument.Parse(payloadJson);
        JsonElement root = doc.RootElement;
        string scheme = root.GetProperty("schemeGuid").GetString()!;
        string subgroup = root.GetProperty("subgroupGuid").GetString()!;
        string setting = root.GetProperty("settingGuid").GetString()!;

        if (root.TryGetProperty("acValue", out JsonElement acElem) && acElem.TryGetUInt32(out uint ac))
        {
            (int exitCode, _, string stderr) = await RunPowerCfgAsync($"/setacvalueindex {scheme} {subgroup} {setting} {ac}", ct).ConfigureAwait(false);
            if (exitCode != 0)
            {
                throw new InvalidOperationException($"powercfg /setacvalueindex restore failed (exit {exitCode}): {stderr.Trim()}");
            }
        }

        if (root.TryGetProperty("dcValue", out JsonElement dcElem) && dcElem.TryGetUInt32(out uint dc))
        {
            (int exitCode, _, string stderr) = await RunPowerCfgAsync($"/setdcvalueindex {scheme} {subgroup} {setting} {dc}", ct).ConfigureAwait(false);
            if (exitCode != 0)
            {
                throw new InvalidOperationException($"powercfg /setdcvalueindex restore failed (exit {exitCode}): {stderr.Trim()}");
            }
        }

        (int activeExit, _, string activeErr) = await RunPowerCfgAsync($"/setactive {scheme}", ct).ConfigureAwait(false);
        if (activeExit != 0)
        {
            throw new InvalidOperationException($"powercfg /setactive restore failed (exit {activeExit}): {activeErr.Trim()}");
        }
    }

    private static async Task RestorePowerPlanExportAsync(string payloadJson, CancellationToken ct)
    {
        using JsonDocument doc = JsonDocument.Parse(payloadJson);
        JsonElement root = doc.RootElement;
        string? powPath = root.TryGetProperty("powPath", out JsonElement p) ? p.GetString() : null;
        string? activeScheme = root.TryGetProperty("previousActiveScheme", out JsonElement s) ? s.GetString() : null;
        string? clonedScheme = root.TryGetProperty("clonedScheme", out JsonElement c) ? c.GetString() : null;

        if (!string.IsNullOrWhiteSpace(activeScheme))
        {
            (int actExit, _, string actErr) = await RunPowerCfgAsync($"/setactive {activeScheme}", ct).ConfigureAwait(false);
            if (actExit != 0)
            {
                // Original scheme missing: re-import from .pow backup into original GUID if available.
                if (!string.IsNullOrWhiteSpace(powPath) && File.Exists(powPath) && Guid.TryParse(activeScheme, out Guid origGuid))
                {
                    await ImportPowerSchemeAsync(powPath, origGuid, ct).ConfigureAwait(false);
                    (int retryExit, _, string retryErr) = await RunPowerCfgAsync($"/setactive {activeScheme}", ct).ConfigureAwait(false);
                    if (retryExit != 0)
                    {
                        throw new InvalidOperationException($"powercfg /setactive failed after import (exit {retryExit}): {retryErr.Trim()}");
                    }
                }
                else
                {
                    throw new InvalidOperationException($"powercfg /setactive failed (exit {actExit}): {actErr.Trim()}");
                }
            }
        }

        // Delete ONLY the LatencyForge-owned cloned scheme after reactivating the user's original scheme.
        if (!string.IsNullOrWhiteSpace(clonedScheme) &&
            !string.Equals(clonedScheme, activeScheme, StringComparison.OrdinalIgnoreCase))
        {
            (int delExit, _, string delErr) = await RunPowerCfgAsync($"/delete {clonedScheme}", ct).ConfigureAwait(false);
            if (delExit != 0)
            {
                throw new InvalidOperationException($"powercfg /delete cloned scheme failed (exit {delExit}): {delErr.Trim()}");
            }
        }
    }

    internal static async Task<(int ExitCode, string StdOut, string StdErr)> RunPowerCfgAsync(string arguments, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "powercfg.exe",
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };

        proc.Start();
        Task<string> outTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
    }

    private static byte[] EncodeRegistryValue(object value, RegistryValueKind kind)
    {
        return kind switch
        {
            RegistryValueKind.DWord => BitConverter.GetBytes(Convert.ToInt32(value, CultureInfo.InvariantCulture)),
            RegistryValueKind.QWord => BitConverter.GetBytes(Convert.ToInt64(value, CultureInfo.InvariantCulture)),
            RegistryValueKind.Binary => value as byte[] ?? [],
            RegistryValueKind.String or RegistryValueKind.ExpandString => Encoding.UTF8.GetBytes(value.ToString() ?? string.Empty),
            RegistryValueKind.MultiString => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value as string[] ?? [])),
            _ => Encoding.UTF8.GetBytes(value.ToString() ?? string.Empty)
        };
    }

    private static object DecodeRegistryValue(byte[] bytes, RegistryValueKind kind)
    {
        return kind switch
        {
            RegistryValueKind.DWord => bytes.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(bytes) : 0,
            RegistryValueKind.QWord => bytes.Length >= 8 ? BinaryPrimitives.ReadInt64LittleEndian(bytes) : 0L,
            RegistryValueKind.Binary => bytes,
            RegistryValueKind.String or RegistryValueKind.ExpandString => Encoding.UTF8.GetString(bytes),
            RegistryValueKind.MultiString => JsonSerializer.Deserialize<string[]>(Encoding.UTF8.GetString(bytes)) ?? [],
            _ => Encoding.UTF8.GetString(bytes)
        };
    }

    private static string FormatDisplayValue(object value, RegistryValueKind kind)
    {
        return kind switch
        {
            RegistryValueKind.DWord => $"0x{Convert.ToUInt32(value, CultureInfo.InvariantCulture):X8}",
            RegistryValueKind.QWord => $"0x{Convert.ToUInt64(value, CultureInfo.InvariantCulture):X16}",
            RegistryValueKind.Binary => Convert.ToHexString(value as byte[] ?? []),
            RegistryValueKind.MultiString => string.Join("; ", value as string[] ?? []),
            _ => value.ToString() ?? string.Empty
        };
    }

    public static string FormatHive(RegistryHive hive) => hive switch
    {
        RegistryHive.LocalMachine => "HKLM",
        RegistryHive.CurrentUser => "HKCU",
        RegistryHive.ClassesRoot => "HKCR",
        RegistryHive.Users => "HKU",
        RegistryHive.CurrentConfig => "HKCC",
        _ => hive.ToString()
    };

    public static RegistryHive ParseHive(string hive) => hive.ToUpperInvariant() switch
    {
        "HKLM" or "HKEY_LOCAL_MACHINE" or "LOCALMACHINE" => RegistryHive.LocalMachine,
        "HKCU" or "HKEY_CURRENT_USER" or "CURRENTUSER" => RegistryHive.CurrentUser,
        "HKCR" or "HKEY_CLASSES_ROOT" or "CLASSESROOT" => RegistryHive.ClassesRoot,
        "HKU" or "HKEY_USERS" or "USERS" => RegistryHive.Users,
        "HKCC" or "HKEY_CURRENT_CONFIG" or "CURRENTCONFIG" => RegistryHive.CurrentConfig,
        _ => throw new ArgumentException($"Unsupported registry hive: '{hive}'.", nameof(hive))
    };

    private static string ToFullRegHiveName(string shortHive) => shortHive.ToUpperInvariant() switch
    {
        "HKLM" or "HKEY_LOCAL_MACHINE" => "HKEY_LOCAL_MACHINE",
        "HKCU" or "HKEY_CURRENT_USER" => "HKEY_CURRENT_USER",
        "HKCR" or "HKEY_CLASSES_ROOT" => "HKEY_CLASSES_ROOT",
        "HKU" or "HKEY_USERS" => "HKEY_USERS",
        "HKCC" or "HKEY_CURRENT_CONFIG" => "HKEY_CURRENT_CONFIG",
        _ => shortHive
    };

    private static string BuildRegRestoreFile(IReadOnlyList<RollbackOperation> ops)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Windows Registry Editor Version 5.00");
        sb.AppendLine("; LatencyForge Safe Mode Registry Restore Pack");
        sb.AppendLine($"; Generated UTC: {DateTimeOffset.UtcNow:O}");
        sb.AppendLine();

        foreach (RollbackOperation op in ops)
        {
            RegistryValueSnapshot? snap = op.BeforeRegistry;
            if (snap is null)
            {
                continue;
            }

            string fullHive = ToFullRegHiveName(snap.Hive);
            sb.AppendLine($"[{fullHive}\\{snap.SubKeyPath}]");
            string valName = string.IsNullOrEmpty(snap.ValueName) ? "@" : $"\"{EscapeRegString(snap.ValueName)}\"";

            if (!snap.ExistedBefore)
            {
                sb.AppendLine($"{valName}=-");
            }
            else
            {
                byte[] bytes = string.IsNullOrEmpty(snap.RawValueBase64) ? [] : Convert.FromBase64String(snap.RawValueBase64);
                sb.AppendLine($"{valName}={FormatRegFileValue(snap.ValueKind, bytes)}");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string FormatRegFileValue(string valueKind, byte[] bytes)
    {
        if (string.Equals(valueKind, nameof(RegistryValueKind.DWord), StringComparison.OrdinalIgnoreCase))
        {
            uint val = bytes.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : 0;
            return $"dword:{val:x8}";
        }

        if (string.Equals(valueKind, nameof(RegistryValueKind.Binary), StringComparison.OrdinalIgnoreCase))
        {
            return "hex:" + string.Join(",", bytes.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        if (string.Equals(valueKind, nameof(RegistryValueKind.QWord), StringComparison.OrdinalIgnoreCase))
        {
            return "hex(b):" + string.Join(",", bytes.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        string str = Encoding.UTF8.GetString(bytes);
        return $"\"{EscapeRegString(str)}\"";
    }

    private static string EscapeRegString(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string BuildWinRePowerShellScript(IReadOnlyList<RollbackOperation> ops)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# LatencyForge Safe Mode / WinRE Automated Restore Script");
        sb.AppendLine("# Usage (Safe Mode): powershell -ExecutionPolicy Bypass -File .\\LatencyForge_WinRE_Restore.ps1");
        sb.AppendLine("# Usage (WinRE Offline): powershell -ExecutionPolicy Bypass -File .\\LatencyForge_WinRE_Restore.ps1 -OfflineWindowsDrive C:");
        sb.AppendLine("param([string]$OfflineWindowsDrive = '')");
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine();
        sb.AppendLine("function Invoke-RegChecked([string[]]$RegArgs, [bool]$IgnoreNotFound = $false) {");
        sb.AppendLine("    & reg.exe @RegArgs");
        sb.AppendLine("    if ($LASTEXITCODE -ne 0) {");
        sb.AppendLine("        if ($IgnoreNotFound -and $LASTEXITCODE -eq 1) { return }");
        sb.AppendLine("        throw \"reg.exe failed (exit $LASTEXITCODE): reg $($RegArgs -join ' ')\"");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("if ([string]::IsNullOrWhiteSpace($OfflineWindowsDrive)) {");
        sb.AppendLine("    Write-Host '[LatencyForge] Applying online Safe Mode registry restore...'");
        sb.AppendLine("    $regFile = Join-Path $PSScriptRoot 'LatencyForge_Restore.reg'");
        sb.AppendLine("    Invoke-RegChecked @('import', $regFile)");
        sb.AppendLine("    Write-Host '[LatencyForge] Online restore completed. Reboot normally.'");
        sb.AppendLine("    exit 0");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("$sysHive = Join-Path $OfflineWindowsDrive 'Windows\\System32\\config\\SYSTEM'");
        sb.AppendLine("Write-Host \"[LatencyForge] Loading offline SYSTEM hive: $sysHive\"");
        sb.AppendLine("Invoke-RegChecked @('load', 'HKLM\\LF_OFFLINE_SYSTEM', $sysHive)");
        sb.AppendLine("try {");
        sb.AppendLine("    $selectProps = Get-ItemProperty -Path 'Registry::HKEY_LOCAL_MACHINE\\LF_OFFLINE_SYSTEM\\Select'");
        sb.AppendLine("    $currentCsNum = [int]$selectProps.Current");
        sb.AppendLine("    $activeControlSet = ('ControlSet{0:D3}' -f $currentCsNum)");
        sb.AppendLine("    Write-Host \"[LatencyForge] Resolved active offline ControlSet: $activeControlSet\"");
        foreach (RollbackOperation op in ops)
        {
            RegistryValueSnapshot? snap = op.BeforeRegistry;
            if (snap is null || !snap.SubKeyPath.StartsWith("SYSTEM\\", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string offlineSub = snap.SubKeyPath
                .Replace("SYSTEM\\CurrentControlSet\\", "$activeControlSet\\", StringComparison.OrdinalIgnoreCase)
                .Replace("SYSTEM\\", string.Empty, StringComparison.OrdinalIgnoreCase);
            string fullKey = $"HKLM\\LF_OFFLINE_SYSTEM\\{offlineSub}";

            if (!snap.ExistedBefore)
            {
                sb.AppendLine($"    Invoke-RegChecked @('delete', \"{fullKey}\", '/v', \"{snap.ValueName}\", '/f') -IgnoreNotFound $true");
            }
            else if (string.Equals(snap.ValueKind, nameof(RegistryValueKind.DWord), StringComparison.OrdinalIgnoreCase))
            {
                byte[] bytes = string.IsNullOrEmpty(snap.RawValueBase64) ? [] : Convert.FromBase64String(snap.RawValueBase64);
                uint val = bytes.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : 0;
                sb.AppendLine($"    Invoke-RegChecked @('add', \"{fullKey}\", '/v', \"{snap.ValueName}\", '/t', 'REG_DWORD', '/d', '{val}', '/f')");
            }
            else if (string.Equals(snap.ValueKind, nameof(RegistryValueKind.Binary), StringComparison.OrdinalIgnoreCase))
            {
                byte[] bytes = string.IsNullOrEmpty(snap.RawValueBase64) ? [] : Convert.FromBase64String(snap.RawValueBase64);
                string hex = Convert.ToHexString(bytes);
                sb.AppendLine($"    Invoke-RegChecked @('add', \"{fullKey}\", '/v', \"{snap.ValueName}\", '/t', 'REG_BINARY', '/d', '{hex}', '/f')");
            }
        }
        sb.AppendLine("} finally {");
        sb.AppendLine("    & reg.exe unload HKLM\\LF_OFFLINE_SYSTEM");
        sb.AppendLine("    if ($LASTEXITCODE -ne 0) { Write-Warning \"reg.exe unload returned $LASTEXITCODE\" }");
        sb.AppendLine("}");
        sb.AppendLine("Write-Host '[LatencyForge] Offline WinRE restore completed. Reboot normally.'");
        return sb.ToString();
    }

    private static string BuildWinReReadme(int opCount)
    {
        return $"""
            # LatencyForge Safe Mode & WinRE Recovery Pack

            Generated UTC: {DateTimeOffset.UtcNow:O}
            Recorded Registry Restore Operations: {opCount}

            ## 1. Safe Mode Recovery (Recommended First)
            1. Boot Windows into **Safe Mode** (`Shift + Restart -> Troubleshoot -> Advanced options -> Startup Settings -> Restart -> F4`).
            2. Double-click `LatencyForge_Restore.reg` (or run `reg import LatencyForge_Restore.reg` in an elevated Command Prompt).
            3. Reboot normally.

            ## 2. WinRE Offline Recovery (If Windows Cannot Boot)
            1. Boot into **Windows Recovery Environment (WinRE)** -> **Troubleshoot -> Advanced options -> Command Prompt**.
            2. **BitLocker Users:** If your OS drive (`C:`) is BitLocker-encrypted, unlock it first with your 48-digit BitLocker Recovery Key (found at `https://account.microsoft.com/devices/recoverykey`):
               ```cmd
               manage-bde -status
               manage-bde -unlock C: -RecoveryPassword XXXXXX-XXXXXX-XXXXXX-XXXXXX-XXXXXX-XXXXXX-XXXXXX-XXXXXX
               ```
            3. Run the offline restore script:
               ```cmd
               powershell -ExecutionPolicy Bypass -File LatencyForge_WinRE_Restore.ps1 -OfflineWindowsDrive C:
               ```
            4. Close Command Prompt and reboot.
            """;
    }
}
