# Release packaging

The release workflow is [.github/workflows/release.yml](../.github/workflows/release.yml). It runs on every pushed tag matching `vX.Y.Z` and refuses to touch an existing GitHub Release.

## What the workflow does

1. Checks that the tag version matches `<Version>` in `source/ZteToolbox.csproj`.
2. Restores the approved binary payload into `source/payload` and verifies its expected files.
3. Restores, builds and runs the offline test suite. Debug and Release builds are logged.
4. Publishes the portable and single-file variants.
5. Calls `scripts/New-ReleasePackage.ps1` to assemble the portable archive, add the package README/license/notices, generate `SHA256SUMS.txt`, verify the archive contents byte-for-byte, and render the release notes.
6. Fails if the release staging directory contains anything outside the allowlist:

   ```text
   ZTE-Toolbox-<version>-win-x64.7z
   ZTE-Toolbox-<version>-single.exe
   SHA256SUMS.txt
   ```

7. Uploads full build and test logs as a GitHub Actions artifact, then publishes only the three allowlisted assets. GitHub's automatic Source code ZIP/TAR.GZ archives remain available.

## Payload source

The payload is intentionally not stored in git. The workflow downloads it from the approved release archive and verifies its SHA-256 before extraction. Defaults are the payload from the existing v2.0.4 portable archive.

To change the payload baseline without editing the workflow, set these repository variables:

- `PAYLOAD_ARCHIVE_URL`
- `PAYLOAD_ARCHIVE_SHA256`

The archive must contain a `payload/` directory with at least `tools/adb.exe`, `tools/fh_loader.exe`, `db/dev.csv`, `res/` and `Magisk29.0.apk`. `scripts/Restore-Payload.ps1` rejects an incomplete payload instead of building a package without it.

## Local validation

The packaging script can be run against an existing publish directory:

```powershell
./scripts/New-ReleasePackage.ps1 `
  -Version 2.0.4 `
  -PortableDirectory build/release-2.0.4-final `
  -SingleExe build/package-2.0.4-final/ZTE-Toolbox-2.0.4-single.exe `
  -OutputDirectory build/package-check/release `
  -NotesPath build/package-check/ci/release-notes.md
```

The output directory must be empty. The script rejects unknown root files, `bin/`, `obj/`, `.vs/`, `TestResults/` and `.pdb` files, checks the binary version metadata, verifies both SHA-256 values twice, and renders the release notes from `scripts/release/RELEASE-NOTES.md`.

## Rules

- Do not rerun the workflow to replace assets of an already published release. Publish a new version instead.
- Do not add `.diff`, `files.txt`, `verification.txt`, test logs or a curated source archive to Release assets.
- Do not change `payload/` content while packaging. Packaging only copies the already approved payload.
