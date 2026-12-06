# SafeFrame (Phase 5)

A transparent Windows gaming optimizer: read-only analysis by default, a preview of every change,
a write-ahead change journal, automatic rollback, and Undo / Restore defaults / Emergency Recovery.
Phase 2 added game detection, per-game profiles and a Game Mode whose changes are always temporary.
Phase 3 adds a service manager, a startup manager, restore points, and a minimal on-demand
elevated helper — the only part of SafeFrame that ever runs as administrator.
Phase 4 adds frame-time measurement with PresentMon (average FPS, 1% / 0.1% lows, p99 frame
time, frame-time variation) and before/after comparisons that only claim a difference when it
exceeds run-to-run variation (95% confidence) and is at least 2%.
Phase 5 adds a per-machine MSI with uninstall recovery, opt-in signed updates, a signing/release
script, UI smoke tests and CI.

## Frame-time measurement

1. Install Intel's [PresentMon](https://github.com/GameTechDev/PresentMon/releases) command-line tool (2.x). SafeFrame doesn't bundle or download it.
2. Performance page → *Choose PresentMon.exe…* (or let SafeFrame find it in Program Files). Only a signed file that identifies itself as PresentMon is accepted.
3. Start the game, pick its window, choose *Baseline*, *Measure…*, switch to the game during the countdown and play a repeatable scene.
4. Make your change, then measure again as *After* with the same scene. Repeat measurements to tighten the confidence intervals.

Without administrator rights or *Performance Log Users* membership, Windows asks for approval once per measurement (before the countdown). Raw CSVs stay in `%LOCALAPPDATA%\SafeFrame\captures`; reports are saved locally. Existing PresentMon CSVs can be analysed offline:

```powershell
safeframe-cli analyze capture.csv
```
```powershell
safeframe-cli compare baseline.csv after.csv
```
See [docs/DESIGN.md](docs/DESIGN.md) for architecture, threat model, safety rules and the phase plan.

## Layout

| Project | Purpose |
|---|---|
| `src/SafeFrame.Core` | Pure logic: snapshot model, recommendation rules, safety policy, transactional change engine, JSON journal, game profiles, launcher-manifest parsers, Game Mode controller, process denylist, service catalog + planner, startup classifier, broker protocol + policy, benchmark comparison, redacting logger. No OS calls. |
| `src/SafeFrame.Windows` | OS adapters: read-only system probe, power/priority/service/startup change handlers, service inventory, startup store, broker client + server logic, process enumeration, game library scanner (Steam/Epic/GOG), SHA-256 + Authenticode inspector, sign-in recovery entry, CPU/memory sampler. |
| `src/SafeFrame.Broker` | `SafeFrame.Broker.exe` (`requireAdministrator`): launched through UAC for one approved operation, serves one verified client over an ACL'd pipe, then exits. |
| `src/SafeFrame.App` | WPF UI (runs `asInvoker`, never elevated). Ships `safeframe-cli.exe` and `SafeFrame.Broker.exe` alongside. |
| `src/SafeFrame.Cli` | `safeframe-cli` – read-only scan, games, history, and recovery commands. No apply command by design. |
| `tests/SafeFrame.Core.Tests` | Unit + failure-recovery tests with in-memory fakes. |
| `tests/SafeFrame.App.UiTests` | FlaUI smoke tests of the real app with an isolated data folder (`Category=UI`; need a desktop session). Read-only. |
| `installer/SafeFrame.Installer` | WiX 5 MSI (per-machine, no services, uninstall recovery). |
| `tools/SafeFrame.ReleaseTool` | `safeframe-release`: update-key generation and manifest signing/verification (maintainers only, not shipped). |
| `scripts/Build-Release.ps1` | Test → publish → sign → MSI. Never installs anything. |
| `tests/SafeFrame.Windows.Tests` | Integration tests against the real OS. System settings are read-only; priority tests only touch a throwaway child process the test starts itself; broker tests run the real pipe server/client in-process with a recording fake backend (no elevation, no writes). |

## Build and test

Requires the .NET 8 SDK on Windows 10 22H2 / Windows 11.

