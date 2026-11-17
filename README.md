# bmw-mcp

An MCP server that lets Claude Code diagnose and (carefully) code an older BMW E-series car, first target an early E39.
It runs BMW's own SGBD files (.prg/.grp) through [EdiabasLib](https://github.com/uholeschak/ediabaslib) and talks to
the car through a K+DCAN cable, either on this PC or plugged into an Android phone that acts as a Wi-Fi relay.

```
E39 (20-pin socket) ── 20-pin→OBD adapter ── K+DCAN cable (FTDI)
      │ USB-OTG
OnePlus 8T: relay app (Deep OBD adapter emulator, BmwMcp.Relay)   ── Wi-Fi, TCP 35000 ──┐
                                                                                        │
Windows PC: bmw-mcp.exe (MCP server, EdiabasLib, safety gate, backups) ◄── DEEPOBDWIFI ─┘
      │ stdio (MCP)
Claude Code
```

The phone does every timing-critical K-line step locally (echo removal, fast init, 5-baud init and the W4 key-byte
reply). Only whole telegrams cross Wi-Fi, so Wi-Fi delay cannot break the K-line timing.

## Status

| Part | State |
|---|---|
| MCP server: identify, fault memory, fault scan, live logging, generic jobs, actuator tests, resets | done, tested against the simulated E39 |
| Safety gate: confirmed/automatic modes, link check, voltage check, backup, verify, audit log | done, tested |
| Deep OBD adapter emulator (relay core) + PC host `bmw-relay` | done, tested end-to-end with EdiabasLib's own client |
| Android relay app (OnePlus 8T, USB-OTG): own FT232R driver, foreground service, status screen | tested on the OnePlus 8T (Android 14) in simulated-car mode over Wi-Fi: 100/100 DS2 telegrams, median 62 ms; **not yet with the real cable** |
| Job finder: offline index of every SGBD job, English/German search | done; tested on the mock and on the 32 generic .prg files (1,266 jobs in 0.24 s) |
| Car profile (modules, versions, VIN, mileage; detects swapped modules) and health check | done, tested on the mock; the real car's jobs are set up per car with the setup tools |
| Coding at block level: read/decode, set feature by name, byte-exact verify with auto-rollback, compare, learn from diff, clone to swapped module | done, tested on the mock incl. rollback after a glitched write |
| NCS data layer (factory coding from the vehicle order, NCS option names) | **not started** – needs the NCS Expert E39 data files |
| Multi-step flashing (WinKFP-style) | **not started** – single Flash-class jobs go through the gate only |
| Real car | **not tested yet** – needs the E39 SGBD files and the first read-only session |

## What you need to supply

BMW's software and data are proprietary and are not part of this repository.

- **E39 SGBD files** (.prg and the group files .grp, e.g. `D_0012.grp`) in `C:\EDIABAS\Ecu`. The base Standard
  Tools install on this PC has 32 generic .prg files but no E39 group files yet.
- **NCS Expert chassis data** for E39 in `C:\NCSEXPER\DATEN\E39` (for the coding engine, later).

Nothing in `vendor/`, `bmw-data/` or the BMW folders is committed (see `.gitignore`).

## Build and test

The .NET 10 SDK lives in the user folder, so use the wrapper script:

```powershell
.\scripts\fetch-ediabaslib.ps1      # sparse clone of EdiabasLib into vendor\ (GPL-3.0)
.\scripts\setup-android.ps1         # JDK 21 + Android SDK into C:\Claude\tools\android (for the phone app)
.\scripts\dotnet.ps1 workload install android
.\scripts\publish.ps1               # builds dist\server, dist\relay, dist\relay-app, runs both test suites
.\scripts\install-relay-app.ps1     # adb install on the phone (USB or Wireless debugging)
```

- `tests/BmwMcp.SelfTest` – safety pipeline, job finder, profile, health check and coding against the simulated E39,
  and a full MCP session over stdio (89 checks).
