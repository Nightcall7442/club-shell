# ClubShell — Updates

Status: descriptive; `ARCHITECTURE.md` §3 (trust), §7 (recovery) and §11 (versioning) are normative.
This document follows one package from the release pipeline to a running PC. Symbols are from
`src/ClubShell.Core/Updates/*.cs`, `src/ClubShell.Core/Security/Signing.cs`,
`src/ClubShell.Agent/Updates/*.cs` and `src/ClubShell.Contracts/Commands/ServerCommand.cs`.

Two components are updated independently: the **Agent** (`ClubShellAgent.exe`, Windows service) and the
**Shell** (`clubshell-shell.exe`, Tauri kiosk). Both ship as MSI (an `.exe` bootstrapper and, for the
Shell, a ZIP are also accepted). The Agent is the only updater: it checks, downloads, verifies, stages
and applies packages for both components, and reports every stage to the Shell UI over IPC.

---

## 1. End-to-end picture

```
release engineering                      server                              gaming PC (Agent, SYSTEM)                        Shell UI
───────────────────                      ──────                              ─────────────────────────                        ────────
package.ps1  → agent-1.2.0.msi
sign.ps1     → sha256 + RSA-PSS sig
publish.ps1  → upload + manifest ──────▶ /updates/{channel}/manifest
                                         (component=agent|shell)
                                                 ▲
                                                 │ GET every checkIntervalSec (±20 % jitter)   UpdateChecker.CheckOnceAsync
                                                 │ ?component=&current=&arch=x64
                                                 └──── 200 UpdateManifest | 204 ─────────────▶ IsApplicable? suppressed?
                                                                                                │ Available event ─────────────────────▶ agent://update.available (toast)
                                                                                                ▼
                                         GET manifest.url (Bearer, Range) ◀───────────────── UpdateDownloader.DownloadAsync
                                                                                                cache\updates\<comp>-<ver>.tmp
                                                                                                size + sha256 + RSA-PSS ─────────────▶ agent://update.progress (downloading/verifying)
                                                                                                rename → <comp>-<ver>.msi
                                                                                                UpdateApplier.StageAsync
                                                                                                pending-update\<comp>\<file> + <comp>.json ▶ agent://update.progress (staging)
                                                                                                                                        ▶ agent://update.ready
                                                                                                AgentUpdater.ProcessComponentAsync:
                                                                                                  no session ∧ autoInstall ∧ in window
                                                                                                  (mandatory: ≥ 60 s after ready)
                                                                                                UpdateApplier.ApplyAsync
                                                                                                  rollback-<comp>.json marker
                                                                                                  Shell: ShellUpdater (stop → backup → msiexec → relaunch)
                                                                                                  Agent: ClubShell.Updater.exe | msiexec (detached, service restarts)
                                                                                                next start: ConfirmAppliedAsync / ReconcileRollbackAsync
```

---

## 2. Manifest

`UpdateManifest` (`ServerCommand.cs`; IPC_PROTOCOL.md §6.19; SERVER_API.md §4):

| Field | Type | Meaning |
|-------|------|---------|
| `channel` | `"stable" \| "beta"` (`UpdateChannel`) | Channel the manifest was published to |
| `component` | `"agent" \| "shell"` (`UpdateComponent`) | Target component |
| `version` | string, semver | Package version (`MAJOR.MINOR.PATCH[-prerelease][+build]`, parsed by `SemanticVersion`) |
| `url` | string | HTTPS download URL; requires the Agent Bearer token; must support `Range` |
| `sha256` | string | Lower-case hex SHA-256 of the package file |
| `size` | long | Package size in bytes (checked before hashing) |
| `signature` | string | Base64 RSA-PSS-SHA256 signature **over the raw package bytes** |
| `releaseNotes` | string | Markdown, shown in the UI |
| `mandatory` | bool | Apply even during a session (after a 60 s notice); also unlocks server-side rollbacks (a *different*, not necessarily newer, version) |
| `publishedAt` | ISO-8601 UTC | Publication time |
| `minAgentVersion` | string, optional | Shell packages only: minimum Agent version required |

Example:

```json
{
  "channel": "stable",
  "component": "shell",
  "version": "1.1.0",
  "url": "https://club.example.uz/updates/stable/shell-1.1.0.msi",
  "sha256": "6b86b273ff34fce19d6b804eff5a3f5747ada4eaa22f1d49c01e52ddb7875b4b",
  "size": 48234496,
  "signature": "MEUCIQ…base64…",
  "releaseNotes": "## 1.1.0\n- Theme picker\n- Uzbek strings",
  "mandatory": false,
  "publishedAt": "2026-09-01T08:00:00.000Z",
  "minAgentVersion": "1.1.0"
}
```

### 2.1 Channels

`policies.json → updates.channel` wins over `agent.json → updates.channel` (`UpdateChecker.Channel`).
Use `beta` on a handful of PCs (one per zone) for a soak of at least a few days, then publish the same
package to `stable`. Both channels are independent manifests on the server; a PC on `beta` that is moved
back to `stable` keeps its version (downgrade protection) until `stable` overtakes it, unless the server
marks the stable manifest `mandatory` (server-side rollback).

