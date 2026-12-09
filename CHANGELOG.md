# Changelog

All notable changes to this project are documented here.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses [Semantic Versioning](https://semver.org/).

---

## [2.0.2] — 2026-12-09

Manual single-partition flashing and a clearer EDL target confirmation. The payload is unchanged; the application version is 2.0.2.

### Added

- **Manual single-partition flash:** the Partitions page can write an image to any partition by its exact live GPT name, including the slot suffix (for example `vendor_a`). The image can be selected in Explorer or typed as a path. The app revalidates LUN, start sector and size against the live GPT, creates a full pre-write backup, writes only the image range and verifies both the image prefix and the untouched tail.
- **Sparse manual images:** sparse images are structurally and CRC validated, expanded to a temporary raw image, then handled by the same backup and readback path. Malformed, oversized and GPT-targeted writes are refused before any EDL write.

### Changed

- **EDL target confirmation:** the unclear product-code text input is replaced by a checkbox that names the selected model and product, for example `RedMagic 9 Pro (NX769J)`. The dialog is fully localized in English, Russian and Simplified Chinese.

### Tests

- Added 5 regression tests for manual writes, exact slot resolution, sparse expansion, unsafe-image refusal and localization. The suite now has **57 tests**, all passing.

## [2.0.1] — 2026-12-08

Safety and correctness release for the full-backup, GPT, device-selection and recovery paths. No payload content changed; the application version is 2.0.1.

### Fixed

- **Full-flash backup preflight (P0-1):** `ValidateFullBackupForFlashAsync` now shares the strict restore validator. It checks every manifest field, product, storage type, expected partition count, primary and backup GPT geometry/content, partition image existence, exact size, SHA-256, safe relative path, reparse points and duplicate records/files; it also requires the exact XML set and validates every `rawprogram` against the manifest and live GPT before Firehose.
- **BackupGPT address (P0-2):** a symbolic `NUM_DISK_SECTORS-N.` offset must equal the live backup GPT sector count (UFS 5, eMMC 33). Zero, non-numeric, overflowing and mismatched offsets are rejected before any write.
- **GPT image validation (P0-3):** PrimaryGPT and BackupGPT files must have the exact sector-size length, parse with valid header and partition-entry CRCs, describe the same disk and layout, and match the XML programs and live GPT. Empty, truncated, oversized and corrupt images are rejected.
- **Recovery journal (P1-3):** every single-partition EDL write atomically records `prepared`, `write-started`, `verified` or `recovery-required`. An interrupted or failed write blocks all further destructive operations until the original image is restored with model, storage, GPT geometry and backup SHA-256 checks. The error text names the backup and journal paths.
- **Multi-device EDL entry (P1-1):** automatic ADB/fastboot reboots require exactly one eligible device, refuse unauthorized/ambiguous/duplicate targets and re-scan immediately before the reboot command.
- **Direct fastboot unlock (P1-2):** the direct scheme no longer promises an EDL safety backup. It has a separate warning and requires a typed `BACKUP` assertion of an external backup; no empty manifest or false "backup complete" log is produced.
- **EDL-to-fastboot identity (P1-4):** after an EDL transition the app requires the actual fastboot serial and product plus a typed physical confirmation; the EDL confirmation cache is pruned when the target disappears.
- **Bootloader lock reporting:** `verified by app` (ADB verified-boot green, no root/Magisk) is separated from `user asserted` (fastboot cannot inspect stock boot/init_boot). Existing fail-closed checks are unchanged.
- **Firmware path containment (P2-2):** XML images and firmware paths are resolved through a reparse-safe final path, rejecting junctions/symlinks that escape the package.
- **QDLoader COM mapping (P2-1):** COM ports are associated through devnode, ContainerId and parent/child chains; an ambiguous mapping yields a USB-only 9008 target instead of an unrelated COM port.
- **Sparse CRC (P2-3):** CRC32 chunks are verified by streaming the expanded data; the expanded size is fail-closed if a CRC does not match. Structural validation remains separate.
- **Embedded payload (P2-4):** the single-file build embeds a generated manifest with every relative path, length and SHA-256. Extraction verifies the complete archive set before writing `.ready`; a changed manifest re-extracts the versioned cache, with traversal, ADS, reserved-name and reparse-point protection.
- **Background exceptions (P2-5):** unobserved task exceptions are logged before being marked observed.
- **Full-backup GPT files:** a safety backup now stores exactly `PrimaryGptSectors * sectorSize` (6 sectors on UFS, 34 on eMMC) instead of a 512 KiB probe, and the manifest/XML validator expects those exact sizes.

### Tests

- Added 33 regression tests for the fixes above; the suite now has **52 tests**, all passing.
- Coverage includes missing/tampered/wrong-size/traversal/reparse backup files, duplicate records, unaccounted live partitions, UFS/eMMC BackupGPT offsets, GPT CRCs and size mismatches, primary/backup disagreement, XML/package/live GPT mismatch, journal states and recovery, multi-device UI gating, direct-unlock wording, EDL-to-fastboot confirmation, payload manifest/extraction, PnP ambiguity and sparse CRC.
- Validation was offline (build plus fake EDL/process layer). No physical phone was used for EDL, flash or unlock testing in this release environment.

---

## [2.0.0] — 2026-12-08

Rebased on **ZTE Family Toolbox 1.3.1** (previously 1.2.8-beta4) and rebuilt the repository presentation.

### Added

- **Firmware variant page** (`一键改定制`, upstream menu item 21): reads the `ztecfg` partition in EDL, backs it up, decodes the current 32-byte identifier at offset `4320`, patches it with the hex value from the model's `variantflag.csv` and writes the partition back.
  - Aborts without writing when the current value is not present in the model's table.
  - Flags table rows that share the same hex value (upstream `NX769J` `GEN_EU` / `GEN_CN` duplicate).
  - No bootloader unlock and no serial-number change.
- `VariantFlagService` and `VariantFlagEntry`: header-driven CSV parser with UTF-8 → GB18030 → Latin-1 fallback, strict 32-byte hex validation and zero-padding.
- Model support for `NX711J`, `NX721J`, `NX769J`, `NX733J` and `NX799J`, including the new per-model EDL programmers and `variantflag.csv` tables (11 tables in total, converted GB18030 → UTF-8).
- AVB exploit mapping for `NX733J` and `NX799J` (`anonymous1` / `8e`).
- Localization keys for the new page and all variant names in English, Russian and 简体中文.
- Two offline tests: model-database coverage/aliases and the `ztecfg` variant patch round-trip.
- Repository files: rewritten `README.md` with badges, screenshots and a supported-model table, `CHANGELOG.md`, `LICENSE`, `THIRD-PARTY-NOTICES.md`, issue templates and `docs/screenshots/`.
- Sidebar entries now expose readable UI Automation names.
- Two release packages: a slim 7z with `ZteToolbox.exe`, `payload/` and `LICENSE` (no docs), and an all-in-one single-file executable with the payload embedded and extracted to `%LOCALAPPDATA%\ZteToolbox\payload\<version>` on first launch.

### Changed

- `PQ83A01` was split upstream into `NX721J` (Nubia Z60 Ultra) and `NX769J` (RedMagic 9). The alias direction was reversed: `PQ83A01` now resolves to `NX769J`.
- `NX737J` no longer aliases `NX799J`; `NX799J` is its own model (RedMagic 11 Air).
- Added aliases `NX712J` / `PQ82A01` → `NX711J` and `NX733J_NY` / `NX736J` → `NX733J`.
- Model database rebuilt from 1.3.1: 39 models (was 35), UTF-8 with BOM, blank lines between rows.
- English names for `P636A01` and `ailsa_ii`, plus a `Snapdragon 7 Gen 1` mapping.
- Version bumped to `2.0.0` in the project file, the UI and the documentation.
- Destructive writes are now fail-closed: pre-write partition backups with SHA-256, full readback verification, immutable flash preflight, typed EDL target confirmation, and a hard block when multiple ADB/fastboot devices are connected.
- Unlock recovery now records `backup-complete` / `payload-written` / `bootloader-confirmed` / `recovery-required` states, keeps the pending marker, and restores with a token independent of the cancelled operation.
- Patched boot images are checked against the actual bootloader state; boot/recovery images must carry a valid Android boot header and fit their partition.
- The bundled test driver certificate is pinned to its audited SHA-256, shown before import, and can be removed from both Windows stores without changing Secure Boot or test signing.
- 1.3.1 payload parity completed: all 15 `abl_unlock` resources, `NX789J\variantflag-test.csv`, the missing AVB UEFI image, and the original `abl_unlock.elf` naming for `efisp` models.
- Restore now trusts only a format-2 manifest: every XML and image has a recorded length and SHA-256, the exact file set is enforced, path escapes are rejected, and the live GPT must match the saved layout before any write.
- Pending-recovery markers are tri-state (`Missing` / `Valid` / `Corrupt`). A corrupt or unknown-version marker blocks destructive operations and is never deleted or overwritten automatically.
- EDL slot switching is transactional: the original primary and backup GPT of every affected LUN are journaled before the first write, a failure stops the operation and rolls back all copies with readback verification; a failed rollback leaves a separate recovery marker.
- Full flash now reads the live GPT, requires a complete backup of the same product and memory type, re-checks the exact rawprogram set against the live partition table, and re-hashes the complete snapshot immediately before Firehose.
- QCN backups record product plus a SHA-256 serial token. QCN restore requires matching sidecars and identity; an unverified import needs an explicit destructive confirmation. The restore result reports that NV content was not read back.
- Bootloader locking from ADB requires verified-boot state `green`; locking from fastboot requires the typed `LOCK` assertion because stock boot/init_boot cannot be inspected there. The app verifies `unlocked=no` after the command.
- ADB partition writes check the `sync` result, and the unified target guard rejects multiple ADB devices before reading or writing a partition.
- Secure Boot is reported as `Enabled`, `Disabled` or `Unknown` instead of treating an unreadable registry state as disabled.

### Removed

- The obsolete `PQ83A01` payload folder (its programmer is now `NX769J`).

---

## [1.0.0] — 2026-11-24

First public release: a native C#/WPF replacement for the batch-script toolbox, based on **1.2.8-beta4**.

### Added

- Native ADB, fastboot and EDL (Sahara/Firehose) integration — no `.bat` wrappers, no console windows.
- Pages: Overview, Unlock bootloader, Magisk root, EDL full flash, Recovery, Partitions, Backup & restore, Slot manager, QCN / modem, Tools, Drivers, Settings, Logs.
- Native unlock flows per `BlPlan` (`flashabl`, `direct`, `avb`, `efisp`, `special__*`) with a crash-safe `pending-restore.json` marker.
- Full EDL backup that also emits a flashable `rawprogram`/`patch` XML set.
- Device detection for ADB, fastboot, fastbootd, 9008 and diagnostic ports, with cross-checked bootloader state and an explicit low-confidence warning.
- Root detection for Magisk, KernelSU, SukiSU, APatch, SuperSU and KingRoot.
- Two-step, 3-second-delayed confirmation dialogs before locking the bootloader.
- Localization: 简体中文, English, Русский (live switching); Light / Dark / Auto themes.
- Bundled payload: ADB, fastboot, firehose tools, QCN utilities, scrcpy, Magisk 29.0 and per-model EDL programmers.
- Four offline tests covering the XML flash plan, GPT handling and the unlock/restore flow.

[2.0.2]: ../../releases/tag/v2.0.2
[2.0.1]: ../../releases/tag/v2.0.1
[2.0.0]: ../../releases/tag/v2.0.0
[1.0.0]: ../../releases/tag/v1.0.0