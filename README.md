<div align="center">

<img src="docs/screenshots/00-overview.png" alt="ZTE Family Toolbox — native Windows edition" width="880">

# ZTE Family Toolbox · Native Windows Edition

**A native C#/WPF reimplementation of the Chinese «中兴家族工具箱» — no BAT wrappers, no console windows, no bundled shell scripts.**

[![Version](https://img.shields.io/badge/version-2.0.4-5E5CE6?style=flat-square)](../../releases/latest)
[![Based on](https://img.shields.io/badge/based_on-ZTE_Family_Toolbox_1.3.1-30B0C7?style=flat-square)](#what-changed-in-200)
[![Platform](https://img.shields.io/badge/platform-Windows_10%2F11_x64-0078D4?style=flat-square)](#edl-9008-requirements)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4?style=flat-square)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-MIT-2EA44F?style=flat-square)](LICENSE)
[![Tests](https://img.shields.io/badge/tests-89%2F89_passing-2EA44F?style=flat-square)](#tests)

[Download](#download) · [Screenshots](#screenshots) · [Supported models](#supported-models) · [Build](#build-from-source) · [Changelog](CHANGELOG.md)

</div>

---

## Why this exists

The original toolbox is a set of Windows batch scripts driving `adb`, `fastboot`, `fh_loader`, `QCN` tools and per-model exploit files. It works, but it opens console windows, parses Chinese CSV at runtime, and gives almost no feedback on what is happening or why it failed.

This project keeps the proven **payload** (the same tools and per-model data) and replaces the shell layer with a real desktop application:

- **Native operations.** ADB, fastboot, EDL/Sahara/Firehose, QCN and GPT work are called directly from C# — the app never starts a `.bat`.
- **Predictable safety.** Every destructive action asks for confirmation. EDL unlock/wipe flows create a backup plus a `pending-restore.json` marker that survives a crash; the direct fastboot unlock is labelled separately because it cannot create an EDL backup.
- **Real device state.** Mode, Android version, A/B slot, bootloader lock state, root manager and firmware identity are read from the phone, cross-checked, and shown with an explicit confidence level.
- **Readable diagnostics.** Every external command and its exit code go to a live log with copy/open-folder buttons.

---

## Download

Grab a build from the [**Releases**](../../releases/latest) page:

| File | Contents |
|---|---|
| `ZTE-Toolbox-2.0.4-win-x64.7z` | `ZteToolbox.exe` (self-contained, no .NET install needed) + `payload/` + `LICENSE` |
| `ZTE-Toolbox-2.0.4-single.exe` | One self-contained executable with the whole payload embedded |
| `SHA256SUMS.txt` | SHA-256 checksums for both downloads |

The 2.0.4 archive contains `ZteToolbox.exe`, `payload/` and `LICENSE`. Unpack it completely and keep `payload` next to the executable.
The single-file build needs no `payload` folder — on first launch it extracts the bundled payload to
`%LOCALAPPDATA%\ZteToolbox\payload\<version>` and reuses that copy afterward.
Run either build **as administrator**. The binary payload is not stored in git — it is attached to the release only.
GitHub's Source code ZIP/TAR.GZ archives are generated automatically; no separate source archive is attached.

> **SHA-256** of both release assets is available in `SHA256SUMS.txt` and repeated in the release notes.

---

## Screenshots

<table>
<tr>
<td width="50%"><img src="docs/screenshots/01-overview.png" alt="Overview"><br><sub><b>Overview</b> — device status, model details and quick actions</sub></td>
<td width="50%"><img src="docs/screenshots/02-unlock.png" alt="Unlock bootloader"><br><sub><b>Unlock bootloader</b> — native EDL schemes with a safety backup</sub></td>
</tr>
<tr>
<td><img src="docs/screenshots/03-magisk.png" alt="Magisk root"><br><sub><b>Magisk root</b> — read, patch and flash the boot image</sub></td>
<td><img src="docs/screenshots/04-variant.png" alt="Firmware variant"><br><sub><b>Firmware variant</b> — switch the branded firmware edition</sub></td>
</tr>
<tr>
<td><img src="docs/screenshots/05-edl-flash.png" alt="EDL full flash"><br><sub><b>EDL full flash</b> — every <code>rawprogram*.xml</code> of a firmware package</sub></td>
<td><img src="docs/screenshots/06-recovery.png" alt="Recovery"><br><sub><b>Recovery</b> — flash TWRP, boot it temporarily, or inject it into boot</sub></td>
</tr>
<tr>
<td><img src="docs/screenshots/07-partitions.png" alt="Partitions"><br><sub><b>Partitions</b> — inspect the live GPT and select a partition</sub></td>
<td><img src="docs/screenshots/08-manual-flash.png" alt="Flash any partition"><br><sub><b>Flash any partition</b> — image checks, write policy and readback</sub></td>
</tr>
<tr>
<td><img src="docs/screenshots/09-backup.png" alt="Backup and restore"><br><sub><b>Backup &amp; restore</b> — full EDL raw backup plus a flashable XML set</sub></td>
<td><img src="docs/screenshots/10-slots.png" alt="Slot manager"><br><sub><b>Slot manager</b> — A/B switching through fastboot, bootctl or GPT</sub></td>
</tr>
<tr>
<td><img src="docs/screenshots/11-qcn.png" alt="QCN and modem"><br><sub><b>QCN / modem</b> — backup and restore the radio configuration</sub></td>
<td><img src="docs/screenshots/12-tools.png" alt="Tools"><br><sub><b>Tools</b> — reboots, scrcpy, FRP/efisp, firehose</sub></td>
</tr>
<tr>
<td><img src="docs/screenshots/13-drivers.png" alt="Drivers"><br><sub><b>Drivers</b> — QDLoader driver and test-signing state</sub></td>
<td><img src="docs/screenshots/14-settings.png" alt="Settings"><br><sub><b>Settings</b> — language, theme, folders, defaults</sub></td>
</tr>
<tr>
<td colspan="2"><img src="docs/screenshots/15-logs.png" alt="Logs"><br><sub><b>Logs</b> — every command, exit code and error</sub></td>
</tr>
</table>

<sub>Screenshots show the desktop UI. No phone was connected while they were captured.</sub>

---

## What changed in 2.0.4

2.0.4 fixes the EDL backup diagnostic path. A non-zero QSaharaServer exit is no longer treated as a failed upload when a Firehose handoff marker is present, and the handoff is confirmed by a read-only configure/GPT probe. The backup GPT range is derived from the header geometry instead of a fixed offset, which removes the false NX769J CRC failure. Native tool output decoding now auto-detects UTF-16, strict UTF-8, CP1251, CP866 and GBK, including mixed lines where a Chinese prefix is followed by a Windows path. The suite has **89 offline tests**, all passing.

On a physical NX769J, a complete EDL backup, reboot and scrcpy were verified. The backup contains 106 images; all 106 match the manifest SHA-256 and size, all 12 GPT partitions and both GPT copies validate. 97 of 106 images are byte-identical to the previous ZTE Family Toolbox backup, including `super`, boot, init_boot and the static firmware. The 9 differences are expected mutable data; `recovery_a` is exact and `recovery_b` is a different custom recovery build. Flash/Restore and cable-pull recovery were not validated on hardware.

## What changed in 2.0.3

2.0.3 is a safety and recovery release. It adds operation-level journals for full flash, full restore and QCN restore, binds backups to a physical device, fixes the sector range used for partial images and adds image-based partition suggestions. It also adds recovery for an interrupted GPT transaction, a confirmed rollback of an interrupted full flash, bounded sparse validation and a separate **Flash any partition** page. The payload content is unchanged. All **80 offline tests** pass.

The 2.0.3 write paths were exercised only through the offline fake EDL/process harness. Partial-image semantics of the real bundled `fh_loader.exe`, real Firehose behaviour, recovery after a physical cable pull and the new GPT/rollback recovery paths have **not** been verified on a phone in this build environment.

| Area | Change |
|---|---|
| **Operation journals** | Full flash, full restore and QCN restore now have separate atomic journals. A started write leaves `write-started` or `recovery-required`; a corrupt, unknown-version or unfinished journal blocks new destructive operations. "Tool reported success" is kept separate from content readback. |
| **Safe full-restore resume** | Resume re-checks the same physical device, model, inputs, live GPT and geometry, then skips only partitions whose live readback already equals the backup SHA-256. Both GPT copies are written and verified as one transaction. |
| **GPT split recovery (P0-1)** | If a disconnect happens between the PrimaryGPT and BackupGPT writes, resume uses the geometry and both source files from the verified journal instead of trusting the inconsistent live GPT. It restores both copies, reads both back and only then continues the remaining restore. |
| **Full-flash rollback (P0-2)** | A `recovery-required` full flash can be rolled back only from its exact pre-flash backup, on the same verified physical device after rechecking manifest, images, GPT files and geometry. The rollback has its own journal and readback verification; the original journal is marked `rolled-back` only after success. |
| **Physical backup identity** | Full backup manifest format 4 stores a hashed, versioned physical-device fingerprint. A backup from another phone of the same model is not accepted as this phone's rollback point. Device-specific NV/calibration partitions are excluded when identity is unverified, and the backup UI lists every excluded category. |
| **QCN restore** | QCN restore records `qcn-restore-journal.json` before QCNTool starts, requires the rollback QCN and its hash, and binds the ADB serial to one DIAG COM through the same PnP ContainerId and instance; count-only or ambiguous multi-port mappings are refused. After a restart, recovery rechecks the phone, DIAG mapping and rollback hash before offering a separately confirmed rollback. Success is labelled `tool-reported; content not read back`. |
| **Partial image range** | The Firehose XML now receives the image size in sectors, not the whole GPT partition. Unaligned, empty and oversized images are refused before backup or write; readback verifies both the written prefix and the untouched tail. |
| **Sparse header checksum** | The Android sparse `image_checksum` is verified by streaming CRC32 over RAW/FILL/DONT_CARE data. Structural validity, header checksum, CRC chunks and content verification are reported separately. |
| **Manual write policy** | Manual writes classify the exact live GPT label as normal, boot chain, device-specific or GPT metadata. Sensitive writes require the exact label to be typed, a full-size image and a valid backup; device-specific writes also require matching physical identity. GPT writes stay blocked in the manual flow. |
| **Image suggestions** | A bounded LRU analyzer recognizes boot, vendor_boot, vbmeta, sparse, ext4/F2FS/EROFS, super and package files, ranks live GPT candidates with visible reasons, and never starts a write. A file fingerprint invalidates stale candidates, A/B boot images without an explicit slot never get High confidence, size-only matches stay Low, and LZ4 is reported as unsupported rather than guessed. Magiskboot runs only for boot-like images, with timeout, size limit and temp cleanup. |
| **Cancellation** | Cancellation during GPT reading or full backup is propagated instead of being recorded as a missing LUN or an incomplete backup. |

| Area | Change |
|---|---|
| **Manual partition flash** | The separate **Flash any partition** page can write an image to any partition by its exact live GPT label, including the slot suffix (for example `vendor_a` or `vendor_b`). Pick the live partition from the list or type the name, then select the image in Explorer or type its full path. |
| **Sparse images** | Sparse images are structurally and CRC validated, expanded to a temporary raw image, then handled by the same backup and readback path. |
| **Write safety** | Before writing, the app re-reads the live GPT and revalidates the LUN, start sector, sector count and sector size. It creates a complete backup of the original partition, writes the image at the start, verifies the written prefix and verifies that the remaining tail is untouched. GPT targets, empty files, malformed sparse images and oversized images are refused before any write. |
| **EDL confirmation** | The dialog no longer asks for a product code that EDL cannot report. It now uses a checkbox that names the selected model and product, for example `RedMagic 9 Pro (NX769J)`, and still refuses to continue until it is checked. |
| **Localization** | The new partition form, validation messages and the EDL confirmation are translated into English, Russian and Simplified Chinese. |

---

## What changed in 2.0.1

2.0.1 is a safety and correctness release. It closes the audit findings in the full-backup gate, BackupGPT geometry, GPT image validation, device selection, direct-unlock messaging, recovery journaling and resource integrity. All **52 offline tests** pass; EDL/flash/unlock behavior was not exercised on physical hardware in the build environment.

| Area | Change |
|---|---|
| **Full-flash backup gate** | Before Full Flash, every manifest field, partition image (existence, exact size, SHA-256, safe path, reparse points, duplicates), primary/backup GPT, XML set and live GPT layout is revalidated. Nothing is written if one file is missing or changed. |
| **BackupGPT geometry** | `NUM_DISK_SECTORS-N.` now requires `N` to equal the live backup GPT sector count (UFS 5, eMMC 33); zero, wrong and overflowing offsets are rejected before Firehose. |
| **GPT images** | PrimaryGPT/BackupGPT files must have the exact sector-size length, parse with valid header/entry CRCs, describe the same layout and agree with the XML programs and the live GPT. |
| **Recovery journal** | Every single-partition EDL write stores an atomic journal before writing. An interrupted, cancelled or failed write leaves `recovery-required` and blocks further destructive operations until the original image is restored and readback-verified. |
| **Device selection** | Automatic EDL reboots require exactly one eligible device, re-scan immediately before the command, and refuse ADB-unauthorized or changed targets. Multi-device and stale-target cases never reboot the first device. |
| **Direct unlock** | The direct fastboot scheme no longer claims to create a safety backup. It shows a separate no-backup warning and requires a typed `BACKUP` assertion that an external backup exists; no empty manifest is created. |
| **EDL → Fastboot** | After an EDL operation, the app asks for the actual fastboot serial and product and requires a typed physical confirmation instead of trusting a matching product code. |
| **Bootloader lock** | The UI and log separate `verified by app` (ADB verified-boot green, no root) from `user asserted` (fastboot cannot attest stock boot/init_boot). Existing root, product and post-lock checks remain fail-closed. |
| **Firmware paths** | XML images and firmware files are resolved through a reparse-safe real-path check, so junctions/symlinks cannot escape the package directory. |
| **QDLoader 9008** | COM ports are matched by devnode, ContainerId and parent chain instead of the first free COM name; ambiguous mappings produce a USB-only target and no arbitrary port. |
| **Sparse images** | Sparse CRC32 chunks are verified by streaming the expanded content without loading the whole image into RAM; a mismatch fails the preflight. |
| **Embedded payload** | The single-file build carries a generated manifest with every path, length and SHA-256. Extraction validates the full set before writing `.ready`; the versioned cache is re-extracted when the manifest identity changes. |
| **Diagnostics** | Unobserved background task exceptions are written to the log before being marked observed. |

---

## What changed in 2.0.0

The app now tracks **ZTE Family Toolbox 1.3.1** (previously 1.2.8-beta4). The upstream update added one menu item and refreshed the model database; everything else was re-verified against the new payload.

| Area | Change |
|---|---|
| **New page** | **Firmware variant** — writes the 32-byte branded-edition identifier into `ztecfg` at offset `4320`, with a full partition backup first, duplicate-value detection and an “unknown current variant” guard |
| **Model database** | 39 models (was 35). Added `NX711J`, `NX721J`, `NX769J` (the old `PQ83A01` row was split into Z60 Ultra and RedMagic 9), `NX733J` (`NX733J_NY` / `NX736J` aliases) and `NX799J` |
| **Unlock mappings** | AVB exploit paths for `NX733J` and `NX799J` (`anonymous1` / `8e`), matching the 1.3.1 batch file |
| **Payload** | 39 per-model folders, 11 `variantflag.csv` tables (converted GB18030 → UTF-8), refreshed `dev.csv` |
| **Localization** | Full translations of the new page in English, Russian and 简体中文 (538 keys per language) |
| **Tests** | 19 offline tests at the 2.0.0 release, including strict XML/GPT planning, slot rollback, pending-recovery states, sparse parsing, QCN identity matching and the `ztecfg` patch round-trip (52 tests in 2.0.1) |
| **Accessibility** | Sidebar entries now expose proper UI Automation names instead of a type name |
| **Docs** | This README, [CHANGELOG](CHANGELOG.md), [LICENSE](LICENSE), issue templates and screenshots |

<details>
<summary><b>Upstream 1.3.1 diff summary</b></summary>

- 219 files (was 203): 18 added, 2 removed, 5 modified.
- No `exe`, `dll` or `apk` was replaced — the update is data-only.
- Added: menu item 21 (`一键改定制`), `variantflag.csv` for 11 models, `NX711J`/`NX721J`/`NX769J`/`NX733J`/`NX799J` programmer folders.
- Removed: the old `PQ83A01` folder (split) and a debug-only `variantflag-test.csv`.
- Known upstream issue: `NX769J` lists `GEN_EU` with the same hex value as `GEN_CN`. The app keeps the value as published and marks the row as a duplicate instead of silently “fixing” it.

</details>

---

## Supported models

39 models are recognised from the bundled database. The unlock scheme decides which native flow runs:

| Scheme | Meaning |
|---|---|
| `flashabl` | Writes a patched `abl` in EDL, then unlocks in fastboot |
| `direct` | Fastboot unlock with an EDL safety backup |
| `avb` | AVB/UEFI exploit through the EDL programmer |
| `efisp` | `efisp` partition replacement |
| `special__*` | Device-specific flow (e.g. `special__P636A01`) |
| `n` | No bootloader unlock is offered — flashing and backups still work |

<details>
<summary><b>Full model table</b></summary>

| Product | Device | SoC | Unlock | Layout |
|---|---|---|---|---|
| `P636A01` | ZTE V890 | Snapdragon 660 | `special__P636A01` | `aonly` |
| `ailsa_ii` | ZTE Axon 7 | Snapdragon 820 | `special__ailsa_ii` | `aonly` |
| `P725A12` | ZTE Axon 11 5G / Axon 20 5G / Blade 20 Pro 5G | Snapdragon 765G | `flashabl` | `ab_rec` |
| `NX651J` | Nubia Play 5G | Snapdragon 765G | `direct` | `aonly` |
| `P768A02` | ZTE A31 5G / S30 Pro | Snapdragon 768G | `flashabl` | `ab_rec` |
| `NX563J` | Nubia Z17 | Snapdragon 835 | `direct` | `aonly` |
| `NX609J` | Nubia RedMagic | Snapdragon 835 | `direct` | `aonly` |
| `P845A02` | ZTE Axon 9 / Axon 9 Pro | Snapdragon 845 | `flashabl` | `ab` |
| `NX606J` | Nubia Z18 | Snapdragon 845 | `flashabl` | `aonly` |
| `NX616J` | Nubia X | Snapdragon 845 | `flashabl` | `aonly` |
| `NX619J` | Nubia RedMagic Mars | Snapdragon 845 | `direct` | `aonly` |
| `P855A01` | ZTE Axon 10 Pro (4G / 5G) | Snapdragon 855 | `flashabl` | `ab` |
| `TP1803` | Nubia Mini 5G | Snapdragon 855 | `direct` | `aonly` |
| `NX629J` | RedMagic 3 / 3S | Snapdragon 855 | `direct` | `aonly` |
| `P855A23` | China Mobile Pioneer X1 | Snapdragon 855 | `flashabl` | `aonly` |
| `P865A02` | ZTE Axon 10s Pro | Snapdragon 865 | `flashabl` | `ab` |
| `NX659J` | RedMagic 5G / 5S | Snapdragon 865 | `direct` | `aonly` |
| `P870A01` | ZTE Axon 30 5G / Axon 30S / Axon 40 Pro / A41 5G | Snapdragon 870 | `n` | `ab` |
| `P875A02` | ZTE A31 Pro 5G / Axon 30 Pro / Axon 30 Ultra / Nubia Z30 Pro / Pad 3D / RedMagic 6R | Snapdragon 888 | `flashabl` | `ab` |
| `NX669J` | RedMagic 6 / 6 Pro / 6S Pro | Snapdragon 888 | `direct` | `ab` |
| `NX701J` | ZTE Axon 40 Ultra / A41 Ultra / Nubia Z40 Pro | Snapdragon 8 Gen 1 | `n` | `ab_rec` |
| `NX679J` | RedMagic 7 / 7 Pro | Snapdragon 8 Gen 1 | `direct` | `ab_rec` |
| `NP01J` | ZTE Axon Pad / RedMagic Gaming Tablet | Snapdragon 8+ Gen 1 | `n` | `ab_rec` |
| `NX679S` | RedMagic 7S | Snapdragon 8+ Gen 1 | `direct` | `ab_rec` |
| `NX709S` | RedMagic 7S Pro | Snapdragon 8+ Gen 1 | `direct` | `ab_rec` |
| `NX711J` | ZTE Axon 60 Ultra / Nubia Z50 / Z50 Ultra / Z50S Pro / Z60S Pro | Snapdragon 8 Gen 2 | `flashabl` | `ab_rec` |
| `NP02J` | Nubia Pad 3D II / RedMagic Tablet 3D Explorer | Snapdragon 8 Gen 2 | `avb` | `ab_rec` |
| `NX729J` | RedMagic 8 series (China / Global) | Snapdragon 8 Gen 2 | `flashabl` | `ab_rec` |
| `NX721J` | Nubia Z60 Ultra (standard / photographer / starry) | Snapdragon 8 Gen 3 | `flashabl` | `ab_rec` |
| `NX769J` | RedMagic 9 series | Snapdragon 8 Gen 3 | `flashabl` | `ab_rec` |
| `NX779J` | RedMagic 10 Air | Snapdragon 8 Gen 3 | `avb` | `ab_rec` |
| `NP03J` | Nubia Tablet Pro / RedMagic Gaming Tablet Pro | Snapdragon 8 Gen 3 | `flashabl` | `ab_rec` |
| `NX733J` | Nubia Z70 Ultra (standard / New Year / Starry TD) | Snapdragon 8 Elite | `avb` | `ab_rec` |
| `NX737J` | Nubia Z70S Ultra Photographer Edition | Snapdragon 8 Elite | `avb` | `ab_rec` |
| `NX789J` | RedMagic 10 series | Snapdragon 8 Elite | `avb` | `ab_rec` |
| `NX799J` | RedMagic 11 Air | Snapdragon 8 Elite | `avb` | `ab_rec` |
| `NP05J` | RedMagic Gaming Tablet 3 Pro | Snapdragon 8 Elite | `avb` | `ab_rec` |
| `NX809J` | RedMagic 11 series | Snapdragon 8 Elite Gen 5 | `efisp` | `ab_rec` |
| `NX741J` | Nubia Z80 Ultra | Snapdragon 8 Elite Gen 5 | `efisp` | `ab_rec` |

</details>

### Firmware variants (new in 2.0.0)

11 models ship a `variantflag.csv` table with 25 branded editions in total:

| Model | Editions |
|---|---|
| `NX721J` | China standard, global standard, Europe, Starry Collector |
| `NX733J` | China standard, Starry Collector, Year of the Dragon, Bumblebee, Wuthering Waves ×2 |
| `NX737J`, `NX741J`, `NX769J`, `NX779J`, `NX789J`, `NX799J`, `NX809J`, `NP03J`, `NP05J` | China standard / global / collector / themed builds as published upstream |

A wrong variant does not unlock anything, but it can leave the phone on a themed bootloop. Flash only official firmware for the exact model afterwards.

---

## Quick start

1. **Download** either the 7z archive or the single-file executable from [Releases](../../releases/latest).
2. For the 7z build, extract it completely and keep `payload/` next to `ZteToolbox.exe`; the single-file build extracts its embedded payload automatically.
3. Right-click the executable → **Run as administrator** (needed for drivers, EDL and Windows test-signing state).
4. Pick the **exact** model in the model selector. The list uses English names and the product codes from `dev.csv`.
5. Connect the phone; the header and **Overview** page show the detected mode.
6. Choose a page. Destructive actions ask twice; EDL-based flows create a backup first. The direct fastboot unlock is explicitly marked as having no app-created backup.

> Do not launch the app through `dotnet ZteToolbox.dll` or a `.bat` wrapper — the executable is self-contained and detaches any inherited console.

---

## Pages

| Page | Operations |
|---|---|
| **Overview** | Mode, Android version, active slot, bootloader state, root manager/version, firmware identity, integrity warnings |
| **Unlock bootloader** | Fastboot unlock, native EDL schemes with a safety backup, two-step safety-confirmed locking, restore of the unlock backup. Direct fastboot unlock has no EDL backup and asks for an external-backup assertion |
| **Magisk root** | Read boot via ADB or EDL, patch with the bundled Magisk, flash through fastboot/ADB/EDL, install the APK |
| **Firmware variant** | Read, back up and patch the branded-edition identifier in `ztecfg` |
| **EDL full flash** | Extract ZIP/7z packages, flash every `rawprogram*.xml`, reboot |
| **Recovery** | Flash TWRP, boot it temporarily, inject recovery into boot on recovery-less devices |
| **Partitions** | Read GPT, dump a partition to an image, write a selected partition, wipe partitions |
| **Flash any partition** | Write a raw or sparse image to one exact live GPT partition, with a pre-write backup, exact range/readback checks and a candidate picker |
| **Backup & restore** | Full EDL raw backup of every readable partition, plus a flashable XML + image set |
| **Slot manager** | Detect the active A/B slot via ADB, fastboot or EDL; switch through fastboot, `bootctl` or GPT |
| **QCN / modem** | Back up and restore QCN, reboot into diagnostic mode |
| **Tools** | Reboot to system/recovery/bootloader/EDL/fastbootd, scrcpy, clear FRP, clear efisp, send firehose |
| **Drivers** | Install the bundled QDLoader driver, toggle Windows test signing, open the bundled installer |
| **Settings** | Language, Light/Dark/Auto theme, backup folder, Magisk APK, log drawer, defaults |
| **Logs** | Live log with filtering, copy, open folder, clear |

---

## Device detection

The selector only offers models from `payload\db\dev.csv`; Chinese and Russian system properties are never used as a model name. Aliases (`PQ83A01` → `NX769J`, `NX712J` → `NX711J`, `NX736J` → `NX733J`, …) resolve to the canonical product.

- **Modes:** Android (device/recovery/sideload/unauthorized), fastboot, fastbootd, Qualcomm QDLoader 9008, Qualcomm diagnostic.
- **Root:** Magisk, Magisk Kitsune/Delta, KernelSU, KernelSU Next, SukiSU Ultra, APatch, SuperSU, KingRoot and plain `su`. A manager installed without an active grant is reported separately.
- **Firmware:** LineageOS, Nubia/RedMagic ROM properties, build display ID and fingerprint (`REDMAGIC OS 11.0.4 MR1 EU`, `LineageOS 23.2`, …).
- **Bootloader state:** cross-checked from `ro.boot.flash.locked`, verified-boot and vbmeta state, secure-boot state, `/proc/cmdline` and fastboot `getvar`. Conflicting signals produce an explicit low-confidence warning instead of a wrong “Locked”/“Unlocked” badge.

---

## EDL (9008) requirements

1. Install the QDLoader driver from **Drivers** (test-signed; may require test signing and Secure Boot off).
2. Put the phone into EDL/9008 mode.
3. The app needs `payload\res\<PRODUCT>\devprg` for the selected model.
4. For a full flash, point it at a firmware folder with `rawprogram*.xml` + images, or at a ZIP/7z package.
5. Keep the phone connected and the battery charged — never unplug during reads or writes.

The app reads UFS/eMMC geometry, parses GPT, validates readback sizes, and touches only the primary GPT area for slot work.

---

## Firmware variant — how it works

1. Reads the `ztecfg` partition in EDL and saves a full image to the backup folder.
2. Decodes the current 32-byte identifier at offset `4320`.
3. Refuses to continue when the current value is not in the model's table (prevents writing on unknown firmware).
4. Patches the 32 bytes and writes the partition back, then reboots.

No bootloader unlock is needed, the serial number is not touched, but the partition *is* modified — the operation may require a data wipe for the new theme to appear.

---

## Bootloader locking — read this

Locking is offered only for models with a native lock plan, and it **never** uses the EDL unlock exploit — only `fastboot flashing lock`.

Two dialogs are shown; in both, **Yes is disabled for 3 seconds** while No/Escape works immediately. Only lock a phone that has:

- fully official firmware for the exact model and region,
- a stock boot image and stock recovery,
- no Magisk/KernelSU/APatch, AVB edits or custom recovery,
- a stable USB connection and enough battery.

A locked bootloader on modified firmware can hard-brick or bootloop the device.

---

## Tests

Offline tests live in `source/tests/ZteToolbox.Tests` and run without a phone (a fake EDL/process layer is injected):

```powershell
dotnet run --project source\tests\ZteToolbox.Tests
```

```text
PASS  XML plan selects rawprogram only and rejects patch XML
PASS  Synthetic GPT: alternate LBA, CRC and vbmeta_a removal
PASS  GPT backup uses physical LBA context, not file offset
PASS  EDL backup read range is derived from the backup header
PASS  eMMC 512-byte GPT backup uses 128x128 geometry
PASS  Backup GPT rejects CRC, LBA, GUID and range mismatches
PASS  Sahara exit 1 with Firehose marker requires a GPT probe
PASS  Sahara cancellation diagnostics are saved
PASS  Process runner preserves Unicode paths and legacy output
PASS  Process runner drains output after timeout
PASS  EDL diagnostic package contains only safe artifacts
PASS  flashabl unlock on NX769J slot b with fake EDL
PASS  Failed frp write leaves manifest and pending marker
PASS  Cancellation after the first unlock write still restores
PASS  Boot/recovery images must have an Android header
PASS  Full backup tamper is rejected before any write
PASS  Full backup path traversal is rejected
PASS  Full backup restores through the manifest preflight
PASS  AVB restore is bound to the boot partition GPT LUN
PASS  Flash plan rejects overlaps and hashes images
PASS  Slot switch is refused on a single-slot model
PASS  Slot switch rolls back all GPT copies on a write failure
PASS  Pending restore marker distinguishes missing, valid and corrupt
PASS  Model database exposes the 1.3.1 models and PQ83A01 alias
PASS  Variant table parses and patches ztecfg at offset 4320
PASS  Sparse parser validates chunks and rejects trailing bytes
PASS  Variant flag treats zero and truncated data as unproven
PASS  QCN backup identity gates restore
PASS  QCN restore journal blocks on interrupted writes
PASS  QCN cancellation leaves a recoverable journal
PASS  Safety policy classifies GPT labels
PASS  Device identity is stable and physically bound
PASS  Generic serials and conflicting containers are rejected
PASS  Destructive operation journal lifecycle
PASS  Latest backup requires the same physical device
PASS  Image analysis classifies and ranks candidates
PASS  Image analysis handles magiskboot failures
PASS  Image analysis rejects payload packages and cancellation
PASS  Image analysis invalidates its fingerprint and bounded cache
PASS  Image analysis keeps size-only/LZ4 suggestions safe
PASS  Device UI: reboot gating P1-1
PASS  Device UI: direct unlock wording P1-2
PASS  Device UI: EDL to fastboot reconfirmation P1-4
PASS  Device UI: bootloader lock refusals
PASS  Embedded payload manifest generation
PASS  Embedded payload extraction and stale marker
PASS  Embedded payload traversal rejected
PASS  Embedded payload wrong hash/size rejected
PASS  Unobserved task exception logged
PASS  PnP COM mapping is device-bound
PASS  Sparse CRC is verified across all blocks
PASS  Sparse expanded-size limit and cancellation
PASS  BackupGPT UFS symbolic offset
PASS  BackupGPT eMMC symbolic offset
PASS  BackupGPT table geometry
PASS  GPT image exact sizes
PASS  GPT image CRC validation
PASS  Primary and backup GPT mismatch
PASS  Full flash journal uses actual XML ranges
PASS  XML programs must match the GPT
PASS  Multiple XML files journal every program
PASS  Firmware symlink escape is rejected
PASS  Full backup preflight accepts a verified backup
PASS  Full flash rejects a different physical device
PASS  Full flash rejects an old backup format
PASS  Full backup preflight rejects a missing image
PASS  Full backup preflight rejects a tampered image
PASS  Full backup preflight rejects a wrong-size image
PASS  Full backup preflight rejects a tampered XML
PASS  Full backup preflight rejects a tampered backup GPT
PASS  Full backup preflight rejects duplicate partitions
PASS  Full backup preflight rejects an unaccounted live partition
PASS  Full backup preflight rejects traversal paths
PASS  Full backup preflight rejects reparse points
PASS  Partition journal blocks writes and recovers
PASS  Partition journal rejects a tampered backup
PASS  Partition journal corrupt state blocks writes
PASS  Partition journal state transitions
PASS  Full restore journal resumes after a failed write
PASS  Full restore recovers a torn GPT transaction
PASS  Full flash rollback restores the verified backup
PASS  Full restore cancellation after a write requires recovery
PASS  Full restore resume rejects a different device
PASS  Manual partition write preserves the tail and backs up
PASS  Manual partition write enforces exact sector boundaries
PASS  Manual partition write expands a sparse image
PASS  Manual partition write requires the exact slot name
PASS  Manual partition write rejects unsafe images
PASS  Manual partition and EDL confirmation localization

89/89 tests passed.
```

The tests need `source\payload` (or `source\..\build\payload`). Create a junction if your payload lives elsewhere:

```powershell
cmd /c mklink /J source\payload build\payload
```

---

## Build from source

Requirements: **.NET 10 SDK**, Windows x64.

```powershell
dotnet build   source\ZteToolbox.csproj -c Debug
dotnet run  --project source\tests\ZteToolbox.Tests

# Portable folder: ZteToolbox.exe + payload/
dotnet publish source\ZteToolbox.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=None -p:DebugSymbols=false

# All-in-one executable with the payload embedded
dotnet publish source\ZteToolbox.csproj -c Release -r win-x64 --self-contained true `
  -p:EmbedPayload=true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=None -p:DebugSymbols=false
```

The first publish command copies `payload/` next to the executable. The second bundles it into
`ZteToolbox.exe`, which extracts to `%LOCALAPPDATA%\ZteToolbox\payload\<version>` on first launch.
Full notes: [`source/BUILD-FROM-SOURCE.txt`](source/BUILD-FROM-SOURCE.txt).
Maintainers: release assets are built, verified and published by the [release workflow](.github/workflows/release.yml); local packaging rules are in [`scripts/README.md`](scripts/README.md).

---

## Repository layout

```text
.
├── .github/workflows/         # tag-triggered release pipeline
├── docs/screenshots/          # screenshots used in this README
├── scripts/                   # payload restore and release packaging
├── source/                    # C# / WPF application
│   ├── Models/                # device snapshot, model record, GPT, log entry
│   ├── Services/              # ADB, fastboot, EDL, QCN, GPT, payload, localization
│   ├── ViewModels/            # MainViewModel and helpers
│   ├── Views/                 # one XAML page per feature
│   ├── Localization/          # en / ru / zh-CN JSON tables
│   ├── Resources/             # themes and icon
│   └── tests/                 # offline test harness
├── CHANGELOG.md
├── LICENSE
└── README.md                  # payload/ and the archive live in Releases
```

### Payload layout

```text
payload/
├── tools/            adb, fastboot, fh_loader, QCN tools, scrcpy, …
├── res/<PRODUCT>/    devprg (EDL programmer), abl_unlock.elf/img, variantflag.csv
├── db/dev.csv        model database (UTF-8, 39 models)
├── android/          misc_wipedata.img and Android-side helpers
├── other/            frp_empty.img, efisp images, exploit folders
├── pic/  drivers/    UI assets and the QDLoader driver
└── Magisk29.0.apk
```

---

## Safety

**You are responsible for your own device.** This tool writes bootloaders, partitions and modem configuration.

- Make a full EDL backup before any write operation. A full flash now refuses to start without a complete, hash-verified backup of the connected device.
- Verify the exact model, region and firmware package. EDL cannot report the product code, so the app asks you to confirm the selected model with a physical-check checkbox before opening the programmer.
- Never flash a package or boot image built for another model.
- Never unplug USB or power off during EDL reads/writes.
- Keep the safety backup until the phone boots normally.
- Disconnect other phones: the app refuses ADB, fastboot and EDL writes when more than one target is visible.
- Restore only accepts the exact XML manifest written by the backup. Missing, extra, duplicate or tampered XML/images are rejected before the programmer starts.
- A corrupt or incomplete pending-recovery marker blocks every destructive operation until it is resolved; it is never deleted automatically.
- Slot switching journals the original primary and backup GPT of every affected LUN and rolls all of them back if one write fails.
- Full flash validates the live GPT, requires the complete backup, hashes the whole XML/image set immediately before Firehose, and verifies the GPT again after flashing.
- QCN restore requires a sidecar hash, a rollback QCN bound to the same physical phone, and a DIAG COM mapped to the ADB serial through PnP; an unverified import is a separate, explicit risk confirmation.
- QCN restore, FRP/efisp clearing, slot switching and bootloader locking are the riskiest operations.
- The bundled QDLoader test certificate is pinned by SHA-256 and shown before import; remove it from both Windows stores with the driver page when finished.

Validated on a RedMagic 9 (NX769J) running official firmware. Everything else is implemented from the upstream scripts and the documented flows — treat untested models as unverified until you try them on a non-critical device.

---

## Localization

English, Русский and 简体中文 (default: 简体中文) are embedded as JSON tables and switch live from the sidebar. Missing keys fall back to the English table, then to the hard-coded fallback string.

---

## Troubleshooting

| Symptom | Fix |
|---|---|
| “payload folder is missing” | Extract the complete archive; don't run the exe from inside the ZIP |
| A console window flashes | Launch `ZteToolbox.exe` directly (not `dotnet …`, not a `.bat`) |
| Device not detected | Enable USB debugging, accept the RSA prompt, install the phone/ADB driver, try another cable |
| 9008 port not found | Install the QDLoader driver, check Device Manager, try another USB port |
| fastboot can't see the phone | Install the Google/fastboot driver; prefer a USB 2.0 port |
| Root not detected | Grant root to `adb shell` in the manager and refresh |
| Lock button unavailable | The selected model has no native lock plan — do not force it |
| Antivirus warning | The payload contains low-level flashing tools; verify the release source before adding an exclusion |

---

## License

The application source is released under the [MIT License](LICENSE).
`payload/` contains third-party utilities (Qualcomm/Sahara/fh_loader, ADB/fastboot, Magisk tools, QCN tools, scrcpy) whose licenses and terms belong to their authors — see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Magisk is GPL-3.0; the bundled APK is redistributed unmodified.

This project is not affiliated with ZTE, Nubia or RedMagic. Flashing firmware can void your warranty.

---

## Русский / 中文

<details>
<summary><b>Кратко по-русски</b></summary>

Нативная замена оригинального ZTE Family Toolbox (обновлено до базы 1.3.1). Распакуйте архив целиком, запустите `ZteToolbox.exe` **от имени администратора** и не отделяйте папку `payload`. .NET устанавливать не нужно — сборка self-contained. Выберите точную модель, сделайте полную EDL-резервную копию, и только потом что-либо пишите. Новая страница «Вариант прошивки» меняет 32-байтовый идентификатор брендовой редакции в `ztecfg` (смещение 4320): разблокировка загрузчика не требуется, SN не меняется, но раздел перезаписывается, и для появления темы может потребоваться сброс данных. Блокировка загрузчика разрешена только на полностью официальной прошивке — приложение показывает два предупреждения, кнопка «Да» активна через 3 секунды.

</details>

<details>
<summary><b>简体中文摘要</b></summary>

这是原版「中兴家族工具箱」的原生 Windows 替代品，已同步到 1.3.1 的数据。请解压完整压缩包，直接以**管理员身份**运行 `ZteToolbox.exe`，并保持 `payload` 与 exe 同级；无需安装 .NET。先在「机型」中选择准确型号，刷机前务必做完整 EDL 备份。新增的「一键改定制」页面会修改 `ztecfg` 分区偏移 4320 处的 32 字节版本标识：无需解锁 BL、不改 SN，但会写入系统分区，定制主题可能需要清空数据后才会出现。锁定 Bootloader 仅限完全官方固件，应用会连续显示两次警告，「是」按钮 3 秒后才可用。

</details>