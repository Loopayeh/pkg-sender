# PS5 Firmware 10+ / 12 / 14.x — PKG Sender Receiver Porting Notes

Technical handoff for an agent working on PS5 firmware 14.x and newer support
in PKG Sender. Everything here is derived from the current code and the
commits that made firmware 10+/12/14.x installs work.

Last updated: 2026-12-30
Current receiver build tag: `20261227-05`
Current PKG Sender version: `v1.3.6` (pre-release)

---

## 1. What the system is

PKG Sender has two halves:

- **PC app** (`library/`, `LoopDPI.Core/`) — Avalonia UI, library scanner,
  local HTTP file server, queue, and the receiver deployer/discovery client.
- **PS5 receiver payload** (`payload/main.c` → `payload/pkg-receiver.elf`) —
  a standalone ELF that runs on the PS5, listens on TCP `12800`, exposes an
  HTTP API + web UI, installs PKG URLs via Sony's `libSceAppInstUtil.sprx`,
  and broadcasts a UDP discovery beacon.

No etaHEN/arsenal dependency. The intended chain is:

```
jailbreak -> kstuff -> pkg-receiver.elf
```

On firmware 14.x the chain is:

```
ElNino -> 14.xx no-TF kstuff build -> wait for "FPKG patch installed successfully"
       -> send pkg-receiver.elf (elfldr :9021 or Payload Manager :8084)
```

On first run the receiver also writes and registers a PS5 home-screen
launcher shortcut (`PKGS12800`, Media category) using the same AppInstUtil
path.

### Key files

| File | Purpose |
| --- | --- |
| `payload/main.c` | Full receiver payload (HTTP server, install worker, auth/ucred, launcher, beacon, web UI) |
| `payload/Makefile` | SDK build rules for `pkg-receiver.elf` and diagnostic `pkg-receiver-diag.elf` |
| `payload/pkg-receiver.elf` | Prebuilt receiver ELF embedded into the PC app and packaged in builds |
| `droid/pkg-receiver.elf` | Second copy used by the Android project (`droid/PkgSender.Droid.csproj` embeds it) |
| `payload/diag.c` | Standalone diagnostic payload for bringing up a new firmware step by step |
| `payload/pkg-receiver-diag.elf` | Prebuilt diagnostic ELF |
| `payload/serve_pkg.py` | Local test PKG HTTP server helper |
| `tests/mock_receiver.py` | Mock receiver for PC-side tests |
| `firmware-test.md` | Firmware test checklist, including 14.x rows with the required kstuff build |
| `LoopDPI.Core/LoopDPI.Core.csproj` | Embeds `..\payload\pkg-receiver.elf` as `PkgSender.pkg-receiver.elf` |
| `LoopDPI.Core/ReceiverDeployer.cs` | Sends the embedded ELF to PS5 via Payload Manager :8084 or elfldr :9021, waits for :12800 |
| `LoopDPI.Core/NetDiscovery.cs` | LAN discovery: UDP beacon :12801 first, TCP sweep fallback |
| `LoopDPI.Core/ConsoleClient.cs` | Receiver/RPI HTTP client (probe, status, install, pull endpoints) |
| `installer.iss`, `Build-Release.bat`, `Build-Release.sh` | Package build scripts; they copy `payload/pkg-receiver.elf` into app builds |

---

## 2. Build requirements (critical for 14.x)

The receiver must be built with the **current `ps5-payload-sdk` toolchain/CRT**.
The old CRT dies silently on 14.10 and some 14.x variants.

`payload/Makefile`:

```make
ifdef PS5_PAYLOAD_SDK
    include $(PS5_PAYLOAD_SDK)/toolchain/prospero.mk
else
    $(error PS5_PAYLOAD_SDK is undefined)
endif

CFLAGS := -Os -Wall -Werror

all: pkg-receiver.elf
$(ELF): main.c
	$(CC) $(CFLAGS) -o $@ $^ -lkernel_sys -lSceNet
	$(STRIP) --strip-all $@

diag: pkg-receiver-diag.elf
$(DIAG_ELF): diag.c
	$(CC) $(CFLAGS) -o $@ $^ -lkernel_sys -lSceNet
	$(STRIP) --strip-all $@
```