- `tests/BmwMcp.RelayTest` – adapter protocol test vectors, DS2, KWP2000 with fast init and response-pending,
  5-baud init with local W4 reply, EdiabasLib's DEEPOBDWIFI client through the relay, and the FT232R register
  encodings used by the phone's USB driver (32 checks).

## Running

Simulated car, no hardware: set `"backend": "mock"` in `bmw-mcp.json` (the default).

Real car through the phone relay: set `"backend": "ediabas"` and `"comPort": "DEEPOBDWIFI:<phone-ip>:35000"`.
Cable on this PC instead: `"comPort": "COM4"` (set the FTDI latency timer to 1 ms).

Register with Claude Code:

```bash
claude mcp add bmw --scope user -- C:\Claude\bmw-mcp\dist\server\bmw-mcp.exe --config C:\Claude\bmw-mcp\bmw-mcp.json
```

PC relay host for bench tests: `dist\relay\bmw-relay.exe --sim` (simulated E39) or `--com COM4 --bind 0.0.0.0`.
The relay has **no authentication**: anyone on the same network can send commands to the car while it runs.

## Setting up a real car (once, after the E39 SGBD files are in place)

Real job names differ per module variant, so nothing is guessed: each car is set up once with the setup tools, and
the result is stored in `data/car-settings.json` (laid over `bmw-mcp.json`).

1. `bmw_profile_read` – which modules answer, their variants and versions. Saved; later reads report swapped modules.
2. `bmw_find_job` – search the jobs of a module by meaning, offline (`"battery voltage"`, module `DME`).
3. `bmw_set_value_source` – battery voltage and engine speed for the safety gate (an ECU job, never the cable's
   pin 16). Test-read and checked for plausibility. Until this is done, writes that need a voltage check are blocked.
4. `bmw_health_suggest` → test with `bmw_run_job` → `bmw_health_add` – the values `bmw_health_check` rates.
5. `bmw_profile_add` – VIN, options, mileage.
6. `bmw_coding_setup` – each codable module's coding read/write jobs.

## Coding

- `bmw_coding_read` saves a snapshot (the first one per module is the **baseline**) and decodes known features.
- `bmw_coding_set module feature value` shows the exact bits that change, then goes through the safety gate. After
  the write, the coding is read back and must match **byte for byte**; otherwise the original coding is written back
  automatically.
- `bmw_coding_compare` diffs snapshots bit by bit and names the features involved.
- Features come from a catalogue: `bmw_coding_write_bits` (experiment) + `bmw_coding_learn` (name the bits that
  changed between two snapshots) + `bmw_coding_verify_feature` (confirmed on the car). The NCS data layer will fill it
  from BMW's own option names later.
- `bmw_coding_clone` recodes a replaced module with the old one's coding, only when variant, coding index and length
  match.
## The phone relay app

1. Install `dist\relay-app\bmw-relay.apk` (`scripts\install-relay-app.ps1`, or copy it to the phone and open it).
2. Plug the K+DCAN cable into the phone with a USB-OTG adapter. Android asks to open BMW Relay for the cable: allow it.
3. Tap **Start relay**. The screen shows the cable, the phone's address and the exact `comPort` string for
   `bmw-mcp.json` (long-press to copy), the connected PC, and telegram/echo/overrun counters.
4. **Test with simulated car** runs the same relay against the built-in simulated E39 without a cable, to check the
   Wi-Fi path: `tests\BmwMcp.RelayTest --remote <phone-ip>:35000` from the PC.
5. The relay keeps running with the screen off (foreground service with wake and Wi-Fi locks). Stop it when done.

The cable uses the phone's only USB-C port, so use Android's Wireless debugging for `adb logcat -s BmwRelay`.
## Safety model

Every job is classified by name (`STATUS_*`, `*_LESEN`, `IDENT` … are reads; `FS_LOESCHEN`, `STEUERN_*`, `*ADAPTION*`,
`C_*_AUFTRAG`, `*_SCHREIBEN`, `FLASH_*` … are writes). **Anything not recognised counts as a write.**

