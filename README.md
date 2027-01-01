# PS4 PS5 PKG Sender

**PKG Sender** installs PlayStation games over LAN from your PC: pick games, they queue up and install on the console. No USB juggling, no manual IP typing. PS5 **PKG** games install fine, no FPKG patching needed on your side. Disc images (`.exfat` / `.ffpfsc` / `.ffpkg`) copy straight to `/data/homebrew`.

## Download

Get `PkgSender-Setup-X.Y.Z.exe` from [Releases](../../releases) — self-contained, no .NET needed, no admin needed.

On Linux: the `.deb` from the CI workflow installs to `/usr/lib/pkgsender` with a `pkgsender` menu entry; the portable `PkgSender-X.Y.Z-linux-x64.tar.gz` and `PkgSender-X.Y.Z-linux-x64.AppImage` run from anywhere. All are self-contained, no .NET needed:

```sh
tar -xzf PkgSender-X.Y.Z-linux-x64.tar.gz && ./PkgSender
```

On Arch Linux, install the community AUR package with your AUR helper of choice:

```sh
yay -S pkgsender-bin
```

> ⚠ **`pkg-receiver.elf` is PS5 ONLY.** PS4 does NOT need any ELF — it uses
> Remote Package Installer or GoldHEN (see [Tutorial — PS4](#tutorial--ps4)).
> Sending the ELF to a PS4 will not work.

| Console | What runs on the console | Shipped where |
| ------- | ------------------------ | ------------- |
| PS5 | `pkg-receiver.elf` (send once via WebKit, stays listening on `12800`) | built into the app and included in the PC install folder |
| PS4 | **Remote Package Installer** homebrew (port `12800`) **or** GoldHEN with Payload Server on (ports `9090`/`9021`/`9020`) — install either yourself | not shipped, get it from its own release |

On first launch the About window opens (support links live there).

---

## Screenshots

![PKG Sender compact view](docs/screenshot-compact.png)

![Sending ASTRO BOT to PS5](docs/screenshot-sending.png)

![Console browser — Images view](docs/screenshot-console-images.png)

---

## Tutorial — PS5

### 1. Start the receiver on the console

1. Jailbreak your PS5 and keep a loader running: **Payload Manager** (PLDMGR, port `8084`) or **elfldr** (port `9021`).
2. In PKG Sender press **Send receiver** — it finds your PS5 on the LAN itself (an already-running receiver on :12800, Payload Manager on :8084, or elfldr on :9021), switches to that console, and sends the receiver: upload + launch through Payload Manager (HTTP :8084, works on 0.5 and 0.6), otherwise raw ELF to elfldr (:9021); then it waits for the receiver to answer. No manual IP, no manual ELF copy into a payload manager, no separate file to send. Once connected, pick games and press **Send PKG**.
   - Prefer doing it by hand? `pkg-receiver.elf` still ships inside the PC install folder — send it through your payload manager like before.
3. Wait for the console toast *listening on port 12800*.
4. On first run the receiver also installs a **pkg remote installer** shortcut on the PS5 home screen (Media category, `PKGS12800`).

> **PS5 firmware 14.00–14.42:** use the ElNino chain with a 14.xx no-TF kstuff build (e.g. Fenix46's `kstuff-ng-14.xx` / ElKerninoStuff or a compatible fork). Wait for **FPKG patch installed successfully**, then send `pkg-receiver.elf` through elfldr on port 9021. No PC-side change is needed; the receiver detects the firmware, switches to the SYSTEM authid on FW 10+, and exposes diagnostics at `http://<PS5-IP>:12800/api/version`.

### 2. Connect PC and console

Put the console on the same network as this PC (Wi-Fi or LAN). The console itself needs no internet. See [LAN connection](#lan-connection) below for the direct-cable option.

Open PKG Sender — it finds the console by itself (receiver beacon first, LAN sweep as fallback). If the console got a new DHCP address, it asks: *switch to it?* The status dot next to **Send receiver** turns green by itself once the receiver answers.

### 3. Install a PKG game

1. Press **Scan drives…** (or **+ Add folder**, or just drag files/folders onto the window), select games, press **Send PKG**.
2. Updates and DLCs stay glued to their base game (exact Title ID — regions stay separate). Click the 🔗 chip on a card to show only that family.
3. Watch the send queue: per-file progress, pause, reorder, retry. Tick **PS4 console** only for PS4 targets (see below) — PS5 queues natively.

### 4. Install from the console browser (no PC walking)

1. In PKG Sender press **Share to console**. The status bar shows the catalog URL (`http://<pc-ip>:9898/catalog`).
2. On the PS5, open the **pkg remote installer** home-screen shortcut (or browse to `http://<console-ip>:12800/`).
3. **Games** tab: base games with covers; click one for details, install updates/DLCs individually or everything at once with **Install all**.
4. **Images** tab: disc images with a **Copy to homebrew** button each. Copy progress (percent + speed) shows above the list with **Pause** / **Cancel copy** — works even for copies started from the PC app.
5. The header shows `page X • receiver Y` — if they differ, resend the newest ELF.

### 5. Copy a disc image (PC side)

Select `.exfat` / `.ffpkg` / `.ffpfsc` rows and press **Copy images** — they land in `/data/homebrew`. Each copy gets a queue row with live progress; ⏸ pauses the receiver, ✕ cancels it for real (partial file stays for resume).

---

## Tutorial — PS4

> No ELF, no USB, no FTP. The PS4 only needs a jailbreak plus one installer
> service (below). PKG Sender pushes an install task to it; the PS4 then
> downloads the PKG from your PC over plain HTTP (port `9898`).

### 1. Prepare the console

Jailbreak the PS4 and start **one** of these (the app tries them in this order):

1. **Remote Package Installer (RPI)** — install the RPI `.pkg` on the PS4 and run it (serves its API on port `12800`). Easiest path, use this one. Get it from the author: <https://github.com/flatz/ps4_remote_pkg_installer> (Releases page).
2. **GoldHEN with Payload Server enabled** — enable it in GoldHEN settings (ports `9090` / `9021` / `9020`). PKG Sender injects its installer payload itself; you install nothing extra.

### 1b. Install speed (measured, same gigabit LAN)

| Path | Typical speed | Why |
| ---- | ------------- | --- |
| RPI (recommended) | ~75 MB/s | RPI's own downloader, 2 parallel 16 MB streams |
| GoldHEN | ~50 MB/s | BGFT pulls the manifest pieces strictly one-by-one in 16 MB chunks — a console-side pipeline cap, not your network |

Reference points on the same setup: USB install ~100 MB/s, plain LAN file transfer ~100 MB/s, PKG Sender's own HTTP server benchmarks at 2000+ MB/s loopback. So if install speed matters, do not use the GoldHEN path — use RPI. No PC-side tuning raises the GoldHEN path further.

### 2. Connect and test

Same network as the PC (see [LAN connection](#lan-connection)). Open PKG Sender — it finds the console by itself and the status shows which mode it found (`RPI` or `GoldHEN`).

### 3. Install a PKG game

1. Drag & drop the `.pkg` file onto the window — it goes **straight to the send queue** (nothing is added to the library). Or scan/add a folder and select games, then press **Send PKG**.
2. Tick **PS4 console** above the queue — PS4 installs go strictly one-by-one (a PS5 queues natively, a PS4 does not).
3. What happens per mode:
   - **RPI**: the PC sends the file URL to `http://<ps4>:12800/api/install`; the PS4 downloads and installs it itself. Watch it appear in RPI on the TV.
   - **GoldHEN**: payload injection over the binloader ports, then the PS4 pulls the PKG from your PC. If the console reports a BGFT error (`0x80990033`), it couldn't reach `http://<pc-ip>:9898` — check the firewall rule and that the PC IP in the app is your real LAN address.
4. The queue row stays live until the download finishes; **Resume** continues a stopped one instead of starting over.

No FTP is involved on either console — all transfers are plain HTTP from the PC's file server (port `9898`).

---

## LAN connection

### Method 1 — Through a router

The easiest option — connect both your PC and console to the same router.

```
PC ─────┐
        ├── Router
PS5/PS4 ┘
```

You don't need to configure IP addresses manually.

1. Connect your PC to the router using Ethernet or Wi-Fi.
2. Connect your PS5/PS4 to the same router.
3. Start the receiver (PS5) / RPI-HEN (PS4) on the console.
4. Open PKG Sender — it discovers the console on your local network automatically.

### Method 2 — Direct Ethernet connection

PC straight to PS5/PS4 with an Ethernet cable, no router.

```
PC ───────── Ethernet ───────── PS5/PS4
192.168.10.1                  192.168.10.2
```

Because there is no router providing DHCP, you must manually assign an IP address to both devices.

**1. Set the PC IP address.** On Windows: Settings → Network & Internet → Ethernet → IP assignment → Edit. Select Manual, enable IPv4, and enter (on Linux, use the IPv4 → Manual tab of your network settings, e.g. NetworkManager):

- IP address: `192.168.10.1`
- Subnet mask: `255.255.255.0`
- Gateway: leave empty
- DNS: leave empty

**2. Set the console IP address.** Configure the console's Ethernet connection with:

- IP address: `192.168.10.2`
- Subnet mask: `255.255.255.0`
- Gateway: leave empty
- DNS: leave empty

The important part is that both devices are on the same subnet (`255.255.255.0`).

**3. Start the receiver** on the console, then launch PKG Sender on your PC. In the app pick the PC address from the PC box, then press **Send receiver** — it finds the console on the LAN itself and starts the receiver.

> ⚠ Do NOT leave a direct cable on automatic IP assignment. Windows or the console may fall back to a `169.254.x.x` address when no DHCP server is available — PKG Sender ignores these automatic link-local addresses on purpose. If the cable is plugged in but nothing is found, this is almost always the cause.

---

## Features

- Zero-config networking: auto PC address, console auto-detect at startup with switch prompt, live status dot; **Send receiver** finds the console itself when the IP is unknown or stale
- **Send receiver**: one click — the app finds the console on the LAN itself when the IP box is empty or stale (sweeps :8084 PLDMGR, :9021 elfldr, :12800 receiver), switches to it, pushes the built-in `pkg-receiver.elf` through Payload Manager (:8084 HTTP upload + launch) or elfldr (:9021 raw ELF), and waits for it on :12800 — no manual IP typing, no manual ELF copy into a payload manager
- Right-click any game card or queue row: **Open file location** in Explorer, copy path / file name / Title ID, send PKG or copy images straight from the menu, and jump to the game's updates & DLC family
- PS5 updates (LIH delta packages) show up as UPDATE cards; if the PS5 refuses a package the queue row fails fast with the SCE error code and a hint (wrong base version, missing base, no space, …)
- Library: cover art, Title ID, version, size; filter PS5/PS4, sort name/size, search with in-bar clear (✕)
- Add games three ways: **Scan drives…**, **+ Add folder**, or **drag & drop** files/folders onto the window
- Family linking: updates and DLCs stay glued to their base game (exact Title ID — regions stay separate); 🔗 chip shows the family, click to filter, click again to go back
- Section tabs **All / Games / Updates / DLC / Images**: the DLC tab shows one folder per game (cover, DLC count, size) and base-game cards link straight to their Updates and DLC sections
- Send queue with per-file progress, pause, reorder, retry, clear-done (orphaned rows included)
- Image copies with live progress, receiver-side pause, and real cancel (partial kept for resume)
- Console browser page (PS5): logo header, 5-column grid, platform badges, details modal, install-all queue, copy progress with pause/cancel
- Self-updating: silent check at startup, footer button lights up on new release (off switch in About for offline PCs)
- Guide window with setup + troubleshooting, first-run About

---

## Receiver API (PS5)

The receiver listens on `http://<console-ip>:12800`. File paths are jailed
under `/data/homebrew`. This API is not stable and may change between versions.

| Method | Path | Input | Reply |
| ------ | ---- | ----- | ----- |
| GET | `/api` | — | probe (online check, no action) |
| GET | `/api/status` | — | `{"busy":bool,"active":N,"pull":bool,"pullName","pullGot","pullWant","pullPaused":bool}` |
| GET | `/api/pc` | — | `{"pc":"1.2.3.4","age":N}` (last PC announce, `age` -1 = never) |
| GET | `/api/version` | — | `{"build":"..."}` (compare with the page header) |
| GET | `/api/space` | — | `{"free":N,"total":N}` (`/data` bytes) |
| GET | `/logo.png`, `/favicon.ico` | — | sender logo PNG |
| POST | `/api/install` | `{"packages":["<url>"],"name":"...","icon_url":"..."}` (`name`/`icon_url` optional) | `{"status":"success"}` or `{"status":"fail",...}` |
| GET | `/install?url=` | PKG URL as query arg (+`name`, `+icon`) | starts install, plain-text reply |
| GET | `/api/files/stat?path=` | remote path | `{"exists":bool,"size":N}` |
| POST | `/api/files/pull` | `{"url":"http://pc:9898/pkg/id","path":"/data/homebrew/f.pkg","mode":"overwrite"/"resume"}` | `{"ok":true,"started":true}` + console toast on finish |
| POST | `/api/pull/pause` | `{"paused":1/0}` | `{"ok":true,"paused":bool}` |
| POST | `/api/pull/cancel` | `{}` | `{"ok":true,"cancelled":true}` (partial stays for resume) |

File-explorer endpoints (`/api/fs/*`, Files tab) are temporarily disabled in the receiver.

Discovery: the receiver broadcasts `PKGSENDER v1` to UDP `255.255.255.255:12801`
every 3 seconds.

## Console library (pkg remote installer, PS5)

Browse and install the scanned PC library from the console's own browser —
no need to walk back to the PC:

1. In PKG Sender, scan your folders, then press **Share to console**. The status
   bar shows the catalog URL (`http://<pc-ip>:9898/catalog`). While shared,
   the PC also broadcasts `PKGSENDER-PC <pc-ip>:9898` to UDP `255.255.255.255:12802`
   every 3 seconds, so the console finds it automatically (no manual IP entry).
2. On first run the receiver installs a **pkg remote installer** shortcut on
   the PS5 home screen (Media category, `PKGS12800`). Open it — or browse to
   `http://<console-ip>:12800/` manually.
3. **Games tab**: base games only (alphabetical, with covers, sizes and IDs);
   click a base game for details and its updates/DLCs, each with its own Install
   button, or **Install all** for the whole family. Search filters by title or
   Title ID; chips filter PS5/PS4.
4. The **Images** tab shows disc images (exfat/ffpfsc/ffpkg) with a
   **Copy to homebrew** button each, plus live progress with Pause/Cancel.

Published endpoints on the PC file server (`:9898`, CORS-open):

| Method | Path | Reply |
| ------ | ---- | ----- |
| GET | `/catalog` | `[{"id","title","titleId","version","size","sizeText","role","familyKey","platform","format","file","hasIcon"}]` (`role` = Game/Patch/DLC/Image) |
| GET | `/icon/{id}` | cover PNG (`image/png`) |
| GET | `/pkg/{id}` | file bytes (range-capable, same as pushes use) |

---

## Credits

- [ps5-web-file-manager](https://github.com/owendswang/ps5-web-file-manager)
  (GPL-3.0) — the home-screen web-shortcut launcher idea; reimplemented here,
  no code copied.
- [seregonwar/zftpd](https://github.com/seregonwar/zftpd) (MIT) - pointed at
  PS5 TCP socket-buffer tuning as the fix for slow bulk transfers; our
  pull-downloader buffering was rewritten from scratch, no code copied.

## Contributors

- [Friauche](https://github.com/Friauche) - PS5 firmware 10+ / 14.x receiver
  hardening (BCD firmware detection, ucred/caps elevation, authid fallback),
  integrated into receiver `20261227-05`.
- [AfonsoNeto](https://github.com/AfonsoNeto) - Linux tar.gz / AppImage support
  and Arch AUR instructions.
- [AldySan](https://github.com/AldySan) - wired NIC preference, last-folder
  picker, backport/CNT parsing and the Retry failed button.

## Support

If you enjoy what I build and want to support my work, you can donate — every bit means a lot. 💙

<a href="https://coffeebede.com/loopayeh" target="_blank" rel="noopener"><img src="https://coffeebede.com/banner.svg?u=loopayeh" width="468" height="100" alt="برام یه قهوه بخر" /></a>

[☕ برام یه قهوه بخر — coffeebede.com/loopayeh](https://coffeebede.com/loopayeh)
*(🇮🇷 برای ایران — حمایت تومانی)*

- USDT (BEP-20) *(🌍 بین‌المللی)*: `0x839a30D52Ef7D2b53e818b9931efd7FE6F472e50`
  ([send via TrustWallet](https://link.trustwallet.com/send?coin=20000714&address=0x839a30D52Ef7D2b53e818b9931efd7FE6F472e50&token_id=0x55d398326f99059fF775485246999027B3197955))
- More: [loopayeh.github.io](https://loopayeh.github.io/)

## Troubleshooting

- **● Not connected (red)** — the receiver isn't answering. Press **Send receiver** (it stays blue while disconnected): it scans the LAN for the console (Payload Manager :8084, elfldr :9021 or a running receiver) and sends the receiver there itself. Once the dot is green, pick games and press **Send PKG**. On the console page, `page X • receiver Y` mismatch means the same thing.
- **○ No network (gray)** — this PC has no active LAN/Wi-Fi.
- **Push goes through but download never starts** — allow inbound TCP port 9898: on Windows in Windows Firewall (the installer adds this rule plus UDP 12801 for beacons); on Linux, e.g. `sudo ufw allow 9898/tcp` or `sudo firewall-cmd --permanent --add-port=9898/tcp`.
- **Console IP keeps changing (DHCP)** — just press **Send receiver**: it scans the LAN, switches to the console's new address and starts the receiver. Reopening the app also auto-detects a running receiver and offers the new address.
- **Image cards without covers** — the header bridge is embedded in the app (no loose `pkgviewer.py` next to the exe) and needs a system Python with `mkpfs` (`pip install mkpfs`); the scripts are extracted to the per-user cache on demand. Rescan after installing Python/mkpfs.

## Build from source

Needs .NET 8 SDK (+ Inno Setup 6 for the installer):

```bat
Build-Release.bat
```

This publishes a self-contained single-file build to `dist\`, copies in `pkg-receiver.elf` (the Python header bridge is embedded inside the exe — no `.py` files are copied), and, if `iscc` is available, produces `PkgSender-Setup-X.Y.Z.exe`. The PS5 receiver rebuilds with the ps5-payload-sdk toolchain:

```sh
cd payload && make PS5_PAYLOAD_SDK=/path/to/ps5-payload-sdk
```

On Linux the tar.gz and AppImage artifacts build with .NET 8 SDK only (`DOTNET=/path/to/dotnet ./Build-Release.sh` if the SDK is not on `PATH`):

```sh
./Build-Release.sh
```

This publishes linux-x64 to `dist/` and produces `PkgSender-X.Y.Z-linux-x64.tar.gz` and `.AppImage` there (the AppImage step downloads `appimagetool` when it is not installed). The `.deb` is built separately by the `Linux .deb` CI workflow.

Automated tests (updater version/asset/network logic, update-repo override normalization, embedded bridge resource decoding/extraction and the Linux tar.gz self-update contract) run with:

```sh
dotnet test tests/coretests/CoreTests.csproj
```

## How updates work

The app checks GitHub releases for a `PkgSender-Setup-*.exe` asset newer than its own version. **Download + Install** fetches it to a temp dir, launches it silent, and exits so Setup can overwrite the running app.

On Linux it looks for the `PkgSender-*-linux-x64.tar.gz` asset instead: a portable (tar.gz) install is swapped in place — the new binary lands next to the old one (kept as `PkgSender.old`, removed on next start) and the app restarts itself. The official `.deb` and AppImage installs skip the in-place swap and ask for the usual package/update path.

## Semi-closed source / closed-source release

The application source repository (`Loopayeh/pkg-sender`) is meant to stay private. Public users receive compiled release artifacts only — publish them from a separate **release-only** repository (for example `Loopayeh/pkg-sender-releases`) that contains no source code, only GitHub Releases with the built assets.

What ships in a release and what is protected:

- **No loose Python bridge source.** `pkg_header.py` and `pkgviewer.py` are gzip-compressed and XOR-masked with a split key, then embedded as resources in `LoopDPI.Core` (inside the single-file `PkgSender.exe`). They are not present next to the installed exe; the installer also deletes legacy loose `pkgviewer.py` / `pkg_header.py` on upgrade and excludes `*.py` / `*.pyc`. On first use they are extracted on demand to a per-user cache directory (`%LOCALAPPDATA%\PKG Sender\bridge\<id>` on Windows, `~/.cache/pkg-sender/bridge/<id>` on Linux), and only when a system Python with `mkpfs` is actually available.
- **No debug symbols or PDBs** in Release builds (`DebugType=none`, `DebugSymbols=false`), and single-file assemblies are compressed (`EnableCompressionInSingleFile=true`).
- **Release builds carry only binaries**: `PkgSender.exe` (single file) plus the binary `pkg-receiver.elf` payload (and `README-linux.txt` in the Linux tarball).

Regenerate the embedded bridge after changing `library/pkg_header.py` or updating `pkgviewer.py` from the pkg-viewer repo:

```sh
python tools/pack_bridge.py --pkgviewer /path/to/pkg-viewer/pkgviewer.py
python tools/pack_bridge.py --check
```

Honest limits — this is obfuscation, not DRM:

- .NET assemblies (including the embedded resources and the split key) can still be decompiled or unpacked by a determined person; the XOR + gzip layer only stops casual reading/copying of the scripts from the install folder.
- Once the Python bridge runs, the scripts exist as readable files in the per-user cache directory for that user (and for anything running as that user). The cache is per-user, not a sandbox.
- The bridge needs a separately installed system Python with `mkpfs`; without it the app falls back to its built-in parsers and filename stubs.
- Update downloads are fetched from GitHub Releases over HTTPS; there is no code-signing or cryptographic release verification step here.

### Updating from a release-only repository

Self-update checks the repository resolved in this order:

1. `PKGSENDER_UPDATE_REPO` environment variable
2. `"UpdateRepo"` in `settings.json` (`%APPDATA%\LoopDPI-Sender\settings.json` on Windows, `~/.config/LoopDPI-Sender/settings.json` on Linux; the file uses PascalCase keys)
3. default `Loopayeh/pkg-sender`

Accepted forms are `owner/repo`, `owner/repo.git` or a full GitHub URL (`https://github.com/owner/repo`); invalid values are ignored and fall through to the next source. Before publishing public builds from a release-only repo, point the default (`UpdateService.UpdateRepo`) at that repo so installed clients find updates there, or ship the setting / environment variable. Behavior is unchanged when nothing is set. `PKGSENDER_UPDATE_API` still overrides the releases API URL (used by tests).