```powershell
dotnet test SafeFrame.sln
```

This includes the UI smoke tests, which briefly open SafeFrame windows. Skip them on a machine without a desktop session:

```powershell
dotnet test SafeFrame.sln --filter "Category!=UI"
```

If the repository is in a deep folder and Windows long paths are disabled, point build output somewhere short first:

```powershell
$env:SAFEFRAME_ARTIFACTS = "C:\b\sf"
```

## Run

```powershell
dotnet run --project src/SafeFrame.App
```

```powershell
dotnet run --project src/SafeFrame.Cli -- scan
```

Set `SAFEFRAME_DATA` (app) or pass `--data-dir` (CLI) to use an isolated journal/profile/log folder; the default is `%LOCALAPPDATA%\SafeFrame`.

## What SafeFrame can change

| Change | Where | Lifetime | Reversal |
|---|---|---|---|
| Active power plan → High performance (Low risk) | Recommendations, or a game profile option | Persistent (recommendation) / temporary (Game Mode) | Undo restores the exact previous plan GUID |
| Game process priority Normal → Above normal | Game Mode | Temporary, only while that game instance runs | Restored on exit; nothing to restore once the process ends |
| Approved background app priority Normal → Below normal | Game Mode | Temporary | Same as above |
| `HKCU\...\Run\SafeFrameRecovery` (runs `safeframe-cli recover` at sign-in) | Game Mode | Only while temporary changes are in effect | Removed automatically once everything is restored |
| Start type of an allowlisted service (SysMain, DiagTrack, WSearch, MapsBroker, Fax, RetailDemo, WMPNetworkSvc, RemoteRegistry, Spooler, PhoneSvc) | Services | Persistent; takes effect after restart | Undo restores the previous start type. Admin (UAC) each time; a restore point is requested first |
| Startup app on/off (Explorer `StartupApproved`, same as Task Manager) | Startup | Persistent | Undo restores the exact original bytes (or removes the value). All-users entries need UAC |
| System Restore point | Recovery | — | Managed by Windows (System Protection) |

Never: High/Realtime priority writes, closing or suspending apps, stopping services, deleting startup entries, touching anti-cheat/security/update/networking/audio/input/storage/driver services or Windows processes, editing game files or configs.

## Packaging, install, update, uninstall

**Build an MSI** (nothing is installed; output goes to `artifacts\release`):

```powershell
./scripts/Build-Release.ps1 -Version 0.2.0
```

Signed release (certificate in your user store, plus update settings):

```powershell
./scripts/Build-Release.ps1 -Version 0.2.0 -CertThumbprint <40-hex thumbprint> -UpdateManifestUrl https://github.com/<you>/<repo>/releases/latest/download/manifest.json -UpdatePublicKey <base64> -UpdateHosts github.com
```

* **Install:** per-machine into `Program Files\SafeFrame` with a Start menu shortcut. No service, scheduled task, driver or auto-start.
* **Updates:** off in development builds. Release builds check only when you click *Recovery › Check for updates*. The manifest must be signed with the release key (ECDSA P-256), offer a newer version, and point to an HTTPS `.msi` on an allowlisted host. The download must match the signed hash and size and carry the same Authenticode publisher as the running app. Only then can you start the installer.
* **Update keys:** `dotnet run --project tools/SafeFrame.ReleaseTool -- keygen update-key.pem` prints the public key. Keep the PEM secret (CI secret `SAFEFRAME_UPDATE_KEY_PEM`).
* **Uninstall:** *Recovery › Prepare to uninstall* restores temporary changes, removes the sign-in entry, optionally undoes lasting changes, and keeps a copy of history and logs in `%LOCALAPPDATA%\SafeFrame\recovery-log`. The uninstaller runs the same cleanup automatically (`safeframe-cli uninstall-cleanup`) but never silently undoes lasting changes. Your data folder is left in place.
* **CI:** `.github/workflows/ci.yml` builds, tests and produces an unsigned MSI on every push. Tags `v1.2.3` build a signed release as a *draft* GitHub release (see the comments at the top of the workflow for the required secrets). The workflow refuses to publish unsigned binaries.