**ZTE Family Toolbox {{VERSION}}** is a native Windows 10/11 x64 build for ZTE, Nubia and RedMagic phones.

| Download | Contents |
|---|---|
| `ZTE-Toolbox-{{VERSION}}-win-x64.7z` | Portable build: `ZteToolbox.exe`, the required `payload/` folder and license/notice files ({{SIZE_7Z}}) |
| `ZTE-Toolbox-{{VERSION}}-single.exe` | One self-contained executable with the payload embedded ({{SIZE_SINGLE}}) |
| `SHA256SUMS.txt` | SHA-256 checksums for both downloads |

The portable **.7z** is the recommended download: extract it completely and keep `payload` next to `ZteToolbox.exe`. The **single.exe** needs no separate payload folder; on first launch it extracts the bundled payload to `%LOCALAPPDATA%\ZteToolbox\payload\<version>`. Both variants need administrator rights and do not require a .NET installation.

**SHA-256**

```text
{{SHA256_7Z}}  ZTE-Toolbox-{{VERSION}}-win-x64.7z
{{SHA256_SINGLE}}  ZTE-Toolbox-{{VERSION}}-single.exe
```

The same values are attached as `SHA256SUMS.txt`. Verify them after downloading.

### Tests and verification

The complete offline test suite passed (**89/89**), and the Debug and Release builds completed with 0 errors. Tests use fake ADB, fastboot, EDL and QCN runners; they do not replace a physical phone. A NuGet vulnerability-index warning may appear when the index is not reachable.

On a physical NX769J, the following were verified for this build:

- **EDL full backup:** 106/106 image hashes and sizes match `backup.json`; all 12 GPT partitions and the primary/backup GPT files validate.
- **Reboot:** the app's reboot path worked.
- **scrcpy:** screen mirroring launched and worked.

A byte comparison with the previous backup found **97/106 images identical**, including `super`, boot, init_boot, vendor_boot and the static firmware partitions. The 9 differences are expected mutable data (`frp`, `logfs`, `metadata`, `modemst1`, `modemst2`, `persist`, `recovery_b`, `xbl_sc_logs`, `ztecfg`). `recovery_a` is identical; `recovery_b` is a different custom recovery build (ramdisk +3,100 bytes), not a read error.

### Hardware verification limits

Physical-device Flash/Restore and cable-pull recovery scenarios have not yet been validated on hardware. In particular, real `fh_loader` partial-write semantics, physical Full Restore GPT recovery and Full Flash rollback after a cable pull remain unverified. Make a complete EDL backup before any write and keep the phone connected during reads and writes.

Source code is available in the automatically generated GitHub **Source code (ZIP)** and **Source code (TAR.GZ)** archives for this tag.