A channel name this agent does not know (a newer server's, read as `unknown`) skips the check: no manifest is
requested (never `updates/unknown/manifest`), nothing is offered and `LatestAgent` / `LatestShell` are cleared,
with a warning in the log. The agent does not fall back to `stable`, which could install packages from a channel
the club did not choose. A server `update` command that carries its manifest still stages and applies it.

### 2.2 Server endpoint

`GET /api/v1/updates/{channel}/manifest?component=agent|shell&current=<semver>&arch=x64` — auth:
agent (Bearer + HMAC request signature). `200 UpdateManifest` when a package is published for the
channel/component, `204` when `current` is already the latest, `404` for an unknown channel/component
(`ServerClient.GetUpdateManifestAsync`, `Endpoints.UpdateManifest`). The MockServer implements it in
`tools/MockServer/src/routes/pcs.ts` (`204` when the published version is not newer than `current`).

The club server (`server/`) answers it from the release published to it (§8.1), and only for a PC whose club turned
on «Обновлять автоматически» in the admin console (`clubs.auto_update`, off by default); otherwise `204`. The same
switch sets `AgentServerConfig.updates.enabled`, so without it a PC does not even check on its schedule.

---

## 3. Checking — `UpdateChecker`

* **Schedule**: `RunAsync` sleeps `Jitter(max(60 s, updates.checkIntervalSec))` (±20 % uniform, from
  `RandomNumberGenerator`) and then `CheckOnceAsync`. `AgentUpdater` also calls `CheckOnceAsync` once at
  start-up and on IPC `update.check`.
* **Per component**: fetch → `UpdateManifestDocument { Manifest, FetchedAt, CurrentVersion, AgentVersion }`
  → `IsApplicable` → not `IsSuppressed` → raise `Available` (→ `update.available` IPC event) and remember
  it as `LatestAgent` / `LatestShell`.
* **`IsApplicable(current, agentVersion)`** (`UpdateManifestExtensions`): the package version must parse;
  it must be **greater** than `current` (or merely *different* when `mandatory`); when
  `minAgentVersion` is set the running Agent must be ≥ it. Unparsable `current` counts as `0.0.0`.
  Prerelease ordering follows semver (`1.2.0-beta.2 < 1.2.0`).
* **Suppression**: `Suppress(component, version, FailedSuppression = 6 h)` after a failed apply; the
  same version is ignored until the timer expires (also persisted on disk as `failed-<component>.json`,
  see §6).
* **Effective policy**: `Channel`, `AutoInstall` (`policies.json → updates.autoInstall`, fallback
  `agent.json`), `ApplyWindow` (`agent.json → updates.applyWindow`, `{ from, to }` local `HH:mm`,
  wraps midnight, `null` = any time). `MayApplyNow(manifest)` = `mandatory || (AutoInstall && IsInApplyWindow())`.
* `Current` (`ComponentVersions { Agent, Shell }`) is `ClubShellVersion.Current` for the Agent and the
  version the Shell reported in `auth.hello` for the Shell (until then `0.0.0`, so the Shell manifest is
  always "newer" — the Agent still refuses to apply while no Shell has said hello only through the
  session/window rules, so run a Shell before expecting the version to settle).

---

## 4. Download and verification — `UpdateDownloader`

`DownloadAsync(manifest, publicKey, progress, ct)`:

1. Target `updates.downloadDir` (default `cache\updates`), file name `PackageFileName()` =
   `<agent|shell>-<version>.<msi|exe>` (extension from the URL; unsafe characters → `_`). A finished and
   verified package is reused without a download.
2. Download to `<name>.tmp` over the `RetryPolicy.DownloadHttpClientName` client; `Authorization:
   Bearer <agent access token>` is sent **only when `manifest.url` is on the club server** (same scheme, host and
   port as `server.baseUrl`, `UpdateDownloader.IsServerOrigin`) — a package hosted elsewhere (a GitHub release, a CDN)
   is fetched without it, so the token never leaves for a third party; an existing `.tmp` resumes with `Range: bytes=<existing>-`. Up to
   `MaxAttempts = 3` attempts, 2 s × attempt between them, each resuming. Progress is reported at most
   every `ProgressInterval = 500 ms` as `UpdateProgress { phase: downloading, percent, bytesDone, bytesTotal }`.
3. `VerifyAsync`: file length must equal `size`; `Signing.Sha256FileAsync` must equal `sha256`
   (case-insensitive hex); `Signing.VerifyFileSignatureAsync(path, signature, publicKey)` must succeed
   (RSA-PSS, SHA-256, `RSASignaturePadding.Pss`). With no public key the package is **refused** unless
   `AllowUnsignedPackages` is set (dev/mock only; never in production).
4. Atomic rename `.tmp → .msi`. Any `UpdateException(UpdatePhase.Downloading|Verifying)` deletes the temp
   file and propagates to `AgentUpdater.FailAsync` (§6).

`CleanStale(7 d, keep)` at start-up removes old temp/packages except the currently staged ones.

### 4.1 What exactly is signed

Two signature forms exist in `Signing.cs`, both made by `sign.ps1` and both verified by the Agent.

**Package signature (`UpdateManifest.signature`, verified)** — RSA-PSS-SHA256 over the raw bytes of the
`.msi`/`.exe`/`.zip` file, base64-encoded. `sign.ps1` must produce exactly this.

**Manifest signature (`UpdateManifest.manifestSignature`, canonical JSON)** — `Signing.ManifestCanonicalBytes(manifest)` builds the
UTF-8 JSON object with **these fields, in this order, no whitespace**:

| # | Field | Encoding |
|---|-------|----------|
| 1 | `component` | camelCase enum name (`"agent"` / `"shell"`) |
| 2 | `version` | string as published |
| 3 | `url` | string as published (`signedUrl` when the club server serves its own copy under another `url`) |
| 4 | `sha256` | string as published |
| 5 | `size` | JSON number |
| 6 | `publishedAt` | `yyyy-MM-dd'T'HH:mm:ss.fff'Z'`, UTC |

The package signature says who built the bytes, not which component and version they are; this one does, so an old
package cannot be offered as a new version, nor the Shell's as the Agent's. The club server sends it from
`manifest.json → manifestSignatures` (`Release.Component`); `UpdateDownloader.VerifyManifest` checks it before the
download. One that is there and wrong refuses the package. One that is absent (a club server older than this, or a release
such a server imported) is only a warning in the log until `updates.requireManifestSignature` is `true` in the PC's
`agent.json` (the server cannot set it). Turn it on once the club server is updated and has taken a release since:
until then a compromised server can leave the signature out.

`mandatory` is **not** signed: it is the server's own flag for a rollback, and with it a server can still send the PCs
back to an older package the publisher once signed (§3, `IsApplicable`).

---

## 5. Staging and apply — `UpdateApplier`, `AgentUpdater`, `ShellUpdater`

### 5.1 Paths

| Path | Content |
|------|---------|
| `cache\updates\<comp>-<ver>.tmp` | in-flight download |
| `cache\updates\<comp>-<ver>.msi` | verified package |
| `cache\updates\shell-backup\` (+ `.version`) | copy of the current Shell install, taken before a Shell apply (`ShellUpdater.BackupDirectory`) |
| `pending-update\<agent\|shell>\<file>` | staged copy (`UpdateApplier.StageAsync`) |
| `pending-update\<comp>.json` | `PendingUpdate { Component, Version, PackagePath, Sha256, Mandatory, StagedAt, PreviousVersion, Attempts }` |
| `pending-update\rollback-<comp>.json` | `RollbackMarker { Component, FromVersion, ToVersion, PackagePath, CreatedAt, Attempts }` — written immediately before the installer runs |
| `pending-update\failed-<comp>.json` | `FailedUpdateMarker { Component, Version, Reason, FailedAt, RetryAfter }` |
| `logs\update-<comp>-<ver>.log` | `msiexec /l*v` log |

### 5.2 Decision loop (`AgentUpdater`)

`AgentUpdater` is a `BackgroundService`. After `StartupAsync` (§5.5) it subscribes to
`UpdateChecker.Available` and `ISessionService.Changed` (session ended → re-evaluate), runs the checker
loop, and evaluates both components every `EvaluateInterval = 1 min` or whenever signalled:

```
ProcessComponentAsync(component, latestManifest):
  pending = applier.GetPendingAsync(component)
  if latestManifest and not (suppressed or marked failed) and pending.version != manifest.version:
      pending = StageAsync(manifest)                     # download → verify → stage → update.ready
  if pending is null: return
  if pending.mandatory:
      allowed = no open session
             or (now − readyAt ≥ MandatoryNoticeDelay = 60 s)
  else:
      allowed = no open session and checker.AutoInstall and checker.IsInApplyWindow()
  if allowed: ApplyPendingAsync(component, pending)
```

"Open session" is `ISessionService.State.IsOpen()`; a paused or locked session still counts as open. A
mandatory package therefore interrupts a player after the 60 s banner (`update.ready.applyAt = readyAt +
60 s`), a normal one waits for the seat to free up **and** the apply window (default 04:00–07:00 local).

### 5.3 Shell update (`ShellUpdater.ApplyAsync`)

1. `update.progress { phase: applying, 0 % }`.
2. `IShellRelauncher.StopAsync` — the Shell process is terminated (the watchdog is told not to restart it).
3. `BackupCurrent(previousVersion)` copies `C:\Program Files\ClubShell\Shell\` to
   `cache\updates\shell-backup\` and writes `.version`; progress 25 %. While `rollback-shell.json` is there (an apply that
   did not finish) the existing backup is kept: what is installed may be half of the new version.
4. ZIP package (`IsZipPackage`: `PK\x03\x04` magic) → hash re-check, unpack to `cache\updates\shell-staged\`, rollback
   marker, copy over the Shell directory;
   otherwise `UpdateApplier.ApplyAsync(Shell)` → rollback marker → `msiexec /i <msi> /qn /norestart /l*v
   <log>` (or `<exe> /quiet /norestart`), synchronous, `InstallTimeout = 10 min`, exit code `0` or
   `3010` (`MsiRebootRequired`) = success.
5. `shell.exePath` must exist afterwards; progress 100 %; pending + rollback markers cleared.
6. `finally`: `IShellRelauncher.RelaunchAsync` — the new Shell starts in the kiosk session and sends
   `auth.hello{shellVersion}`; `SessionHandlers` calls `ShellUpdater.ConfirmRunningVersionAsync` →
   `UpdateApplier.ConfirmAppliedAsync(Shell, version)`.
7. On any failure (exit code, an installer over the timeout, a file in use): `RestoreBackup()`, `MarkFailedAsync`,
   pending/rollback cleared, `update.progress { phase: failed, error }`, relaunch of the (restored) Shell. When the restore
   itself fails, or the apply is cut off by the Agent stopping, the rollback marker stays and the next start restores (§5.5).

`tauri.conf.json → bundle.windows.allowDowngrades = true` so a server-side rollback of the Shell MSI
installs without a manual uninstall.

### 5.4 Agent self-update (`UpdateApplier.ApplyAsync(Agent)`, `AgentUpdateRunner`, D-119)

The installer stops (and, as a major upgrade, deletes and re-creates) the very service that runs the applier, so the
install runs **outside the service's process tree**:

1. `update.progress { phase: applying }`, rollback marker written
   (`rollback-agent.json { FromVersion: running, ToVersion: package }`).
2. The Agent executable is copied to `pending-update\runner\ClubShellAgent.exe` (the installed one is replaced while
   the runner waits for it), the job is written to `pending-update\agent-update-job.json` (package, version, log,
   result path) and the runner is started by a one-shot scheduled task `\ClubShell\AgentUpdate` (SYSTEM, highest
   privileges, on demand only, not stopped on batteries, at most 1 h; `schtasks /Create /XML` + `/Run`). If Task
   Scheduler refuses, the copy is started directly; only without an executable to copy is `msiexec` started as before.
   A job younger than 30 min without a result means the runner is still busy: no second one is started.
3. `ClubShellAgent.exe --run-update <job>` (`AgentUpdateRunner`, log `logs\update-agent-<ver>.log.runner.txt`):
   waits 5 s (the command's ack reaches the server), stops the service and waits up to **3 min** — the MSI's own stop
   waits 30 s, and a busy Agent outlasting it means error 1921 and a rollback — ending the process if the stop hangs;
   runs `msiexec /i <msi> /qn /norestart /l*v logs\update-agent-<ver>.log MSIRESTARTMANAGERCONTROL=Disable` (Restart
   Manager must not close the player's Shell; a file in use is replaced at the next reboot, exit code 3010), retrying
   while another install holds Windows Installer (1618, 5 × 30 s); then, **whatever the installer did**, registers the
   service again if a rollback left none (`ClubShellAgent.exe --install` + `sc privs`), sets it to start automatically
   with `failureflag 1`, starts it and waits until it runs (3 × 1 min); finally writes
   `pending-update\agent-update-result.json { version, exitCode, succeeded, serviceRunning, error }` and deletes the task.
4. `UpdateApplyResponse { scheduled: true, at: now }` is returned; the service is stopped by the runner.
5. At the next start the Agent logs the runner's result (`Agent update runner: … exit code …`) and, when the version did
   not change, marks it failed with the installer's exit code in the reason (§5.5).

**Before 1.0.34** the Agent ran `msiexec` itself as a child of `ClubShellAgent` (the `ClubShell.Updater.exe` helper it
looked for was never built). When the install failed, Windows Installer rolled back to the old version and nothing
started the service again: the MSI had stopped it cleanly (exit code 0, so the SCM recovery actions, which count only
failures, never ran). The PC stayed with «Служба клуба отключена» until someone came. That is what «Обновить все ПК»
did to every PC on 1.0.32 going to 1.0.33. The server therefore sends no Agent package to an Agent older than 1.0.34
(§8, `agentManual`) and offers it none at night; such a PC is updated by hand once (§12.1).

### 5.5 Start-up reconciliation and crash detection (`AgentUpdater.StartupAsync`)

1. Load the public key from `updates.publicKeyPath` (`Signing.LoadRsaPublicKeyFileAsync`; PEM
   `PUBLIC KEY`, `RSA PUBLIC KEY` or an X.509 certificate). Missing/invalid → error logged, packages
   refused (`HasPublicKey = false`).
2. `ReconcileRollbackAsync(Agent)`: `ConfirmAppliedAsync(Agent, ClubShellVersion.Current)` clears
   pending + rollback when the running version equals `ToVersion`. A leftover `rollback-agent.json`
   whose `ToVersion` ≠ running version means the installer did not produce a running new version: the
   version is `MarkFailedAsync` + `Suppress`ed for 6 h, pending/rollback cleared. Because the MSI keeps the
   previous binaries when it fails (Windows Installer rollback), the old Agent is what is running now —
   that is the rollback.
3. `ReconcileRollbackAsync(Shell)`: a leftover `rollback-shell.json` means the Shell apply never
   completed (`ConfirmRunningVersionAsync` was never called with the new version — power loss mid-install,
   or the new Shell crash-looped and the watchdog's `CrashRecovery` entered safe mode before any
   `auth.hello`). The version is marked failed + suppressed and `ShellUpdater.RollbackAsync` restores
   `shell-backup\` and relaunches.
4. Any still-pending package publishes `update.ready` again so the UI banner survives an Agent restart. What old
   versions left behind goes with the automatic cleanup two minutes later (§5.6); until 1.0.33 `CleanStale(7 d)`
   pruned the download directory here.

### 5.6 Automatic cleanup of old versions (`UpdateCleanup`, `UpdateCleanupService`, D-122)

The owner's «Автоочистка» on the «Обновления ClubShell» page (on by default; `clubs.auto_cleanup`,
`PATCH /api/v1/admin/updates {autoCleanup}`) reaches the PCs as `storage.cleanup.enabled` of their config
(`agent.json → storage.cleanup`, the other keys local: `logRetainDays` 14, `lowDiskLogRetainDays` 7, `logsMaxMb` 500,
`keepNewestLogs` 5, `lowDiskFreeGb` 5). Off — the Agent deletes nothing at all, not even stale downloads.

**When.** Two minutes after every Agent start (so also right after an Agent update: the runner's result has been read
by then), a minute after a Shell update was applied, when a session ends if the last run had to leave the processes
for later, and once a day. Idempotent; one line in the Agent log:
`Cleanup (start): 412.3 MB freed, 7 files, 1 folders, 1 processes, 1 tasks, 0 failed, 48.2 GB free`.

**What.**

| | Goes | Stays |
|---|---|---|
| Processes (not while a session is open) | `ClubShellAgent.exe` / `clubshell-shell.exe` / `ClubShell.Updater.exe` running from another path inside ClubShell's folders than the installed one; the runner's copy (`pending-update\runner\`) or the helper updater an hour after it started with no update under way; the installed Shell in a session other than the kiosk's active one, 10 min after it started; `msedgewebview2.exe` with `--webview-exe-name=clubshell-shell.exe` whose parent is gone, 2 min after it started, with its WebView2 children | this Agent; the installed Agent at its own path (a command-line run); the Shell the watchdog tracks and the installed Shell in the kiosk's session; the running games and everything in their jobs or started by them; any process without a readable image path or start time; anything else (`ClubDisklessHelper.exe` included) |
| Scheduled task `\ClubShell\AgentUpdate` | once no update is under way and no runner runs | while a job younger than 2 h or an Agent rollback marker exists |
| `pending-update\` | `runner\` and a job no runner will finish (same condition); staged files other than the pending package, the rollback marker's or the job's — of a version up to the running one at once, others an hour after they were written; a result nobody read after 7 days | `agent.json`/`shell.json`, `rollback-*.json`, `failed-*.json` (state) |
| `cache\updates\` | packages and `.tmp` of versions up to the running one; newer packages that are not staged after 7 days, `.tmp` after 2 days; other files after 7 days; `shell-backup\` once it holds the running Shell's version; with the system drive under `lowDiskFreeGb` also the download copy of a staged package | the previous Shell in `shell-backup\` (the one rollback `ShellUpdater` has); a newer download in progress |
| `logs\` (`.log .txt .json .clef .gz .zip .dmp .old .bak`, top level) | older than `logRetainDays` (`lowDiskLogRetainDays` with low disk), then the oldest above `logsMaxMb` | the `keepNewestLogs` newest and anything written in the last hour |

**Safety.** Every deletion goes through `CleanupGuard`: only inside `ProgramData\ClubShell`, the install folder and
the Shell's folder, each a full path, not a drive root, with a `ClubShell` segment and not itself a link; paths are
normalised first (no `..` out of a root) and refused when any folder between them and their root is a junction or
symbolic link; folders are deleted entry by entry, a link inside removed as a link and never followed. A configured
path outside those folders (`logging.directory`, `updates.downloadDir`) is left alone. A process is ended only while its
id still names the listed process (same start time). Windows Installer's own cache (`C:\Windows\Installer`) is not
ClubShell's and is never touched. The last run rides on the heartbeat (`cleanup`: `at`, `freedBytes`, `files`,
`processes`, `lowDisk`, `freeBytes`) and «Состояние ПК» shows «освобождено N МБ».

`tools/scripts/recover-agent.ps1` runs the same rules in PowerShell (for a PC whose Agent is too old or not running;
`-NoCleanup` skips it, an owner's «Автоочистка» off is respected); `prepare-image.ps1` ends the runner, deletes the task
and empties the update and log folders link-safely; `uninstall.ps1` deletes the task.

**Server side.** The update storage (`Updates:StoragePath`, `<channel>/<version>/`) keeps the newest
`Updates:KeepReleases` (3) versions up to each channel's current release; never deleted: the current release and
anything newer (a publisher uploads before it posts the manifest), a version any PC reports running, a folder a current
manifest points into, a folder written in the last day, anything that is not a version folder or is a link. `*.part`
of an interrupted import goes after a day. Hourly, in the maintenance pass under its lock (`ReleaseStorageCleanup`);
`update_releases` holds one row per channel, so there are no update rows to prune.

---

## 6. Failures

`AgentUpdater.FailAsync(component, version, UpdateException)`:

* `UpdateChecker.Suppress(component, version, 6 h)` and `UpdateApplier.MarkFailedAsync` (persisted
  `failed-<comp>.json` with `RetryAfter`), so the same version is not retried in a loop.
* `update.progress { phase: failed, error: { code: internal, message } }` to the Shell.
* Telemetry: the error is in the Agent log (`update-*.log` for installer failures); `ARCHITECTURE.md` §7
  reports it as "mark manifest version as failed for 6 h".

A missing signing key is treated as a **local configuration problem**, not a bad package: the version is
not suppressed, `update.progress{failed, "No update signing key configured"}` is sent, and the next check
retries once the key is fixed.

---

## 7. Shell UI

Events (`agent://update.*`, wired in `apps/shell/src/store/index.ts`):

| Event | UI |
|-------|----|
| `update.available { manifest, current }` | Toast `update.availableTitle` with component + version (8 s) |
| `update.progress { component, version, phase, percent, bytesDone, bytesTotal, error? }` | `notifications.setUpdateProgress` → progress banner in `NotificationCenter`; `failed` shows the error |
| `update.ready { component, version, restartRequired, mandatory, applyAt? }` | `notifications.setUpdateReady` → "update ready / will install at …" banner; for `mandatory` a countdown to `applyAt` |

Commands: `update_check` (IPC `update.check` → `AgentUpdater.CheckNowAsync`, returns
`UpdateCheckResponse { current: { agent, shell }, agent?, shell? }`) and `update_apply { component }` (IPC
`update.apply` → `AgentUpdater.ApplyAsync`: applies now when no session is open or the package is
mandatory; otherwise `{ scheduled: true, at: null }` — deferred to the next idle moment; `{ scheduled:
false }` when nothing is staged). Both are behind the admin panel in the Shell (`AdminPanel`).

---

## 8. Server-pushed update command

`ServerCommand{ type: "update", payload: UpdateCommand { component, applyNow, manifest? } }` over WS or
`GET /agents/{pcId}/commands` → `AgentUpdater.HandleCommandAsync`:

* With `manifest`: it is staged as given (download + verify still apply) **bypassing suppression** — this
  is the operator's "I know, try again" path, and the way to push a specific version to one PC.
* Without: `CheckOnceAsync` and stage the latest applicable manifest for the component; nothing applicable
  → `{ scheduled: false }`.
* `applyNow: true` → `ApplyPendingAsync` immediately when no session is open, regardless of the auto-install flag
  or the apply window (the owner has decided). With a player on the PC it is **not** applied: the request is
  remembered (`cache\update-requested-<agent|shell>`, so it survives the Agent's own restart) and the decision loop
  applies the package at the first idle moment, window or not — `{ scheduled: true }`. A mandatory package keeps
  its own rule (§5.2). `applyNow: false` → the package waits for the normal decision loop.
* The response (`UpdateApplyResponse`) is the command ack payload.
* D-119: the club server sends an Agent package only to an Agent from 1.0.34 on (`UpdateAdminEndpoints.SelfUpdateMinAgent`,
  pre-releases of 1.0.34 count); an older one gets its Shell package alone and the result carries `agentManual: true`
  (`manual` when nothing else was due; the console says «службу клуба нужно один раз обновить вручную»). `{forceAgent:
  true}` in the request body sends it anyway (one test PC). `getUpdateManifest` answers `204` for the agent component of
  such an Agent, so the nightly automatic update never runs it either.

### 8.1 Updates from the club server — «Обновления ClubShell»

The club server hosts the releases itself (`server/src/ClubShell.Server/Updates`):

| Step | Who | Request |
|------|-----|---------|
| Upload the packages | publisher (`publish.ps1 -Target Http -Destination https://<server>`) | `PUT /<channel>/<version>/<file>` (outside `/api/v1`), `Authorization: Bearer <publishToken>`; stored under `Updates:StoragePath` (default `data/updates`, on the data volume) |
| Publish the release | publisher | `POST /api/v1/updates/<channel>/manifest` with the signed `manifest.json` (`publishUpdateManifest`): every component must be signed (`400` otherwise); the latest per channel is kept in `update_releases` |
| Check | publisher | `GET /api/v1/updates/<channel>/manifest?component=<c>&current=0.0.0` with the same token: the component as published |
| Offer | PC | `getUpdateManifest` (§2.2): the component when newer than `current` and the club's automatic updates are on |
| Download | PC | `GET /<channel>/<version>/<file>` with the Agent's access token alone (no request signature; `Range`) |
| Update now | owner, admin console «Обновления ClubShell» | `POST /api/v1/admin/updates/apply {channel?, pcIds?}`: to every connected PC that is behind, an `update` command per component (Shell first, then Agent) with the manifest and `applyNow: true` (§8): a free PC installs at once, a busy one when the session ends (`afterSession`), an offline PC gets nothing (`offline`); journalled as `pcCommand` · `update` |
| Automatic | owner | `PATCH /api/v1/admin/updates {auto}`: «Обновлять автоматически ночью» — PCs check every `checkIntervalSec` and install in their apply window (`04:00–07:00`) with nobody on them |
| Cleanup | owner | `PATCH /api/v1/admin/updates {autoCleanup}`: «Автоочистка» (on by default) — the PCs delete what old versions left behind (§5.6) |

The publisher token is the server's `Updates:PublishToken` (environment `Updates__PublishToken`, at least 24
characters) and CI's `CLUBSHELL_PUBLISH_TOKEN`; without it the server hosts no releases (`501`). Package the release
with `-BaseUrl https://<server>` (CI: `UPDATE_BASE_URL`), so the manifest URLs point at the server and the Agents
download from it with their token. `GET /api/v1/admin/updates` shows the published releases and each PC's Agent and
Shell versions; a PC reports them in every heartbeat.

### 8.3 Releases taken from GitHub — «Проверить обновления»

No publisher is needed: the club server takes the newest GitHub release itself (`Updates/GitHubImport.cs`).

- **When.** The owner presses «Проверить обновления» in «Обновления ClubShell» (`POST /api/v1/admin/updates/check`,
  `202`, runs in the background; `GET /api/v1/admin/updates` → `check {state: running|imported|upToDate|failed,
  version, error, at}`), and every `Updates:GitHub:CheckEveryHours` (default 6, `0` — button only) while a club of the
  server updates automatically.
- **What.** The newest release of `Updates:GitHub:Repository` (default `Nightcall7442/club-shell`; empty — off,
  `canCheck: false`, `501`) with a `manifest.json` asset, not a draft, a pre-release only for `beta`, newer than the
  channel's release. Each component's package (the asset named as the last segment of its `url`) is downloaded into
  `Updates:StoragePath` and must match the manifest's SHA-256 and size; an unsigned component is refused (the PCs would
  refuse it too). A private repository needs `Updates:GitHub:Token`.
