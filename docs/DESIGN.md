# SafeFrame — Design, Safety Model and Implementation Plan

SafeFrame is a transparent Windows gaming optimizer. Its guiding rule: **measure, explain, ask, journal, and be able to undo — or don't do it.**

---

## 1. Environment inspected

| Item | Finding |
|---|---|
| Project directory | Empty at start (no existing files to preserve) |
| OS | Windows 11 Home, build 26300 |
| Toolchain | .NET SDK 8.0.428; NuGet reachable; no git, Node or Python |
| Privileges | Developer shell is **not** elevated (good: prototype is built to run without admin) |

## 2. Technology stack and why

| Layer | Choice | Reason |
|---|---|---|
| Language/runtime | **C# / .NET 8 (LTS)** | First-class access to Win32 (P/Invoke), WMI, the Service Control Manager, ETW and the registry through documented APIs; memory-safe; good testability. |
| UI | **WPF** (MVVM, no third-party UI kit in the prototype) | Ships in the .NET SDK, mature accessibility (UI Automation), high-DPI support, works on Windows 10 and 11. WinUI 3 is a valid later migration but needs the Windows App SDK runtime and is harder to package/test headlessly. |
| System data | WMI/CIM (`System.Management`), `powrprof.dll`, `kernel32` (`GetSystemPowerStatus`, `GlobalMemoryStatusEx`, `GetSystemTimes`), registry (read-only), `ServiceController` | All documented Microsoft APIs. |
| Frame timing (later phase) | ETW `Microsoft-Windows-DxgKrnl` present events, via Microsoft's open-source **PresentMon** console/service | The only reliable, documented way to get FPS / 1% lows / frame-time variance without injecting into games (injection is incompatible with anti-cheat). |
| Persistence | JSON files in `%LOCALAPPDATA%\SafeFrame` written atomically (temp file + `File.Replace`) | Human-readable journal survives crashes; no database dependency. |
| Tests | xUnit | Standard in .NET; runs in `dotnet test`. |
| Packaging (later) | MSIX (signed) for the UI + optional MSI for the elevated broker service | MSIX gives clean install/uninstall and update channels; the service needs MSI/ServiceInstall. |

## 3. Architecture

```
┌─────────────────────────────── standard user ───────────────────────────────┐
│ SafeFrame.App (WPF)            SafeFrame.Cli (scan / journal / rollback)     │
│   Views ─ ViewModels                                                        │
│        │                                                                    │
│ SafeFrame.Core  (pure .NET, no OS calls → fully unit-testable)              │
│   Analysis model ─ Recommendation engine (rules) ─ Safety policy            │
│   Change model ─ Transaction executor ─ Change journal ─ Recovery           │
│   Benchmark comparison                                                      │
│        │ interfaces (ISystemProbe, IChangeHandler, IJournalStore…)          │
│ SafeFrame.Windows (OS adapters; read-only probes + user-level handlers)     │
└────────────────────────────────────┬────────────────────────────────────────┘
                                     │ UAC prompt per operation ("runas"), then a
                                     │ one-shot named pipe ACL'd to the client's
                                     │ user SID; both ends verify each other's PID
┌──────────── elevated (admin), on demand, exits after use ─▼─────────────────┐
│ SafeFrame.Broker.exe — fixed set of operations only:                        │
│   SetServiceStartType(name∈allowlist, Auto|Delayed|Manual|Disabled)         │
│   SetStartupApproval(all-users entry, exact 12-byte value or "absent")      │
│   CreateRestorePoint(description), Goodbye. No shell, no paths, no scripts. │
└─────────────────────────────────────────────────────────────────────────────┘
```

> **Design change in Phase 3:** the original plan was an always-running LocalSystem Windows
> service. It was replaced by an on-demand helper launched through UAC: there is no permanent
> privileged endpoint for malware to attack, the user explicitly approves every elevated
> operation, and the helper's lifetime is one operation (or 2 idle minutes). Process priority
> never needed elevation and stays in the user-level Game Mode.

* **UI** never touches the OS directly; it calls Core services.
* **Core** holds every safety decision, so policy is testable without Windows.
* **Windows adapters** are thin; each change type is one `IChangeHandler` that can `ReadCurrent`, `Apply`, and `Revert` from journal data alone (needed for crash recovery).
* **Broker** (later phase) is the only elevated code. It accepts typed messages, never command strings, and re-validates every request against its own allowlist.