Build commands:

```sh
cd payload
make PS5_PAYLOAD_SDK=/path/to/ps5-payload-sdk          # full receiver
make PS5_PAYLOAD_SDK=/path/to/ps5-payload-sdk diag     # diagnostic ELF
make PS5_PAYLOAD_SDK=/path/to/ps5-payload-sdk clean
```

`make TEST_ONLY=1` produces `pkg-receiver-testonly.elf`: beacon, `/api`,
`/api/status`, `/api/version` stay alive, but every install/file route is
refused. Use it only for discovery testing.

### Rebuild checklist after changing `payload/main.c`

1. Build `payload/pkg-receiver.elf`.
2. Copy the new ELF over `payload/pkg-receiver.elf`.
3. Copy the same ELF over `droid/pkg-receiver.elf`.
4. Rebuild the PC app so `LoopDPI.Core.csproj` embeds the new ELF.
5. Rebuild the Setup/portable/Linux packages. The ELF is shipped inside the
   app and every build; there is **no standalone ELF release asset** (do not
   re-add one unless explicitly requested).
6. Bump `RECEIVER_BUILD` in `payload/main.c` whenever behavior changes.
7. Update `firmware-test.md` and `README.md` firmware notes if the supported
   firmware chain changes.

### Build detection probe contract

`ConsoleClient.IsOnlineAsync` and `ReceiverDeployer.IsReceiverUpAsync`
consider a receiver online only if:

```
GET http://<ip>:12800/api
```

returns a body containing both `Unsupported method` and `fail`. The receiver
answers exactly:

```json
{"status":"fail","error":"Unsupported method: use POST /api/install"}
```

Do not change that response wording without updating the PC-side probe
(`ConsoleClient.cs`, `ReceiverDeployer.cs`, `NetDiscovery.cs`).

---

## 3. Firmware detection

`detect_firmware_major()` in `payload/main.c` is **BCD-first**:

1. Try `kernel_get_fw_version()` from the SDK.
   - High byte is BCD major: `0x14` → 14, `0x13` → 13.
   - Next byte is BCD minor: `0x42` → 42, `0x00` → 00.
   - Example: `0x14420000` → `14.42`; `0x14000000` → `14.00`.
   - Stored as `g_fw_str` like `"14.42"`; returns major `int`.
2. Fallback: `sysctlbyname("kern.version", ...)`.
   - Look for `releases/NN.NN` first.
   - Else parse the `NN.NN` token after `FreeBSD `.
3. Store raw `kern.version` text in `g_fw_text`, code in `g_fw_code`.

Globals are exposed through `GET /api/version`:

```json
{
  "build": "20261227-05",
  "fw": 14,
  "fw_str": "14.42",
  "fw_code": "0x14420000",
  "kern": "...",
  "auth_before": "0x...",
  "auth_after": "0x...",
  "auth_mode": "default",
  "auth_switched": 0,
  "caps_switched": 0,
  "attrs_switched": 0,
  "init_rc": -999,
  "installer_ready": 0,
  "last_install_rc": -999
}
```

`auth_switched` / `caps_switched` / `attrs_switched` are tri-state:
`0` not needed, `1` succeeded, `-1` failed.

`auth_mode` values: `default`, `system-temp`, `shellcore-temp`, `debug-temp`.

---

## 4. ucred elevation model for firmware >= 10 — the core of the port

On firmware 10+, Sony's AppInstUtil requires elevated credentials:
SYSTEM authid, full SCE capabilities, and attrs bit `0x80`. Under the default
WebKit/elfldr identity, initialize/install either wedges or fails preflight
with `0x80B22404` / `0x80B2116F`.

### Constants

```c
#define AUTHID_SYSTEM    0x4801000000000013ULL
#define AUTHID_SHELLCORE 0x3800000000000010ULL
#define AUTHID_DEBUG     0x4800000000010003ULL
```

### Per-call elevation only — never stay elevated

At startup, `prepare_installer_identity()` only:
- detects firmware,
- snapshots `kernel_get_ucred_authid(getpid())` into `g_orig_authid`,
- snapshots caps (`kernel_get_ucred_caps`, 16 bytes) and attrs
  (`kernel_get_ucred_attrs`, 32 bytes),
