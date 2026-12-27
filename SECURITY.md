# Security Policy

## Supported Versions

| Version | Supported |
| --- | --- |
| Latest `main` | Yes |

## Trust Boundaries & Security Architecture

LatencyForge enforces strict privilege separation between user interaction and elevated Windows operations:

1. **Privilege Separation**
   - `LatencyForge.UI` runs unelevated (Medium Integrity Level) whenever possible.
   - `LatencyForge.Collector` (kernel ETW / PresentMon / telemetry) and `LatencyForge.Broker` (PCI IRQ/MSI policy, process scheduling, reversible OS tweaks, WAL rollback) run elevated (High Integrity Level) only when explicitly launched via UAC.

2. **Local IPC Hardening**
   - Named Pipes grant `SYSTEM` and `Administrators` `FullControl`, while the current interactive user receives `ReadWrite | Synchronize` when the server runs elevated.
   - Every incoming Named Pipe connection is authenticated via `GetNamedPipeClientProcessId` + `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `QueryFullProcessImageNameW`. Only the co-located or matching solution-sibling `LatencyForge.UI.exe` binary is accepted; all other callers are disconnected immediately before request dispatch.
   - Shared Memory telemetry snapshots expose a read-only DACL to the current user with a Medium Mandatory Integrity Label (`S:(ML;;NW;;;ME)`).

3. **Transactional Rollback & Recovery Path Confinement**
   - Every privileged registry or power-plan change is recorded to a write-ahead log (WAL) before mutation.
   - Server-side WinRE recovery pack generation confines output strictly to a descendant of the journal base directory, rejects UNC/device paths, traversal segments, alternate data streams, and reparse points (symlinks/junctions), and writes recovery artifacts with `FileMode.CreateNew`.

4. **External Link Validation**
   - Official driver/OEM support links opened from the UI are validated against a strict `https://` allowlist of vendor and OEM hostnames with default port and empty userinfo.

5. **Anti-Cheat Safety**
   - LatencyForge never injects code, hooks APIs, suspends threads, or alters memory/priority of protected game or kernel anti-cheat processes. Protected processes are automatically blocked from process scheduling edits.

## Reporting a Vulnerability

Do **not** open public issues for security vulnerabilities. Report vulnerabilities privately via **GitHub Security Advisories** on this repository (Security tab → *Report a vulnerability*). Include a clear description, affected component, reproduction steps, and impact assessment.
