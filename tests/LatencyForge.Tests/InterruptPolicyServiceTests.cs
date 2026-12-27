using System.Buffers.Binary;
using LatencyForge.Broker.Pci;
using LatencyForge.Broker.Safety;
using LatencyForge.Core.Models;
using Xunit;

namespace LatencyForge.Tests;

public sealed class InterruptPolicyServiceTests
{
    [Fact]
    public void EncodeAffinityMask_Encodes8ByteLittleEndianKaffinity_AndDecodesRoundTrip()
    {
        byte[] bytes = InterruptPolicyService.EncodeAffinityMask([0, 3, 10, 63]);
        Assert.Equal(8, bytes.Length);

        ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        ulong expected = (1UL << 0) | (1UL << 3) | (1UL << 10) | (1UL << 63);
        Assert.Equal(expected, mask);

        IReadOnlyList<ushort> decoded = InterruptPolicyService.DecodeAffinityMask(mask);
        Assert.Equal([0, 3, 10, 63], decoded);
    }

    [Fact]
    public void EncodeAffinityMask_RejectsEmptyNegativeAndMultiGroupIndices()
    {
        Assert.Throws<ArgumentException>(() => InterruptPolicyService.EncodeAffinityMask([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => InterruptPolicyService.EncodeAffinityMask([-1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => InterruptPolicyService.EncodeAffinityMask([64]));
        Assert.Throws<ArgumentOutOfRangeException>(() => InterruptPolicyService.EncodeAffinityMask([0, 72]));
    }

    [Fact]
    public void ValidateAutoPinGuardrail_BlocksSingleCorePinForMultiQueueNvmeRssRaidAndXhci()
    {
        var nvme = new PciDeviceIrqInfo(
            @"PCI\VEN_144D&DEV_A808", "NVMe SSD", "SCSIAdapter", "stornvme", "stornvme.sys",
            "PCI bus 1", true, true, 16, 16, 5, 2, 0, [], true);
        var raid = new PciDeviceIrqInfo(
            @"PCI\VEN_8086&DEV_2822", "Intel RAID", "SCSIAdapter", "iaStorAC", "iaStorAC.sys",
            "PCI bus 0", true, true, 8, 8, 0, 2, 0, [], true);
        var rssNic = new PciDeviceIrqInfo(
            @"PCI\VEN_8086&DEV_15F3", "Intel I225-V", "Net", "e2fexpress", "e2fexpress.sys",
            "PCI bus 2", true, true, 4, 4, 0, 2, 0, [], false);
        var xhci = new PciDeviceIrqInfo(
            @"PCI\VEN_1022&DEV_1639", "AMD USB 3.10 eXtensible Host Controller", "USB", "USBXHCI", "USBXHCI.SYS",
            "PCI bus 4", true, true, 8, 8, 0, 2, 0, [], true);

        // Single-core without expert override -> BLOCKED
        Assert.False(InterruptPolicyService.ValidateAutoPinGuardrail(nvme, [2], allowExpertOverride: false).Allowed);
        Assert.False(InterruptPolicyService.ValidateAutoPinGuardrail(raid, [2], allowExpertOverride: false).Allowed);
        Assert.False(InterruptPolicyService.ValidateAutoPinGuardrail(rssNic, [2], allowExpertOverride: false).Allowed);
        Assert.False(InterruptPolicyService.ValidateAutoPinGuardrail(xhci, [2], allowExpertOverride: false).Allowed);

        // Multi-core -> ALLOWED even without expert override
        Assert.True(InterruptPolicyService.ValidateAutoPinGuardrail(nvme, [8, 10], allowExpertOverride: false).Allowed);
        Assert.True(InterruptPolicyService.ValidateAutoPinGuardrail(rssNic, [8, 10], allowExpertOverride: false).Allowed);

        // Single-core WITH expert override -> ALLOWED
        Assert.True(InterruptPolicyService.ValidateAutoPinGuardrail(nvme, [2], allowExpertOverride: true).Allowed);
        Assert.True(InterruptPolicyService.ValidateAutoPinGuardrail(xhci, [2], allowExpertOverride: true).Allowed);
    }

    [Fact]
    public async Task ResolveDriverToPciAsync_ReadOnlyLiveMapping_ReturnsConfidenceScoredCandidates()
    {
        var service = new InterruptPolicyService(journal: null, new AntiCheatGuard(), expertModeConfirmed: false);
        IReadOnlyList<DriverToPciCandidate> gpuCandidates = await service.ResolveDriverToPciAsync("dxgkrnl.sys");

        Assert.NotEmpty(gpuCandidates);
        Assert.All(gpuCandidates, c => Assert.InRange(c.ConfidenceScore, 0.4, 1.0));
        // Sorted descending by confidence
        for (int i = 1; i < gpuCandidates.Count; i++)
        {
            Assert.True(gpuCandidates[i - 1].ConfidenceScore >= gpuCandidates[i].ConfidenceScore);
        }
    }
}