- keeps the receiver idle on its loader identity.

**Why**: leaving the receiver permanently on SYSTEM/caps/attrs made games
hang at launch until the console was restarted, observed on firmware 12.xx.
The receiver must stay on the startup identity while idle.

Elevation is applied **only around AppInstUtil calls**, under `g_inst_lock`:
- `sceAppInstUtilInitialize` (inside `installer_init`)
- `sceAppInstUtilInstallByPackage` (inside `installer_install`)
- `sceAppInstUtilAppInstallTitleDir` (launcher registration)

`elevate_begin(why)` order:

1. Skip entirely when `g_fw_major < 10`.
2. Require `g_orig_authid != 0`.
3. `kernel_set_ucred_caps(pid, 0xff * 16)` — full SCE caps.
4. `kernel_get_ucred_attrs` snapshot or zero buffer, then
   **`attrs[3] |= 0x80`** and `kernel_set_ucred_attrs(pid, attrs)`.
   - SDK 0.42+ copies the full 32-byte `cr_sceAttr` array from
     `authinfo + 0x80`; the ptrace/system bit is `attrs[3]`, not `attrs[0]`
     (an earlier implementation wrote `attrs[0]` by mistake).
5. `kernel_set_ucred_authid(pid, AUTHID_SYSTEM)`, then read it back with
   `kernel_get_ucred_authid(pid)` and verify equality. Log `verify=OK/FAILED`.
6. Set `g_elevated = 1`; on SYSTEM failure return `-1`.

`elevate_end(why)` order:

1. If not `g_elevated`, return.
2. Restore original authid if current differs.
3. Restore original caps if snapshot was available.
4. Restore original attrs if snapshot was available.
5. Reset `g_auth_mode` to `default`; refresh `g_auth_after`.

### Fallback authid retries (FW >= 10 only)

- **`installer_init`**: if `sceAppInstUtilInitialize` returns non-zero on
  FW >= 10:
  1. switch to `AUTHID_SHELLCORE`, retry `p_init()`;
  2. if still non-zero and still elevated, switch to `AUTHID_DEBUG`, retry;
  3. always `elevate_end("init")` after the attempt chain.
- **`installer_install`**: if `sceAppInstUtilInstallByPackage` returns a
  retryable auth code, retry under ShellCore, then Debug, zeroing `info` and
  `playgo` before each retry.

Retryable install codes (`auth_retryable`):

```
0x80B22404
0x80020001
0x8002000D
```

**Not retryable**: `0x80B2116F` — that error is a MetaInfo preflight reject,
not an auth failure (see next section). It was deliberately removed from the
retry list.

---

## 5. SceAppInstUtil ABI and the 0x70 MetaInfo struct

### Dynamic loading, never link AppInstUtil

`libSceAppInstUtil.sprx` is resolved at runtime via `dlopen`/`dlsym`, because
linking it kills the payload at load time on some setups (proven on 6.02).

Order matters:
1. `dlopen("libSceIpmi.sprx", RTLD_LAZY)` (fallback
   `/system/common/lib/libSceIpmi.sprx`) — AppInstUtil dies on load unless
   Ipmi is loaded first.
2. `dlopen("libSceAppInstUtil.sprx", RTLD_LAZY)` (fallback
   `/system/common/lib/libSceAppInstUtil.sprx`).
3. `dlsym`:
   - `sceAppInstUtilInitialize`
   - `sceAppInstUtilInstallByPackage`
   - optional `sceAppInstUtilAppInstallTitleDir` for the launcher.

### Structs (exact sizes enforced by `_Static_assert`)

```c
typedef struct pkg_metadata {
    const char *uri;
    const char *ex_uri;
    const char *playgo_scenario_id;
    const char *content_id;
    const char *content_name;
    const char *icon_url;
    uint32_t slot;
    uint32_t is_playgo_enabled;
    uint64_t reserved[7];          /* total size MUST be 0x70 */
} pkg_metadata_t;                  /* sizeof == 0x70 */

typedef struct pkg_info {
    char content_id[48];
    int type;
    int platform;
} pkg_info_t;                      /* sizeof == 0x38 */

typedef struct playgo_info {
    char languages[30][8];
    char scenario_ids[64][3];
    char content_ids[64][48];
    long unknown[810];
} playgo_info_t;                   /* sizeof == 0x2700 */
```