- **How the PCs get it.** The stored manifest names each package by path — `/<channel>/<version>/<file>` — and an Agent
  resolves a path against its own `server.baseUrl` (`UpdateDownloader.ResolveUrl`): the PCs download from the club
  server with their token, never from GitHub, whatever name they reach the server by. Then «Обновить все ПК» or the
  nightly automatic update, as in §8.1.

CI builds such a release without `UPDATE_BASE_URL`: the packages are the release's own assets (`…/download/v<version>/
<file>`, the shell's ZIP included), and `UPDATE_MANIFEST_KEY_PEM` signs them (§11). Pushing to an update server
(`CLUBSHELL_PUBLISH_TOKEN`, S3) stays optional.

---

## 9. Offline behaviour

* Manifest fetch failures (`ServerApiException`, network errors) are logged at Warning and yield "no
  manifest" — nothing else changes; the next check happens after the normal jittered interval.
* A download interrupted by connectivity loss keeps its `.tmp`; the next attempt (same run, up to 3, or
  the next check once the manifest is seen again) resumes with `Range`.
* A package that is already **staged** is applied offline without any server contact (all decisions are
  local: session state, clock, apply window). A club can therefore pre-stage an update during the day and
  let it install at 04:00 even if the WAN is down at night.
* `ARCHITECTURE.md` §8 lists updates as "skipped" in offline mode — that describes the check, not a
  pending apply.

---

## 10. Release engineering

Scripts live in `tools/scripts/` (PowerShell 5.1). Together with `.github/workflows/release.yml` they
form the pipeline `package → sign → publish`.

| Step | Script | Input | Output |
|------|--------|-------|--------|
| Build | `build.ps1 [-Target All\|Dotnet\|Rust\|Web\|Installer\|Contracts\|Agent\|Shell]` | repo | `dotnet build`/`test`, `dotnet publish` of the Agent (win-x64) into `artifacts/publish/agent`, `pnpm --filter @clubshell/shell build`, `cargo build --release` / `tauri build`, `artifacts/build-info.json` |
| Package | `package.ps1 -Version <ver> -Channel stable\|beta -BaseUrl <url> [-NotesFile] [-Mandatory] [-MinAgentVersion]` | build outputs | `artifacts/release/<ver>/`: `ClubShell-<ver>.msi` (WiX Agent+Shell MSI → component `agent`), `ClubShellSetup-<ver>.exe` (Burn bundle), `ClubShell-Shell-<ver>.zip` (`clubshell-shell.exe` alone → component `shell`, extracted over the Shell directory by `ShellUpdater`; the Tauri MSI next to it installs into `ClubShell` rather than `ClubShellShell` and is for manual installs only), `agent/` payload, `manifest.json` (one unsigned `UpdateManifest` per component under `components.{agent,shell}`), `SHA256SUMS.txt`, plus `artifacts/release/ClubShell-<ver>.zip` |
| Sign | `sign.ps1 -Files <globs>` (Authenticode: `-PfxPath`/`-PfxPassword` or `CODESIGN_PFX_PATH`/`CODESIGN_PFX_PASSWORD`, or `-Thumbprint`) and `sign.ps1 -ManifestPath <release>/manifest.json -ManifestKeyPem <private.pem>` | MSI/EXE files, RSA private key PEM | Authenticode-signed binaries; `manifest.json` with `components.<c>.signature` = base64 RSA-PSS-SHA256 over the package bytes (the `signature` field), `manifestSignatures.<c>` over `Signing.ManifestCanonicalBytes`, refreshed `sha256`/`size`/`SHA256SUMS.txt`/zip. `-Verify` re-checks either |
| Publish | `publish.ps1 -Target S3\|Http\|Folder -Destination <s3://…\|https://…\|\\share> [-Version] [-Channel]` | signed release folder | uploads `<Destination>/<channel>/<version>/<files>` and `<Destination>/<channel>/manifest.json` (HTTP target: `PUT` files + `POST /api/v1/updates/<channel>/manifest` with `Authorization: Bearer $CLUBSHELL_PUBLISH_TOKEN`), then reads the manifest back and compares |

