using LatencyForge.Broker.Rollback;
using LatencyForge.Core.Models;
using Microsoft.Win32;
using Xunit;

namespace LatencyForge.Tests;

public sealed class TransactionalJournalTests
{
    [Fact]
    public async Task IsolatedHkcuTransaction_RollbackRestoresOriginalValues_PreservesUnrelatedValues_AndGeneratesWinRePack()
    {
        string testGuid = Guid.NewGuid().ToString("N");
        string testSubKey = $@"Software\LatencyForge_Test_{testGuid}";
        string tempWalDir = Path.Combine(Path.GetTempPath(), $"LF_WAL_{testGuid}");
        string tempWinReDir = Path.Combine(tempWalDir, "WinRE_Pack");

        try
        {
            // Seed isolated HKCU test key with an existing value and an unrelated sibling value
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(testSubKey, writable: true))
            {
                key.SetValue("ExistingDword", 42, RegistryValueKind.DWord);
                key.SetValue("UnrelatedPreExisting", "keep-me", RegistryValueKind.String);
            }

            var journal = new TransactionalJournal(tempWalDir);

            // 1. Begin transaction -> Prepared
            RollbackTransaction tx = await journal.BeginTransactionAsync("Isolated QA Registry Test", "Verifier");
            Assert.Equal(RollbackState.Prepared, tx.State);

            // 2. Write two WAL-protected registry mutations:
            //    (a) Modify ExistingDword 42 -> 99
            //    (b) Create NewlyAddedBinary [0x04, 0x00, ...]
            await journal.WriteRegistryValueTransactionalAsync(
                tx.TransactionId,
                RegistryHive.CurrentUser,
                testSubKey,
                "ExistingDword",
                99,
                RegistryValueKind.DWord,
                "Update ExistingDword",
                requiresReboot: false);

            await journal.WriteRegistryValueTransactionalAsync(
                tx.TransactionId,
                RegistryHive.CurrentUser,
                testSubKey,
                "NewlyAddedBinary",
                new byte[] { 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 },
                RegistryValueKind.Binary,
                "Create NewlyAddedBinary",
                requiresReboot: true);

            // Transition Prepared -> Applied
            RollbackTransaction applied = await journal.TransitionStateAsync(tx.TransactionId, RollbackState.Applied);
            Assert.Equal(RollbackState.Applied, applied.State);
            Assert.Equal(2, applied.Operations.Count);

            // Simulate concurrent unrelated modification by another process after Applied
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(testSubKey, writable: true)!)
            {
                Assert.Equal(99, (int)key.GetValue("ExistingDword")!);
                Assert.NotNull(key.GetValue("NewlyAddedBinary"));
                key.SetValue("ConcurrentUnrelated", 777, RegistryValueKind.DWord);
            }

            // 3. Generate Safe Mode / WinRE Recovery Pack before rollback
            WinReRecoveryPackResult pack = await journal.GenerateWinReRecoveryPackAsync(tempWinReDir, tx.TransactionId);
            Assert.Equal(2, pack.OperationCount);
            Assert.True(File.Exists(pack.RegFilePath));
            Assert.True(File.Exists(pack.PowerShellScriptPath));
            Assert.True(File.Exists(pack.ReadmePath));
            string regText = await File.ReadAllTextAsync(pack.RegFilePath);
            Assert.Contains("Windows Registry Editor Version 5.00", regText);
            Assert.Contains("ExistingDword", regText);

