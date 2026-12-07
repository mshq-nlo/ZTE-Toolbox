## What changed

<!-- One or two sentences. Link the issue if there is one. -->

## Type

- [ ] Bug fix
- [ ] New operation or page
- [ ] Model / payload data update
- [ ] Localization
- [ ] UI / theme
- [ ] Build, docs or CI

## How it was tested

- [ ] `dotnet build` succeeds
- [ ] `dotnet run --project source\tests\ZteToolbox.Tests` — all tests pass
- [ ] Manually verified on a real device: <!-- model + mode, or "not tested on hardware" -->

## Safety check

- [ ] The change does not add a new write path without a backup and a confirmation dialog
- [ ] Destructive operations still create `pending-restore.json` where applicable
- [ ] No IMEI, serial numbers, QCN dumps or personal data are included in this PR