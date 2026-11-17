# Deep OBD adapter protocol (EdiabasLib `DEEPOBDWIFI`) – emulator specification

Scope: the byte protocol between EdiabasLib (`EdInterfaceObd` with `ObdComPort=DEEPOBDWIFI...`) and a
Deep OBD WiFi adapter (ELM327 hardware with the Deep OBD PIC18F25K80 replacement firmware behind an
ESP8266 TCP-to-UART bridge), restricted to what an emulator needs for an E39 on K-line
(DS2 9600 8E1, KWP2000/BMW-FAST 10400 8N1 with fast init, 5-baud init modules).

Legend: **[R]** read directly in the source, **[I]** inferred, **[?]** could not be determined.
Everything without a tag is [R].

Source abbreviations (all under `vendor/ediabaslib/`):

| Tag | File |
| --- | --- |
| `FW` | `EdiabasLib/CanAdapterElm/CanAdapterElm.X/main.c` (adapter firmware, authoritative) |
| `CAC` | `EdiabasLib/EdiabasLib/EdCustomAdapterCommon.cs` |
| `WIFI` | `EdiabasLib/EdiabasLib/EdCustomWiFiInterface.cs` |
| `OBD` | `EdiabasLib/EdiabasLib/EdInterfaceObd.cs` |
| `BASE` | `EdiabasLib/EdiabasLib/EdInterfaceBase.cs` |
| `SX` | `EdiabasLib/EdiabasLib/StreamExtension.cs` |
| `ESW` | `EdiabasLib/EdiabasLib/EscapeStreamWriter.cs` |

Line numbers are those shown by a normal editor (1-based).

---

## 0. Architecture in one paragraph

The TCP byte stream is exactly the PIC's 115200 Bd UART stream (the ESP8266 is a transparent bridge
**[I]**, FW UART setup `FW:3755-3776`). The PIC parses every incoming frame by length and an additive
checksum (`FW:4062-4225`); a frame that does not parse is dropped silently. There are three frame
families, distinguished by the first byte:

| First byte | Family | Handled by |
| --- | --- | --- |
| `0x00` | "special mode" adapter telegram: K-line (type `0x00`/`0x02`) or CAN (type `0x01`/`0x03`) | `FW:1434-1619` |
| other, with byte1 = byte2 = `0xF1` | internal command to the adapter itself (identification, config) | `FW:2282-2478` |
| `0x81 0x00 0x00 cfg cs` (5 bytes) | legacy CAN-mode write | `FW:2266-2280` |
| other | plain BMW-FAST telegram (115200 K-line or D-CAN, depending on CAN mode) | `FW:1620-1680` |

K-line data the adapter receives from the ECU is **streamed back raw, byte by byte, with no framing,
no length interpretation and no checksum** (`FW:1162-1362`). EdiabasLib alone decides when a response
telegram is complete.

---

## 1. TCP connection

### 1.1 Port string

`WIFI:34-42`, parsing `WIFI:88-165`.

| Constant | Value |
| --- | --- |
| `PortId` | `"DEEPOBDWIFI"` (prefix match, case-insensitive, `WIFI:88`; `OBD:1463`) |
| `RawTag` | `"RAW"` (must be the last `:` element, **case-sensitive** ordinal compare, `WIFI:138`) |
| `AdapterIp` default | `192.168.0.10` |
| `AdapterPort` default | `35000` |
| `AdapterIpEspLink` / `AdapterPortEspLink` | `192.168.4.1` / `23` |
| `ConnectTimeout` | 5000 ms (`WIFI:42`) |
| `TcpReadTimeoutOffset` | 1000 ms (`WIFI:40`) |
| `EchoTimeout` (raw path) | 1000 ms (`WIFI:41`) |

Grammar: `DEEPOBDWIFI[:<ipv4>[:<port>]][:RAW]`.

* `DEEPOBDWIFI` alone: 192.168.0.10:35000; on Windows, if an *up* Wireless80211 NIC has DHCP server
  192.168.4.1 it switches to 192.168.4.1:23 (`WIFI:223-253`).
* `DEEPOBDWIFI:<ip>`: port 35000, except ip == `192.168.4.1` → port 23 (`WIFI:145-153`).
* `DEEPOBDWIFI:<ip>:<port>`: explicit port (`WIFI:155-163`).
* The IP goes through `IPAddress.Parse` (`WIFI:256`): numeric IPv4/IPv6 only, no host names.
* `RAW`: `RawMode = true` → no identification, no adapter telegrams; everything is sent as-is and an
  echo is expected (`WIFI:264`, `CAC:966-1016`). Not useful for K-line; do not use for the emulator.

For the emulator use **`DEEPOBDWIFI:127.0.0.1:35000`**.

### 1.2 Socket options, keep-alive, disconnect

* `TcpClientWithTimeout(..., ConnectTimeout, noDelay: true)` (`WIFI:259`): Nagle disabled
  (`TcpClientWithTimeout.cs:73`). No TCP keep-alive, no read/write timeouts set on the socket.
* EdiabasLib sends **no application keep-alive**. The only unsolicited traffic is the periodic
  voltage poll (§2.4) and protocol idle telegrams (e.g. KWP2000 tester present, §4.5).
* If already connected to the same port string, `InterfaceConnect` returns immediately without
  re-identification (`WIFI:77-86`). The interface state is `static` → one connection per process.
* `InterfaceDisconnect` keeps the socket open if config `ObdKeepConnectionOpen` != 0 (`WIFI:304-320`).

### 1.3 Reconnect