Critical details:

- Sony reads the **full 0x70-byte** `SceAppInstallMetaInfo`, not just the six
  pointers. The 7 reserved `uint64_t` fields exist specifically to make the
  struct 0x70 bytes. Uninitialized stack in this tail caused preflight
  rejection `0x80B2116F`. Always `memset(&meta, 0, sizeof(meta))`.
- The string buffers passed in `meta.uri`, `meta.content_name`,
  `meta.icon_url` must outlive `InstallByPackage` because Sony may read them
  after the call returns. The receiver uses persistent `static` buffers
  `s_uri`, `s_name`, `s_icon` protected by `g_inst_lock`.
- Paths starting with `/data/` are translated to `/user/data/` before being
  placed in `meta.uri`. Remote `http://...` URLs are passed through.
- `content_name` comes from the PC `name` hint or is derived from the URL
  basename with percent-decoding; `icon_url` is the PC-served cover URL.
- Zero `info` and `playgo` before every call and before every retry.

### Install worker

- `POST /api/install` / `GET /install?url=` parse the input and call
  `queue_install()`, which spawns a **detached pthread** `install_worker`.
- A slow/hanging Sony call must never wedge the single-threaded HTTP accept
  loop. The worker calls `installer_install()`.
- `g_last_install_rc`:
  - `-999` = not attempted yet
  - `-998` = worker currently running / pending
  - final `0` = success, otherwise Sony SCE error code (also `installer_init`
    return codes `-1`/`-2` for missing sprx/symbol).
- Toasts go through `sceKernelSendNotificationRequest` (e.g.
  `Loopayeh: installing <name>`, `Loopayeh: install failed ...`,
  `Loopayeh: AppInstUtil init failed`).

---

## 6. Runtime startup sequence (`main` in `payload/main.c`)

1. `slog_open()` — open `/user/data/pkg-receiver.log` (fallback
   `/data/pkg-receiver.log`).
2. `syscall(SYS_thr_set_name, -1, "pkg-receiver.elf")` — names the thread so
   payload managers list it correctly.
3. `prepare_installer_identity()` — firmware detect + ucred snapshot only.
4. Kill a previous receiver instance by scanning `sysctl` process list for
   another PID whose thread name matches `pkg-receiver.elf`; loop with
   `kill(old, SIGKILL)` so re-injection works without a console reboot.
5. `socket` + `SO_REUSEADDR` + `bind 0.0.0.0:12800` + `listen(8)`.
   On bind failure toast `Loopayeh: port 12800 busy, exiting`.
6. `resolve_lan_ip()` — `SIOCGIFCONF` interface enumeration (step with
   `_SIZEOF_ADDR_IFREQ`, never fixed `ifreq[]` indexing), fallback UDP
   connect-to-8.8.8.8 + `getsockname()`.
7. Startup toast `Loopayeh: <lan-ip>:12800 listening` (or TEST variant).
8. Start threads: UDP beacon, PC announce UDP listener, home launcher worker
   (launcher skipped in `TEST_ONLY`).
9. Accept loop on TCP `12800`.

### Network ports

| Port | Proto | Role |
| --- | --- | --- |
| `12800` | TCP | Receiver HTTP API / Web UI / install endpoint |
| `12801` | UDP | Receiver beacon: broadcast `PKGSENDER v1 <lan-ip>` every 3 s |
| `12802` | UDP | PC announce listener: `PKGSENDER-PC <pc-ip>:<port>` from PC when Share to console is on; re-served at `GET /api/pc` |

### Launcher (`PKGS12800`)

On first run, `launcher_worker` checks `/user/app/PKGS12800/sce_sys/`,
writes embedded `launcher_param.json` + `icon0.png`, then resolves and calls
`sceAppInstUtilAppInstallTitleDir("PKGS12800", "/user/app/", NULL)` under
`installer_init` + temporary elevation (`elevate_begin("launcher")`). It is
best-effort: missing symbol or failure only toasts.

### HTTP endpoints (receiver on :12800)

