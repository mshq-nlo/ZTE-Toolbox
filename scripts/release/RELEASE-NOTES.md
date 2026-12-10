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

The complete offline test suite passed, and the Debug and Release builds completed with 0 warnings and 0 errors. Tests use fake ADB, fastboot, EDL and QCN runners; they do not replace a physical phone.

### Hardware verification limits

Physical-device Flash/Restore and cable-pull recovery scenarios have not yet been validated on hardware. In particular, real `fh_loader` partial-write semantics, physical Full Restore GPT recovery and Full Flash rollback after a cable pull remain unverified. Make a complete EDL backup before any write and keep the phone connected during reads and writes.

Source code is available in the automatically generated GitHub **Source code (ZIP)** and **Source code (TAR.GZ)** archives for this tag.