`release.yml` (GitHub Actions) runs on a `v*.*.*` tag or `workflow_dispatch` (channel + version): the tag's
pre-release suffix selects `beta`, otherwise `stable`. On `windows-latest`: web build → `tauri build` →
`dotnet publish` → Authenticode (`sign.ps1`, `CODESIGN_PFX_BASE64` / `CODESIGN_PFX_PASSWORD` secrets, optional) →
WiX MSI/bundle → `package.ps1` → `sign.ps1 -ManifestPath` with the `UPDATE_MANIFEST_KEY_PEM` secret → GitHub
release with the installers, `manifest.json` and `SHA256SUMS.txt` → `publish.ps1` (S3 with `AWS_*` secrets and
`UPDATE_S3_BUCKET`, or HTTP with `CLUBSHELL_PUBLISH_TOKEN` / `UPDATE_BASE_URL`) in the `production` environment,
for `stable` tags and every manual dispatch. Promotion of a soaked `beta` build to `stable` is a manual
dispatch of the same version with `channel = stable`. See `ci.yml` for the per-PR build/test matrix; its job
`installer` runs `package.ps1` without any secret (nothing signed, version `0.0.0-ci.<run>`), so an installer
regression shows up there before a release: on every push to main it packs the freshly built shell and keeps the
MSI and bundle as the artifact `agent-installer-unsigned`.