- `GET /api` — open probe, must return the `Unsupported method ... fail`
  body described above.
- `GET /api/status` — `{"busy":bool,"active":int,"pull":bool,"pullName":...,
  "pullGot":...,"pullWant":...,"pullPaused":bool}`.
- `GET /api/version` — diagnostics JSON shown above; web page compares its
  `PAGE_BUILD` with `receiver` build and shows `MISMATCH - resend the newest ELF`.
- `GET /api/pc` — last PC announce `{"pc":"...","age":N}`.
- `GET /api/space` — `/data` free/total bytes.
- `POST /api/install` — JSON `{"packages":["<url>"],"name":"...","icon_url":"..."}`
  → `{"status":"success"}` or `{"status":"fail","error":...}`; queues install.
- `GET /install?url=...&name=...&icon=...` — install query endpoint.
- `GET /api/files/stat?path=` — `{"exists":bool,"size":N}`.
- `POST /api/files/pull` — `{"url":...,"path":...,"mode":"overwrite"|"resume"}`;
  receiver downloads PC file to `/data/homebrew`, with Pause (`/api/pull/pause`)
  and Cancel (`/api/pull/cancel`, keeps partial for resume).
- `/api/fs/*` and Files tab are currently disabled (`ENABLE_FILES_TAB` commented).
- `GET /` — built-in Web UI (Library/Manual URL/Images tabs), served from
  embedded HTML in `main.c`; `RECEIVER_BUILD` is embedded as `PAGE_BUILD`.

---

## 7. Diagnostics & logs

### Startup log

`payload/main.c` writes and flushes a line **before each risky step** to:
`/user/data/pkg-receiver.log` (fallback `/data/pkg-receiver.log`).

Key lines to read on a failing firmware:
- `pkg-receiver start: build=... pid=...`
- `fw_major=... fw_str=... fw_code=0x...`
- `auth_before=0x... (SYSTEM)/(not SYSTEM) (idle identity kept)`
- `ucred snapshot: caps=OK/FAILED attrs=OK/FAILED`
- `auth step: set_ucred_authid(<mode>) rc=... after=0x... verify=OK/FAILED`
- `installer: ipmi dlopen ...`, `installer: libSceAppInstUtil dlopen ...`
- `installer: sceAppInstUtilInitialize rc=... (0x...)`
- `installer: retry init under shellcore/debug rc=...`
- `restore(init/install/launcher): authid=0x... (idle default)`
- `launcher: ...` stages
- `READY: entering accept loop on :12800`

### Diagnostic payload (`payload/diag.c`)

A deliberately small standalone payload that does NOT talk to the PC app and
does not install games. Use it first when porting a brand-new firmware.

Confirmed stages on 14.23:
1. load + log + HTTP server + heartbeat;
2. SYSTEM authid switch `rc=0`, verified;
3. `libSceIpmi` + `libSceAppInstUtil` dlopen OK, Initialize + InstallByPackage
   symbols found, Initialize returned 0, payload stayed alive with
   `init_rc=0 / ready=1`;
4. stage 4 mirrors the full receiver's launcher registration: stat/mkdir
   `/user/app/PKGS12800`, write `sce_sys/param.json` + `icon0.png`, dlsym
   `sceAppInstUtilAppInstallTitleDir` and call it with rc/errno logging.

Diag behavior:
- single-instance lock `/user/data/pkg-diag4.lock`;
- HTTP port `12800` preferred, fallbacks `12890`/`12891` if old DIAG is alive;
- log `/user/data/pkg-diag.log` (fallback `/data/...`, alternate
  `/user/data/pkg-diag-s4.log` on fallback port);
- serves log over HTTP (`/log`, `/api/version`) and heartbeat every 10 s
  with authid + init/launcher state;
- toast `Loopayeh DIAG: payload loaded`.

If the full receiver dies in the first seconds, run the diag payload to
pinpoint whether `dlopen`, `Initialize`, or launcher registration is the
culprit. After each risky step, the log line is already on disk before the
call runs.

### `/api/version` diagnostic fields

