ZTE Family Toolbox 2.0.3 — native Windows edition
====================================================

Release assets
--------------
ZTE-Toolbox-2.0.3-win-x64.7z
  ZteToolbox.exe (self-contained, no .NET install needed) and payload\.
  Keep payload next to the executable. Run ZteToolbox.exe directly as
  administrator, not through dotnet or PowerShell.

ZTE-Toolbox-2.0.3-single.exe
  One self-contained executable with the payload embedded. On first launch
  it extracts payload to %LOCALAPPDATA%\ZteToolbox\payload\<version>.

ZTE-Toolbox-2.0.3-source.zip
  Full C#/WPF source tree, offline tests and documentation. The payload is
  not duplicated in the source archive; use the release payload folder.

Important
---------
- Administrator rights are required.
- Make a complete EDL backup before any write operation.
- The UI and all 80 offline tests were verified without a physical phone.
  Real fh_loader/Firehose writes, Full Restore GPT recovery and Full Flash
  rollback after a real cable pull remain unverified on hardware.
- A wrong image, model or firmware package can permanently brick the phone.