* `ReconnectRequired` is set on any stream exception (`CAC:828-832`, `CAC:1031-1035`, `CAC:1106-1110`)
  and on a missing/wrong echo in the raw BMW-FAST path (`echoFailureReconnect = true`, `WIFI:44`,
  `CAC:995-1015`).
* The next `InterfaceSendData`/`InterfaceSendPulse` closes the socket and reconnects
  (`WIFI:489-512`, `WIFI:534-544`; send is retried once). A reconnect **skips the escape test**
  (§2.1) but repeats the full identification (§2.2).
* → The emulator must accept a new TCP connection at any time and reset per-connection state.

### 1.4 Read path and timeouts (important for the emulator's TCP writes)

Receive call chain: `OBD.ReceiveData` adds `AddRecTimeout` = 20 ms (`OBD:158`, `OBD:3389-3390`)
→ `CAC.InterfaceReceiveData` adds `_readTimeoutOffsetLong` = 1000 ms (WiFi passes
`readTimeoutOffsetShort = -1`, so the long offset is always used, `CAC:1042-1053`, `WIFI:44`)
→ `WIFI.ReceiveData` (`WIFI:568-619`).

Effective timeouts seen by the emulator:

| Wait | Value |
| --- | --- |
| first byte of a requested chunk | protocol timeout (e.g. `ParTimeoutStd`) + 1020 ms |
| remaining bytes of the chunk | `ParTimeoutTelEnd` + 1020 ms |
| identification / escape test replies | 1000 ms after the last received byte (`CAC:786`, `WIFI:747`) |
| echo in raw BMW-FAST path | 1000 + 1000 ms (`CAC:995`) |

`WIFI.ReceiveData` reads the first byte, then the rest of the chunk with **one**
`ReadBytesAsync` call. On Windows (`!ANDROID`) that is a single `NetworkStream.Read`
(`SX:90-97`), which returns whatever is available; if fewer bytes than requested arrive in that
read, the receive fails (`WIFI:610-617`). On Android it loops until complete (`SX:99-175`).

**Emulator rule [I]:** write each ECU telegram (and each identification echo+reply) to the socket in
a single `send()` so that it arrives as one segment. EdiabasLib requests chunks of: DS2 header
(2 bytes) then the rest; KWP header (4 bytes) [+2 length bytes] then the rest
(§4.6). A telegram split across TCP writes can fail on a Windows host.

Before every data telegram EdiabasLib discards all pending input (`OBD:3328-3334`,
`WIFI:621-631`), so stale bytes are harmless.

---

## 2. Connect-time handshake (escape test, identification)

All internal commands use BMW-FAST framing: `[0x80|len] [0xF1] [0xF1] [cmd ...] [cs]`,
`cs` = 8-bit sum of all preceding bytes (`CAC:522-530`, `FW:1367-1375`). The PIC treats any
standard-mode frame with byte1 = byte2 = `0xF1` as internal (`FW:2282`).

**Every internal command is answered with an exact echo of the request first, then the reply frame**
(`FW:2285` echo, then the per-command `uart_send`). An unknown `F1 F1` command gets the echo only
(`FW:2477`). EdiabasLib verifies the echo byte-for-byte and the reply checksum
(`CAC:738-755`, `WIFI:725-744`).

### 2.1 Escape test (first connect only, not on reconnect)

`WIFI:264-274`, `WIFI:667-782`. Sent with raw `TcpStream.Write` (never escaped).

| # | Request | Expected reply (after echo) | On timeout |
| --- | --- | --- | --- |
| 0 | `82 F1 F1 82 01 E7` (read CAN mode; bit 7 of byte 3 = read) | `82 F1 F1 82 <can_mode> cs` | connect fails |
| 1 | `82 F1 F1 82 00 E6` (same, with a `00` byte) | `82 F1 F1 82 <can_mode> cs` | `WriteEscapeRequired = true` |

FW handler: `FW:2314-2327` (`(byte3 & 0x7F) == 0x02`, write only if bit 7 clear). Only echo and
checksum are checked; `<can_mode>` is free. Firmware values (`FW:233-236`): `0x00` K-line only,
`0x01` CAN 500k, `0x09` CAN 100k, `0xFF` auto (factory default, `FW:2172-2177`). Recommend
`0x00` for the emulator [I]. Purpose: detect a bridge that swallows `0x00` bytes. A TCP emulator is
8-bit clean → test 1 succeeds → no escaping.

### 2.2 Identification (`UpdateAdapterInfo(true)`)

`WIFI:276-282` → `CAC:610-853`. Order is fixed (`CAC:645-704`); each request is preceded by an
input discard (`CAC:717`).