## 4. Threat model (STRIDE summary)

| Threat | Example | Mitigation |
|---|---|---|
| Elevation of privilege | Malware talks to the broker pipe to disable Defender | No resident broker: it exists only after a UAC approval. Random 128-bit pipe name, `FirstPipeInstance` (no squatting), DACL = client's user SID + broker's account only. Broker checks `GetNamedPipeClientProcessId` equals the PID it was launched for, and that the client image is SafeFrame.exe / safeframe-cli.exe in the broker's own folder (same Authenticode signer when signed). Client checks `GetNamedPipeServerProcessId` equals the process it launched. 4 KB message cap, strict JSON schema (unknown fields/integer enums rejected), per-op field whitelist, hard-coded service allowlist, live re-check with the same planner, no generic "run" verb. |
| Tampering | Attacker edits the journal so "rollback" disables a service | Journal values are re-validated against the same allowlists on revert; reverts only restore to values the handler accepts; broker ignores journal content outside its allowlist. Journal is in a per-user ACL'd folder. |
| Command injection | Game path `"C:\x" & del …` | No shell execution anywhere. Processes are started with `ProcessStartInfo.UseShellExecute=false` and argument lists; paths are canonicalised with `Path.GetFullPath`, must exist, and executables are identity-checked (Authenticode where present, plus SHA-256 pinned in the game profile). |
| Spoofing | Fake "game.exe" to receive High priority | Profile pins full path + hash; priority boost capped at AboveNormal (never Realtime). |
| Information disclosure | Telemetry leaks hardware/usage | No network calls in the product. Any future upload is opt-in per send with a preview of the exact payload. Logs exclude user names, paths under the profile folder are redacted to `%USERPROFILE%`. |
| Denial of service | Bad change leaves system sluggish or unbootable | Only reversible, documented settings; service denylist; transactional apply with automatic rollback; journal written *before* each change (write-ahead) so a crash/restart can still revert; Emergency Recovery reverts everything in the journal. |
| Repudiation | "What did the tool change?" | Append-only journal with timestamps, before/after values, outcome; shown in History. |

## 5. Supported Windows versions

| Version | Status |
|---|---|
| Windows 11 22H2, 23H2, 24H2 and later (builds ≥ 22621) | Supported |
| Windows 10 22H2 (build 19045) | Supported (last servicing release of Win10) |
| Windows 10 older builds, Windows Server, Windows 10/11 S mode, LTSC/IoT, ARM64 emulation edge cases | **Analysis-only** (changes disabled; the app says why) |

Builds are detected with `RtlGetVersion`-equivalent data (registry `CurrentBuildNumber` + `Environment.OSVersion`), never by the compatibility-shimmed `GetVersionEx`.

## 6. Safety rules (enforced in `SafeFrame.Core.Safety`)

1. **Analysis-only by default.** Changes require the user to turn on "Allow changes" for the session, then confirm a preview.
2. **Preview everything.** Each change shows target, current value, new value, reason, side effects, reversal.
3. **Write-ahead journal.** A `Pending` entry with the captured *before* value is persisted before the OS is touched.
4. **Transactional sessions.** If any step fails, completed steps are reverted in reverse order and the session is marked `RolledBack`.
5. **Verification.** After apply, the handler re-reads the value; mismatch = failure = rollback.
6. **Environmental guards** – changes blocked or downgraded when: unsupported OS; running in a VM (power changes blocked); on battery (performance power changes blocked); managed/MDM/domain device (only informational recommendations); policy-controlled setting (e.g. Group Policy sets the power scheme).
7. **Never**: disable Defender/Update/firewall/BitLocker/authentication/recovery/security services; registry "cleaning"; deleting unknown files; driver removal; firmware or overclocking; undocumented kernel/"gaming tweaks"; touching anti-cheat, game files or protected processes; Realtime priority.
8. **Least privilege.** The prototype runs entirely as a standard user. Admin is requested only for an approved operation that needs it (Phase 3 broker).
9. **No consent dark patterns.** Nothing pre-selected for apply; equal-weight Cancel buttons; risk shown before benefit.

## 7. Service-classification strategy (Phase 3)

Default answer for any service is **"Leave as is"**. A service can only be changed if it is in the allowlist *and* passes runtime checks.

