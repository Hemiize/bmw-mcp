<p align="center">
  <img src="assets/banner.svg" alt="bmw-mcp: diagnose and code an older BMW from Claude, behind a safety gate for every write" width="100%">
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white" alt=".NET 10">
  <img src="https://img.shields.io/badge/MCP-38%20tools-4fb3ff" alt="38 MCP tools">
  <img src="https://img.shields.io/badge/cars-E39%20%C2%B7%20E36%20%C2%B7%20E46-1c3b5e" alt="E39, E36, E46">
  <img src="https://img.shields.io/badge/real%20car-not%20tested%20yet-e2352f" alt="Not tested on a real car yet">
  <img src="https://img.shields.io/badge/license-GPL--3.0-6d8299" alt="GPL-3.0">
</p>

<p align="center">
  <a href="#how-it-connects">How it connects</a> ·
  <a href="#status">Status</a> ·
  <a href="#quick-start">Quick start</a> ·
  <a href="#safety-model">Safety model</a> ·
  <a href="#coding">Coding</a> ·
  <a href="#mcp-tools">Tools</a>
</p>

---

**bmw-mcp** is an MCP server that lets Claude Code read fault memories, log live data, run tests and code modules on an older BMW E-series car, the way EDIABAS, INPA and NCS Expert do. It runs BMW's own SGBD files through [EdiabasLib](https://github.com/uholeschak/ediabaslib), and every write goes through a safety gate: approval, link check, battery voltage, backup, verify.

The first target is an early E39 with the round 20-pin socket in the engine bay.

> [!CAUTION]
> **Not tested on a real car yet.** Everything below has been tested against a simulated E39 and with the Android relay over Wi-Fi, not with a car. Writing to control modules can leave a car undrivable. Start read-only, and use it at your own risk.

## How it connects

```mermaid
flowchart LR
    car["E39<br/>20-pin socket"] -->|20-pin → OBD adapter| cable["K+DCAN cable<br/>(FTDI)"]
    cable -->|USB-OTG| phone["Android phone<br/>relay app"]
    cable -.->|or USB| pc
    phone -->|"Wi-Fi · TCP 35000<br/>Deep OBD protocol"| pc["Windows PC<br/>bmw-mcp.exe<br/>EdiabasLib · safety gate · backups"]
    pc <-->|stdio MCP| claude["Claude Code"]
```

The phone does every timing-critical K-line step itself: echo removal, fast init, 5-baud init and the W4 key-byte reply. Only whole telegrams cross Wi-Fi, so Wi-Fi delay cannot break the K-line timing. You can also plug the cable straight into the PC.

## Status

| Part | State |
| :--- | :--- |
| MCP server: identify, fault memory, fault scan, live logging, generic jobs, actuator tests, resets | ✅ done, tested against the simulated E39 |
| Safety gate: confirmed/automatic modes, link check, voltage check, backup, verify, audit log | ✅ done, tested |
| Deep OBD adapter emulator (relay core) + PC host `bmw-relay` | ✅ done, tested end to end with EdiabasLib's own client |
| Android relay app: own USB serial drivers (FTDI, CH340/CH341, CP210x, PL2303, CDC-ACM), foreground service, unplug/replug handling, status screen | 🟡 tested on a OnePlus 8T (Android 17) in simulated-car mode over Wi-Fi, screen on and off (100/100 DS2 telegrams, median 61 ms); **not yet with a real cable**. Only the FTDI path has been exercised; the other chip drivers follow usb-serial-for-android but are untested on hardware |
| Job finder: offline index of every SGBD job, English/German search | ✅ done (1,266 jobs of 32 generic .prg files in 0.24 s) |
| Car profile (modules, versions, VIN, mileage, swapped modules) and health check | ✅ done on the mock; the real car is set up once with the setup tools |
| Coding at block level: decode, set feature by name, byte-exact verify with auto-rollback, compare, learn from diff, clone | ✅ done on the mock, incl. rollback after a glitched write |
| NCS data layer (factory coding from the vehicle order, NCS option names) | ⬜ not started, needs the NCS Expert E39 data |
| Multi-step flashing (WinKFP-style) | ⬜ not started; single Flash-class jobs only, through the gate |
| Real car | ⬜ **not tested yet** |

## What you need

BMW's software and data are proprietary and are **not** part of this repository.

- **SGBD files** for your car (.prg and the group files .grp, e.g. `D_0012.grp`) from BMW Standard Tools, in `C:\EDIABAS\Ecu`.
- **NCS Expert chassis data** (e.g. `C:\NCSEXPER\DATEN\E39`), later, for the coding engine.
- A **K+DCAN cable** (FTDI genuine or clone; CH340, CP210x and PL2303 cables are supported but untested) and, for an early E39, a 20-pin → OBD adapter with OBD pin 8 wired.
- Windows with the **.NET 10 SDK**. The phone relay needs an Android phone with USB-OTG (Android 8+).