| Step | Request | Reply (after echo) | Reply layout / parsing | Failure behaviour |
| --- | --- | --- | --- | --- |
| 0 ignition | `82 F1 F1 FE FE 60` | `82 F1 F1 FE ss cs` (6 B) | `ss = 0x80 \| (ign ? 1 : 0)` (`FW:2464-2471`; bit 7 = "invalid mark"). Stored as `IgnitionStatus`, only logged (`CAC:759`) | no reply: `AdapterType=0`, **connect fails** (`CAC:801-803`) |
| 1 escape mode | `84 F1 F1 06 mm cc kk cs` with `mm = mode^0x55`, `cc = 0xFF^0x55 = AA`, `kk = 0x80^0x55 = D5`; normally `84 F1 F1 06 55 AA D5 40` | same 8-byte layout reporting the active mode | `mode` bit0 `EscapeConfRead`(adapter→PC escaping), bit1 `EscapeConfWrite`(PC→adapter) (`CAC:44-48`, `FW:2388-2418`) | no reply but echo ok: escape off, continue (`CAC:805-809`) |
| 2 firmware | `82 F1 F1 FD FD 5E` | `85 F1 F1 FD TH TL VH VL cs` (9 B) | `AdapterType = TH<<8\|TL`, `AdapterVersion = VH<<8\|VL` (`CAC:771-772`, `FW:2452-2463`) | connect fails |
| 3 serial (only if type ≥ 2) | `82 F1 F1 FB FB 5A` | `89 F1 F1 FB s0..s7 cs` (13 B) | 8-byte serial = PIC ID locations (`FW:2430-2442`, `CAC:776`) | connect fails |
| 4 voltage (only if type ≥ 2) | `82 F1 F1 FC FC 5C` | `82 F1 F1 FC vv cs` (6 B) | `vv` = battery voltage × 10 (0.1 V units, `CAC:51`, `FW:2443-2451`) | connect fails |

Any echo mismatch or reply checksum error → connect fails (`CAC:738-755`).

### 2.3 Values that unlock all K-line features

Version gates in EdiabasLib (all `>=` on `AdapterVersion` unless noted):

| Gate | Needed for | Ref |
| --- | --- | --- |
| type ≥ `0x0002` | any adapter telegram, serial + voltage queries, KWP interbyte rule | `CAC:213`, `CAC:688`, `CAC:697` |
| ver ≥ `0x0003` | K-line data telegrams | `CAC:213` |
| ver ≥ `0x0007` | pulse telegrams (5-baud) | `CAC:304` |
| ver ≥ `0x0008` | telegram type `0x02`, adapter-side baud reply, auto KWP1281 | `CAC:239`, `CAC:336`, `CAC:886` |
| ver ≥ `0x0009` | ISO-TP (CAN, VAG) | `CAC:416` |
| ver ≥ `0x000A` | clamp status query `FA` | `CAC:975` |
| ver ≥ `0x000B` | KWP interbyte time honoured (else forced 0) | `CAC:269` |
| ver ≥ `0x000C` | BMW-FAST long (2-byte length) telegrams | `CAC:984` |
| ver ≥ `0x000D` (and type ≥ 2) | `MinBaudRate` 980 instead of 4000 | `CAC:140-151` |

**Report `AdapterType = 0x0010`, `AdapterVersion = 0x000F`.** `0x000F` is the current firmware
version (`FW:92`). `0x0010` is the firmware build for "ELM327 Wifi v1.5 Mini ESP8266ex"
(`FW:170-173`); EdiabasLib only checks type ≥ 2, so any value ≥ 2 works [I: choosing 0x10 is
cosmetic]. Reply: `85 F1 F1 FD 00 10 00 0F 83`.

### 2.4 Serial-number blacklist

`CAC:153` `public static List<byte[]> AdapterBlackList` is checked before every data send
(`CAC:943-950`, exact 8-byte match, `CAC:532-547`). **Nothing in the vendored tree assigns it**
(grep over `vendor/ediabaslib` finds only the declaration and the check) → it is `null` in plain
EdiabasLib and no serial is blacklisted. The host application (Deep OBD app) may set it at
runtime **[?]**; the list content is not in the source. Any 8 bytes work, e.g. `"EMUL0001"`.

### 2.5 Polls that can arrive later

* **Voltage re-poll:** before any data/pulse telegram, if someone read `AdapterVoltage`, the
  current protocol is not `Kwp`, and ≥ 10 s passed, EdiabasLib re-sends only step 4
  (`82 F1 F1 FC FC 5C`) (`CAC:612-628`, `CAC:52`). Can appear between any two data telegrams.
* **Clamp (ignition) query:** `IgnitionVoltage` sends the internal BMW-FAST telegram
  `82 F1 F1 FA FA 58` through the raw 115200 path when no concept is active or BMW-FAST is active
  (`OBD:1150-1206`). For DS2/KWP2000/concept 2/3 the value comes from DSR instead (WiFi DSR is
  constant `true`, `WIFI:399-407`). Reply: echo + `83 F1 F1 FA bb cc cs` with
  `bb = (can_enabled ? 1 : 0) | (clamp_valid ? 2 : 0)`, `cc` = clamp status (`FW:2419-2429`).
  K-line emulator: `83 F1 F1 FA 00 00 5F` → EdiabasLib treats `(bb & 3) != 3` as "K-line, ignition
  on" (`OBD:1206-1220`).
* `UBatt`/`State` from the IFH come from DSR (constant 12000 mV / on), not from the adapter
  (`OBD:1113-1131`).

---

## 3. PC → adapter K-line telegram

### 3.1 Layout

Built by `CAC.CreateAdapterTelegram` (`CAC:210-298`) and `CreatePulseTelegram` (`CAC:300-394`);
parsed by `FW:1437-1470` (type 0) and `FW:1524-1563` (type 2), framed by `FW:4084-4135`.
With version ≥ 8 EdiabasLib always uses **type `0x02`**.

Type `0x02` (11 bytes overhead):