* **Denylist (never touch; UI shows a lock):** anything matching security (WinDefend, WdNisSvc, Sense, SecurityHealthService, mpssvc/BFE, wscsvc), update (wuauserv, UsoSvc, BITS, TrustedInstaller, DoSvc), crypto/auth (CryptSvc, KeyIso, Netlogon, VaultSvc, SamSs, LSM, NgcSvc, NgcCtnrSvc), core (RpcSs, RpcEptMapper, DcomLaunch, PlugPlay, Power, ProfSvc, Schedule, EventLog, Winmgmt, SystemEventsBroker, BrokerInfrastructure, StateRepository), networking (Dhcp, Dnscache, NlaSvc, nsi, WlanSvc, netprofm), audio (Audiosrv, AudioEndpointBuilder), input/display (hidserv, TabletInputService, DispBrokerDesktopSvc, GPU vendor services), storage (StorSvc, VSS, swprv, vds), accessibility, recovery (SDRSVC, wbengine), plus **any service whose binary is signed by an anti-cheat vendor** (EasyAntiCheat, BEService, vgc, FACEIT …), any service that is a *dependency* of a running service, and any `SERVICE_TRIGGER_START` service.
* **Allowlist (curated, documented, reversible; default proposal is Manual, not Disabled):** e.g. `SysMain` (only on SSD + ≥16 GB RAM, Low impact, Medium risk), `DiagTrack` (privacy, Low perf impact), `WSearch` (Manual only if user doesn't use Start search – Medium risk), `Fax`, `MapsBroker`, `RetailDemo`, `XblGameSave` is **not** offered (games need it).
* **Unknown services:** displayed with "Unknown – no recommendation"; never offered for change.
* **Dependencies:** `ServiceController.DependentServices` / `ServicesDependedOn` and trigger info (`QueryServiceConfig2(SERVICE_CONFIG_TRIGGER_INFO)`) are checked before any change; a change that would affect a running dependent is blocked.
* **Risk tiers:** Low = apply after preview; Medium = extra confirmation stating the specific feature that may stop working; High = blocked.

## 8. Data model (prototype)

```
SystemSnapshot      OS, CPU, GPUs[], Memory, Drives[], Power, Environment flags,
                    StartupItems[], ServiceSummary, ProcessCount, TakenAt
EnvironmentFlags    IsAdmin, OnBattery, HasBattery, IsVirtualMachine, IsManagedDevice,
                    IsSupportedOs, PowerSchemePolicyControlled
Recommendation      Id, Title, Category, Impact, Risk, Explanation, AffectedAreas,
                    ReversalMethod, IsActionable, BlockedReason?, ProposedChanges[]
ProposedChange      Kind, Target, DisplayName, CurrentValue, NewValue (+display text)
ChangeSession       Id, StartedAt, Status(Pending|Applied|RolledBack|PartiallyFailed|Reverted),
                    Source (recommendation id), Entries[]
ChangeEntry         Id, Kind, Target, Before, After, State(Pending|Applied|Failed|Reverted|RevertFailed),
                    Timestamps, Error?
PerformanceSample   CpuPercent, MemoryLoadPercent, ProcessCount, DurationMs, TakenAt
                    (Phase 4: FrameStats: AvgFps, P1LowFps, FrameTimeStdDevMs, Samples)
```

## 9. UI map

```
Shell (left navigation, Basic/Advanced toggle, "Analysis-only" banner always visible)
├── Dashboard ........ system summary, environment warnings, top recommendations   [prototype]
├── Scan ............. progress + rescan                                           [prototype: Dashboard "Scan"]
├── Recommendations .. list w/ risk + impact chips, filters, preview dialog         [prototype]
├── Game Mode ........ on/off, per-game profile picker                              [Phase 2]
├── Game Profiles .... detected (Steam/Epic/GOG/Xbox manifests) + manual add        [Phase 2]
├── Services ......... searchable table, risk lock icons, dependency panel          [Phase 3]
├── Startup .......... Run keys / Startup folder / Task Scheduler, impact           [Phase 3]
├── Performance ...... baseline vs. after, measured vs. estimated labels            [prototype: idle sample]
├── History .......... journal sessions, per-session Undo                           [prototype]
├── Recovery ......... Undo all, Emergency Recovery, restore point link             [prototype]
└── Settings ......... privacy, logging, data folder                                [Phase 2]
```

## 10. Test strategy

* **Unit (Core):** recommendation rules per scenario (battery, VM, managed, already-optimal, missing plan), safety policy, journal round-trip and atomic write, transaction rollback on mid-session failure, crash recovery from `Pending` entries, revert idempotence.
* **Integration (Windows, read-only):** probes return sane data on the real machine; power-scheme handler `ReadCurrent` works. Tests **never** apply a change to the developer machine.
* **Failure-recovery:** fault-injecting handlers (throw on apply, throw on verify, throw on revert) and a simulated crash (journal left with `Pending`/`Applied` entries, new process recovers).
* **Cross-version (Phase 5):** CI matrix on Windows 10 22H2 and Windows 11 23H2/24H2 VMs (GitHub-hosted `windows-2022` + self-hosted Win11 runners), including *destructive* apply/revert tests that run only inside disposable VMs.
* **UI (Phase 5):** FlaUI smoke tests (`tests/SafeFrame.App.UiTests`, `Category=UI`) launch the real app with an isolated data folder: analysis-only mode on start, every tab opens, every visible button has an accessible name, browsing writes nothing (no journal entries, no Run value, no broker process). Accessibility Insights scans remain manual.

## 11. Capability realism / limitations

| Requested | Realistic? | Notes |
|---|---|---|
| Hardware/OS/process/service detection | Yes | Documented APIs. |
| FPS, 1% lows, frame-time | Yes, with PresentMon (ETW) | Needs admin or membership in *Performance Log Users* to start an ETW session. Not possible for some exclusive/UWP edge cases; we report "unavailable" rather than guess. |
| GPU utilisation | Partly | Windows "GPU Engine" performance counters (Win10 1709+); vendor-specific detail would need NVAPI/ADL – out of scope. |
| Pausing background apps | Partly | Suspending arbitrary processes can hang apps or break overlays; we will only *close or deprioritise* user-approved apps, never suspend services/system processes. `NtSuspendProcess` is undocumented → excluded. |
| Restore after crash/restart | Yes | Write-ahead journal + a per-user Scheduled Task / Run-key "recovery check" on logon reverts temporary Game Mode changes. |
| Restore points | Yes, admin only | `SRSetRestorePoint`; Windows throttles to one per 24 h by default and System Protection may be off. We report this honestly. |
| Guaranteed FPS gains | **No** | Many systems are GPU-bound; OS tweaks often yield 0–3 %. We measure and say "no measurable change" when that is the result. |
| Windows 11 "power mode" slider | Limited | The overlay API (`PowerSetActiveOverlayScheme`) is undocumented → we only switch documented power *plans* and link to Settings for the slider. |
| Game config editing | Later, per-format | Only for formats we parse losslessly, with backup + diff approval. |

## 12. Phased plan

| Phase | Scope | Exit criteria |
|---|---|---|
| **1 – Prototype** ✅ | Read-only detection, rule engine, preview, one reversible low-risk change (power plan), journal + rollback + crash recovery, basic WPF dashboard, CLI, tests | Builds clean; tests green; no system changes during development |
| **2 – Game library & Game Mode** ✅ | Steam/Epic/GOG detection (Xbox deferred), manual add with hash pinning, profiles, polling process watcher, temporary priority/power changes, sign-in recovery entry | Kill-the-optimizer test restores state |
| **3 – Broker, services, startup** ✅ | On-demand elevated helper w/ allowlist, service manager UI, startup manager, restore points | Pipe abuse tests (squatting, wrong PID, malformed input, policy bypass); denylist tests |
| **4 – Measurement** ✅ | PresentMon integration, repeatable benchmark runs, before/after reports with confidence intervals | Same-workload comparison with variance shown |
| **5 – Release** ✅ (VM verification pending) | Signing, MSI, signed update manifest, uninstaller recovery, FlaUI tests, CI | Signed installer, clean uninstall verified in VM |

## 13. Phase 2 implementation notes

**Game detection (read-only).** Steam: `HKCU\Software\Valve\Steam\SteamPath` → `libraryfolders.vdf` → `appmanifest_*.acf` (own KeyValues parser; `installdir` must be a single folder name, tools/redistributables filtered). Epic: `%ProgramData%\Epic\EpicGamesLauncher\Data\Manifests\*.item` (JSON; `LaunchExecutable` must stay inside the install folder). GOG: `HKLM\SOFTWARE\WOW6432Node\GOG.com\Games`. Xbox/Microsoft Store games are deferred: their packaged executables live under WindowsApps with restricted ACLs and need the PackageManager API. Steam doesn't record the main exe, so the user picks it.

**Profiles.** `games.json` (atomic write). Each profile pins the exe's full path, SHA-256 and Authenticode signer (`WinVerifyTrust`, no network revocation check). If the hash differs when the game starts (usually a game update), Game Mode does nothing for it and asks the user to re-approve. Paths: local drive only, `.exe` only, no UNC/device/ADS paths, nothing under `%WINDIR%`.

**Game Mode.** Off by default; turning it on shows exactly what every enabled profile will do. A 3-second poll (documented `QueryFullProcessImageName` + `GetProcessTimes` with `PROCESS_QUERY_LIMITED_INFORMATION`) avoids WMI process-start events, which need admin. On start, changes go through the same journaled `ChangeEngine` as a temporary session:
* game priority Normal → Above normal (left alone if the game set its own priority);
* user-approved background apps Normal → Below normal (current session only);
* optional High performance plan if it exists, plugged in, not VM, not policy-controlled.
Processes are identified by PID + creation time + image path, re-checked on the very handle used for `SetPriorityClass`, so a reused PID is never touched. A denylist (Windows core, security, anti-cheat, audio/input/display helpers, SafeFrame itself) plus a `%WINDIR%` rule blocks everything else. Realtime is never written; High only as a restore of an original value.

**Restoration paths.** (1) game exits → session undone; (2) Game Mode turned off / "Restore now" / app closes → undone; (3) SafeFrame killed → next app start runs `RecoverOnStartup`; (4) PC restarts → `HKCU\...\Run\SafeFrameRecovery` runs `safeframe-cli recover` at sign-in. The Run value exists only while temporary changes are in effect. A process that has already exited counts as restored (`IEphemeralTargetHandler`).

**Deliberately not done.** Closing or suspending apps (data loss / undocumented API), editing game config files (no lossless parser + approval UI yet), Xbox games, WMI start-trace events.

## 14. Phase 3 implementation notes

**Elevated helper (`SafeFrame.Broker.exe`, `requireAdministrator`).** Launched by the client with `ShellExecute "runas"` only when a previewed, confirmed change needs it; UAC cancel (error 1223) = "declined", nothing changes. Arguments are exactly `--pipe SafeFrame.Broker.<32 hex> --client-pid <n>`; anything else exits with code 64. The helper serves one client, then exits on Goodbye, disconnect, malformed input, or 2 idle minutes. The app closes the session (`SharedBroker.Close`) after every apply / undo / emergency recovery / restore point, so admin rights never outlive one operation. Request handling lives in `SafeFrame.Windows.Privileged.BrokerServer` so it is testable without elevation.

**Operations.**
* `SetServiceStartType` — shape check (`BrokerPolicy`), then re-reads the live service list and re-runs `ServicePlanner` (allowlist, permitted targets, dependents, triggers; machine conditions such as SSD+16 GB are the app's job). Writes with `ChangeServiceConfigW` + `ChangeServiceConfig2W(DELAYED_AUTO_START)`, then re-reads and fails if Windows reports a different value. Running services are never stopped; the change applies at next boot.
* `SetStartupApproval` — all-users locations only (per-user ones are written by the app itself, no admin). Refuses values for entries that no longer exist and refuses turning off Locked (security / anti-cheat) items. Writes only `Explorer\StartupApproved\*` — the same switch Task Manager uses; Run values and shortcuts are never deleted. Original bytes are journaled exactly and restored exactly (or the value is deleted if there was none).
* `CreateRestorePoint` — `SRSetRestorePointW` (BEGIN/END_SYSTEM_CHANGE, MODIFY_SETTINGS). Error 1058 → "System Protection is off". Windows' 24-hour throttle reports success without creating a point, so the helper compares the WMI `root\default:SystemRestore` count before/after and reports "skipped" honestly.

**Restore points in the change engine.** Any session containing a change whose handler is `IRestorePointWorthyHandler` (service start types) requests one restore point first. Declined UAC → `ChangeRejectedException` before anything is journaled. Created / skipped / disabled / failed → the outcome is added to the session's notes and shown in History.

**Service manager.** Inventory via `ServiceController` + `QueryServiceConfig(2)` (no admin). Basic view lists only the 10 allowlisted services; Advanced lists all ~300 read-only with purpose, recommendation, impact and dependencies. Classification order: drivers/boot/system → locked; per-user (`_LUID`) instances → locked; allowlist; denylist names; denylist keywords; otherwise "Unknown — leave as is".

**Startup manager.** HKCU Run, HKLM Run, HKLM WOW6432Node Run, user and common Startup folders. Classification uses only the entry name and the program's file name (folder names caused false hits such as `ProgramData` ⊃ "amd"); short keywords must match whole words. Values seen in the wild with first byte `0x00`/`0x01` are accepted for exact restore (low bit = off).

**Known limitations.** Task Scheduler and per-app "startup tasks" (packaged apps) are not listed yet. Undoing a service change back to a start type the catalog doesn't permit (e.g. SysMain originally *Disabled* by another tool) is refused rather than forced; the user is told why. The broker logs to the elevating account's `%LOCALAPPDATA%\SafeFrame\logs` (differs from the user's when an over-the-shoulder admin approves). Real write paths (SCM, HKLM, System Restore) are exercised only by manual testing in a disposable VM — automated tests use a recording fake backend over a real pipe.

## 15. Phase 4 implementation notes

**Tool.** SafeFrame uses Intel's open-source PresentMon 2.x command-line tool (ETW-based) and neither ships nor downloads it. The user installs it and SafeFrame looks in `Program Files\Intel\PresentMon` / `Program Files\PresentMon`, or the user chooses the file. A file is accepted only if (1) it passes the executable path rules, (2) it has a valid Authenticode signature, (3) it identifies as PresentMon — its version resource says so, or (official releases have no version resource) it is signed by exactly "Intel Corporation" and named `PresentMon*.exe`; checked *before* anything is executed — and (4) `--version` (or the file version) is 2.0+. The path, signer and SHA-256 are remembered; before each capture the file is opened with write/delete sharing denied and re-hashed, so it can't be swapped between check and launch.

**Capture.** Fixed argument list: `--process_id N --output_file <data>\captures\<time>-<guid>.csv --delay D --timed T --terminate_after_timed --terminate_on_proc_exit --no_console_stats --session_name SafeFrame_PresentMon --stop_existing_session`. Every value is a validated integer, a fixed word, or a full local path that SafeFrame generated itself (must end in `.csv`, no quotes, no network path). Real-time ETW needs admin or *Performance Log Users* membership. Without either, PresentMon is started with `runas`, so Windows asks once per measurement *before* the countdown (a UAC prompt during a fullscreen game would minimise it). SafeFrame never adds the user to that group: that's a security setting the user changes themselves.

**Analysis.** The CSV parser handles 2.x (`FrameTime`, `GPUBusy`) and 1.x / `--v1_metrics` (`MsBetweenPresents`) columns, keeps the busiest swap chain (overlays are often separate swap chains), counts unreadable rows instead of guessing, and caps files at 2 M rows. Each capture is split into 3 equal-time segments. Per segment: average FPS = frames ÷ time; 1% / 0.1% low = 1000 ÷ 99th / 99.9th percentile frame time (interpolated); median and p99 frame time; standard deviation; stutters (frames > 2 × median); GPU-bound share (GPUBusy ≥ 90 % of the frame time). At least 100 frames per segment are required.

**Comparison.** Baseline segments vs After segments for the same executable: mean ± 95 % CI (Student t), and a Welch 95 % CI for the difference. A metric is called **better/worse only if that CI excludes zero and |change| ≥ 2 %**; otherwise "No measurable change". Fewer than 2 segments on either side = "Not enough data". A hint explains GPU-limited results ("Windows tweaks rarely help; in-game settings matter more"). Reports are local Markdown files with only the exe file name — no paths, user names or hardware IDs.

**Limits.** Segments within one capture show run-to-run variation inside one play session; between-session variation (different scene, thermal state, background tasks) is only captured if the user records several Baseline/After measurements, which SafeFrame then pools. The confidence interval treats segments as independent samples, which is an approximation. PresentMon can't see some protected or exclusive-mode cases; the user then gets "no frame data", never an estimate. The elevated PresentMon process can't be force-stopped by the non-elevated app; it stops itself by `--timed` / `--terminate_on_proc_exit`.

## 16. Phase 5 implementation notes

**Installer (`installer/SafeFrame.Installer`, WiX 5).** Per-machine MSI into `Program Files\SafeFrame`, so a standard user can't replace `SafeFrame.Broker.exe` next to the app (the broker trusts clients in its own folder). Contents: the self-contained `win-x64` publish of the app, CLI and broker, plus one Start menu shortcut. It installs no service, scheduled task, driver, firewall rule or Run key, and nothing starts automatically. WiX 5 was chosen over 6 because it is MS-RL licensed and needs no EULA-acceptance step on build machines. MSIX was dropped: the broker needs `requireAdministrator` + `runas`, and the sign-in recovery entry writes `HKCU\...\Run`, both of which are awkward in a packaged container.

**Uninstall recovery.** `safeframe-cli uninstall-cleanup` (`UninstallCleanup.Run`): finishes any interrupted session (`RecoverOnStartup`), removes the sign-in recovery entry, lists changes still in effect, and copies `journal.json`, `games.json`, `benchmarks.json`, the logs and a `summary.txt` to `%LOCALAPPDATA%\SafeFrame\recovery-log\<timestamp>`. It deletes nothing, and for a user who never ran SafeFrame it creates nothing (it only removes a stray sign-in entry). `--restore-all` additionally runs Emergency Recovery. The MSI runs the plain form as a deferred, impersonated custom action (type 1122) just before `RemoveFiles`, only on full removal (`REMOVE~="ALL" AND NOT UPGRADINGPRODUCTCODE`), with `Return="ignore"` so a recovery problem never leaves a half-removed product. Persistent changes the user chose (service start types, startup items, power plan) are deliberately **not** reverted silently: the Recovery page's *Prepare to uninstall* shows them and offers to restore all (UAC where needed) before the user uninstalls.

**Signed updates.** Opt-in and manual: nothing is requested until the user clicks *Check for updates*, and the request carries only `User-Agent: SafeFrame` (no IDs, no query string). Wire format `{ "manifest": base64(JSON bytes), "signature": base64(ECDSA P-256/SHA-256, P1363) }`; the exact bytes are signed, so no canonicalisation. The public key, manifest URL and host allowlist are compiled in (`AssemblyMetadata`, set by `Build-Release.ps1`); development builds have none, so updates are disabled. Refused: bad signature, unknown JSON members, envelope > 64 KB, same/older version, non-HTTPS, host not allowlisted, non-`.msi`, bad hash, size ≤ 0 or > 500 MB. The download is capped at the signed size, hashed, and must carry the **same Authenticode signer as the running app** (full certificate subject: CN, O, L, C — fields the CA validates — not just the display name; the broker's client check uses the same rule); an unsigned app refuses to install any update. Failed downloads are deleted. Install = `msiexec /i <file>` started by the user's click, with normal Windows UI. Just before launch the MSI is opened with write/delete sharing denied and re-hashed through that handle; the lock is held until msiexec exits, so the verified file can't be swapped. Key handling: `tools/SafeFrame.ReleaseTool` (`keygen` writes a PKCS#8 PEM readable only by the current user and refuses to overwrite; `sign` self-verifies with the app's own `UpdateVerifier` before writing; `verify`).

**Release build (`scripts/Build-Release.ps1`).** Tests (non-UI) → publish app, CLI, broker to one folder → optional `signtool` with a certificate thumbprint and RFC 3161 timestamp on our EXEs/DLLs → asserts every EXE has a *Valid* signature from one certificate → MSI → sign MSI → `SHA256SUMS.txt`. Update metadata must be all-or-nothing. The script never installs anything.

**CI (`.github/workflows/ci.yml`).** Actions pinned to commit SHAs. `windows-2022` and `windows-2025`: build, unit tests, UI smoke tests, unsigned MSI artifact (from 2022). Tags `v*.*.*`: the `release` job (GitHub environment `release`, so it can require approval) imports the PFX from secrets into the runner's user store, builds and signs, signs and re-verifies the update manifest against the public key baked into the app, removes the certificate (`if: always()`), and creates a **draft** GitHub release. It fails instead of publishing unsigned binaries.

**Not done / limits.** CI covers GitHub's `windows-2022` (Windows 10 21H2 code base) and `windows-2025` (Windows 11 24H2 code base) images only; client Windows 10 22H2 / 11 VMs are not in the matrix. Self-hosted runners and disposable VMs for destructive apply/revert tests are infrastructure the project owner has to provide. An actual install/uninstall has not been run (the development PC must not be changed); it needs a disposable VM: install → apply a service + startup change → uninstall → check `recovery-log` and the Run key. Unsigned builds work, but they can't update themselves and the broker then trusts clients by folder only. The CLI is a console app, so a console window may flash briefly during uninstall.