| Field | Meaning |
| --- | --- |
| `build` | `RECEIVER_BUILD` string |
| `fw` / `fw_str` / `fw_code` / `kern` | detected firmware major, `"14.42"` string, raw BCD code, `kern.version` text |
| `auth_before` | authid snapshot at startup |
| `auth_after` | most recent authid after elevation end (should equal startup identity at idle) |
| `auth_mode` | `default` or temporary fallback mode |
| `auth_switched` / `caps_switched` / `attrs_switched` | 0=not needed, 1=ok, -1=failed |
| `init_rc` | `sceAppInstUtilInitialize` result |
| `installer_ready` | 1 when init succeeded |
| `last_install_rc` | `-999` initial, `-998` running, otherwise final SCE rc |

Alongside `/api/version`, the built-in web page header shows:
`page <PAGE_BUILD> receiver <build> fw <fw> auth FAIL` when mismatched or
`auth_switched < 0`; a mismatch means the console is running an old ELF.

---

## 8. PC-side deployment and discovery (context for porting)

- `LoopDPI.Core/LoopDPI.Core.csproj` embeds
  `..\payload\pkg-receiver.elf` as `PkgSender.pkg-receiver.elf`.
  `ReceiverDeployer.LoadElf()` prefers the embedded copy, falls back to a
  loose `pkg-receiver.elf` near the app or `payload/pkg-receiver.elf` in dev.
- `ReceiverDeployer.SendAsync` tries, in order:
  1. If receiver already answers on `:12800`, report already running.
  2. Payload Manager / PLDMGR on `:8084` (HTTP upload + launch; 0.5 uses
     existing load payload flow, 0.6 requires `X-PLDMGR-Request: 1` header).
  3. elfldr on `:9021` raw TCP stream; errors come back as `[elfldr.elf] ...`,
     quiet close means spawned.
  4. Wait up to 15 s for `GET /api` probe success on `:12800`.
- `NetDiscovery` listens for UDP beacons on `:12801` first (4 s), then
  sweeps all non-virtual IPv4 NIC subnets for TCP `12800` (receiver) and
  `9090` (PS4 fallback) in parallel. Beacon hit + sweep merged/deduped.
  Console IP hint picks the matching PC NIC (`BestPcIpFor`).
- `README.md` LAN/firmware notes: 14.00–14.42 uses ElNino + 14.xx no-TF
  kstuff; wait for `FPKG patch installed successfully`; send receiver via
  elfldr :9021; receiver detects firmware and temporarily switches to SYSTEM
  authid on FW 10+; diagnostics at `http://<ps5-ip>:12800/api/version`.

---

## 9. Pitfalls / failure modes seen during 14.x porting

| Symptom / error | Cause | Fix |
| --- | --- | --- |
| Payload loads then silently dies on 14.10 | Old CRT / SDK build | Rebuild receiver with current `ps5-payload-sdk` |
| `0x80B2116F` preflight reject | `pkg_metadata_t` only defined the six pointers; uninitialized stack tail beyond them | Pad struct to 0x70 with `uint64_t reserved[7]`; zero-init full struct; static asserts |
| `0x80B22404` preflight/auth fail | AppInstUtil called under loader/WebKit identity on FW 10+ | Elevate caps + attrs + SYSTEM authid per call; verify readback; fallback ShellCore/Debug |
| Games hang on launch until console restart | Receiver kept SYSTEM/caps/attrs permanently (seen on FW 12.xx) | Snapshot at startup, stay idle on loader identity, elevate only around AppInstUtil calls and restore immediately |
| `attrs` elevation ineffective | Wrote `attrs[0]` (old offset assumption) | SDK 0.42+ uses 32-byte `cr_sceAttr` array; set `attrs[3] |= 0x80` |
| AppInstUtil dies at load time | Linked AppInstUtil directly, or loaded it before Ipmi | `dlopen libSceIpmi.sprx` first, then `dlopen libSceAppInstUtil.sprx`, resolve symbols with `dlsym` |
| Strings garbage during/after install | Local stack buffers passed in `meta` | Use persistent `static` buffers protected by `g_inst_lock` |
| Whole receiver wedges during install | Slow/hanging Sony call on HTTP thread | Run install in detached pthread worker; report `-998`/final rc via `/api/version` and `busy` via `/api/status` |
| Home launcher registration fails or kills payload | Missing elevation around `sceAppInstUtilAppInstallTitleDir` | Wrap launcher registration in `elevate_begin("launcher")` / `elevate_end`; keep best-effort logging |
| Web page says receiver MISMATCH | Old receiver ELF still running after app update | Resend newest ELF; bump `RECEIVER_BUILD`; compare page vs receiver tags |
| PC app says Not connected though payload runs | `/api` probe response wording changed or receiver crashed | Keep `GET /api` body exact; check `/user/data/pkg-receiver.log`; run diag ELF |