Versioning: the Agent version comes from `Directory.Build.props` (`ClubShellVersion.Current` reads the
assembly informational version), the Shell from `tauri.conf.json → version` as merged with the build
`--config` (`clubshell_shell::shell_version()`, which `auth.hello`, `kiosk_state` and the logs report; the
`Cargo.toml` workspace version is not used). The manifest `version` must match the version the component
reports or `ConfirmAppliedAsync` will never see a match and the rollback logic will flag a successful
install as failed. A release passes `-p:Version` from its tag, so the sources' version (1.0.18 since
SHELL_CHANGES 39) is what local and CI builds report.

**A versioned release** (SHELL_CHANGES 39). Merge to `main`, then push the tag: `git tag v1.0.18 && git push origin
v1.0.18`. `release.yml` builds the Agent (self-contained, .NET 10: the PC needs no .NET install, SHELL_CHANGES 38),
the MSI, `ClubShellSetup.exe` and `SHA256SUMS.txt`, and creates the GitHub release `v1.0.18` with them. The binaries
are Authenticode-signed only when the `CODESIGN_PFX_BASE64` / `CODESIGN_PFX_PASSWORD` secrets are set (unsigned
otherwise, with a warning; `publish.ps1` then refuses to publish them to the update channel), and `manifest.json` is
signed with `UPDATE_MANIFEST_KEY_PEM`. Whoever installs the release checks the MSI against `SHA256SUMS.txt`
(`Get-FileHash ClubShell-1.0.18.msi`); a PC running it then reports `agentVersion 1.0.18` in its heartbeat, which is
what to check on every approved PC before switching `Agents:RegisterProof` to `enforce` (docs/SECURITY.md).

