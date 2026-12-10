ZTE Family Toolbox 2.0.4 — native Windows edition
====================================================

Release assets
--------------
ZTE-Toolbox-2.0.4-win-x64.7z
  ZteToolbox.exe (self-contained, no .NET install needed) and payload\.
  Keep payload next to the executable. Run ZteToolbox.exe directly as
  administrator, not through dotnet or PowerShell.

ZTE-Toolbox-2.0.4-single.exe
  One self-contained executable with the payload embedded. On first launch
  it extracts payload to %LOCALAPPDATA%\ZteToolbox\payload\<version>.

SHA256SUMS.txt
  SHA-256 checksums for both downloads. GitHub also generates the Source code
  ZIP/TAR.GZ automatically; no separate source archive is attached.

What changed in 2.0.4
---------------------
- EDL diagnostics: a non-zero QSaharaServer exit is accepted after a verified
  Firehose handoff marker, and the handoff needs a read-only GPT probe.
- Backup GPT range and validation are derived from the backup header geometry;
  the false NX769J "partition entry array CRC" failure is fixed.
- Tool output decoding auto-detects UTF-16, strict UTF-8, CP1251, CP866 and GBK,
  including mixed Chinese-prefix + Windows-path lines.
- Sahara diagnostics are saved on cancellation and timeout; session.json is
  written before the handshake.

Important
---------
- Administrator rights are required.
- Make a complete EDL backup before any write operation.
- All 89 offline tests pass. On a physical NX769J, a complete EDL backup,
  reboot and scrcpy were verified; 106/106 manifest hashes were valid and
  97/106 images matched the previous backup. The 9 differences are mutable
  data, including a different recovery_b build.
- Real fh_loader/Firehose writes, Full Restore GPT recovery and Full Flash
  rollback after a real cable pull remain unverified on hardware.
- A wrong image, model or firmware package can permanently brick the phone.