| Offset | Field | Notes |
| --- | --- | --- |
| 0 | `0x00` | special-mode header |
| 1 | `0x02` | telegram type: K-line 2 |
| 2-3 | baud/2, big-endian | `0x0000` = BMW-FAST 115200 (`CAC:246-249`), `0x0001` = auto-baud (value 2 = `BaudAuto`, `BASE:44`), else baud>>1; valid 980..25000 (`FW:177-178`, `FW:1538-1541`) |
| 4 | flags1 | §3.2 |
| 5 | flags2 | bit0 `KLINEF2_KWP1281_DETECT` |
| 6 | interbyte time [ms] | gap the adapter inserts before every byte after the first (`FW:850-861`) |
| 7 | KWP1281 timeout [ms] | EdiabasLib always `KWP1281_TIMEOUT` = 60 = `0x3C` (`CAC:41`) |
| 8-9 | payload length, big-endian | |
| 10.. | payload | the complete ECU telegram incl. its own checksum (DS2 XOR / KWP sum) |
| last | checksum | 8-bit sum of bytes 0..n-1 (`CAC:295`) |

Type `0x00` (old firmware < 0x0008, 9 bytes overhead): `00 00 bh bl flags1 interbyte lenH lenL
payload cs` (`CAC:279-286`, `FW:1437-1470`). Not produced when version ≥ 8, but the emulator may
accept it.

Firmware receive limits: `rec_buffer` is 275 bytes (`FW:345`), frame longer → dropped
(`FW:4202-4206`) → max payload 264 bytes for type 2 [R-derived]. Inter-byte gap on the PIC UART
must be < 1 ms (Timer1 reload `FW:204`, timeout `FW:4272-4308`) or the frame is discarded. Over TCP
this only matters as "a frame may arrive in pieces"; the emulator should reassemble by length [I].

### 3.2 flags1 / flags2

| Bit | Name | Value | Set by EdiabasLib when | FW effect |
| --- | --- | --- | --- | --- |
| 0-2 | `KLINEF1_PARITY_*` | `0` none, `1` even, `2` odd, `3` mark, `4` space | from `CurrentParity` (`CAC:549-575`) | parity bit on TX (`FW:905-986`); RX skips (does not check) the parity bit (`FW:1331-1335`) |
| 3 | `KLINEF1_USE_LLINE` | `0x08` | `setDtr == false` (`CAC:253-256`, `CAC:350-353`), or `bothLines` | output on L-line; without `USE_KLINE` **only** L-line (`FW:738-751`) |
| 4 | `KLINEF1_SEND_PULSE` | `0x10` | pulse telegrams | payload is a bit pattern, §3.4 |
| 5 | `KLINEF1_NO_ECHO` | `0x20` | **always** for K-line and pulse telegrams (`CAC:245`, `CAC:345`) | suppresses echo of the payload (`FW:3884-3887`) |
| 6 | `KLINEF1_FAST_INIT` | `0x40` | the telegram following a fast-init request (`CAC:258-261`) | 25 ms low + 25 ms high before the bytes (`FW:815-845`) |
| 7 | `KLINEF1_USE_KLINE` | `0x80` | pulse with `bothLines` (`CAC:346-349`) | output on K and L |
| f2 bit0 | `KLINEF2_KWP1281_DETECT` | `0x01` | `CurrentProtocol == Kwp` (5-baud concepts) (`CAC:266-268`) | enables adapter-side KWP1281 handling after key bytes (`FW:1268`) |

Which line is used (`FW:738-751`): `use_kline = USE_KLINE || !USE_LLINE`; `use_lline = USE_LLINE`.

`setDtr` per concept (`OBD:561-845`, `HasAdapterEcho` is `false` for WiFi, `WIFI:441-444`):

| Concept | `ParSendSetDtr` | Line for data |
| --- | --- | --- |
| 0x0006 DS2 | `!HasAdapterEcho` = true (`OBD:702-705`) | K |
| 0x0005 DS1, 0x0001 concept 1 | false (`OBD:590`, `OBD:701`) | L only |
| 0x010C KWP2000 BMW, 0x010D KWP2000*, 0x010F BMW-FAST | true | K |
| 0x0002 / 0x0003 (5-baud wake pulses) | `SendWakeAddress5Baud(addr, 10)` → setDtr false, bothLines false (`OBD:3561-3564`) | L only |
| FinishConcept3 stop byte | false (`OBD:5907`) | L only |

[I] On an E39 K+DCAN cable with pins 7+8 bridged there is only one physical K-line; the emulator
should drive that line for both "K" and "L" requests.

### 3.3 Checksums

* Adapter frame and internal commands: 8-bit additive sum (`CAC:522-530`, `FW:1367-1375`; FW verifies
  it while receiving, `FW:4207-4213`, and **drops bad frames silently**).
* Payload checksums are the protocol's own and are computed by EdiabasLib before wrapping:
  DS2 / KWP2000* = XOR (`OBD:4984-4992`, `OBD:4874-4878`, `OBD:4770-4773`), KWP2000 / BMW-FAST = sum
  (`OBD:4119-4124`). The adapter never touches them.

### 3.4 Pulse telegram payload (`KLINEF1_SEND_PULSE`)

`CAC:300-394`, `FW:752-811`. Payload (length = `nbytes + 3`):

| Payload byte | Meaning |
| --- | --- |
| 0 | pulse (bit) width [ms] |
| 1 | number of bits `n` (0..64) |
| 2..2+nbytes-1 | bit pattern, little-endian, LSB first; bit = 1 → line recessive/high, 0 → dominant/low |
| last | W4 auto key-byte response delay [ms], 0 = off (`CAC:391`) |

Use cases:

* **5-baud address** (`OBD:3566-3577`): bits = `(addr << 1) | 0x200`, n = 10, width 200 ms →
  start bit (low), 8 data bits LSB first, stop bit (high), 2000 ms total. PC then sleeps
  `width × n` = 2000 ms (`CAC:1135`).