Nothing in `vendor/`, `bmw-data/` or the BMW folders is committed (see `.gitignore`).

## Quick start

```powershell
git clone https://github.com/Hemiize/bmw-mcp.git
cd bmw-mcp
.\scripts\fetch-ediabaslib.ps1             # sparse clone of EdiabasLib into vendor\ (GPL-3.0)
Copy-Item bmw-mcp.example.json bmw-mcp.json
.\scripts\publish.ps1                      # builds dist\server and dist\relay, runs both test suites
```

`scripts\dotnet.ps1` runs a per-user .NET SDK from `%LOCALAPPDATA%\Microsoft\dotnet`; with a normal machine-wide SDK, plain `dotnet` works too.

Register it with Claude Code:

```powershell
claude mcp add bmw --scope user -- C:\path\to\bmw-mcp\dist\server\bmw-mcp.exe --config C:\path\to\bmw-mcp\bmw-mcp.json
```

The default backend is `"mock"`: a simulated E39 that needs no car and no BMW files. Try every tool on it first.

<details>
<summary><b>Real car settings</b></summary>

- Through the phone relay: `"backend": "ediabas"` and `"comPort": "DEEPOBDWIFI:<phone-ip>:35000"`.
- Cable on this PC: `"comPort": "COM4"` (set the FTDI latency timer to 1 ms).
- `ediabas.variantFallback`: group file → variant, used when a group file finds no variant for a module that does answer (some early E39 DMEs are only matched by one hardware number), e.g. `{ "D_0012": "MS410DS3" }`. Only for variants confirmed on your car.
- `vaultCarNote`: a Markdown file (an Obsidian note works well) where confirmed fixes are kept. `bmw_fault_scan` reads it, `bmw_note_fix` appends to it.

PC relay host for bench tests: `dist\relay\bmw-relay.exe --sim` (simulated E39) or `--com COM4 --bind 0.0.0.0`.

</details>

<details>
<summary><b>Android relay app</b></summary>

```powershell
.\scripts\setup-android.ps1                # JDK 21 + Android SDK, checksums verified
.\scripts\dotnet.ps1 workload install android
.\scripts\publish.ps1                      # now also builds dist\relay-app\bmw-relay.apk
.\scripts\install-relay-app.ps1            # adb install (USB or Wireless debugging)
```

The toolchain goes to `C:\Claude\tools\android` by default; set `BMW_ANDROID_ROOT` to put it elsewhere.

1. Plug the K+DCAN cable into the phone with a USB-OTG adapter and allow **BMW Relay** to open it.
2. Tap **Start relay**. The screen shows the cable, the phone's address and the exact `comPort` string (long-press to copy), the connected PC and telegram/echo/overrun counters.
3. **Test with simulated car** runs the relay against the built-in E39 without a cable: `tests\BmwMcp.RelayTest --remote <phone-ip>:35000` from the PC.
4. The relay keeps running with the screen off. Stop it when you are done.

The cable takes the phone's only USB-C port, so use Wireless debugging for `adb logcat -s BmwRelay`.

</details>

> [!WARNING]
> The relay has **no authentication**: anyone on the same network can send commands to the car while it runs. Use it on a network you trust, and stop it after the session.

## Setting up a car

Real job names differ per module variant, so nothing is guessed. Each car is set up once, and the result is stored in `data/car-settings.json` (laid over `bmw-mcp.json`):

