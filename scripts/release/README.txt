ZTE Family Toolbox {{VERSION}} - portable Windows x64
=====================================================

Contents
--------
ZteToolbox.exe          Native application (self-contained).
payload\                Required tools and per-model data. Do not separate it
                        from ZteToolbox.exe.
LICENSE                 MIT license for the application source.
THIRD-PARTY-NOTICES.md  Licenses and terms for bundled third-party tools.
README.txt              This file.

Quick start
-----------
1. Extract the whole archive to a writable folder. Do not run the program
   from inside the .7z archive and do not move ZteToolbox.exe away from the
   payload folder.
2. Run ZteToolbox.exe directly and approve the Windows administrator prompt.
3. Select the exact phone model before using any write operation.

Requirements
------------
- Windows 10 or Windows 11, x64.
- Administrator rights.
- .NET does not need to be installed.
- USB drivers for the phone and, for EDL mode, the QDLoader driver.

Safety
------
- Make a complete EDL backup before any write operation.
- A wrong image, model or firmware package can permanently brick the phone.
- Keep the phone connected and do not unplug USB during reads or writes.
- Real fh_loader/Firehose write semantics, physical Full Restore GPT recovery
  and Full Flash rollback after a physical cable pull have not been verified
  on hardware in this build environment.

Source code and checksums
-------------------------
The matching source code is available from the GitHub release page under
Source code (ZIP/TAR.GZ). SHA-256 checksums for the downloads are published
as SHA256SUMS.txt in the same release.