* **Settings update** (`CAC:1062-1074`): `CreatePulseTelegram(0,0,0,false,false,0)` → payload
  `00 00 00`. Sent before a receive if baud/parity/data bits changed without a send (e.g. concept 3
  switching to even parity). FW: no pulse, but reconfigures UART params and restarts reception.
* **Fast init is never sent as a pulse.** `InterfaceSendPulse(0x02, 2, 25, …)` is recognised by
  `IsFastInit` (`CAC:501-504`) and only sets `FastInit = true`; the next data telegram carries
  `KLINEF1_FAST_INIT` (`CAC:1115-1126`, `CAC:258-261`).

### 3.5 Escape mode (byte stuffing)

Only used if the escape test (§2.1) found that `0x00` bytes are lost. PC→adapter direction
(`EscapeModeWrite`, `ESW:298-336`): each `0x00` or `0xFF` byte is sent as `FF, b ^ 0x80`
(escape code `0xFF`, mask `0x80`, `CAC:46-47`). The FW un-stuffs when `escape_mode_rec`
(`FW:4041-4056`). Adapter→PC stuffing (`escape_mode_send`, `FW:458-474`, `FW:4238-4253`) is never
requested by the WiFi interface (`EscapeModeRead` stays false; the TCP stream is read raw,
`WIFI:568-619`). The escape-config values are XORed with `0x55` so the config telegram itself never
contains `00`/`FF`. FW config rule: if any of the 3 value bytes is `00`, escaping is switched off
(`FW:2392-2398`).

Emulator: implement un-stuffing only if the escape command enables `EscapeConfWrite`; with an 8-bit
clean TCP link it will not be enabled.

---

## 4. Adapter behaviour on the K-line

Main loop: `FW:3848-3926`. For a K-line telegram: optional echo of the payload
(only if `NO_ECHO` clear), then either KWP1281 byte-wise mode (§6.3) or
`kline_send(payload)` followed by `kline_receive(true)` (`FW:3916-3920`).

### 4.1 UART parameters

* 8 data bits always (EdiabasLib's `dataBits` argument is ignored by `CAC`, `CAC:855-864`).
* Parity per flags1 bits 0-2; FW transmits **2 stop bits** (`FW:987-999`, BMW-FAST `FW:712-717`).
  [I] 1 stop bit (8E1 / 8N1) is what the ECUs expect and is fine for an FTDI emulator.
* Baud from bytes 2-3; `kline_baud == 0` → 115200 BMW-FAST bit-bang (`FW:516-525`);
  `kline_baud == 2` → auto-detect (§4.3).
* While the adapter transmits on the K-line its PC UART receiver is **disabled** (`FW:678`, `FW:731`)
  → bytes the PC sends meanwhile are lost (EdiabasLib never does this in normal operation).

### 4.2 Fast init (`KLINEF1_FAST_INIT`)

`FW:815-845`: drive selected line(s) low 25 ms, release (high) 25 ms, then immediately send the
first byte. No idle-time (W5/TIdle) wait in the adapter; EdiabasLib waits `ParTimeoutStd` since the
last communication before the wake-up (`OBD:4692-4695`). Fast init is only used by concept 0x010C
KWP2000 BMW (`OBD:4696-4704`); BMW-FAST 0x010F sends no wake-up at all.

### 4.3 5-baud init

1. Pulse telegram (§3.4) → bit pattern on the selected line (`FW:752-811`); the W4 delay from the
   last payload byte is stored as `kline_auto_delay` (`FW:759-762`).
2. `kline_receive(true)` → `kline_baud_detect()` (`FW:554-663`), **only if baud field = auto (2)**:
   * waits up to ~60 s (TMR0 overflow count > 16, `FW:585-596`) or until a new PC frame arrives;
   * measures the ECU sync byte `0x55` (start bit to stop bit = 9 bit times, 2 µs timer, `FW:598-635`);
   * replies to the PC with **2 bytes: detected baud / 2, big-endian** (`FW:644-646`), e.g.
     `14 50` for 10400, `12 C0` for 9600; `00 00` if outside 980..25000. The `0x55` itself is **not**
     forwarded.
   * if `kline_auto_delay > 0`: arms auto response for the 2nd following byte (`FW:652-655`).
3. Key bytes KB1, KB2 are forwarded raw. After KB2 the adapter waits `kline_auto_delay` ms (W4) and
   sends **~KB2** on the K-line (flags reduced to parity + NO_ECHO → K-line only, `FW:1261-1288`).
   This inverted byte is not reported to the PC. If flags2 has `KWP1281_DETECT` and KB2 != `0x8F`,
   the adapter switches into KWP1281 mode (`FW:1268`, §6.3).
4. Everything the ECU sends next (e.g. `~address` for KWP2000, or KWP1281 blocks) is streamed raw.

If the baud field is a fixed rate (concept 3 uses 9600, not auto), detection is skipped, the auto
key-byte response is **not** armed (`kline_auto_response = 0`, `FW:556-560`) even when a W4 delay
was given, and all bytes including `0x55` are forwarded raw.

EdiabasLib side (with `HasAutoBaudRate = true`, `WIFI:451-454`):

| Concept | Config before pulse | After pulse PC reads | Key-byte response by |
| --- | --- | --- | --- |
| 0x0002 ISO9141/KWP1281 (`OBD:4994-5181`) | `Kwp`, `BaudAuto`, interbyte 0 | 2 B baud/2 (timeout `ParTimeoutStd`), then 2 key bytes (500 ms), sleep 40 ms | adapter (W4 = 10 ms) |
| 0x0003 (`OBD:5623-5807`) | `Uart`, 9600 none | 1 B must be `0x55`, then 3 key bytes (200 ms), then switches to 9600 even → settings-update pulse; then receives blocks only (20 ms byte gap ends a block) | nobody (adapter auto response not armed) |
| 0x0000 EDIC KWP2000 5-baud (`OBD:3773-4054`) | only reachable in EDIC simulation (`OBD:497-503`) – not used for BMW | | |

### 4.4 Data bytes, interbyte delay

`FW:846-1000`: bytes are bit-banged at the configured baud; if interbyte ≠ 0, `interbyte` ms are
inserted before every byte except the first. Interbyte time sources: DS2 `CommParameter[8]` if
present (`OBD:697-700`), KWP2000 BMW/KWP2000* `CommParameter[5]` (`OBD:738`, `OBD:794`), forced 0 for
5-baud concepts (`OBD:5024-5032`, `OBD:5645-5653`).

### 4.5 Echo of transmitted K-line bytes

The adapter does **not** read back its own K-line transmission: reception (bit-bang on `KLINE_IN`)
starts only after `kline_send` returns (`FW:3918-3919`). Nothing of the request appears on the PC
side when `NO_ECHO` is set (always, from EdiabasLib).
[I] An FTDI K+DCAN cable *does* loop the K-line TX back to RX; the emulator must strip exactly the
bytes it just transmitted before forwarding ECU data.

### 4.6 Receiving the ECU response – who decides completeness

The adapter does not. After sending, `kline_receive` (`FW:1148-1362`) forwards every received byte
immediately to the PC and keeps receiving until a **new PC frame starts** (`PIR1bits.RCIF`,
`FW:1173-1177`) or ~60 s without traffic (`FW:1178-1187`). Multiple ECU telegrams (e.g.
`7F xx 78` "response pending" followed by the final answer, or unsolicited concept-3 blocks) simply
continue to stream.

EdiabasLib's completeness rules (what the emulator's ECU side must deliver):