---

## 11. Key management

The update signing key is an RSA keypair (2048-bit minimum; 4096 recommended, it is used rarely).
The **private** key never leaves the release machine / CI secret store; the **public** key is deployed
with the Agent MSI as `C:\Program Files\ClubShell\Agent\update-public.pem` (`agent.json →
updates.publicKeyPath`).

**Key replaced in 1.0.23.** The key whose public half shipped until 1.0.22 had no private half in CI
(`UPDATE_MANIFEST_KEY_PEM` unset), so every release up to 1.0.22 came out unsigned and no PC could take it as an
update. 1.0.23 ships a new public key (`config/update-public.pem`); its private half is the CI secret
`UPDATE_MANIFEST_KEY_PEM`. A PC on 1.0.22 or older gets 1.0.23 by hand once (the MSI from the GitHub release); from
then on, «Проверить обновления» and «Обновить все ПК» (§8.3) carry every release.

**Key replaced again in 1.0.24.** The private half of the 1.0.23 key never reached the CI secret store and was lost, so
1.0.23 could not be signed either. 1.0.24 ships a new public key; its private half is `UPDATE_MANIFEST_KEY_PEM`. A PC
on 1.0.23 or older gets 1.0.24 by hand once (the MSI from the GitHub release); after that the console updates it.