---

## 10. Porting to a new firmware (15+ or new 14.x variant) — checklist

1. **Check exploit chain**: confirm the new firmware's kstuff/FPKG patch
   stack; wait for FPKG patch success before sending the receiver.
2. **Update SDK/toolchain**: build both `payload/pkg-receiver.elf` and
   `payload/pkg-receiver-diag.elf` with the newest `ps5-payload-sdk` CRT;
   never reuse an old binary.
3. **Run the diag ELF first**:
   - send via elfldr `:9021` or Payload Manager `:8084`;
   - verify toast `Loopayeh DIAG: payload loaded`;
   - read `/user/data/pkg-diag.log` over HTTP or from `/user/data`;
   - confirm stage 1 log/heartbeat, stage 2 SYSTEM authid `rc=0` verify OK,
     stage 3 dlopen/init `rc=0`, stage 4 launcher title-dir rc.
4. **Run full receiver**:
   - toast `Loopayeh: <ip>:12800 listening`;
   - `GET http://<ps5-ip>:12800/api/version` → check `build`, `fw`, `fw_str`,
     `fw_code`, `auth_before`, `auth_after`, `auth_switched`,
     `caps_switched`, `attrs_switched`, `init_rc`, `installer_ready`.
   - At idle, `auth_after` should be back at the startup identity and
     `auth_mode` should be `default`; if it stays elevated, do not ship.
5. **Install a real PKG** from PC via `Send PKG` or POST `/api/install`:
   - watch `/api/status` `busy/active`;
   - check `/api/version` `last_install_rc` (0 ok);
   - confirm console toast and actual install tile on PS5.
6. **Post-install check**: launch an installed game after receiver has been
   idle for a while; ensure no launch hang / watchdog issue from leftover
   elevated ucred.
7. **Launcher check**: `/user/app/PKGS12800/sce_sys/param.json` + `icon0.png`
   exist; home screen shortcut opens `http://<ps5-ip>:12800/`; page vs
   receiver build match.
8. **Sync artifacts**:
   - bump `RECEIVER_BUILD` in `payload/main.c` if behavior changed;
   - copy new ELF to `payload/pkg-receiver.elf` and `droid/pkg-receiver.elf`;
   - rebuild PC app + Setup/portable/Linux packages;
   - update `firmware-test.md`, `README.md`, and release notes;
   - run PC tests (`dotnet test tests/coretests/CoreTests.csproj`) and, if
     relevant, `ReceiverDeployerTests`/network tests.
9. **Known good reference on 14.23**: diag stages 1–3 confirmed on 14.23;
   full receiver `20261227-05` is the current reference build in
   PKG Sender `v1.3.6` pre-release.

---

## 11. Credits / history

- `babd0ee` — receiver: support PS5 10+/14.x installs (new SDK, SYSTEM
  authid, diagnostics).
- `d4073a1` — receiver `20261227-03`: ucred hardening, 0x70 MetaInfo,
  safe authid fallback. Integrates PR #31 by Friauche (BCD-first firmware
  detection, `fw_str`, full caps, ShellCore/Debug retry) with review fixes:
  `attrs[3]` ptrace bit, `pkg_metadata_t` padded to 0x70, fallback authids
  restored after each call, static MetaInfo strings, pending/init failure
  `last_install_rc` reporting; rebuilt ELF for payload and droid.
- `de21d16` — receiver `20261227-05`: elevate ucred per call only (idle
  receiver stays on loader identity; fixes game launch hang on FW 12.xx);
  drop `0x80B2116F` from auth retryable list; PkgSender 1.3.3.
- `45b995e` — PkgSender 1.3.1: Graphite UI, one-click receiver deploy,
  PS5 14.x diagnostics.