| Protocol | Chunks requested | Length rule | Checksum | Ref |
| --- | --- | --- | --- | --- |
| DS2 / DS1 (CommAnswerLen = {-1,0}) | header = 2 bytes (timeout `ParTimeoutStd`), then `len - 2` (timeout `ParTimeoutTelEnd`) | `len = byte[1]` = total length incl. address, length and XOR byte | XOR of all but last | `OBD:4914-4950`, `OBD:4969-4982`, `OBD:687` |
| concept 1 ({-2,0}) | header 3 bytes | `len = byte[2]` | XOR | `OBD:580` |
| KWP2000 / BMW-FAST (0x010C, 0x010F) | 4 header bytes; byte0 must match `(b0 & 0xC0) == 0x80`; if `(b0 & 0x3F)==0 && b3==0` 2 more bytes; then rest + checksum | `b0 & 0x3F` = data length (`+3` header); 0 → length in `b3` (`+4`); `b3 == 0` → 16-bit length in `b4..b5` (`+6`) | sum | `OBD:4159-4209`, `BASE:881-905` |
| KWP2000* (0x010D) | 4 header bytes, then `b3` bytes + 1 | `len = b3 + 4` (+1 XOR) | XOR | `OBD:4809-4836`, `OBD:4861-4865` |
| concept 3 | 1 byte (`ParTimeoutStd`), then byte-by-byte with 20 ms gap timeout | gap > 20+1020 ms ends block [!] | XOR | `OBD:5750-5791` |

Response-pending handling: KWP2000/BMW-FAST and KWP2000* loop while the response is
`7F <sid> 78` (data length 3), using `ParTimeoutNr78` for the next header and `ParRetryNr78`
retries (`OBD:4246-4258`, `OBD:4840-4852`, `OBD:3719-3750`). NR `0x21`/`0x23` cause a resend after
`ParRequestTimeNr21/23` if configured (`OBD:4218-4244`). DS2 has no pending mechanism.

[!] Concept 3 on WiFi: the 20 ms inter-byte timeout becomes 20 + 20 + 1000 ms through the WiFi
offsets (§1.4), so a block is only considered finished after ~1 s of silence, unless
`CommAnswerLen[0] = 52` fixed length is used (`HasPreciseTimeout` is false for WiFi, `WIFI:446-449`,
`OBD:5763-5769`; concept 3 sets `CommAnswerLen = {52,0}`, `OBD:652`) [R-derived].

### 4.7 Idle traffic generated by EdiabasLib

* KWP2000 BMW (0x010C): tester-present telegram every `ParTesterPresentTime` ms from
  `CommParameter[8..20]` (`OBD:4725-4750`), sent as a normal data telegram.
* Concept 3: `IdleConcept3` keeps receiving blocks (`OBD:5809-5857`) — no PC→adapter traffic.
* Concept 2/KWP1281: ACK block every 500 ms (`OBD:5183-5219`).
* DS2: none (frequent mode just repeats the user telegram, `OBD:4958-4966`).

---

## 5. Adapter → PC framing summary

