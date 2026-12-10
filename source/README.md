# ZTE Family Toolbox — Native Windows Edition

Version 2.0.4 · Windows 10/11 x64 · Administrator required

This is a native C#/WPF replacement for the original ZTE Family Toolbox 1.2.8-beta2. It does not launch or wrap the original `.bat` scripts. ADB, fastboot, EDL, QCN and the bundled payload tools are called directly by the application.

The UI follows a macOS System Settings / Cupertino style: rounded sidebar, grouped navigation, colored icons, light cards and animated page/log transitions. The application uses a custom blue/indigo ZT icon. Light, Dark and Auto themes are available; Auto follows the Windows app theme and updates while the app is running.

---

## 1. Quick start

1. Extract the whole release folder. Do not move only `ZteToolbox.exe`.
2. Keep the `payload` folder next to `ZteToolbox.exe`.
3. Run `ZteToolbox.exe` directly (double-click) and approve the Windows administrator prompt. The app is self-contained: .NET does not need to be installed. Do not start it with `dotnet ZteToolbox.dll` or a PowerShell script; use the native executable so no terminal window is involved.
4. Select the exact model in **Model** (the list uses English model names).
5. Connect the phone and wait for detection in the header/Overview.
6. Choose the required page from the sidebar.

If the app says the payload is missing, the folder was moved or extracted incorrectly. Put `payload` back beside the exe.

Supported UI languages: **简体中文 (default), English, Русский**. Change the language at the bottom of the sidebar.

## 2. What is included

| Page | Operations |
|---|---|
| Overview | Device mode, Android version, active slot, bootloader state, root manager/version, firmware identity, integrity warnings |
| Unlock bootloader | Fastboot unlock, native EDL unlock schemes, two-step safety-confirmed bootloader lock, restore unlock backup |
| Magisk root | Read boot via ADB or EDL, patch with Magisk, flash patched boot through fastboot/ADB/EDL, install Magisk APK |
| EDL full flash | Extract ZIP/7z packages, flash every `rawprogram*.xml` in a firmware folder, reboot |
| Recovery | Flash TWRP/recovery image, boot it temporarily, inject recovery into boot on recovery-less devices |
| Partitions | Read GPT, read selected partition to an image, write a selected partition, wipe selected partitions |
| Flash any partition | Write a raw or sparse image to one exact live GPT partition, with a pre-write backup, exact range/readback checks and an image candidate picker |
| Backup & restore | Full EDL raw backup of all readable partitions, flashable XML + images, full restore |
| Slot manager | Detect current A/B slot via ADB, fastboot or EDL; switch active slot via fastboot, `bootctl` or GPT |
| QCN / modem | Back up and restore QCN, reboot to diagnostic mode |
| Tools | Reboot to system/recovery/bootloader/EDL/fastbootd, scrcpy, clear FRP, clear efisp, send firehose |
| Drivers | Install the bundled Qualcomm QDLoader driver, enable/disable Windows test signing, open the bundled installer, restart Windows |
| Settings | Language, Light/Dark/Auto theme, backup folder, Magisk APK, log drawer, defaults |
| Logs | Live log with filtering, copy, open folder, clear |

All destructive actions ask for confirmation first.

## 3. Device detection

The app recognises:

- Android (ADB device/recovery/sideload/unauthorized)
- Fastboot and fastbootd
- Qualcomm HS-USB QDLoader 9008 (EDL)
- Qualcomm diagnostic ports

Device model names in the selector always come from the bundled English model database (`PQ83A01 · Nubia Z60 Ultra / RedMagic 9 series`), never from Chinese or Russian system properties.

Root detection checks `su` access, `su` paths, manager packages and manager version strings. It recognises Magisk, Magisk Kitsune/Delta, KernelSU, KernelSU Next, SukiSU Ultra, APatch, SuperSU, KingRoot and generic `su` root. Manager installed without an active root grant is shown separately.

Firmware detection uses LineageOS, Nubia/RedMagic ROM properties, build display ID and fingerprint. Examples: `RedMagic OS 11.04 EEA`, `LineageOS 23.2`, `Nubia OS 14.0.2`.