Generate (OpenSSL 3.x):

```powershell
# private key, PKCS#8 PEM, protected with a passphrase
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:4096 -aes-256-cbc -out update-private.pem

# public key, SubjectPublicKeyInfo PEM ("-----BEGIN PUBLIC KEY-----"), what Signing.LoadRsaPublicKey expects
openssl pkey -in update-private.pem -pubout -out update-public.pem

# sign a package the way UpdateDownloader.VerifyAsync verifies it (RSA-PSS, SHA-256, salt = digest length)
openssl dgst -sha256 -sign update-private.pem `
  -sigopt rsa_padding_mode:pss -sigopt rsa_pss_saltlen:-1 `
  -out ClubShellShell-1.1.0.msi.sig ClubShellShell-1.1.0.msi
[Convert]::ToBase64String([IO.File]::ReadAllBytes('ClubShellShell-1.1.0.msi.sig'))   # → manifest.signature

# hash for manifest.sha256
(Get-FileHash -Algorithm SHA256 ClubShellShell-1.1.0.msi).Hash.ToLowerInvariant()

# verify locally before publishing
openssl dgst -sha256 -verify update-public.pem -sigopt rsa_padding_mode:pss -sigopt rsa_pss_saltlen:-1 `
  -signature ClubShellShell-1.1.0.msi.sig ClubShellShell-1.1.0.msi
