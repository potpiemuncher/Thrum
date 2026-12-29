# Pre-release review — change log

One line per change made during the pre-release review, with the reason.
Grouped by review phase. Findings that were reviewed but deliberately *not*
changed are listed in `RELEASE-READINESS.md`, not here.

Baseline: `main` @ `29ce29f` (0.9.0-beta.2).

## Phase 1 — Warnings

### Build warnings (baseline: 11 unique, reported by MSBuild as 19)

- `Mapping.cs`: removed unused static field `macroEndIndex` — CS0414; the value was never read.
- `Mouse.cs`: removed unused fields `currentToggleGyroMouse` / `currentToggleGyroStick` and their resets — CS0414; written in `ResetToggleGyroModes` but never read.
- `TrayIconViewModel.cs`: removed unused field `prevBattery` — CS0414.
- `DS4Device.cs`: removed unused field `outputPendCount` and the commented-out line that referenced it — CS0414.
- `ScpUtil.cs`: `catch (InvalidOperationException e)` → `catch (InvalidOperationException)` in `Load()` — CS0168; the variable was unused.
- `CurrentOutDeviceViewModel.cs`: `Refresh()` now raises `InputSlotNumChanged` like every sibling `*Changed` event — CS0067; the event was declared for the `InputSlotNum` property but never raised. Removing it instead could make a future WPF binding to that property leak its view model.
- `DualSenseDevice.cs` / `DualSenseBluetoothSpeakerPassthrough.cs`: removed the `bluetoothCombinedSpeakerStaleHapticsSilenced` counter and its `staleHapticsSilenced=` log field — CS0649; nothing ever incremented it, so the diagnostics line always printed 0.
- `Translations/Strings.ru.resx`: removed the second `Program` / `RunAs` / `Task` entries — MSB3568; MSBuild already ignored them, so the Russian text users see is unchanged.
- `UdpServer.cs`: `throw ex;` → `throw;` when the DSU socket fails to bind — CA2200; rethrowing the variable discarded the original stack trace.

### Build configuration

- `Thrum.csproj`: turned on the .NET analyzers (`EnableNETAnalyzers` was explicitly `false`) at `AnalysisLevel 8.0`, `AnalysisMode Default`. The stricter levels were measured and deliberately not enabled; see `RELEASE-READINESS.md` → Phase 1.
- `Directory.Build.props`: when `CI=true` (always true on GitHub Actions), compiler, analyzer, MSBuild and NuGet warnings are errors — so zero warnings stays zero. Local builds still only warn.
- `global.json` (new): pins the .NET 8 SDK feature band (`8.0.400`, roll forward within 8.0.x). CI was silently building with the runner's newest SDK (.NET 10), not the documented .NET 8 SDK — that is why CI reported a CS0649 that local builds did not.
- `ci-build.yml`, `release.yml`: `actions/checkout@v4→v5`, `setup-dotnet@v4→v5`, `setup-python@v5→v6` (release: `@v3→v6`), `upload-artifact@v4→v6` — every run printed "Node.js 20 is deprecated" and `punycode` deprecation warnings.
- `duplicate.yml`, `fix-shipped.yml`, `out-of-scope.yml`: `dessant/support-requests@v2→v5` — v2 runs on Node 12. `issue-close-reason: 'completed'` keeps v2's close reason (v5 defaults to "not planned").
- `.github/dependabot.yml`: added the `github-actions` ecosystem (monthly) — only NuGet was watched, which is how the workflow actions drifted onto deprecated Node runtimes.
- `docs/dev/ADR-0005-code-signing.md`: added a dated amendment — two of its premises are out of date: EV certificates stopped giving instant SmartScreen trust in 2024, and Azure Artifact Signing now accepts individual developers in Canada.

### Warnings, prompts and banners on a normal launch