Bootloader state is cross-checked from `ro.boot.flash.locked`, verified-boot state, vbmeta device state, secure-boot state and `/proc/cmdline`, or from fastboot `getvar`. If signals disagree, or root is active while the bootloader reports locked, the UI shows a low-confidence/conflict warning instead of pretending the state is certain.

## 4. EDL (9008) requirements

1. Install the QDLoader driver from the **Drivers** page. The included driver is test-signed; Windows may require test signing and Secure Boot disabled.
2. Put the phone into EDL/9008 mode.
3. The app needs a programmer for the selected model under `payload\res\<PRODUCT>\devprg` (some models use a programmer folder).
4. For a full flash, select a firmware folder containing `rawprogram*.xml` and image files, or select a ZIP/7z package. Packages made for a different model can hard-brick the phone.
5. Keep the phone connected, keep enough free disk space, and do not unplug USB during reads/writes.

The app reads storage as UFS/eMMC, reads GPT and partition tables, validates readback sizes, and writes only the primary GPT area when a GPT operation is requested.

## 5. Bootloader locking — read this

Locking is available only for models that support it in the native app. Locking **never** uses the EDL unlock exploit; it uses `fastboot flashing lock` only.

Before locking, two warnings are shown in sequence:

1. **Are you sure you want to lock the bootloader?** — Yes/No.
2. **Do you confirm bootloader locking on `<English device name>`?** — includes the hard-brick/bootloop warning.

In both dialogs **Yes is disabled for 3 seconds**. No/back/Escape works immediately. The second dialog includes the English model name and product code.

Only lock when the phone has:

- fully official firmware for the exact model/region,
- a stock boot image,
- no Magisk/KernelSU/APatch or other system modifications,
- no custom recovery/AVB modifications,
- a stable USB connection and enough battery.

A locked bootloader with modified firmware can hard-brick or bootloop the phone. Unlocking normally wipes user data.

## 6. Driver / test-signing warning

The bundled Qualcomm QDLoader driver is test-signed. Installing it may require:

- disabling Secure Boot,
- enabling Windows test signing (`bcdedit /set testsigning on`),
- a Windows restart.

The app shows the current test-signing/Secure Boot state and asks before changing boot configuration. Test signing lowers Windows driver-signing protection; turn it off again when you no longer need the driver. Driver installation is performed with `pnputil`, and the bundled certificate is added to the trusted root/publisher stores.

## 7. Risks and current validation status

**Physical NX769J validation is partial.** A real NX769J session verified a complete EDL backup, the app's reboot path and scrcpy. The backup produced 106/106 manifest-valid images, all 12 GPT partitions and both GPT copies validated, and 97/106 images were byte-identical to the previous ZTE Family Toolbox backup; the 9 differences were mutable runtime/config/log partitions. Real ADB/fastboot/EDL/QCN writes, spoofed bootloader properties and actual firmware flashing were not validated on hardware.

All **89 offline tests** use a fake EDL/process runner. They prove application logic, validation order, journal transitions and failure handling, but they do **not** prove the semantics of the real bundled `fh_loader.exe` or Firehose. In particular, partial `rawprogram` writes, readback of the written prefix, preservation of the untouched tail, Full Restore recovery between the two GPT writes, and Full Flash rollback after a real cable pull still require a hardware smoke test on a non-critical, recoverable test device. Do not run those experiments on your only phone.

Recommended hardware smoke-test plan:

1. On a test device, flash one small non-critical partition and confirm the written prefix and the untouched tail by an independent readback.
2. Interrupt Full Restore between PrimaryGPT and BackupGPT, then reconnect and verify that recovery restores both copies before other steps.
3. Interrupt Full Flash during a batch, reconnect, and verify the explicitly confirmed rollback from the pre-flash backup, including both GPT copies.
4. Repeat the rollback and GPT recovery with a different test device to confirm that identity and backup binding reject it.
5. Record the real `fh_loader` version and exit output; fake-runner success is not a substitute.

Therefore:

- Treat every destructive operation as unverified until you test it on a non-critical device.
- Always make a full EDL backup first.
- Verify the exact model, region, firmware package and partition layout before flashing.
- Do not use a firmware package or boot image from another model.
- Do not disconnect USB, power off the phone, or close the app during EDL reads/writes.
- Keep the original safety backup until the phone boots normally.
- QCN restore, FRP/efisp clearing, slot switching and bootloader locking are especially risky.