```

`rsa_pss_saltlen:-1` (salt length = digest length) matches .NET's `RSASignaturePadding.Pss` verifier.
`sign.ps1` wraps these steps; `-1` is also what `openssl` calls `digest`.

Rotation: ship the new public key in an Agent release signed with the **old** key (the MSI carries
`update-public.pem`), wait until every PC reports the new Agent version (heartbeat `X-Agent-Version`),
then sign subsequent releases with the new private key. Keep the old private key until then. A
compromised key means: rotate immediately by the same procedure and publish the rotation release as
`mandatory`.

Trust chain summary (`ARCHITECTURE.md` §3): TLS + Bearer + HMAC authenticate the **channel** to the
server; the RSA signature authenticates the **package** independently of the server, so a compromised
server cannot push code. The public key file is under `C:\Program Files` (Administrators/SYSTEM write
only), which is the same trust level as the Agent binary itself.

---

## 12. Troubleshooting

| Symptom | Where to look | Likely cause / fix |
|---------|---------------|--------------------|
| `Update signing key … not found; packages will be refused` | Agent log at start-up | `updates.publicKeyPath` wrong or the PEM not installed. Fix the path or reinstall the Agent. |
| `update.progress{failed}` "No update signing key configured" | Shell banner, Agent log | Same as above; the version is **not** suppressed, fix and wait for the next check (or `update_check`). |
| "Package signature is invalid" | Agent log (`Verifying`) | Package signed with a different key, wrong padding (PKCS#1 v1.5 instead of PSS), or signature made over the wrong file. Re-run `sign.ps1`; verify with the `openssl dgst -verify` line above. |
| "Package SHA-256 does not match the manifest" / size differs | Agent log | Manifest and file out of sync (re-uploaded file, CDN cache). Re-publish; the Agent re-downloads on the next check. |
| Same version keeps being skipped: `… is suppressed after a failed apply` | Agent log, `pending-update\failed-<comp>.json` | A previous apply failed; wait 6 h, or delete the marker and restart the service, or push `update{ manifest, applyNow }` from the server (bypasses suppression). |
| Shell manifest ignored: `Ignoring shell manifest … minAgent` | Agent log | `minAgentVersion` > running Agent. Publish the Agent first. |
| Update staged but never applied | `update.ready` banner stays | A session is open (paused/locked counts), or `autoInstall = false`, or outside `applyWindow`. Check `policies.json`; force with `update_apply` from the admin panel or `applyNow` from the server. |
| Agent update "handed to the installer" but old version still runs | `logs\update-agent-<ver>.log`, Event Viewer → Application (MsiInstaller), `rollback-agent.json` | msiexec failed (another install in progress = 1618, insufficient rights, bad MSI). After restart the Agent marks the version failed. Fix the MSI and republish with a new version number. |
| Shell rolled back after update | `rollback-shell.json` was present at start; `logs\shell-crash.log`, `logs\shell.*.log` | The new Shell never sent `auth.hello` (crash loop → `CrashRecovery` safe mode, missing WebView2, CSP change). Fix, republish. |
| `msiexec` exit 3010 | `update-*.log` | Reboot required; treated as success. Schedule the reboot via the server `reboot` command. |
| Download stuck at N % | Agent log `Download attempt k … failed; resuming` | Server without `Range` support or proxy stripping `Authorization`; the `.tmp` resumes on the next attempt/check. |
| `204` from the manifest endpoint although a newer version was published | Server | `current` compared as semver on the server; check the published `version` string (`v` prefix is tolerated by the Agent, not necessarily by the server). |
| Clock jump / PC clock wrong | Agent log HMAC `clockSkew` rejections | Manifest checks fail with `unauthorized`/`clockSkew`; fix the PC clock (the Agent re-derives from `X-Server-Time`). |

| «Служба клуба отключена» after «Обновить все ПК» on 1.0.32/1.0.33, service `ClubShellAgent` stopped | `logs\update-agent-<ver>.log` (search `Return value 3`, `Error 19`, `1603`), Event Viewer → Application (MsiInstaller 1033/11708) and System (Service Control Manager) | The pre-1.0.34 self-update (§5.4): the install failed and rolled back, nothing restarted the service. Run `recover-agent.ps1` (§12.1). |
| Agent update with the runner did not finish | `logs\update-agent-<ver>.log.runner.txt`, `pending-update\agent-update-result.json`, `schtasks /Query /TN \ClubShell\AgentUpdate /V` | The runner's log says which step failed and the installer's exit code; the service is started again whatever happened. |

### 12.1 A PC left with the service stopped — `tools/scripts/recover-agent.ps1` (D-119)

Copy the script (and, to install by hand, the new `ClubShell-<ver>.msi` from the GitHub release) to the PC, e.g. on a
USB stick, and run as Administrator:

```powershell
# only bring the service back (the PC keeps the version Windows Installer rolled back to) and collect the logs
powershell -NoProfile -ExecutionPolicy Bypass -File E:\recover-agent.ps1
# bring it back and install the new Agent by hand, the safe way (stop with a long wait, msiexec, start)
powershell -NoProfile -ExecutionPolicy Bypass -File E:\recover-agent.ps1 -MsiPath E:\ClubShell-1.0.34.msi
```

Without the script, the minimum is `sc.exe config ClubShellAgent start= auto` and `sc.exe start ClubShellAgent` in an
elevated prompt, or a reboot (the service starts automatically if the rollback kept it). The script always writes
`Desktop\ClubShell-recover-<PC>-<time>.zip`: `logs\update-*` (the MSI's verbose log and the runner's), the newest
`MSI*.LOG` from `C:\Windows\Temp`, `pending-update\*.json`, the last two agent and shell logs, `sc qc / qfailure /
qprivs / queryex`, the installed ClubShell products, the `\ClubShell\AgentUpdate` task and the MsiInstaller, Service
Control Manager and ClubShellAgent events of the last three days — send it with the report. Once the PC runs 1.0.34,
the console updates its Agent again.

**A PC that boots to a Windows desktop or the administrator** (D-119). The installer does not take kiosk mode down on an
upgrade or its rollback (`CA_UninstallCleanup` runs only on a real uninstall: `REMOVE~="ALL" AND NOT
UPGRADINGPRODUCTCODE`). Kiosk mode is the Agent's: the Shell is the kiosk account's own shell (its hive), auto-logon
carries a password only the Agent holds. With the service down, a kiosk profile reset at the end of the last session
comes back from Default without the Shell (a desktop), and a technician sign-in (`ClubTech`, an administrator) under way
keeps auto-logon on the technician. `recover-agent.ps1` step 4 checks and repairs that and prints «Исправлено» /
«Найдено»; reboot afterwards. From 1.0.34 the Agent does the same at every start (`KioskSelfHeal`, logged as «Kiosk mode
found broken at Agent start …» / «Kiosk mode repaired»), and an Agent update waits for a running profile reset.

Manual reset of the update state on one PC (as Administrator, service stopped):

```powershell
Stop-Service ClubShellAgent
Remove-Item -Recurse -Force 'C:\ProgramData\ClubShell\pending-update\*'
Remove-Item -Force 'C:\ProgramData\ClubShell\cache\updates\*.tmp'
Start-Service ClubShellAgent
```

The next check re-stages whatever the channel offers.