1. `bmw_profile_read`: which modules answer, their variants and versions. Later reads report swapped modules.
2. `bmw_find_job`: search a module's jobs by meaning, offline (`"battery voltage"`, module `DME`).
3. `bmw_set_value_source`: battery voltage and engine speed for the safety gate, from an ECU job (never the cable's pin 16). Until this is done, writes that need a voltage check are blocked.
4. `bmw_health_suggest` → test with `bmw_run_job` → `bmw_health_add`: the values `bmw_health_check` rates.
5. `bmw_profile_add`: VIN, options, mileage.
6. `bmw_coding_setup`: each codable module's coding read/write jobs.

**First session on a car:** copy the SGBD files, switch `backend` to `ediabas`, ignition on, then `bmw_status` and `bmw_identify`. If modules are missing, try the cable's 7/8 switch both ways. Then set the car up as above, and only then run `bmw_health_check` and `bmw_fault_scan`.

## Safety model

Every job is classified by name: `STATUS_*`, `*_LESEN`, `IDENT` … are reads; `FS_LOESCHEN`, `STEUERN_*`, `*ADAPTION*`, `C_*_AUFTRAG`, `*_SCHREIBEN`, `FLASH_*` … are writes. **Anything not recognised counts as a write.**

```mermaid
flowchart LR
    A[Approval] --> B[Link check] --> C[Voltage check] --> D[Backup] --> E[Write] --> F[Verify]
    A & B & C & D -.->|fails| X([stopped, nothing written])
```

1. **Approval.** Confirmed mode (default): you approve every write. With MCP elicitation, Claude Code asks you directly; without it, the tool returns a one-time token you approve in chat. Automatic mode: you approve switching to it, for at most 60 minutes. **Flashing always asks.**
2. **Link check.** A fresh probe of the target module, and no communication errors in its last 10 jobs (30 for flashing).
3. **Voltage check**, read from an ECU job: coding 12.5 V, flashing 13.2 V with the engine off, resets 12.0 V, actuators 11.5 V.
4. **Backup.** IDENT plus the data the write changes is saved to `data/backups` and read back from disk. No backup, no write.
5. **Write**, logged to `data/logs/audit.jsonl`.
6. **Verify.** Read back and diff against the backup, re-read the fault memory, or check the module still answers.

## Coding

- `bmw_coding_read` saves a snapshot; the first one per module is the **baseline**.
- `bmw_coding_set module feature value` shows the exact bits that change, then goes through the gate. Afterwards the coding is read back and must match **byte for byte**; otherwise the original coding is written back automatically.
- `bmw_coding_compare` diffs snapshots bit by bit and names the features involved.
- New features are learned: `bmw_coding_write_bits` (experiment) → `bmw_coding_learn` (name the bits that changed) → `bmw_coding_verify_feature` (confirmed on the car).
- `bmw_coding_clone` recodes a replaced module with the old one's coding, only when variant, coding index and length match.

**Fault loop:** `bmw_fault_scan` → Claude explains likely causes, using fixes already confirmed in your notes → `bmw_clear_faults` with `recheckSeconds` → see which faults come back → `bmw_note_fix` once a fix is confirmed.

## MCP tools

<details>
<summary><b>All 38 tools</b></summary>

| Group | Tools |
| :--- | :--- |
| Status and modes | `bmw_status`, `bmw_confirm`, `bmw_request_automatic_mode`, `bmw_set_confirmed_mode` |
| Diagnosis | `bmw_list_modules`, `bmw_identify`, `bmw_read_faults`, `bmw_fault_scan`, `bmw_clear_faults`, `bmw_live_log`, `bmw_note_fix` |
| Jobs | `bmw_list_jobs`, `bmw_job_info`, `bmw_run_job`, `bmw_find_job`, `bmw_index_jobs`, `bmw_actuator_test`, `bmw_service_reset` |
| Backups | `bmw_list_backups`, `bmw_show_backup`, `bmw_restore_backup` |
| Car profile and health | `bmw_profile_read`, `bmw_profile_add`, `bmw_health_check`, `bmw_health_suggest`, `bmw_health_add`, `bmw_health_remove`, `bmw_set_value_source` |
| Coding | `bmw_coding_setup`, `bmw_coding_read`, `bmw_coding_features`, `bmw_coding_set`, `bmw_coding_write_bits`, `bmw_coding_compare`, `bmw_coding_snapshots`, `bmw_coding_learn`, `bmw_coding_verify_feature`, `bmw_coding_clone` |

</details>

## Tests

- `tests/BmwMcp.SelfTest`: safety pipeline, job finder, profile, health check and coding against the simulated E39, and a full MCP session over stdio (89 checks).
- `tests/BmwMcp.RelayTest`: adapter protocol test vectors, DS2, KWP2000 with fast init and response-pending, 5-baud init with the local W4 reply, EdiabasLib's DEEPOBDWIFI client through the relay, the FT232R register encodings of the phone's USB driver, DTR handling and echo alignment (35 checks).

`scripts\publish.ps1` runs both.

## Layout

| Path | What |
| :--- | :--- |
| `src/BmwMcp.Core` | job classifier, safety gate, modes, backups, link monitor, fault scanner, live logger, mock E39 |
| `src/BmwMcp.Ediabas` | EdiabasLib backend |
| `src/BmwMcp.Server` | MCP server (`bmw-mcp.exe`, stdio) |
| `src/BmwMcp.Relay` | Deep OBD adapter emulator, K-line driver, simulated E39 UART (shared with the phone app) |
| `src/BmwMcp.RelayHost` | `bmw-relay.exe` for PCs |
| `src/BmwMcp.RelayApp` | Android relay app (.NET for Android, own USB serial drivers) |
| `src/EdiabasLib` | builds EdiabasLib from `vendor/` for .NET 10 |
| `docs/deepobd-protocol.md` | the Deep OBD adapter protocol, worked out from EdiabasLib's source |

## License

[GPL-3.0](LICENSE), because it builds on [EdiabasLib](https://github.com/uholeschak/ediabaslib) (GPL-3.0). BMW, EDIABAS, NCS Expert, INPA and the SGBD/NCS data files belong to BMW and are not included. Not affiliated with BMW.