| PC sent | Adapter replies |
| --- | --- |
| Internal `xx F1 F1 cmd … cs` | **echo of the full frame**, then reply frame (§2) |
| `81 00 00 cfg cs` | echo, then `81 00 00 ~can_mode cs` (`FW:2266-2280`) |
| K-line telegram, `NO_ECHO` set (always from EdiabasLib) | nothing, then raw ECU bytes as they arrive (and 2-byte baud/2 after an auto-baud 5-baud pulse) |
| K-line telegram, `NO_ECHO` clear | echo of the **payload only** (not the adapter header), then raw ECU bytes (`FW:3884-3887`) |
| Plain BMW-FAST telegram (no `00` header, not `F1 F1`) with CAN disabled | `reset_comm_states()` clears flags (`FW:1673`, `FW:2136-2137`) → echo of the full telegram, then transmission on K-line at 115200 8N2, then raw received bytes |
| Bad checksum / malformed / oversize frame | nothing (silently dropped, `FW:4158-4161`, `FW:4202-4213`) |

EdiabasLib expectations:

* DS2/KWP/5-baud K-line telegrams: **no echo** (`HasAdapterEcho == false` → echo removal skipped,
  `OBD:4137`, `OBD:4787`, `OBD:4891`).
* Raw/115200 path (BMW-FAST at 115200 incl. clamp query): exact echo of the telegram within
  2000 ms, else `ReconnectRequired` (`CAC:991-1015`).
* There is **no error/status frame** from the adapter for K-line errors; failures show up only as
  EdiabasLib timeouts (`EDIABAS_IFH_0009` no response, `IFH_0003` send failure) [R-derived from FW:
  no error path writes to the UART].

---

## 6. Special cases

### 6.1 CAN frames (reject cleanly)

* `00 01 …` (CAN telegram 1) and `00 03 …` (CAN telegram 2): TP2.0 / ISO-TP for VAG
  (`CAC:396-499`, `FW:1471-1523`, `FW:1564-1618`). Layout type 3: `00 03 prot baud flags bs st
  txH txL rxH rxL lenH lenL payload cs` (14 B overhead); type 1: `00 01 prot baud flags bs
  interval idle lenH lenL payload cs`. `prot`: 0 BMW, 1 TP2.0, 2 ISO-TP; `baud`: `01` 500k,
  `09` 100k; `flags` always include `CANF_NO_ECHO|CANF_CAN_ERROR` (`0x03`). Never produced for BMW
  concepts. Emulator: validate checksum and ignore → EdiabasLib times out.
* BMW D-CAN (concept 0x0110) is **not** a CAN-type frame: it is a plain BMW-FAST telegram at 115200
  (raw path, `CAC:966-1016`) that the real adapter routes to CAN when CAN is enabled. A K-line-only
  emulator should behave like a real adapter with `can_mode = 0x00`: echo the telegram, then either
  forward on K-line at 115200 or (simplest) send nothing more → EdiabasLib reports "no response"
  without reconnecting. Do **not** omit the echo (that triggers reconnect loops).
* `F1 F1` internal frames are never forwarded to the vehicle.

### 6.2 L-line

L-line is used for DS1/concept 1 data, for the 5-baud wake pulses of concepts 2/3, and for the
concept 3 stop byte (§3.2). See the [I] note on pin 7+8 bridging.

### 6.3 KWP1281 (out of scope for E39, documented for completeness)

With `KWP1281_DETECT` and KB2 != `0x8F`, the adapter (`FW:3888-3915`, `FW:1195-1259`) sends PC
bytes one at a time, waits for the ECU's complement, and while receiving forwards each ECU byte
followed by a status byte (`bit7` = block restarted, `bits0-6` = wait time in 10 ms units) and sends
the complement itself. EdiabasLib only uses this in `Kwp1281AutoMode`, which is assigned solely in
the EDIC KWP2000 path (`OBD:3795`); for BMW concept 2 it stays false and EdiabasLib does manual
byte-wise acks (`OBD:5486-5528`, `OBD:5581-5620`) while the flags it sends still request adapter-side
detection. **[?]** Whether BMW concept 2 actually works through a Deep OBD adapter could not be
determined from source; treat concept 2 as unsupported in the first emulator version and capture a
real adapter trace if an E39 module needs it.

### 6.4 Other internal commands (not used by EdiabasLib, answer or ignore)

`F1 F1` with `cmd & 0x7F`: `00` CAN block size, `01` CAN separation time, `02` CAN mode
(§2.1), `04` BT pin, `05` BT name, `06` escape mode, `FA` clamp, `FB` serial, `FC` voltage,
`FD` type/version, `FE` ignition, `FF FF` reset (no reply, adapter resets) (`FW:2286-2476`).
Bit 7 of `cmd` = read; clear = write (values persist in EEPROM on the real adapter).

---

## 7. Emulator checklist

### 7.1 Minimal behaviour

1. Listen on TCP 127.0.0.1:35000, `TCP_NODELAY`, one client at a time; reset state on (re)connect.
2. Frame parser identical to `FW:4062-4225`: header-based length, additive checksum, drop bad
   frames silently; optional 1 s reassembly timeout [I].
3. Internal `F1 F1` commands: echo + reply for `82`(CAN mode), `06`(escape), `FD`, `FB`, `FC`,
   `FE`, `FA`; echo only for unknown. Report type `0x0010`, version `0x000F`.
4. K-line telegram type `0x02` (and `0x00`): decode baud (0 → 115200, 2 → auto), parity, line
   selection, fast init, interbyte, payload; never echo when `NO_ECHO` is set.
5. Transmit: optional fast init (25/25 ms), payload with interbyte delay; strip the FTDI loop-back
   echo.
6. Receive: forward ECU bytes until the next PC frame arrives; **batch each ECU telegram into one TCP
   write** (flush on inter-byte gap, e.g. ≥ 10-25 ms, or by protocol-aware length) [I].