            // 4. Rollback -> restores ExistingDword=42, deletes NewlyAddedBinary, preserves unrelated values
            RollbackTransaction rolledBack = await journal.RollbackAsync(tx.TransactionId);
            Assert.Equal(RollbackState.RolledBack, rolledBack.State);
            Assert.Null(rolledBack.ErrorMessage);

            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(testSubKey, writable: false)!)
            {
                Assert.Equal(42, (int)key.GetValue("ExistingDword")!);
                Assert.Null(key.GetValue("NewlyAddedBinary"));
                Assert.Equal("keep-me", key.GetValue("UnrelatedPreExisting") as string);
                Assert.Equal(777, (int)key.GetValue("ConcurrentUnrelated")!);
            }

            // 5. Idempotent second rollback call succeeds cleanly without modifying anything
            RollbackTransaction secondRollback = await journal.RollbackAsync(tx.TransactionId);
            Assert.Equal(RollbackState.RolledBack, secondRollback.State);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false);
            if (Directory.Exists(tempWalDir)) Directory.Delete(tempWalDir, recursive: true);
        }
    }

    [Fact]
    public async Task GenerateWinReRecoveryPack_RejectsOutsidePathsTraversalUncAdsPreexistingFilesAndReparsePoints()
    {
        string testGuid = Guid.NewGuid().ToString("N");
        string tempWalDir = Path.Combine(Path.GetTempPath(), $"LF_WAL_Sec_{testGuid}");
        string siblingEvilDir = tempWalDir + "Evil";
        string junctionTargetDir = Path.Combine(Path.GetTempPath(), $"LF_JuncTarget_{testGuid}");
        string junctionDir = Path.Combine(tempWalDir, "JunctionPack");

        try
        {
            Directory.CreateDirectory(junctionTargetDir);
            var journal = new TransactionalJournal(tempWalDir);

            // 1. Path traversal outside base directory
            await Assert.ThrowsAsync<ArgumentException>(() =>
                journal.GenerateWinReRecoveryPackAsync(Path.Combine(tempWalDir, "..", "Escape")));

            // 2. Base directory equality
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                journal.GenerateWinReRecoveryPackAsync(tempWalDir));

            // 3. Sibling-prefix collision
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                journal.GenerateWinReRecoveryPackAsync(siblingEvilDir));

            // 4. UNC and Win32 device paths
            await Assert.ThrowsAsync<ArgumentException>(() =>
                journal.GenerateWinReRecoveryPackAsync(@"\\localhost\c$\temp\winre"));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                journal.GenerateWinReRecoveryPackAsync(@"\\?\C:\temp\winre"));

            // 5. Alternate data stream (colon after drive letter)
            await Assert.ThrowsAsync<ArgumentException>(() =>
                journal.GenerateWinReRecoveryPackAsync(Path.Combine(tempWalDir, "pack:stream")));

            // 6. Pre-existing file must not be overwritten (FileMode.CreateNew)
            string preexistingDir = Path.Combine(tempWalDir, "PreexistingPack");
            Directory.CreateDirectory(preexistingDir);
            string existingReg = Path.Combine(preexistingDir, "LatencyForge_Restore.reg");
            await File.WriteAllTextAsync(existingReg, "DO-NOT-OVERWRITE");
            await Assert.ThrowsAsync<IOException>(() =>
                journal.GenerateWinReRecoveryPackAsync(preexistingDir));
            Assert.Equal("DO-NOT-OVERWRITE", await File.ReadAllTextAsync(existingReg));

            // 7. Directory junction (ReparsePoint) must be rejected
            using (var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionDir}\" \"{junctionTargetDir}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }))
            {
                Assert.NotNull(proc);
                await proc!.WaitForExitAsync();
                Assert.Equal(0, proc.ExitCode);
            }

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                journal.GenerateWinReRecoveryPackAsync(junctionDir));
        }
        finally
        {
            if (Directory.Exists(junctionDir))
            {
                try { Directory.Delete(junctionDir, recursive: false); } catch { }
            }
            if (Directory.Exists(tempWalDir)) Directory.Delete(tempWalDir, recursive: true);
            if (Directory.Exists(siblingEvilDir)) Directory.Delete(siblingEvilDir, recursive: true);
            if (Directory.Exists(junctionTargetDir)) Directory.Delete(junctionTargetDir, recursive: true);
        }
    }
}