A write goes through these steps, and any failing step stops it:

1. **Approval.** Confirmed mode (default): the user approves every write. With MCP elicitation, Claude Code shows the
   question to the user directly; without it, the tool returns a one-time token the user has to approve in chat.
   Automatic mode: the user approves switching to it, for at most 60 minutes. **Flashing always asks.**
2. **Link check.** A fresh probe of the target module, and no communication errors in its last 10 jobs (30 for flashing).
3. **Voltage check**, read from an ECU job: coding 12.5 V, flashing 13.2 V with the engine off (0 rpm), resets 12.0 V,
   actuators 11.5 V. Until `car.batteryVoltage` is configured, these writes are blocked.
4. **Backup.** IDENT plus the data the write changes (fault memory, or the matching `*_LESEN` job) is saved to
   `data/backups` and read back from disk. No backup, no write. Unknown writes need an explicit `backup_job`.
5. **Write**, logged to `data/logs/audit.jsonl`.
6. **Verify.** Read back and diff against the backup, or re-read the fault memory, or check the module still answers.

## MCP tools

`bmw_status`, `bmw_list_modules`, `bmw_identify`, `bmw_read_faults`, `bmw_fault_scan`, `bmw_list_jobs`,
`bmw_job_info`, `bmw_live_log`, `bmw_run_job`, `bmw_clear_faults` (with recheck), `bmw_actuator_test`,
`bmw_service_reset`, `bmw_confirm`, `bmw_request_automatic_mode`, `bmw_set_confirmed_mode`, `bmw_list_backups`,
`bmw_show_backup`, `bmw_restore_backup`, `bmw_note_fix`,
`bmw_find_job`, `bmw_index_jobs`, `bmw_profile_read`, `bmw_profile_add`, `bmw_health_check`, `bmw_health_suggest`,
`bmw_health_add`, `bmw_health_remove`, `bmw_set_value_source`, `bmw_coding_setup`, `bmw_coding_read`, `bmw_coding_features`,
`bmw_coding_set`, `bmw_coding_write_bits`, `bmw_coding_compare`, `bmw_coding_snapshots`, `bmw_coding_learn`,
`bmw_coding_verify_feature`, `bmw_coding_clone` (38 in total).

Fault loop: `bmw_fault_scan` → Claude explains causes, using confirmed fixes from the vault car note →
`bmw_clear_faults` with `recheckSeconds` → see which faults come back → `bmw_note_fix` once a fix is confirmed.

## First real session (read-only)

1. Copy the E39 SGBD files to `C:\EDIABAS\Ecu`, switch `backend` to `ediabas`, ignition on.
2. `bmw_status`, then `bmw_identify` (all modules): checks the module list in `bmw-mcp.json` against the real car.
   Try the cable's 7/8 switch both ways if modules are missing.
3. Set up the car as described under "Setting up a real car" (voltage and rpm sources first).
4. `bmw_health_check` and `bmw_fault_scan`.

## Layout

| Path | What |
|---|---|
| `src/BmwMcp.Core` | job classifier, safety gate, modes, backups, link monitor, fault scanner, live logger, mock E39 |
| `src/BmwMcp.Ediabas` | EdiabasLib backend |
| `src/BmwMcp.Server` | MCP server (`bmw-mcp.exe`, stdio) |
| `src/BmwMcp.Relay` | Deep OBD adapter emulator, K-line driver, simulated E39 UART (shared with the phone app) |
| `src/BmwMcp.RelayHost` | `bmw-relay.exe` for PCs |
| `src/BmwMcp.RelayApp` | Android relay app (.NET for Android, own FT232R USB driver) |
| `src/EdiabasLib` | builds EdiabasLib from `vendor/` for .NET 10 |
| `docs/deepobd-protocol.md` | the adapter protocol, from EdiabasLib's source |

## Licences

EdiabasLib is GPL-3.0; this project builds on it and is meant for private use. BMW EDIABAS, NCS Expert, INPA and the
SGBD/NCS data files are BMW's proprietary software and are not included.
