# Third-party notices

The MIT license in [LICENSE](LICENSE) applies to the application source in `source/`.
The `payload/` folder shipped in the release archive contains unmodified third-party
tools. They are redistributed for interoperability only, and their own licenses and
terms of use take precedence over the MIT license of this project.

| Component | Location | License / terms |
|---|---|---|
| **Magisk** (`Magisk29.0.apk`, `magiskboot`, `magiskinit`, stub APK) | `payload/Magisk29.0.apk`, `payload/tools/magisk*` | GPL-3.0 — © John Wu and Magisk contributors — <https://github.com/topjohnwu/Magisk> |
| **Android platform-tools** (`adb.exe`, `fastboot.exe`, `AdbWinApi.dll`, `AdbWinUsbApi.dll`) | `payload/tools/` | Apache-2.0 / Android SDK terms — © The Android Open Source Project |
| **Qualcomm Firehose tools** (`fh_loader.exe`, `QSaharaServer.exe`, related DLLs) | `payload/tools/` | Proprietary Qualcomm tooling, redistributed as part of the original toolbox payload |
| **QDLoader driver** (test-signed `.inf`/`.cat`/`.sys`) | `payload/drivers/` | Proprietary Qualcomm driver package |
| **scrcpy** (`scrcpy.exe`, `scrcpy-server.jar`, `adb` helpers) | `payload/tools/` | Apache-2.0 — © Genymobile / scrcpy contributors — <https://github.com/Genymobile/scrcpy> |
| **QCN / DIAG utilities** (`Qspt`, `diag` helpers, `qcn` tools) | `payload/tools/`, `payload/other/` | Distributed with the original ZTE Family Toolbox; authorship belongs to their respective authors |
| **AVB / UEFI exploit images** (`abl_unlock.*`, `uefi_unlock_*`, `efisp_empty.img`, `anonymous1`, `Littlenine`) | `payload/res/`, `payload/other/` | Community research artefacts distributed with the original toolbox |
| **Model database** (`dev.csv`, `variantflag.csv`) | `payload/db/`, `payload/res/*/` | Data extracted from the upstream ZTE Family Toolbox 1.3.1 package |

## Notes

- The bundled `Magisk29.0.apk` is redistributed **unmodified**. Its GPL-3.0 source is available from the upstream project; the corresponding source offer is satisfied by that public repository.
- The Qualcomm programmers (`devprg`) and the QDLoader driver are vendor binaries. Do not redistribute them commercially; check Qualcomm's terms before any redistribution.
- If you are a rights holder and want an artefact removed, open an issue and it will be deleted from the release archive.

## Trademarks

ZTE, Nubia, RedMagic, Qualcomm, Snapdragon, Android and Magisk are trademarks or
registered trademarks of their respective owners. This project is an independent,
unofficial tool and is not affiliated with, endorsed by or supported by any of them.