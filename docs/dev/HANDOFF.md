# Handoff — state of Thrum as of 2026-08-11

> **Newer than the text below (2026-12-28).** 0.9.0-beta.3 is released
> (`ab439f4`). The fixes from its review are on the branch `fix/beta3-review`,
> not in a release: 1,558 tests pass, 0 warnings, not yet tried on a controller.
> Start with the top of [`RELEASE-READINESS.md`](../../RELEASE-READINESS.md)
> (what to check, what needs the owner) and
> [`CHANGES-REVIEW.md`](../../CHANGES-REVIEW.md#beta-3-review-2026-12-28) (what
> changed). The virtual-controller connect time waits for a VIIPER fork release.

Written for whoever picks this project up next. It says what is true now, what
is *not* true despite appearing so, and which mistakes this project has already
made so they are not made twice.

`main` is at `41f3a1d`. Suite ~1027 tests, 0 failing. Build: 0 errors,
17 known warnings.

## Read these first, in this order

1. `README.md` — what Thrum is, and the driver-safety posture. Not optional
   context: the driver situation shapes most design decisions here.
2. `NOTICE.txt` — three unresolved third-party licence items, each with a
   recorded decision. **Recorded is not resolved.** A future release must
   re-examine each rather than inheriting these.
3. `CONTRIBUTING.md` — especially "Kernel-driver work is [VM]-only" and the
   minimal-diff policy for inherited engine files.
4. `docs/dev/PLAN-PROGRESS.md` — the running ledger, ending with the release and
   Phase 5 section.
5. This file.

## The one thing that was broken, and where it stands

**Beta 1 could not create a virtual DualSense.** Its VIIPER v0.0.6 backend
answered `400 Bad Request: unknown device type: dualsense` because Thrum asked
for the legacy `dualsenseext` name, which v0.0.6 had dropped in favour of the
PadSense V5 personas. Evidence: issue #70 and
`vm-validation-reports/viiper-006-dualsense-regression-20260810/REPORT.md`.

