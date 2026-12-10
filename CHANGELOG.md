# Changelog

All notable changes to this project are documented here.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses [Semantic Versioning](https://semver.org/).

---

## [2.0.4] — 2026-12-10

EDL backup diagnostic fix. The payload content is unchanged; the application version is 2.0.4.

### Fixed

- **Sahara handoff (P0):** a non-zero QSaharaServer exit code is no longer treated as a failed upload when the process emitted a Firehose handoff marker. The candidate handoff still requires a read-only Firehose configure and GPT probe before the EDL session is accepted; timeouts, missing markers and failed probes remain fatal.
- **Backup GPT range and validation (P0):** the backup read range is now derived from the backup header's `PartitionEntryLBA`, entry count, entry size and sector size, including vendor gap sectors. Entry offsets are calculated from the physical buffer start LBA instead of a fixed "entries before header" layout. Header/entry CRCs, current/alternate LBAs, disk GUID, usable range and read bounds are validated independently against the primary GPT.
- **NX769J false failure:** the real 20480-byte backup block contains a 1-sector entry array at offset 0, three gap sectors and the backup header at offset 16384. The old heuristic calculated offset 12288; the fixed parser calculates offset 0 and verifies stored/computed CRC `0x1bc435ed`. The reported backup GPT CRC error was a parser offset defect, not proven device damage.
- **Native tool output:** raw stdout/stderr bytes are preserved, ASCII handoff markers are checked on raw bytes, and display text is decoded from UTF-16, strict UTF-8 or Windows OEM/ANSI without assuming UTF-8. Mixed lines that contain a GBK Chinese prefix and a Windows path are split at the drive path so the Cyrillic path is decoded as ANSI instead of corrupting it as GBK. Output is drained after a timeout or cancellation instead of being discarded with the cancelled read task.
- **Sahara diagnostics on stop:** `sahara_output.txt` is now written even when the operation is cancelled or times out, with explicit `timedOut`, `cancelled` and byte-count fields. If QSaharaServer produced no output because it was still waiting for the phone's hello, the file says so instead of looking like a healthy empty run.
- **EDL hello timeout:** the programmer handshake is limited to 90 seconds and the error now tells the user to re-enter 9008 mode from a powered-off phone and try another USB port or cable.

### Added

- **EDL diagnostics export:** the Logs page can create a support ZIP with GPT metadata/CRCs, probe files, Sahara output, `port_trace.txt`, session metadata and two newest app logs. Partition images, QCN/NV, IMEI, serial numbers and userdata are excluded; the Windows username is masked in text artifacts.
- **Session metadata:** new EDL sessions write `session.json` before the programmer handshake, then update it to `ready`, `failed` or `cancelled`. A failed session is therefore visible in the diagnostics export instead of an older successful session being selected.

### Tests

- The suite now has **89 tests**, all passing. Coverage includes the Sahara exit-1/marker/probe matrix, cancellation diagnostics, timeout output draining, dynamic backup ranges for UFS and eMMC, CRC/LBA/GUID/range rejection, Cyrillic paths, mixed GBK/ANSI paths and legacy output, and the diagnostic-package allowlist/masking.
- Real NX769J GPT files were verified offline: both copies parse, all CRCs match and all 12 partitions agree.
- A physical NX769J session was verified for this build: a complete EDL backup finished with 106/106 manifest hashes valid, reboot worked and scrcpy worked. 97 of 106 images are byte-identical to the previous ZTE Family Toolbox backup (2026-12-04), including `super`, boot, init_boot and all static firmware; the 9 differences are mutable partitions (`frp`, `logfs`, `metadata`, `modemst1`, `modemst2`, `persist`, `recovery_b`, `xbl_sc_logs`, `ztecfg`). `recovery_a` is exact; `recovery_b` is a different custom recovery build (+3,100 bytes ramdisk), not a read error. Flash, full restore and cable-pull recovery remain unverified on hardware.

---

## [2.0.3] — 2026-12-09

Safety and recovery release. The payload content is unchanged; the application version is 2.0.3.

### Added

- **Full operation journals:** a separate atomic `destructive-operation-journal.json` tracks `FullFlash` and `FullRestore` from `prepared` through `write-started`, `recovery-required`, `completed-tool-reported` and `verified`. Full flash never claims `verified` from a tool exit code alone.
- **Full-restore resume:** resume revalidates the same physical device, model, input SHA-256 values, live GPT and geometry, then rewrites only steps whose live readback does not already equal the target SHA-256. Primary and backup GPT are one journaled transaction with readback of both copies.
- **QCN restore journal:** `qcn-restore-journal.json` is saved as `prepared` before QCNTool starts and `write-started` immediately before the process, and becomes `recovery-required` on error or cancellation. A corrupt or unfinished journal blocks new destructive operations. On startup, recovery revalidates the same physical phone, DIAG mapping, rollback path and rollback SHA-256 before offering to write the pre-restore QCN backup; QCNTool success is reported as tool-reported, never readback-verified.
- **Physical backup identity:** full backup manifest format 4 records a hashed, versioned physical-device fingerprint, its source and confidence. Old manifests without identity fail closed, and `FindLatestCompleteBackup` accepts only a complete backup from the same physical phone.
- **Device-specific backup policy:** NV/calibration/identity partitions are excluded when the device identity is unverified, recorded separately when included, and the backup completion dialog lists excluded userdata, device-specific and other policy partitions plus the exact completeness scope.
- **Manual write risk policy:** live GPT labels are classified as normal, boot chain, device-specific or GPT metadata. Sensitive writes require a typed exact label; device-specific writes also require matching identity; GPT targets remain blocked in the manual flow.
- **Image analysis:** a bounded analyzer recognizes Android boot, vendor_boot, AVB vbmeta, sparse, ext4, F2FS, EROFS, super and package formats; ranks live GPT candidates with reasons and confidence; handles explicit and ambiguous slots; caches by path, length, timestamp and header hash; and limits `magiskboot` to boot-like images with an 8-12 second timeout and temp-directory cleanup.
- **Analysis UI:** the **Flash any partition** page shows the detected kind, original/expanded size, sparse structural/header/CRC status, up to five candidates with LUN, size, confidence and localized reasons, and warnings. Selecting a candidate only fills the partition name; nothing is written automatically.
- **Separate manual-flash page:** "Flash any partition" is now its own sidebar section instead of a card inside Partitions. It includes a picker fed by the live GPT, the image analyzer and the full pre-write confirmation flow.
- **Full-flash rollback:** a full flash left in `recovery-required` now has a separately confirmed rollback from its exact pre-flash backup, with a child journal, same-device revalidation, input rehashing, GPT/partition readback and a terminal `rolled-back` state for the original operation.
- **GPT split recovery:** a full restore interrupted between the PrimaryGPT and BackupGPT writes can resume from trusted journal geometry and source files without requiring a consistent live GPT.

### Fixed

- **Full Restore GPT transaction (P0-1):** recovery after a disconnect between the two GPT writes uses the journal-recorded LUN/start/count and verified backup files, checks device identity and capacity first, rewrites both copies in order, reads both back, and only then continues the remaining restore.
- **Full Flash rollback (P0-2):** rollback is allowed only for a `FullFlash` journal in `recovery-required`, only from its recorded backup folder, only on the same verified physical device, and only after the manifest, every image, both GPT files and LUN geometry are rehashed. Failure or cancellation keeps rollback recovery required and blocks other destructive operations.
- **Bounded sparse validation (P1-1):** `Validate` accepts a cancellation token and an expanded-size limit, checks the target partition before any CRC pass or temporary file, and the UI runs the full validation off the UI thread. Oversized or cancelled expansions leave no temporary image.
- **A/B image confidence (P1-2):** a boot-like image without an explicit slot suffix can never receive High confidence when the live GPT has `_a`/`_b` candidates. Both candidates remain visible with `slot-ambiguous`.
- **Size-only candidates (P1-3):** an unknown image whose expanded size exactly matches a partition is offered only at Low confidence with an explicit `exact size only` reason; oversized images are excluded.
- **LZ4 and nested extensions (P1-4):** known extensions are stripped repeatedly, LZ4 frames are detected and reported as a compressed image that must be unpacked first. The app deliberately does not decompress or guess a partition for LZ4 without a verified unpacker.
- **Analysis fingerprint and cache (P1-5):** results store a canonical path, length, timestamp and bounded header/tail fingerprint. Candidate apply and the destructive write recheck it, and the analyzer cache is bounded, evicts old entries and drops failed/cancelled work.
- **Batch progress honesty (P2-2):** the full-flash journal now records each XML program's real LUN, label, start sector, sector count, sector size and sparse flag. Symbolic BackupGPT starts are resolved against the live GPT. Recovery shows "batch in progress — exact in-flight program unknown" instead of a fabricated current step.
- **Generic serials (P2-3):** placeholder/generic serials are not accepted as verified physical identity, and two conflicting ContainerIds in one USB mode are rejected instead of silently choosing one.
- **Partial-image Firehose range (P0-3):** `num_partition_sectors` now reflects the actual image size instead of the full GPT partition. Empty, unaligned and oversized images are rejected before backup or Firehose; readback verifies the written prefix and unchanged tail; any mismatch leaves `recovery-required`.
- **QCN DIAG identity:** restore requires a non-empty ADB serial and a selected DIAG COM whose PnP instance and ContainerId match that ADB serial. Count-only matching, missing containers and ambiguous multi-port mappings are refused instead of selecting the first port; recovery repeats the same physical mapping check.
- **Sparse header checksum:** `image_checksum` is read from the sparse header and verified by streaming CRC32 over RAW/FILL/DONT_CARE data. Analysis reports `StructuralValid`, `HeaderChecksumPresent`, `HeaderChecksumVerified`, `CrcChunksVerified` and `ContentChecksumVerified` separately.
- **Cancellation (P1-3):** cancellation during GPT reads and full backup is rethrown instead of being converted into a missing LUN or an ordinary backup error.
- **Sparse classification:** the analyzer derives `IsSparse` from the detected image kind, so sparse images are validated and expanded-size ranked correctly.
- **Full Restore terminal state:** the bootable-drive command cannot be read back, so its journal step is marked `tool-reported` and the operation ends at `completed-tool-reported` instead of `verified`. All partition and GPT ranges are still read back and compared with the backup SHA-256; only the boot setting is not overclaimed.

### Tests

- Added regression coverage for operation-journal lifecycles and corruption, same-device backup selection, old-format rejection, full-restore resume/cancellation and identity mismatch, GPT split recovery and full-flash rollback, QCN interrupted and cancelled writes, sparse header checksums and bounded expansion/cancellation, image-analyzer classification/ranking/caching/fingerprint invalidation/A-B and size-only/LZ4 safety, generic serial rejection, symbolic BackupGPT journal ranges, manual write risk policy and exact sector-boundary writes.
- The suite now has **80 tests**, all passing.
- All 2.0.3 verification was offline: Debug/Release builds plus fake ADB/fastboot/EDL/QCN process runners. No physical phone was used; real `fh_loader` partial-write semantics, real Firehose recovery, Full Restore GPT recovery and Full Flash rollback after a physical cable pull remain unverified. The hardware smoke-test plan is listed in `source/README.md`.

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