7. Pulse telegram: bit pattern at the given width; length-0 pulse = only apply UART settings and
   restart receive. Auto-baud: detect 9600/10400 from the sync byte, send `baud/2` (2 bytes BE),
   forward KB1/KB2, after W4 send `~KB2`. [I] With an FTDI, reading at 9600 and classifying like
   `ConvertStdBaudResponse` (`0x55` → 9600, `(b & 0x87) == 0x85` → 10400, `CAC:506-520`) is a
   practical replacement for timing measurement.
8. Plain BMW-FAST frames: echo, then nothing (or K-line 115200). CAN frames: ignore.

### 7.2 Test vectors (checksums computed; ECU payloads are synthetic examples)

Connect handshake (→ = PC to emulator, ← = emulator to PC, `|` separates echo and reply):

| # | → | ← |
| --- | --- | --- |
| 1 | `82 F1 F1 82 01 E7` | `82 F1 F1 82 01 E7` \| `82 F1 F1 82 00 E6` |
| 2 | `82 F1 F1 82 00 E6` | `82 F1 F1 82 00 E6` \| `82 F1 F1 82 00 E6` |
| 3 | `82 F1 F1 FE FE 60` | echo \| `82 F1 F1 FE 81 E3` (ignition on; off = `80 E2`) |
| 4 | `84 F1 F1 06 55 AA D5 40` | echo \| `84 F1 F1 06 55 AA D5 40` |
| 5 | `82 F1 F1 FD FD 5E` | echo \| `85 F1 F1 FD 00 10 00 0F 83` |
| 6 | `82 F1 F1 FB FB 5A` | echo \| `89 F1 F1 FB 45 4D 55 4C 30 30 30 31 5A` ("EMUL0001") |
| 7 | `82 F1 F1 FC FC 5C` | echo \| `82 F1 F1 FC 7C DC` (12.4 V) |
| 8 | `82 F1 F1 FA FA 58` (clamp, when queried) | echo \| `83 F1 F1 FA 00 00 5F` |

On reconnect only rows 3-7 are sent.

Data telegrams:

| Case | → adapter frame | K-line action | ← to PC |
| --- | --- | --- | --- |
| DS2 9600 8E1, DME 0x12 ident `12 04 00 16`, interbyte 0 | `00 02 12 C0 21 00 00 3C 00 04 12 04 00 16 61` | send 4 bytes on K, 8E1 | e.g. `12 05 A0 01 B6` in one write |
| KWP2000 BMW 0x010C start comm with fast init (`81 12 F1 81 05`) | `00 02 14 50 60 00 00 3C 00 05 81 12 F1 81 05 11` | 25 ms low, 25 ms high, 5 bytes 10400 8N1 | e.g. `83 F1 12 C1 EF 8F C5` |
| KWP2000 BMW request `82 12 F1 1A 80 1F` | `00 02 14 50 20 00 00 3C 00 06 82 12 F1 1A 80 1F 06` | 6 bytes | e.g. `83 F1 12 7F 1A 78 97` then later `84 F1 12 5A 80 01 02 64` (two writes) |
| KWP2000* 0x010D 9600 8E1, example `B8 12 F1 02 1A 80 C3` (format byte is SGBD-defined, not checked) | `00 02 12 C0 21 00 00 3C 00 07 B8 12 F1 02 1A 80 C3 52` | 7 bytes | `fmt F1 12 len data… xor` |
| Concept 3 wake, address 0x40 | `00 02 12 C0 38 00 00 3C 00 05 C8 0A 80 02 0A AB` | 10 bits × 200 ms on L (K+L bridged) | raw: `55 KB1 KB2 KB3 …` |
| Concept 3 parity switch (settings update) | `00 02 12 C0 39 00 00 3C 00 03 00 00 00 4C` | none; set 9600 8E1, keep receiving | raw blocks |
| Concept 3 stop byte | `00 02 14 50 28 00 00 3C 00 01 FF CA` | `FF` at 10400 on L | — |
| Concept 2 wake, address 0x40 (auto-baud) | `00 02 00 01 38 01 00 3C 00 05 C8 0A 80 02 0A DB` | 10 bits × 200 ms, detect sync | `14 50` (10400) or `12 C0` (9600), then `KB1 KB2` raw; emulator sends `~KB2` after 10 ms |

Flag byte decoding used above: `0x21` = NO_ECHO|EVEN; `0x20` = NO_ECHO; `0x60` = NO_ECHO|FAST_INIT;
`0x38` = NO_ECHO|SEND_PULSE|USE_LLINE; `0x39` = same + EVEN; `0x28` = NO_ECHO|USE_LLINE.

---

## 8. Open questions

1. **[?]** `AdapterBlackList` contents: set only by the host app at runtime, not in this source tree.
2. **[?]** BMW concept 2 (ISO9141/KWP1281) through the adapter: EdiabasLib manual mode vs the
   adapter's KWP1281 auto mode looks inconsistent (§6.3); needs a real trace.
3. **[I]** ESP8266 TCP segmentation of the PIC's byte stream (when bytes are flushed into TCP
   segments) is not in this source; the "one ECU telegram per TCP write" rule is derived from the
   Windows read path (`SX:90-97`, `WIFI:587-617`).
4. **[?]** `IgnitionStatus` bit 7 ("invalid mark") semantics beyond the firmware comment; EdiabasLib
   only logs the value.
5. **[I]** Mapping "L-line" onto the K+DCAN cable (pin 7+8 bridge) and stop-bit count (FW uses 2) are
   emulator design choices, not protocol facts.