- `MainWindowsViewModel.CheckDrivers`: no longer opens the "Install or repair VIIPER support now?" box at every launch when VIIPER is not ready — it was forced past the once-per-session guard, raised from a background thread with no owner, and held back controller detection until answered. It still starts an installed backend as before; the install offers remain the wizard, the output-type choice and the refusal when a virtual output is plugged (the design `App.xaml.cs` already documented).
- Update check: "Skip this version" now works — the choice was saved but never read, and opening the dialog erased it, so the update box returned every 24 h. The skip is an exact tag match (`ReleaseChannelPolicy.IsSkippedRelease`, tested) so skipping one beta does not hide the next; choosing Update withdraws it; the manual Check for updates button still shows skipped releases.
- `ControlService.Start`: the usbip port sweep runs only when usbip-win2 is installed — otherwise it logged a WARN ("could not query usbip ports") on every start and resume for everyone without the driver.
- `ControlService.Start`: the "Windows UAC Conflictions" line (every start for every non-admin user, linking to DS4Windows' website) moved to verbose startup diagnostics.
- `ScpUtil.LoadLinkedProfiles`: a missing LinkedProfiles.xml (the normal state until a profile is linked) is no longer logged as "can't be found" at every launch; the two parse-error messages no longer dereference a possibly-null `InnerException`, which would have crashed on a corrupt file.
- `ViiperSetupManager`: a successful setup started from the first-run wizard no longer restarts the app under the open wizard — the restart ran before the first-run marker existed, so the wizard came back while the old process kept starting up. The restart now waits until the main window is shown (`AllowRestartAfterSetup`); during the wizard nothing needs it.
- `App.xaml.cs` first-run bootstrap: creates `Profiles\Default.xml` and slot assignments only where they are missing. First run is inferred from a marker file, so it could be true over surviving settings, and it overwrote the user's Default profile and pointed every controller at it.
- Settings > Driver setup: waits for the elevated setup window asynchronously (the main window showed "Not Responding" for as long as it was open), restarts the controller service afterwards if it was running (it stayed stopped), and says so plainly when the administrator prompt is declined (it was swallowed).
- Overview status card: Audio Haptics with automatic game detection is "Ready" while waiting for a game, not amber "Needs attention" on every launch. Real capture failures still show. **This reverses a choice recorded in PLAN-PROGRESS (2026-09-06)**; the pinned test is updated, and a new test pins the new rule.
- Automatic game audio: a game that refuses capture is reported once and retried with a growing delay (5 s → 5 min); it was retried and logged as a warning every 500 ms (~7,200 lines an hour on Windows 10, where it always fails).
- Audio Haptics source check: an app remembered by path or name is "waiting to start", not a red "select it again" error, and following one app or a detected game is refused up front on Windows builds before 20348 (it needs Windows 11) instead of failing silently. Tests added.
- Native PS5 card: exclusive access counts as hiding the pad, so the "HidHide is not installed, games may also see the physical pad" warning no longer shows on every launch when the pad is already hidden.
- Output Slots: the "Virtual audio endpoints are off" note uses neutral styling when audio is off only because it was never switched on (the default and recommended state). A controller-blocked banner is unchanged, and any other audio refusal still shows as a warning. Pinned test updated.
- `ControlService`: the HidHide "could not be hidden" warning is skipped when an exclusive open already hides the pad; the per-launch "no PlayStation audio interface was created" paragraph and `ViiperOutDevice`'s "starting without its audio interfaces" line go to verbose diagnostics when the only reason is that audio endpoints are off (other reasons still log); the rate-cap line moved to diagnostics; the gate's own refusal log was removed because every caller already logs it (it printed twice per connect).
- DualSense Edge output on a standard DualSense: the "native feedback is not forwarded" notice is information, not a warning, on each connect — the configuration is valid.
- Stick-mouse without FakerInput: the tray toast is gone (it returned at every launch because its flag was per session); the log line stays.
- `DS4Device` / `DualSenseDevice` read loops: when Stop cancels the pending read, the loop exits quietly — it used to log a read-failure warning, send a "kick" report and fire a second device removal alongside Stop's own teardown. A normal power-off, dead battery or out-of-range (timeout or error 1167) now goes to diagnostics, since the removal handler already reports it in plain words; any other read error is still a warning.
- `DS3Device`: idle disconnect cannot work on a DS3, so the idle clock restarts instead of logging "disconnecting due to idle disconnect" on every poll until the pad is touched.
- `HidDevice.ReadSerial`: a controller without a serial number is reported as information in plain words, not a "WARNING: Failed to read serial#" on every connect.
- `AudioHapticsService`: "Audio Haptics requires a DualSense" is information, once per slot per session, not a warning on every profile load.
- `Util.LogAssistBackgroundTask`: a failed background task writes its stack trace to the log file only; the app shows one sentence.
- `DualSenseHapticsStreamer`: the 30-second "BT stream health" telemetry is gated on verbose logging, like Audio Haptics' own telemetry.
- Profile editor: opening it no longer runs the VIIPER readiness probe on the UI thread (and could no longer show the experimental-driver notice) — only a user's change of output type does.

### PowerShell scripts (linter: PSScriptAnalyzer 1.25.0, Warning and Error)

Baseline: 42 warnings across `extras/install-viiper-backend.ps1`, `extras/sign-release.ps1` and `utils/measure-runtime.ps1`; now 0.

- `install-viiper-backend.ps1`: each of the six empty `catch { }` blocks now writes a `Write-Verbose` line saying why the error is ignored — behaviour unchanged (verbose output is off), but the reason is on record. Private helpers renamed to singular nouns (`Get-RunningViiperProcess`, `Stop-ViiperProcess`; only called inside the script). Seven em dashes in comments replaced with ASCII so the file has no non-ASCII bytes (Windows PowerShell 5.1, which runs setup, reads a BOM-less file as ANSI).
- `sign-release.ps1` / `measure-runtime.ps1`: values used inside functions are passed as parameters instead of read from script scope (the analyzer flagged them as unused); the measurement helpers use non-state-changing verbs.
- Suppressions, each justified in the script: `PSAvoidUsingWriteHost` in all three (interactive console scripts: the text is for the person running them, not pipeline output); `PSUseShouldProcessForStateChangingFunctions` for two private helpers of the setup script (it runs as one elevated unit and offers no `-WhatIf`).
- Left as is: four Information-level `PSAvoidUsingPositionalParameters` notes in the setup script (not warnings; changing call style in the VM-validated installer buys nothing).
- `ci-build.yml`: new `lint-scripts` job fails the build on any PSScriptAnalyzer warning.
- `sign-release.ps1`: signs `Thrum.resources.dll` (the satellites are Thrum's own; the comment called them Microsoft's) and `*.ps1` (the setup script runs elevated) by default, and a new `-IncludeUnsignedThirdParty` switch signs bundled third-party binaries that carry no signature. Syntax-checked; the signing path itself still needs a real certificate to run.

## Phase 2 — Code review fixes

Findings come from a full read of the codebase (every file, by 33 reviewers)
followed by independent skeptic verification of every Medium-or-worse
finding. Severity is the verified severity.

### Crashes, hangs and deadlocks

- `ScpUtil.DebouncingMsHasChanged` (Critical): null-safe invoke — saving a profile with a changed debounce value before any controller had connected crashed the app (no subscribers yet).
- `AudioHapticsService` (High): wired USB Audio Haptics output is retired from the thread pool when NAudio reports it stopped. NAudio raises `PlaybackStopped` on its own playback thread and `WasapiOut.Dispose` joins that thread, so the old in-handler dispose made the thread join itself and hang forever while holding the output lock. Confirmed against NAudio 2.2.1's source.
- `DualSenseAudioPassthrough` (High): the replaced capture is disposed after the lock is released — `StopCapture` runs under `syncRoot` and NAudio's `Dispose` joins the capture thread, which could be waiting for `syncRoot` in `Capture_DataAvailable`: a restart or profile change deadlocked. The handler also ignores a buffer from a capture that has just been replaced.
- `ProcessLoopbackWaveCapture` (High): exceptions on its monitor and capture threads after `Dispose` (which joins with a 1.2 s limit, then disposes what they use) are dropped instead of escaping — the `when (not disposed)` filters let them end the whole process.
- `DualSenseDevice.DrainQueuedInputEvents` (High): queued actions run after `eventQueueLock` is released. A profile switch that unplugged the virtual pad waited for VIIPER's feedback callbacks, which call `queueEvent` and need that lock: the input and feedback threads deadlocked mid-game.
- `ControlService` OSC (High): the server callback is wrapped so an unreadable packet (an OSC bundle, a short address, a missing argument, an out-of-range controller number — anything on the network can send one) is dropped and reported once, instead of crashing the app on SharpOSC's thread; `packet as OscMessage` replaces a hard cast. A port already in use or a bad sender address now logs a plain error instead of aborting the controller service start (which left Start/Stop disabled); turning the OSC server off after Stop no longer throws; OSC sends check that the sender actually started.

- Auto Profiles (Critical): scanning a folder skips subfolders the user cannot read (`C:\Program Files\WindowsApps`, a drive's System Volume Information) instead of crashing the app on the first one; a folder that cannot be read at all shows a plain message, and the page is always re-enabled afterwards. Hidden and system files are still scanned, as before.
- Profile editor, Gyro Calibration (Critical): with no controller connected in the slot it now says so instead of crashing.
- Special Actions, Launch Program (Critical): Save with no program chosen asks for one instead of crashing (and no longer stores an empty path). A failed save keeps the editor's controls working; it used to unbind them first.
- Duplicate Profile (High): the name box starts empty each time, an existing profile name (including the source's own) is refused with a message, and a copy failure is reported. It used to reuse the last name, overwrite that profile without asking, list it twice, or crash on a same-name copy.
- Import Profile (High): a file already in the Profiles folder is reported instead of copied onto itself (a crash); replacing an existing profile asks first, reloads any controller using it so the old settings are not saved back over it, and never lists it twice; a copy failure is reported. The profile list refuses duplicate names.
- Export Profile (High): the profile is no longer held open while the dialog is up and left open on Cancel (which made a later save, rename or delete of it fail). The dialog suggests the profile's name.
- Switch Pro and Joy-Con HID writes (High): a write that is still in flight is always cancelled and drained before its stack buffer goes away, and a timeout of 0 (what those drivers pass) waits up to 500 ms. It used to return immediately with the write still pending, reporting failure and letting the kernel complete it into freed stack memory. Needs a check on real Nintendo pads.
- Profile editor, DS3 pitch/roll simulation (Medium): the service restarts once, in order, after a successful save (and only if it is running). It used to queue two overlapping Start/Stop toggles before the save, which could leave the service off.
- Macro recorder (High): closing it with the window's X (or Alt+F4) puts the touchpad mode back and stops recording, like Cancel. It used to leave the touchpad in Passthru (saved into the profile) and, mid-recording, remapping switched off for every controller.
- Trigger Lab presets (High): every save, rename, delete or import re-reads the library file first, and a Trigger Lab shown again reloads it. The main tab and the profile editor each hold a copy, and a change in one used to silently delete presets saved in the other. Tested.
- Overview refresh (Medium): battery and ID changes no longer refresh the Overview from the controller's input thread (the 250 ms UI timer already picks them up); the Native PS5 sheet handler also marshals to the UI thread. The old path could throw on WPF objects off the UI thread, which ends the process.
- VIIPER debugger (Medium): device probes consult the same driver-safety gate as the product and are skipped with the reason when it refuses.
- Profile editor output prompt (Phase 1 follow-up): unbinding the editor (Select Preset) also no longer counts as choosing an output, so it cannot show the VIIPER notice.

- First-run wizard (Medium): choosing a data location no longer writes an empty settings file over an existing `Profiles.xml`. First run is inferred from `Auto Profiles.xml`, so deleting only that file reran the wizard and erased the user's settings. Tested.
- Auto Profiles rules (Medium): a rule whose profile was renamed or deleted is skipped with one plain log line per profile per session. Loading the missing profile used to blank the slot and unplug its virtual controller, retried every second while the program stayed in front.

### Leaks

- `ProfileDTO.SharedSerializer` (High): one cached serializer for profile files. `new XmlSerializer(type, overrides)` generates an assembly .NET never unloads, and one was built per profile load and save, so every profile switch leaked. Tested (instance reuse, and a source guard against building one per call).
- `DS4Device.SetupDebouncer` (Medium): the debounce-changed subscription holds the device weakly, replaces the device's previous one, and removes itself once the device is gone — every connection used to add a closure to a static event that kept each disconnected controller alive for the session.

### Audio output format (wired USB)

- `AudioHapticsService` (High) and `DualSenseAudioPassthrough` (High): samples are encoded against the standard form of the endpoint's `WAVE_FORMAT_EXTENSIBLE` mix format. Its `Encoding` reads Extensible, not IeeeFloat, so USB Audio Haptics wrote int32 PCM into a float32 stream (near-silent, full-scale spikes, NaN) and USB speaker passthrough matched no branch at all and wrote silence. The provider and `WasapiOut` keep the extensible format and its channel mask. The speaker writer also stops allocating a byte array per sample on the audio path. Tested.

## Phase 6 — Other

- `.github/workflows/release.yml`: runs the test suite before building the release package. A release is built from the tagged commit, which may never have been through CI, and used to publish without running any tests.
- `RELEASE-READINESS.md` (new): verdict, before/after measures, decisions needed, manual steps (including code-signing setup), a pre-release test checklist and every finding with its severity and status.

### Found early

- `docs/dev/HANDOFF.md`: replaced a local `C:\Users\<account>\...` path with a neutral description — CONTRIBUTING.md forbids account names and local paths in committed content.
- `docs/dev/patches/viiper-0.1.2-usbip-0.9.8.0.patch`: `From:` headers now use the project's GitHub no-reply address instead of a personal email address — same rule. (Both remain in git history; see `RELEASE-READINESS.md`.)
- `ThrumDiagnostics*Tests.cs`: the sample user name in the redaction tests is now `somebody`, as in the other redaction tests, instead of a real first name. Test meaning unchanged.

## Phase 3 — Performance

- `utils/measure-runtime.ps1` (new): times cold and warm starts and runs an idle or active soak (CPU, private memory, handles, threads, GDI/USER objects) with growth rates, closing Thrum through its own `-command shutdown` — runtime numbers cannot be measured in the review's Linux container, so this gives the owner a repeatable way to measure them on Windows. It needs no admin rights and changes nothing on the machine.
- Game Bar compatibility (High): the Game Bar API probe, which starts a hidden copy of Thrum.exe each time, runs every 150 ms only while the overlay is visible or for 10 s after Thrum opens it, and once a second otherwise; it stops for the session if the API is not present. It used to run every 150 ms for the whole session (thousands of process launches an hour, and a pattern antivirus products flag). Window-based detection still runs on every check. Opening Game Bar with the keyboard may now take up to a second to be noticed.
- Timer resolution on Windows 11 (Medium): Thrum opts out of Windows 11 ignoring its 1 ms timer request while its windows are hidden (its normal state in the tray). 1 ms waits in the VIIPER input-rate limiter, Audio Haptics and the DualShock 4 speaker lanes became ~15.6 ms when minimised. No effect on Windows 10.
- DualShock 4 Bluetooth audio power setting (Medium): the USB selective-suspend values Thrum turns off in the active power plan are put back when no DS4 audio lane is running and when the service stops. They used to stay off permanently, on battery too, for every USB device. The log line now says so. A crash still leaves the setting off.
- Audio Haptics writer (Medium): waits on a high-resolution waitable timer and spins only for the last ~0.75 ms, as the Bluetooth audio pacer does. The old wait yielded in a loop for the last 1.5 ms of every 10.667 ms packet: about 12-14% of a core per controller while Audio Haptics was on, silent or not. Same packet timing.
- Battery tray icon (Medium): only a change of icon is posted to the UI thread. It queued a dispatcher operation (and allocated) for every input report of the primary controller.

## Phase 4 — Audio

- Default playback device changes (High): a new `DefaultRenderEndpointWatcher` (one Windows endpoint-notification callback that only counts changes) lets every capture bound to "the default device" reopen on the new default: Audio Haptics' default "System audio" source, the DualSense and DualShock 4 Bluetooth speaker lanes, the wired DualSense speaker passthrough and the Bluetooth haptics streamer. They used to keep looping back the old device after Windows switched output (headset connected, output picked in the volume flyout), so haptics and the controller speaker went silent while their status still read active.
- Lost audio sources (High): the speaker lanes and the haptics streamer reopen a device capture that stopped on its own (device unplugged, audio service restarted), once a second with back-off, and say so in plain words once per loss. They used to log the raw error and stay silent until the profile was reloaded. App (process) captures are left to their own detection as before.
- DualShock 4 Bluetooth speaker (High): each 8 ms tick reads exactly one tick of loopback audio. It read up to 1024 frames and encoded only 384, discarding the rest and filling other ticks with silence (choppy, crackling speaker audio).
- DualSense Bluetooth headset audio (High): "headset only" audio (packet type 0x96) goes through the paced audio lane like speaker audio. It was treated as a control report, skipping the prime gate and the 10.667 ms schedule, and after each sound could send hundreds of reports a second. Tested.
- Surround playback devices (Medium): the Bluetooth speaker lanes fold quad, 5.1 and 7.1 loopback down to stereo, keeping the centre channel (dialogue) and the surrounds; front channels keep full level, so stereo content is exactly as loud as before, and LFE is left out. They used to keep only front left and right, so on a surround endpoint (many gaming headsets present virtual 7.1) dialogue never reached the controller speaker. Tested.

## Phase 5 — Ready for real users

- Settings files (High): `Profiles.xml`, each profile file and `Auto Profiles.xml` are written to a temporary file, flushed to disk and swapped in, keeping the previous version as `<name>.bak`. They used to be emptied and rewritten in place, so a crash or power cut during a save (every settings change, and on exit) left a truncated file. New `.bak` files appear next to them. Tested.
- Damaged `Profiles.xml` (High): if it cannot be read, Thrum loads the `.bak` copy, keeps the damaged file as `Profiles.xml.damaged-<time>`, and says so once in a dialog after the window opens. It used to log one line to the log file, run on defaults (profile assignments and the experimental-driver acknowledgement lost) and overwrite the damaged file on the next save. Tested.
- Log files (Low): each log file is capped at 10 MB (with the existing 7 archives, about 80 MB at most). One long session used to grow a single file without limit.
- Log tab (Low): keeps the most recent 10,000 lines instead of every line for the life of the process; the log file still has everything.
- Crashes (Medium): an unrecoverable error now shows one dialog saying Thrum has to close and where the log file is, after controllers are released. The app used to disappear with no message.
- High-DPI screens (Medium): the main window, the live input tester and the first-run wizard keep their minimum and opening size within the monitor's work area. At 175-200% scaling on a 1080p screen their bottom row (the Start/Stop footer, the wizard's Next button) was below the screen edge, even maximized.
- README (docs): a "Using Thrum" section for end users: requirements, install with hash check, what setup may install and why, updating, uninstalling, privacy (with advice to decline the Windows Firewall prompt for the VIIPER backend, which only needs connections on the same PC), and where logs are.
- NOTICE.txt (docs): paths updated from the pre-rename `DS4Windows/` folder to `Thrum/` (each checked to exist); FakerInput, the Microsoft Visual C++ runtime and VB-CABLE added to the external components Thrum requires but does not ship.

## Owner decisions

Made by the owner on 2026-09-24 (#1–#6), 2026-09-25 (#7–#8) and 2026-09-26 (#9–#10) from the recommendations in `RELEASE-READINESS.md` (numbers as there).

- #1 Exclusive mode ("Hide DS4 Controller", Native PS5) (High): when another program already has the controller open, Thrum stays in shared mode and says so in the log (and once per controller per session in the tray), naming any well-known controller programs that are running (Steam, DS4Windows, DSX, reWASD and others). It used to relaunch itself with a UAC prompt, mid-game, to restart the device, and blocked the device thread for up to 30 s while waiting. Windows cannot say which process holds a HID device without administrator rights, so the named programs are likely holders, not certain ones. Running Thrum as administrator still restarts the device as before. The old shared-mode warning was never shown (its call was commented out). Tested.
- #2 Driver Setup and the Welcome dialog (High): Driver Setup opens the setup window without administrator rights, and its HidHide and FakerInput buttons open the vendors' release pages. It used to run the whole window elevated, which let it start the user-writable `viiper.exe` as administrator, and downloaded the installers to `%TEMP%` and ran them elevated with no integrity check. VIIPER setup still asks for administrator rights itself.
- #3 Run at startup (High): the "Task" mode is gone; Run at startup always uses the Startup-folder shortcut. The Task mode registered a highest-privilege logon task that ran `task.bat` from the user-writable program folder. An existing task is removed and replaced with the shortcut the next time Thrum runs with administrator rights (which the task itself provides at the next sign-in); until then the log explains how to delete it in Task Scheduler. `-runtask` now starts Thrum normally instead of running the task. The settings card with the Program/Task choice and its UAC shield is gone.
- #4 VIIPER setup script (High): in a signed release (Thrum.exe carries a signature), setup runs only if the script is signed by the same publisher, and runs under `-ExecutionPolicy AllSigned`, so PowerShell checks the script in the elevated process. The setup window first says what to answer if PowerShell asks whether to trust the publisher, and waits with the reason if the script did not run. Unsigned builds keep `Bypass`. `extras/sign-release.ps1` already signs the script. Tested.
- #5 First-run wizard (High): the Backend step shows the experimental-driver notice in full with an unticked checkbox; ticking it records the same consent as the Settings switch and saves at once. Setup used to install the backend without ever asking, so a new user's virtual controller was refused on every connect until they found the switch in Settings. Tested.
- #6 .NET 10 (High): Thrum, its tests and the icon tool target .NET 10 (LTS, supported until November 2028); `global.json`, CI and the release workflow use the .NET 10 SDK. The release bundles its own runtime, and .NET 8's support ends on 2026-11-10, after which users would stop getting its security fixes. Two source changes were needed: the `System.Memory` package reference is removed (it is part of the framework, and the .NET 10 SDK rejects the redundant reference), and `ProfileEditor.xaml.cs` aliases WPF's `ContextMenu` and `MenuItem`, because .NET 10's Windows Forms brings back types with those names. The unpacked package grows from about 195 MB (527 files) to 216 MB (536 files), and the zip from about 79 MB to 86 MB. Build: 0 warnings.

- #7 Installer (Medium): releases and CI builds now include `Thrum_<version>_x64_setup.exe`, built with Inno Setup from `installer/Thrum.iss` by `utils/build-installer.ps1`, beside the unchanged zip. It installs for all users in Program Files by default (one UAC prompt, while installing; the owner's rules allow prompts during install) or, on its first page, for the current user in `%LOCALAPPDATA%\Programs` without admin. It adds a Start menu entry and a Settings > Apps entry, asks for Thrum to be closed before replacing or removing it, starts Thrum as the signed-in user rather than elevated, and its uninstaller removes the Run at startup shortcut and asks whether to delete the settings folder (default No). Program Files also protects the elevated setup script from edits by programs running as the user, which a user-writable zip folder could not. Supporting changes: Thrum holds a named mutex (`Thrum_AppRunning`) while it runs, for the installer's check; Settings > Custom exe name, which copies Thrum.exe inside the program folder, now logs why when it cannot (Program Files) instead of failing silently from a binding. `InstallerScriptTests` keep the script's names in step with the app. CI compiles it (about 59 MB); not yet run on a real PC.
- #8 Service start pause: see the owner-testing entry (C034).
- #9 Administrator rights: no change. The owner accepts Thrum using admin rights, but Thrum keeps starting as the signed-in user because nothing it needs requires them (HidHide lets any user change its application list); "Run as administrator" still enables the exclusive-mode device restart.
- #10 Virtual audio endpoints (owner request): on by default, and the Native PS5 card no longer shows the orange "Experimental, unverified" badge and risk lines when they are on (it reads "On · game haptics via the virtual pad", green). Reason: the owner has used them daily for a week with no issues, and the warnings read as a fault on a working setup. The default applies to new settings files; an existing file keeps its saved value. The dialog shown every time the switch was turned on is gone; the one-time experimental-driver notice now covers the endpoints, the #181 defect and its fix, and Settings shows the installed package with the not-approved line. Safety counterpart: the gate now refuses audio endpoints on usbip-win2 releases before 0.9.8.0 whatever the setting says (new block `AudioClassNeedsFixedDriver`, logged with the reason), so the default never reaches the defective driver. Setup step 3 now says Windows may move the default speaker and microphone to the virtual pad. README, USERGUIDE, SECURITY and CONTRIBUTING say the same.

## Owner testing (2026-09-25)

Found by the owner running the CI build on their PC.

- First-run wizard consent checkbox (bug from decision #5): the box's label read "System.Windows.Controls.TextBlock"; the checkbox style shows its content as text, so the label is now passed as text.
- Update prompt (Medium): a build of 0.9.0-beta.2 made outside the release workflow (a CI artifact or a local build) has no release marker file and was offered beta.2 as an update at every start. A build whose version is the offered release is now treated as that release. Tested.
- HidHide (Low): the Native PS5 card's link said "Open the HidHide client" even when HidHide is not installed (it opens the download page then); it now says "Get HidHide" in that case. The first-run wizard's Backend step also offers HidHide as an optional download when it is missing; setup used to never mention it. Tested.
- Overview Active Profile box (Low): it was wider (196 px) than its card leaves room for (180 px), so its right edge was cut off; it now fills the card.
- First-run Backend step (Low): with VIIPER and usbip-win2 installed it read "VIIPER server not running" and offered "Install / Repair", although the step deliberately does not start the server; it now says VIIPER is installed and starts with Thrum, and the button reads "Repair VIIPER". Tested.
- Missing setup script (Low): the message now names the file and says antivirus software may have removed it (with where to look), instead of only "could not find the bundled VIIPER setup script".
- Scrolling in the first-run wizard's Backend step (Low): the mouse wheel did nothing while the pointer was over the experimental-driver notice. The notice sits in its own small scroll box inside the scrolling page, and WPF's ScrollViewer takes every wheel event even when it has nothing to scroll. That box, and the same one in the Native PS5 setup sheet, now hands the wheel to the page when it cannot scroll further that way. Tested (the edge decision); confirmed by the owner.
- Native PS5 mode took about 25 s to bring the controller back (Medium): turning it on plugs in a virtual DualSense, and the service restart that follows unplugs it straight away. For 15 s after any VIIPER Sony output is plugged in, controller discovery skipped every pad with a VIIPER Sony product ID, so that the arriving output is not taken for an input; a physical DualSense has the same ID, so the restart found no controller and the pad came back only on a later 10-second recovery scan (both of the owner's logs, admin and not). Pads that were already connected before the output was plugged in are now let through. Tested; the owner measured 1–2 s after the fix.
- Service start pause (Low, C034, decision #8): every service start, including each restart (Native PS5 mode, Hide DS4 Controller), paused 2 s for nothing. The pause came from DS4Windows, where it followed the ViGEmBus connection that Thrum no longer has. It is removed; a start now waits, for up to 2 s, only for a VIIPER backend Thrum launched in the last 10 s, which the virtual outputs it plugs in need. Tested (the wait decision).
- Slow Native PS5 turn-on (diagnostics only, no behaviour change): the owner's log showed 22.7 s between "Using Exclusive Mode" and "Found Controller" in a session running as administrator. With Verbose logging on, the log now marks each step of opening a controller: the exclusive open, whether it was refused and which known controller programs were running, the device disable and enable an administrator session does to take the controller back, and the fallback to shared mode.
- First-run import step (Low, owner report 2026-09-26): after a reinstall that deleted Thrum's settings, the step read "Existing DS4Windows settings were found" with no hint where from, so it looked like leftover Thrum settings. It now says the settings belong to DS4Windows (`%APPDATA%\DS4Windows`, which Thrum's uninstaller never touches), that Thrum can copy them, and how to skip. Wording only.
- DualSense charging (Low, owner report 2026-09-26, inherited from DS4Windows): a DualSense on Bluetooth plugged into a wall charger showed "On battery". "Charging" came from bit 3 of the status byte, which is set only with a USB data connection to the PC. It now comes from the charge state in the battery byte (1 charging, 2 full, as the Linux hid-playstation driver reads it), with the old bit kept as a fallback. The same byte's "full" test matched the charge-error states too and showed them as 100 %; it now matches only "full". The owner confirmed "Charging" on a wall charger with the installed build (e519f79), and the green Native PS5 card (decision #10).

## Second review (2026-10-18)

A second full read of every file (13 reviewers, one per area), with each
finding traced by hand before a fix. Only clear bugs were changed: crashes,
hangs, leaks, wrong logic, unhandled errors. Anything that changes how a
feature behaves is listed in `RELEASE-READINESS.md` for a decision instead.
Tests: 1,199 passing (11 new in `ReleaseReviewRegressionTests`); build 0
warnings with the CI settings.

### Blockers

- Virtual DualSense / Edge with virtual audio endpoints off (`ViiperOutDevice`): the game's rumble, adaptive triggers and lightbar never reached the pad. The gamepad-only V5 persona queues its output state for the control dispatcher, and the dispatcher was started only for personas with a speaker. Endpoints are off for every existing install that saved "off", after the user turns them off, and on usbip-win2 older than 0.9.8.0. Tested (the dispatch decision).
- Keyboard/mouse output (`VirtualKBMFactory`): with the FakerInput driver installed but no Visual C++ runtime, creating the FakerInput handler threw out of `ControlService.Start`, so the service never started and no controller worked. It now falls back to SendInput with one warning, as the docs already said it did.
- Sign-out (`App.xaml.cs`, `ControlService.ShutDown`): the shutdown ran twice (SessionEnding, then Exit); the second run threw and the crash notice appeared during every sign-out with Thrum running. It now runs once, a failed controller-service stop no longer skips the rest of the shutdown (backend, settings save, single-instance release, log flush), and `ShutDown` tolerates a second call.
- Custom curve editor (`ProfileSettingsViewModel`): the curve text from a profile file went unchecked onto the browser's command line, so an imported profile could add browser switches (some run programs). Only four comma-separated numbers are passed now. Tested.

### Crashes and hangs

- Crash handling (`App.xaml.cs`): the handlers are attached at the start of startup (a crash while building the controller service or in the first wizard steps left no log and no notice; those now go to `%TEMP%\Thrum-startup-crash.txt`); virtual pads are unplugged before the crash notice is shown (a game kept the last stick/trigger state behind the modal box); a background-thread crash waits at most 10 s for a blocked UI thread instead of hanging.
- Bluetooth DualSense disconnect (`DualSenseDevice`, `HidDevice.readFeatureData`): the timeout watchdog could read the HID handle after removal had closed it and end the process. It is stopped before removal and the read tolerates a closed handle.
- HID reads and writes (`HidDevice`): after another thread closed the device, a read or write silently reopened it exclusively (a handle nobody owned, so the pad could not be opened again until restart) or dereferenced null on the input thread. They now hold a reference to the open handle and fail cleanly when there is none.
- Malformed profiles (`ScpUtil.LoadProfileNew`, `DS4Device.HaltReportingRunAction`): a bad value or an old-format profile that failed to migrate escaped the loader; from the profile list that froze the controller's input and closed the app, from Auto Profiles it froze input and stopped switching. The load now fails with a log line, and input resumes even if the action throws.
- DSU/UDP motion server (`ControlService`, `UdpServer`): turning it on at runtime bound motion to the enumeration index; with slot 1 empty the first report threw on the input thread. A listen address `Dns` rejects (`::`, `0`) escaped Start and left the service half started.
- OSC sender (`ControlService`): sends from the input thread could hit a sender being closed by the Settings switch, or a network error to a LAN target; both ended the process. Sends go through one guarded helper.
- Special actions (`Mapping`): a Key action's untrigger could leave a shared index at -1 and `actionDone[-1]` ended the process from an `async void`; a faulted lightbar macro task threw `AggregateException` out of the input thread.
- Input tester and profile-editor readings (`ControllerTesterControl`, `ControllerReadingsControl`): an unbounded wait froze the panel when the pad disconnected, and could freeze the whole app when the tester opened during a removal. Bounded to 250 ms.
- Log buffer (`LogViewModel`): Clear racing an append could leave the log lock held, and every later log line from any thread then hung. The lock is exception-safe and Clear takes it.
- Controller list (`ControllerListViewModel`): removal waited on the UI thread while holding the list lock the UI also takes. Settings are now saved asynchronously after the lock is released.
- `ControllerConfigs.xml` (`ScpUtil`): a damaged file made every save throw, which closed the app from the Controller options window and ended it from a wheel calibration. The damaged file is kept aside and a fresh one started.
- Switch Pro / Joy-Con (`SwitchProDevice`, `JoyConDevice`): any initialisation error other than `IOException` escaped HotPlug and left a slot holding a controller with no input thread; every service Stop was reported as a lost controller.
- Missing `Profiles` folder (`ProfileList`): crashed every launch.

### Leaks and silent failures

- Disconnected controllers (`ControllerListViewModel`): each kept its view model and device alive through the profile's Saved/Deleted events; every later profile Save then waited 500 ms per stale entry on the UI thread.
- Timers (`MainWindow`): one exception stopped auto-profile switching or touchpad-swipe profile switching for the session with no log. Each tick is guarded and the timer always restarts; the swipe check enumerates a snapshot of the controller list.
- "Skip this version" (`ScpUtil.PostProcessLoad`): the skipped tag was erased at every launch because `System.Version` cannot parse a beta tag, so the update dialog kept returning. Tested.
- Update check date (`AppSettingsDTO.LastCheckString`): written and read in the user's locale; in en-GB, de-DE and most others the daily check ran at every launch. Now culture-invariant; old files still read. Tested.
- `OutputSlots.xml` (`OutputSlotPersist`): written at every exit with a truncating write; now atomic with a backup, and IO errors are reported instead of escaping the shutdown.
- `SafeFileWriter`: the two-step fallback no longer fails when the replace already moved the target.
- HidHide hidden-device list (`HidHideAPIDevice`, `ControlService`): a failed or racing read returned garbage or nothing, and the callers wrote it back, un-hiding devices the user had hidden. Writes are skipped when the read fails.
- Audio capture that failed to start (`AudioHapticsService`, `DualSenseAudioPassthrough`): the half-built capture stayed installed, so it was never retried and the status could read active with nothing captured.
- App audio capture (`ProcessLoopbackWaveCapture.ResolveProcessId`): with nothing saved to match it still read `MainModule` for every process several times a second (tens of ms of CPU and an exception per protected process each scan); an elevated game was never found by name; a saved PID reused by another program was accepted. Tested.
- Run at startup migration (`StartupMethods.CanWriteStartEntry`): `FileInfo.IsReadOnly` is true for a missing file, so moving from the old startup task never created the shortcut. Tested.
- WinVerifyTrust (`ViiperDriverInspectors`): the marshalled path string leaked on every signature check.
- VIIPER setup (`ViiperSetupManager`): an installer that exited before its Exited handler was attached left "setup is already running" stuck for the session.
- Profile editor (`ProfileEditor.ApplyProfileStep`): a refused new name (one already in use) followed by Cancel switched the controller to that other profile; renaming onto an existing profile deleted this one's file and overwrote the other.
- Export Log (`LogWriter`, `MainWindow`): failures were swallowed; they now show a message, and the export snapshots the buffer under its lock.
- Macro special action (`SpecialActionEditor`): Save with nothing recorded did nothing and said nothing (the error indicator was bound to a property that does not exist).
- Ease-out cubic L2/R2 output curve (`Mapping`): the sign was flipped, so the trigger always read 0.

### Logging and text

- Sign-out log (`ViiperOutDevice`): the stream reader logs the exception behind "feedback reader stopped", does not try to reopen a stream while the app or service is stopping, and a usbip detach failure that printed nothing logs the exit code instead of an empty reason.
- With Verbose logging: which VIIPER persona each virtual pad was created with, and shutdown phase timings.
- The startup log names Windows 11 on Windows 11 and records the display version and build.
- The first-run consent note and the Diagnostics card no longer say virtual audio endpoints are off by default (decision #10 made them on).
- `Thrum.sln`: the Release|x64 solution build includes the test project.

### Found in the live recheck

- Shutdown overlapping a Stop (`App.xaml.cs`): `-command shutdown` (and Stop followed at once by Exit) starts a Stop and closes the app; the final shutdown ran alongside it, and the owner's installed build was seen leaving the VIIPER backend running because the pad had not been unplugged yet. The final shutdown now waits (up to 5 s) for a Stop already under way. Seen working on the fixed build.
- The new "another program had it open" warning (decision #18) was suppressed by the exclusive-status check, which also reads true once HidHide has hidden the pad. It now checks the HID handle's own mode. Seen firing with Steam running.

### Owner decisions (2026-10-18, numbers as in RELEASE-READINESS)

- #11 VIIPER backend (`ViiperBackendLifecycle.ServerArguments`): `--usb.addr=127.0.0.1:3241 --api.addr=127.0.0.1:3242` on every start, including the setup script's verification start. It listened on every interface; with the firewall prompt answered Allow (as on the owner's PC, on Public networks) the unauthenticated USB-IP port carrying the virtual pad's input, speaker and microphone was reachable from the network. Verified on hardware: the virtual pad attaches over 127.0.0.1. Tested.
- #12 Auto profiles (`MainWindow.FlushOverviewQuickSettings`, `ControllerTesterControl`, `Global.ActiveProfileName`): Overview, Audio Haptics and Trigger Lab edits and stick calibration save to the auto (temporary) profile while one is active, and the reload keeps it active. They overwrote the assigned profile with the auto profile's settings. Tested.
- #13 Backups (`SettingsFileRecovery.TryRestoreFromBackup`, `ScpUtil.LoadProfileNew`, `AutoProfileHolder`): a profile or Auto Profiles.xml that cannot be read is restored from its `.bak` when the backup loads, with the existing one-time notice; otherwise it is left in place (Auto Profiles.xml is also the first-run marker). An unreadable Auto Profiles.xml is now logged. Tested.
- #14 HidHide (`HidHideOwnershipRecord`, `ControlService`): `HidHideOwnership.txt` in the data folder records the hidden devices and allowed applications Thrum added and the cloaking state it changed. Recorded entries left by a crash are released at the next Stop; entries the user added are never taken over or removed (Stop used to delete them, and saving an auto profile could remove the user's allowed applications, C030, C355). Entries from builds that kept no record are adopted once, as before. Tested.
- #15 Profile import (`MainWindow.ImportProfBtn_Click`): a profile with a Launch Program shows the path and asks whether to keep it; No imports it without.
- #16 Toggled keys (`Mapping.ReleaseSyntheticState`): keys and mouse buttons a Toggle binding left on, and held keys at Stop, are released on a profile switch, a disconnect and Stop; other controllers' holds on the same key are kept.
- #17 Profile reloads pause the pad (`Mapping.RunProfileSwitchRequests`, `MainWindow` editor open): as every other reload path does; the pad was mapped with reset bindings while the profile loaded.
- #18 Shared-mode warning with HidHide (`ControllerHolderHint.BuildHidHideMessage`): says the program that already had the pad open still sees it next to the virtual controller, and names it. Tested.
- #19 Resume (`MainWindow.PowerEventArrive`): PBT_APMRESUMEAUTOMATIC (18) restarts the service too, and the delayed start skips a service the user already started.
- #20 App audio capture (`ProcessLoopbackWaveCapture`): 48 kHz. Tested.
- #21 Process priority (`MainWindow.ProcessPriorityClasses`): RealTime removed; saved values are clamped (an out-of-range one threw at every Start). Tested.
- #22 DualSense battery (`DualSenseDevice.DualSenseBatteryPercent`): the 0–10 scale. Tested.

## Release workflow (2026-10-24)

`.github/workflows/release.yml`, before 0.9.0-beta.3. Three problems in how a release reaches users; the app's code is unchanged.

- Order (High): the workflow ran on `release: published`, so a release was public, and offered by Thrum's update check, while its zip was still being built (beta.2: published 03:10:31, zip attached 03:12:29), and it would have stayed without downloads if the build or a test failed. The workflow now runs when a release tag (`v*`, `VIIPER*`) is pushed. Tests, build, zip, installer and checksums come first; then the files go onto the release, and only then is it published. A failed step publishes nothing.
- Release procedure (changed for the owner): write the notes in a draft first. On GitHub: Draft a new release, type the new tag and pick the target commit, add the title and notes, tick Pre-release, Save draft (or `gh release create v0.9.0-beta.3 --draft --prerelease --title "..." --notes-file notes.md`). Then push the tag: `git tag v0.9.0-beta.3 <commit>` and `git push origin v0.9.0-beta.3`. The workflow attaches the files to that draft, adds the checksums to its notes and publishes it, as a prerelease when the version has a suffix or the tag is a VIIPER one. A tag pushed with no draft gives a draft with the files and checksums, left unpublished, and a warning on the run: write the notes above the checksums and publish it. A release that is already public when the workflow runs still gets its files, and the run warns that it was public first. Publishing straight from the GitHub page with a new tag (the old way) creates the tag, which should start the workflow on that path (not tried).
- Checksums (High): the README says to check a download against the SHA-256 on the release page, and nothing published one (beta.2's zip hash was added to its notes by hand). The workflow now attaches `SHA256SUMS.txt` (`sha256sum` format, with the hash in capitals as `Get-FileHash` prints it, which `sha256sum -c` also reads) and adds a "SHA-256 checksums" section to the end of the notes with each file's name, size and hash. A re-run replaces that section instead of adding a second one. Once signing starts (ADR-0005), a signed archive attached by hand is a new file with its own hash, which has to be added to both.
- Version (Medium, C511): release builds passed `/p:InformationalVersion=<version>`, which replaced the value in `Directory.Build.props` and dropped " (base: hbashton DS4Windows 4.0.2.1 @ 5d2724a)", the part that file says must never be shortened (GPL correspondence, support triage). The workflow now takes the "(base: ...)" part from `Directory.Build.props`, puts it after the tag's version, and stops if that part is missing. A new step reads the product version back from the built `Thrum.exe` and `Thrum.dll` and fails on any difference. What users see: About, the first Log tab line and the log file read "0.9.0-beta.3 (base: hbashton DS4Windows 4.0.2.1 @ 5d2724a)", as CI and local builds already do. The update check compares only the part before the first space (`ReleaseChannelPolicy.IsSameRelease`), and the prerelease test gives the same answer.
- Smaller changes: a tag with characters other than letters, digits and `. _ + -` is refused, because later steps paste it into PowerShell lines; the tag now reaches the scripts through `env` (half of C510); one run per tag at a time; the run summary lists the checksums. `InstallerScriptTests.TheReleaseWorkflowPublishesTheInstaller` checks the new asset list. Comments in `ci-build.yml` and `Directory.Build.props` say how release.yml is triggered and what it reads.
- Verified locally only (nothing pushed, so the workflow has not run on GitHub): the YAML parses; each step passes `bash -n` or the PowerShell parser (actionlint and shellcheck were not installed). The version step was run for v0.9.0-beta.3, VIIPER-test and v1.0.0, and refused two malformed tags and a props file without "(base: ...)". A stub app published with the same quoted `/p:InformationalVersion` carried the full string in its .exe and .dll, and the check step failed on a mismatch. The checksum step's `SHA256SUMS.txt` passed `sha256sum -c`. The publish step ran against a stand-in `gh` for each case: no draft, draft, already public, two releases on one tag, and a 300 KB body. Tests: the 33 in `InstallerScriptTests`, `ReleasePackagingTests` and `VersionCompatibilityTests` pass. The first real run will be beta.3's.

## Live pass (2026-10-25)

A guided pass on the owner's PC (Bluetooth DualSense, Native PS5 mode, virtual audio endpoints on, Steam running) of the features the second review had not exercised: Auto Profiles, speaker and microphone, Audio Haptics, sleep and resume. Settings were backed up first and restored afterwards.

- Native PS5 speaker and haptics relay (Blocker, `ControlService.CheckProfileOptions`, `NativeAudioPathOwnsControllerAudio`): what a game plays to the virtual DualSense's audio endpoint (speaker on channels 1/2, haptics on 3/4) reached the physical pad only while "Stream audio to controller" was on. Over Bluetooth the speaker audio and the haptics travel together, and the only subscriber is that relay, so with the toggle off (the default) the game got neither: 1,032 packets queued, 0 delivered. The owner confirmed the intended behaviour: in Native PS5 mode the game's own controller audio plays without the toggle. The relay now runs whenever the virtual DualSense/Edge has its audio interfaces, using only the virtual pad's endpoint as the source; the toggle still streams the chosen source as before. The Overview speaker lane reports the relay too. Verified live: the speaker plays with the toggle off. The haptics channels are sent (about 430 paired frames per test) but the Windows "Test" tone does not buzz without a game, on this build and on the previous one: no game sends its controller state, so the profile's rumble-emulation flags keep the pad out of haptics mode (`DualSenseDevice.cs:2874`). A game that drives DualSense haptics sends that state itself (`DualSenseDevice.cs:3673`); to be confirmed with such a game. Not applied to a physical DS4 behind a virtual DualSense (its Bluetooth speaker stalls input, S06-3).
- Audio Haptics in Native PS5 mode (owner decision, `ControlService.ApplyAudioHapticsDeviceOptions`): the page and log said Audio Haptics was off (issue #87), but the Bluetooth haptics streamer read the same settings and kept vibrating the pad from system audio. It now stands down with it. Verified live: no vibration, and the streamer never started.
- Sliders (owner decision): the DualSense haptic strength slider is an evenly spaced Level 1–8 scale, the controller's eight hardware power levels (`MainWindowsViewModel.HapticStrengthLevel`, `HapticStrengthText`, `ControllerOverviewControl.xaml`); it slid over 0–100 % and jumped to the nearest level about 220 ms after release, and could not reach 0. Other controllers keep a 0–100 % slider in 5 % steps. Speaker and microphone level and Audio Haptics gain move in 5 % steps; the rainbow brightness in the profile editor in whole numbers (it showed two decimals). Verified live.
- Passed without changes: Auto Profiles (switch to the rule's profile, revert to default, and decision #12: an Overview edit while the auto profile was active changed only that profile's file); the virtual microphone with the microphone toggle on; a controller power cycle during haptics streaming (back in 10 s); sleep and resume (one Stop at sleep, "Waking Up From Suspend" once, one Start 5 s after wake, virtual pad back 7 s after wake).
- Seen, not changed: after a wake or a Thrum restart Steam opens the pad in the gap before Thrum starts, so Thrum falls back to shared mode and shows the #18 warning until the pad is reconnected. Steam listed only the virtual pad, so no double input was seen. A stuck Overview tooltip was drawn over the Native PS5 card once.
- Build 0 warnings with the CI settings; 1,208 tests pass.

## Beta 3 review (2026-12-28)

A review of the released 0.9.0-beta.3 (`ab439f4`), followed by fixes for what
it found, including the October audit findings that were still live. Each area
was fixed on its own branch and merged with a full test run. One play
session over Bluetooth went well; `RELEASE-READINESS.md` lists what is still to
be checked.

### Shutdown and saving

- Exit and Windows sign-out: settings are saved before the controllers are released, within a time budget, so a slow release can no longer lose them. Quick edits still waiting to be saved are included.
- `Global.SaveProfile` reports whether it saved. A profile load is no longer skipped when the input thread is busy.
- Special actions, linked profiles and output slots are written through a temporary file with a backup. A damaged `Actions.xml` is set aside once and restored from the backup, or started new.
- A locked file is no longer treated as a damaged one, and Thrum does not save over a settings file it could not read.
- First run: a failed save says so and stops startup; missing or locked old settings no longer crash it.

### Profiles

- Settings missing from a profile load as the real defaults, and a load resets every setting first. New profiles used to inherit about 20 settings from the previous one. Old profiles that lack a setting can feel different.
- Touchpad trackball, friction and rotation are saved correctly. A rotation that had already collapsed to about 0 in a saved profile stays lost.
- Decimals are read and written the same way in every app language.
- Shift extras, colours, duplicate controls, cleared lightbar macros and the calibration hold time survive a save and load.
- A rename updates controller slots, linked profiles, Auto Profiles rules, Load a Profile actions and mute-button profiles.
- DS3 pitch and roll simulation is kept per controller.

### Controller input

- Each gyro mode has its own Toggle setting and state. The Toggle box under Controls no longer affects Mouse or Mouse Joystick.
- Toggle keys, macros and delayed special actions are tracked per controller and button, on all eight slots.
- A "Press a key" action always releases its key. A "Load a Profile" action that names a missing profile keeps the current one.
- FakerInput adds up gyro, touchpad and stick movement instead of keeping only the last.
- Gyro smoothing, debounce changes, the absolute touchpad range and diagonal scrolling work as shown. Smooth Weight above 0.5 now smooths.
- A button's own lightbar colour is shown again.
- HidHide: a list or state that could not be read is never written back. An entry Thrum did not add stays after Stop, with one log line.

### Audio and haptics

- A wired DualSense in Native PS5 mode gets the game's haptics; Audio Haptics stands aside only while they run.
- Speaker, microphone and haptics choose the real controller, not the virtual one with the same name, and keep looking until it appears.
- Bluetooth Audio Haptics sends only the vibration and the haptics mode bits. Lightbar, player LEDs, triggers and microphone stay as the profile has them (C316).
- Audio Haptics from an app over Bluetooth now puts the controller in haptics mode, as the other sources already did.
- The haptics streamer follows a changed Windows audio device during silence, and a gain of 0 % is off.
- The microphone and app capture close without holding the lock their own thread needs.
- USB selective suspend is put back in every case, including a cancelled start. DualShock 4 speaker audio that piled up during a stall is dropped.

### Interface

- Every way of switching a profile uses one method. The tray, a touchpad swipe and the command line did nothing until the Controllers page had been opened.
- Nothing loads another profile over the one open in the editor. An Auto Profiles rule used to wipe the unsaved edits, or Save wrote the rule's settings into the profile being edited.
- Closing the editor or Thrum with unsaved changes asks Save, Discard or Cancel. Sign-out asks nothing.
- A profile, rename, deletion or special action that could not be saved changes nothing, and a message says so. A locked or damaged profile does not open or load.
- Special actions with a missing setting are not saved. A rename updates every profile; a removal asks first.
- The macro recorder listens to the controller being edited. Touching a stick or the touchpad opens the right control.
- The first-run wizard follows VIIPER setup to its end. The driver question comes when an output is chosen, not when the editor opens; opening it could start the backend.
- The tray menu shows the real slot numbers. Only one copy of Thrum starts. The notice about repaired settings no longer holds up the controllers.

### Backend, setup and network

- Virtual controllers connect without a two-second wait: the pinned backend is a new build that attaches to 127.0.0.1 instead of `localhost`. Measured on the development PC: 2,032 ms before, 1.7 ms after (median of 8 attaches each). The build also ends the attach attempts an older backend left in the driver, which would plug the same controller in twice after an upgrade.
- An older backend is updated with Thrum: the installer replaces it after the program files (`Thrum.exe -viiperbackendupdate`, not elevated), and the main window offers "Update now" to everybody else. Before, a new version changed only the pin: the installed backend stayed until Install / Repair ran, and nothing said so. Only builds Thrum itself installed are replaced; other apps share the folder. A new backend that does not start is replaced by the previous one.
- The restart after setup asks about unsaved profile changes before it begins, so Cancel keeps the editor open. It used to ask while Thrum was already closing, when Cancel lost the changes, and to ask whether to disconnect the controllers, when No was ignored.
- Virtual controllers come back by themselves after the backend was lost (tries after 1, 3 and 10 seconds), or one message says what to do.
- Each virtual device remembers the backend process it was created on, so a restarted backend's new devices are not taken over or removed by old numbers.
- The chosen output slot is used, and a dead permanent device is replaced.
- An unreadable answer no longer counts as "nothing is attached" before the backend is stopped or the driver replaced.
- Setup keeps its downloads in a folder only administrators can open, and loads PowerShell modules from Windows only.
- The OSC server listens on this PC only, unless "Accept messages from other devices" is on. **Behaviour change** for anyone who sends OSC from a phone or another PC.
- The custom exe name works, and unsafe names are refused. The OpenRGB server, which nothing could turn on, is removed.

### Tests, packaging and workflows

- The test run cannot start the backend, usbip or setup, and fails if a test tries.
- The build fails when fewer than 1,300 tests are found.
- Only the Thrum folder is packed, and the zip must match its file list. The installer removes files the new version no longer has.
- Workflow actions are pinned to commits. The release is built by a job that can only read the repository; a small second job checks the files and publishes them.

Build 0 warnings; 1,577 tests pass (1,208 before the review).

## Remaining October fixes (2026-12-29)

Work from 24 October that never reached the main branch, compared with it fix by fix. Most of it had been fixed there in another way. These were still missing:

- A DualSense or DualShock 4 that reconnects while a virtual one is being plugged in is no longer taken for Thrum's own. It was ignored as a controller until Thrum was restarted, and its HidHide entry was removed. A virtual controller is now recognised by the usbip port it is on, not by having appeared at the right moment.
- A PlayStation controller that has to wait for such a plug is looked for again afterwards. Before, it stayed away until the next device change.
- A controller read that starts at the moment the device is closed no longer waits forever. A DualShock 4 Bluetooth write that is interrupted is taken back before its memory is used for something else.
- App audio: stopping while a capture starts no longer leaves a capture running, and an error while stopping no longer closes Thrum.
- Auto Profiles: any error during a search is reported. Errors from reading Start menu shortcuts closed Thrum. One bad shortcut does not stop the others, and the menu entry comes back so the search can be repeated.
- Importing a profile over one of the same name keeps the old one as `<name>.xml.bak`, and a failed import leaves it as it was.

Build 0 warnings; 1,632 tests pass.
