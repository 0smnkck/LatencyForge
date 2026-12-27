# LatencyForge

Native Windows 11 micro-stutter detector, dual CPU assignment manager (PCI IRQ/MSI + Process CPU Sets/EcoQoS), and science-backed reversible Windows optimizer.

## Key Features

- **Live Telemetry & Root-Cause Correlation**
  - Captures kernel DPC/ISR, hard page fault, disk I/O, and thread wakeup latencies via ETW (`LatencyForge.Collector`).
  - Integrates with Intel PresentMon for frame-time, 1% / 0.1% lows, and stutter-window correlation.
  - Per-CPU and per-driver attribution (inclusive/exclusive DPC time, primary/peak CPU index, active CPU count).
- **Flight Recorder (Game Recording Mode)**
  - Runs the elevated collector headless with zero WPF rendering overhead while gaming.
  - Automatically captures diagnostic BlackBox bundles (`.json`, `summary.md`, `drivers.csv`) when frame-time spikes correlate with DPC/ISR or I/O storms.
- **Dual CPU Assignment**
  - **Process Scheduling:** Assign background/foreground apps via non-destructive Windows CPU Sets, EcoQoS, or optional affinity rules while protecting kernel/anti-cheat processes.
  - **PCI Interrupt Policy (Expert Mode):** Read-only PCI IRQ/MSI topology inspection and guarded, WAL-backed interrupt policy overrides.
- **Reversible Windows Optimizer & Anti-Snake-Oil Guardrails**
  - Clones the active power plan before modifying AC/DC settings (USB Selective Suspend, PCIe ASPM, NVMe APST) — never deletes the user's original plan.
  - Audits critical driver ages, hybrid GPU driver gaps, and links strictly to verified official vendor/OEM HTTPS support pages.
  - Maintains a built-in Snake-Oil Ban List blocking harmful folklore tweaks (standby list purges, blind BCD HPET/tick overrides, global 0.5 ms timers, disabling pagefile/Defender/HVCI).
- **Write-Ahead Rollback & WinRE Recovery**
  - Every privileged registry or power-plan change is persisted to a WAL transaction before execution, supports idempotent reverse-order rollback, post-reboot verification, and generates Safe Mode / WinRE recovery packs (`.reg`, `.ps1`, and instructions).

## Architecture

| Project | Privilege | Responsibility |
| --- | --- | --- |
| `src/LatencyForge.Core` | Shared | Frozen DTOs, QPC clock/UTC calibrator, IPC contracts, security authenticators, root-cause/diff/report engines, driver audit & snake-oil catalogs. |
| `src/LatencyForge.Collector` | Elevated (High IL) | Windowless ETW/PresentMon/NVML/EventLog collector, lock-free SPSC ring buffer, BlackBox flight recorder, Shared Memory seqlock publisher & Named Pipe server. |
| `src/LatencyForge.Broker` | Elevated (High IL) | Privileged broker for CPU topology, PCI IRQ/MSI policies, Process CPU Sets/EcoQoS, Windows optimizer tweaks, anti-cheat guard, and WAL/WinRE rollback journal. |
| `src/LatencyForge.UI` | Unelevated (Medium IL) | WPF desktop dashboard consuming Collector and Broker over hardened local IPC. |
| `tests/LatencyForge.Tests` | Standard | xUnit test suite covering analytics, WAL rollback, path confinement, IPC round-trips, client auth, and URL allowlisting. |
| `tests/LatencyForge.Benchmarks` | Standard | BenchmarkDotNet suite for hot-path telemetry and ring-buffer pipelines. |

## Security & Privilege Separation

- `LatencyForge.UI` stays unelevated (Medium IL). Only `Collector` and `Broker` request UAC elevation.
- Named Pipe servers authenticate every connecting client process via PID + canonical executable path (`LatencyForge.UI.exe` only) and enforce least-privilege DACLs (`ReadWrite | Synchronize` for the current user when elevated; `FullControl` for `SYSTEM`/`Administrators`).
- Shared Memory telemetry snapshots are exposed read-only to the current user with a Medium Mandatory Integrity Label (`S:(ML;;NW;;;ME)`).
- See [SECURITY.md](SECURITY.md) for full trust-boundary details and private vulnerability reporting.

## Requirements

- Windows 11 x64 (24H2 / 25H2 / 26H2)
- [.NET 10 LTS SDK](https://dotnet.microsoft.com/) (`x64`)
- [Intel PresentMon](https://game.intel.com/us/intel-presentmon/) *(optional; required for live frame-time ↔ DPC correlation)*

## Build, Run & Test

```powershell
# Build full solution (x64 Release)
dotnet build LatencyForge.sln -c Release

# Build Any CPU Release outputs (if running tests against bin\Release)
dotnet build src/LatencyForge.UI/LatencyForge.UI.csproj -c Release

# Run test suite
dotnet test tests/LatencyForge.Tests/LatencyForge.Tests.csproj -c Release

# Launch UI (unelevated)
.\src\LatencyForge.UI\bin\x64\Release\net10.0-windows\LatencyForge.UI.exe
```

## Important Safety Disclaimers

- **Administrator Privileges:** Kernel ETW tracing, power-plan cloning, and PCI/OS registry changes require UAC elevation handled exclusively by `LatencyForge.Collector` and `LatencyForge.Broker`.
- **Expert Mode PCI IRQ / MSI Warning:** Modifying PCI `Interrupt Management` registry values (`MessageSignaledInterruptProperties`, `Affinity Policy`) is disabled behind an explicit Expert Mode confirmation and requires a reboot. Incompatible overrides can cause device instability, audio dropouts, or boot failures on certain hardware. Always test one device at a time.
- **BitLocker & WinRE Recovery:** Before applying reboot-required registry changes on a BitLocker-encrypted drive, ensure your 48-digit BitLocker Recovery Key is backed up. Generated recovery packs include Safe Mode (`LatencyForge_Restore.reg`) and offline WinRE PowerShell (`LatencyForge_WinRE_Restore.ps1`) scripts.
- **Anti-Cheat Safety:** LatencyForge does **not** inject DLLs, open invasive memory handles, suspend threads, or modify protected game or kernel anti-cheat processes. Scheduling edits are blocked for detected anti-cheat and critical OS processes.
- **Use at Your Own Risk:** This software is provided *"as is"*, without warranty of any kind. Always create a backup/recovery point before making low-level system modifications.

## License

Released under the [MIT License](LICENSE).