The app is a tool, not a warranty. You are responsible for the device and data.

## 8. Logs and settings

- Settings: `%LOCALAPPDATA%\ZteToolbox\settings.json`
- Logs: `%LOCALAPPDATA%\ZteToolbox\logs\app-YYYYMMDD.log`
- Backups: default `%USERPROFILE%\Documents\ZTE Family Toolbox\Backups`
- EDL work files: `%LOCALAPPDATA%\ZteToolbox\work`

The theme is selected in **Settings → Appearance**. `Auto` reads the Windows app theme (`AppsUseLightTheme`) and switches live when Windows changes between light and dark. The choice is saved in `settings.json`.

The log drawer is closed by default. Use the **Logs** page or the log button in the header to inspect command output.

## 9. Build / publish

Requirements: .NET 10 SDK, Windows x64.

```powershell
dotnet build -c Debug
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=None -p:DebugSymbols=false
```

Published output is under:

```text
bin\Release\net10.0-windows\win-x64\publish\
```

The compact release contains only `ZteToolbox.exe`, the `payload` folder and `LICENSE`; the single-file build embeds the payload. The 7z build unpacks its native .NET runtime beside the exe and needs the `payload` folder kept next to it. The single-file exe extracts its embedded payload into `%LOCALAPPDATA%\ZteToolbox\payload\<version>` on first start.

## 10. Third-party components

`payload` contains Qualcomm/Sahara/fh_loader tools, ADB/fastboot, Magisk patch tools, QCN tools, scrcpy and other utilities. Their licences and terms belong to their respective authors. Do not redistribute the package commercially without checking those terms. The native UI code is the replacement implementation; the payload is required for low-level device communication.

## 11. Troubleshooting

- **“payload folder is missing”** — extract the complete release; do not run the exe from inside the ZIP.
- **A terminal or PowerShell window appears** — launch `ZteToolbox.exe` directly, not `dotnet ZteToolbox.dll` and not a `.ps1`/`.bat` launcher. The app detaches an inherited console on startup, and scrcpy now runs without a console window. If a terminal still appears, edit the shortcut so its target is the exe.
- **Device not detected** — enable USB debugging, accept the RSA prompt, install the phone/ADB driver, try another cable/port.
- **9008 port not found** — install the QDLoader driver, check Device Manager, try another USB port; some systems need test signing/Secure Boot changes.
- **fastboot cannot see the phone** — install the fastboot/Google USB driver; use a USB 2.0 port if USB 3.0 is unreliable.
- **Root not detected** — grant root access to ADB shell in the manager, then refresh; some managers need a few seconds.
- **Lock button unavailable** — the selected model has no native lock plan. Do not try to force a lock with an unlock exploit.
- **Antivirus warning** — the package contains low-level phone tools; verify the source and add an exclusion only if you trust the release.

---

### Кратко по-русски

Это нативная замена оригинального ZTE Family Toolbox. Запускайте `ZteToolbox.exe` напрямую от администратора, а не через `dotnet` или PowerShell; не отделяйте папку `payload`. Доступны светлая, тёмная и автоматическая темы (авто следует теме Windows). Выберите точную модель, сделайте полную EDL-резервную копию перед прошивкой. Блокировка загрузчика разрешена только на полностью официальной прошивке; приложение показывает два предупреждения, кнопка «Да» активна через 3 секунды. Проверка на реальном устройстве не проводилась — все опасные операции выполняйте на свой риск.

### 简体中文摘要

这是原版 ZTE Family Toolbox 的原生 Windows 替代品。请直接以管理员身份运行 `ZteToolbox.exe`（不要通过 `dotnet` 或 PowerShell 启动），并保持 `payload` 文件夹与 exe 同级。支持浅色、深色和自动主题（自动跟随 Windows 应用主题）。选择准确机型；刷机前先做完整 EDL 备份。锁定 Bootloader 只允许在完全官方固件上使用；应用会连续显示两次警告，第二次包含英文机型名，且“是”按钮在 3 秒后才可用。开发环境没有真实手机，所有破坏性操作请自行承担风险。