Two things have happened since. The V5-first negotiation (#70) creates the
DualSense correctly and was VM-validated against v0.0.6. And the backend pin
has moved to **VIIPER v0.1.2** (2026-09-06), which registers the same V5
names; that made the v0.0.5 rollback in #79 moot. **The v0.1.2 pin has now had
its plug validation** (2026-09-06): all five output types — `ViiperX360`,
`ViiperDS4`, `ViiperDualSense`, `ViiperDualSenseEdge`, `ViiperSwitch2Pro` —
plugged and unplugged cleanly in TESTENV, with the DualSense and Edge taking
`dualsensecombinedaudioduplexv5` / `dualsenseedgecombinedaudioduplexv5` at
`frameVersion=5` on the first attempt and no fallback. Evidence:
`vm-validation-reports/viiper-012-plug-validation-20260906/REPORT.md`. It was a
VM pass with no hardware, so physical input, motor feedback and audio payload
correctness are still unproven.

## What is genuinely verified, and what only looks it

Verified on real hardware (a physical DualSense, BT and USB): profile switching,
rumble that stops itself, adaptive triggers, lightbar and identify, gyro, live
input, touchpad, charging, transport switching, and **Audio Haptics streaming to
the pad's actuators over Bluetooth with no virtual controller and no driver**.

Verified in the VM: first-run setup, the hardened installer including refusals,
the driver gate's four states, diagnostics redaction 9/9.

Verified in the VM against the v0.1.2 pin (2026-09-06): one virtual device of
every output type plugged and unplugged, backend stop-on-exit in both
directions, and the installer path including its tampered-archive refusal.

**Not verified, and the release notes say so:** Audio Haptics over USB (#65),
any controller other than DualSense on real hardware, multiple simultaneous
controllers, long-duration stability, keyboard-only navigation (#51). The
virtual-DualSense question from #70/#79 is answered for creation and teardown;
what stays unproven there is physical input, motor feedback and audio payload
correctness, which need a pad in hand.

## Mistakes this project already made — do not repeat them

**A green suite is not working software.** Two crashes shipped that 974 passing
tests could not see (#48 wizard, #55 input tester), both XAML faults that throw
only when a template instantiates. Two more defects were found only by unpacking
the *published* artifact (#75) and by looking at the running app (the donation
card, PR #77). Guards now exist for each class — `XamlStaticResourceTests`,
`XamlBindingModeTests`, `NoDonationSolicitationTests`,
`ReleasePackagingTests` — but the habit matters more than the guards: **run the
app, unpack the artifact.**

**"It starts" is not "it works".** The v0.0.6 pin passed validation that
exercised the installer path and never created a device. A backend pin is not
validated until one virtual device of **every supported type** has plugged
successfully. That needs no hardware — see below.

**Verify the verification.** Several checks in this project passed while testing
nothing: a `Select-String -Recurse` that errored into a null result and reported
"clean"; a UTF-16 binary scan that missed strings on odd byte offsets; a negative
control whose mutation was overridden by a later line. If a check cannot fail,
it is not a check. Mutate the thing and watch it fail before trusting a pass.

**Hex and paths do not survive hand-copying.** Machine-diff digests. A verifier
agent once derived a hash correctly and then transcribed it with two characters
missing.

## Techniques worth reusing

**Create a virtual controller with no physical input.** Mark an output slot
permanent in `%APPDATA%\Thrum\OutputSlots.xml`;
`ControlService.AssignInitialDevices()` plugs it with `InputIndex = -1`:

```xml
<OutputSlots app_version="0.9.0.0">
  <Slot idx="0"><DeviceType>ViiperDualSense</DeviceType></Slot>
</OutputSlots>
```

Types: `ViiperX360`, `ViiperDS4`, `ViiperDualSense`, `ViiperDualSenseEdge`,
`ViiperSwitch2Pro`. This is how #70 was answered, and it makes device-creation
checks runnable unattended.

**Driving the TESTENV guest with no credentials or network:** the harness in
`../vm-phase2-evidence-20260730/` — `vm-drive.ps1` for keyboard and console
screenshots, `vm-rpc.ps1` plus the guest runner for a KVP command channel,
`Copy-VMFile` for staging. Restore a checkpoint, clear the Windows setup nags
(Tab, **screenshot to confirm focus**, Enter — blind key presses open the wrong
thing), then Alt+Y for the runner's UAC prompt.

**USB passthrough into the guest is not available.** DDA was investigated and
refuted: on this host it is a one-way door (`Disable-PnpDevice` persists across
reboot; `Enable-PnpDevice` needs a privilege the working token lacks) and would
be blocked at `Add-VMAssignableDevice` regardless, since Windows 11 client
supports only GPU and NVMe assignment. Full working in
`vm-validation-reports/usb-controller-map-20260808.md`.

## Hard constraints

- **Kernel-driver paths may be tested on the dev PC or in TESTENV** (owner's
  decision, 2026-09-09). The dev PC moved off 0.9.7.8 to 0.9.7.7 in early
  September and is moving to 0.9.8.0, the release that carries the filter fix
  and PR #182. TESTENV remains the place for anything that needs a checkpoint
  rollback.
- **Never enable test signing, or weaken Secure Boot / VBS / HVCI**, anywhere.
- **Never attach a crash dump to a public issue** — they contain kernel memory.
  See `SECURITY.md`.
- **No personal data in committed content or issues** — no names, emails,
  machine names, MACs, or `C:\Users\...` paths.
- Virtual **audio/mic endpoints** stay off by default; that is the teardown path
  with the kernel defect.

## Upstream, and the one event that unblocks a chain

**That event happened: usbip-win2 0.9.8.0 was released on 2026-09-07** with
vadimgrn's `4139f44f6` corruption fix and our PR #182. The chain it unblocked is
done as of 2026-09-19 (0.9.0-beta.2): the manifest recognises 0.9.8.0, the
driver pin moved to it, the audio-consent text is release-aware, and the VM
installer path was re-run on the new pins (see `PLAN-PROGRESS.md`, 2026-09-19).

**What it did not unblock is upstream VIIPER**, which as of 2026-09-19 still
refuses to start on anything but 0.9.7.7 and still sends the 0.9.7.7 attach
layout. Thrum therefore pins its own fork build of VIIPER v0.1.2
(`potpiemuncher/VIIPER`, tag `thrum-v0.1.2-usbip0980.1`); the why, the digests
and the consequences are in `docs/viiper-backend-upgrade-path.md`. **Watch
upstream VIIPER for a 0.9.8.0-capable release** — that is the event that lets
the pin go back to an upstream asset and retires the fork. Also watch for a
usbip-win2 release past 0.9.8.0: it will carry the PR #188 unload-hang fix and
will very likely change nothing in the attach ABI, but check `vhci.h` before
assuming so.

Also open: hbashton/VIIPER PRs #3 and #7 (both ours). Ryochan7 **archived
FakerInputWrapper without applying a licence**, so NOTICE's unresolved item 1
can no longer resolve upstream; the owner's decision (2026-09-19) is to keep
shipping it as is for private testing. Revisit before any public, non-beta
release — removing the dependency is the likely fix, since SendInput is the
keyboard/mouse handler in use.

## Waiting on the maintainer, not on engineering

- Buying a code-signing certificate (the owner has deferred this; beta 2 ships
  unsigned like beta 1). Certum's **Open Source Code Signing in the
  Cloud**, EUR 49/yr, looks like the route; see ADR-0005 including its
  amendment. Tooling is built and proven with a throwaway certificate; only the
  success path is unproven because that needs a real one.

## The workspace outside this repo

The checkout lives in a `PS5Haptics` folder in the maintainer's user profile, which was reorganised on 2026-09-06 and
has its own `README.md` describing the layout. The short version: `Thrum/` (this repo),
`DS4Windows/` (the hbashton fork the BT haptics code came from), `upstream-hbashton-viiper/`,
`usbip-win2-fix/` (the PR #182 tree), then `docs/` (the original phased plan, VM runbooks,
upstream PR drafts, agent prompts), `evidence/` (every VM report, crash triage and
measurement run — the reusable guest harness is in `evidence/vm/vm-phase2-evidence-20260730/`),
`packages/`, `reference/`, `tools/` (Codex bridge and scripts) and `_archive/`. Nothing in
this repo references those paths, so moving them again only affects memory notes and the
harness scripts.

## Beta 2 queue

#51 keyboard nav re-verify · #65 Audio Haptics over USB · #66 double stream start
· #67 user guide rewrite (it still describes the pre-Phase-4 tabbed UI) · #70/#79
VIIPER pin · #71/#72 Ms-PL replacement · #75 ship NOTICE and COPYING inside the
archive.
