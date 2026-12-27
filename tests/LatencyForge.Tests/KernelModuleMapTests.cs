using LatencyForge.Collector.Etw;
using Xunit;

namespace LatencyForge.Tests;

public sealed class KernelModuleMapTests
{
    [Fact]
    public void TryResolve_BinarySearchBoundaries_HalfOpenInterval()
    {
        var map = new KernelModuleMap();
        const ulong base1 = 0xFFFFF800_10000000UL;
        const ulong size1 = 0x0010_0000UL;
        const ulong base2 = 0xFFFFF800_20000000UL;
        const ulong size2 = 0x0020_0000UL;

        map.RegisterLoad(base2, size2, @"\SystemRoot\System32\drivers\nvlddmkm.sys", loadQpc: 1000);
        map.RegisterLoad(base1, size1, @"\SystemRoot\System32\drivers\dxgkrnl.sys", loadQpc: 1000);

        Assert.Equal(2, map.ActiveCount);

        // Exact base (inclusive)
        Assert.True(map.TryResolve(base1, 2000, out var e1));
        Assert.Equal("dxgkrnl.sys", e1.DriverName);

        // Last valid byte (End - 1)
        Assert.True(map.TryResolve(base1 + size1 - 1, 2000, out var e1End));
        Assert.Equal("dxgkrnl.sys", e1End.DriverName);

        // Exact EndAddress (exclusive) -> miss
        Assert.False(map.TryResolve(base1 + size1, 2000, out _));

        // Gap between modules -> miss
        Assert.False(map.TryResolve(base1 + size1 + 0x1000, 2000, out _));

        // Second module interior
        Assert.True(map.TryResolve(base2 + 0x5555, 2000, out var e2));
        Assert.Equal("nvlddmkm.sys", e2.DriverName);

        // Non-kernel / NULL address (Win11 24H2 protection) -> rejected
        Assert.False(map.TryResolve(0, 2000, out _));
        Assert.False(map.TryResolve(0x00007FF6_12345678UL, 2000, out _));
    }

    [Fact]
    public void TryResolve_UnloadAndReloadAtSameBase_ResolvesByQpcLifetime()
    {
        var map = new KernelModuleMap();
        const ulong sharedBase = 0xFFFFF800_50000000UL;
        const ulong size = 0x0008_0000UL;

        // Driver A loaded [1000, 5000]
        map.RegisterLoad(sharedBase, size, @"\SystemRoot\System32\drivers\old_driver.sys", loadQpc: 1000);
        map.RegisterUnload(sharedBase, unloadQpc: 5000);
        Assert.Equal(0, map.ActiveCount);

        // Driver B reloaded at the exact same address starting at 6000
        map.RegisterLoad(sharedBase, size, @"\SystemRoot\System32\drivers\new_driver.sys", loadQpc: 6000);
        Assert.Equal(1, map.ActiveCount);

        // Delayed in-flight sample from QPC 3000 resolves to old_driver.sys (retired)
        Assert.True(map.TryResolve(sharedBase + 0x1234, eventQpc: 3000, out var oldMod));
        Assert.Equal("old_driver.sys", oldMod.DriverName);

        // New sample at QPC 7000 resolves to new_driver.sys (active)
        Assert.True(map.TryResolve(sharedBase + 0x1234, eventQpc: 7000, out var newMod));
        Assert.Equal("new_driver.sys", newMod.DriverName);
    }

    [Fact]
    public void NormalizeKernelPath_HandlesSystemRootAndDevicePrefixes()
    {
        string sysRoot = KernelModuleMap.NormalizeKernelPath(@"\SystemRoot\System32\drivers\ndis.sys");
        Assert.EndsWith(@"System32\drivers\ndis.sys", sysRoot, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\SystemRoot\", sysRoot, StringComparison.OrdinalIgnoreCase);

        string dosPath = KernelModuleMap.NormalizeKernelPath(@"\??\C:\Windows\System32\drivers\usbxhci.sys");
        Assert.Equal(@"C:\Windows\System32\drivers\usbxhci.sys", dosPath);
    }
}
