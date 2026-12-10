[CmdletBinding()]
param(
    [string]$Destination = '',
    [Parameter(Mandatory)][string]$ArchiveUrl,
    [Parameter(Mandatory)][string]$ArchiveSha256,
    [string]$SevenZipPath = ''
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseCommon.ps1')

$repoRoot = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $repoRoot 'source\payload'
}
$Destination = [IO.Path]::GetFullPath($Destination)

$requiredEntries = @(
    'tools\adb.exe',
    'tools\fh_loader.exe',
    'db\dev.csv',
    'res',
    'Magisk29.0.apk'
)

function Test-PayloadLayout {
    param([Parameter(Mandatory)][string]$Path)

    foreach ($entry in $requiredEntries) {
        if (-not (Test-Path -LiteralPath (Join-Path $Path $entry))) {
            return $false
        }
    }

    $files = @(Get-ChildItem -LiteralPath $Path -Recurse -File -ErrorAction SilentlyContinue)
    return $files.Count -ge 150
}

if (Test-Path -LiteralPath $Destination) {
    if (Test-PayloadLayout -Path $Destination) {
        $count = @(Get-ChildItem -LiteralPath $Destination -Recurse -File).Count
        Write-Host "Using existing payload ($count files): $Destination"
        return
    }

    $existing = @(Get-ChildItem -LiteralPath $Destination -Force -ErrorAction SilentlyContinue)
    if ($existing.Count -gt 0) {
        throw "Payload directory exists but is incomplete: $Destination. Remove it and rerun the restore."
    }
}

$sevenZip = Resolve-SevenZip -Path $SevenZipPath
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('zte-payload-' + [Guid]::NewGuid().ToString('N'))
$archivePath = Join-Path $tempRoot 'payload.7z'
$extractPath = Join-Path $tempRoot 'extract'

New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null

try {
    Write-Host "Downloading payload archive: $ArchiveUrl"
    Invoke-WebRequest -Uri $ArchiveUrl -OutFile $archivePath -UseBasicParsing -TimeoutSec 600 | Out-Null
    Assert-Sha256 -Path $archivePath -Expected $ArchiveSha256 | Out-Null

    & $sevenZip x -y "-o$extractPath" $archivePath | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "7-Zip failed to extract the payload archive (exit code $LASTEXITCODE)."
    }

    $sourcePayload = Join-Path $extractPath 'payload'
    if (-not (Test-Path -LiteralPath $sourcePayload -PathType Container)) {
        throw "The downloaded archive does not contain a payload directory."
    }
    if (-not (Test-PayloadLayout -Path $sourcePayload)) {
        throw "The extracted payload is incomplete; expected adb, fh_loader, dev.csv, res and Magisk29.0.apk."
    }

    if (Test-Path -LiteralPath $Destination) {
        Remove-Item -LiteralPath $Destination -Recurse -Force
    }
    $parent = Split-Path -Parent $Destination
    if ($parent) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    Move-Item -LiteralPath $sourcePayload -Destination $Destination

    if (-not (Test-PayloadLayout -Path $Destination)) {
        throw "Payload restore failed validation: $Destination"
    }

    $count = @(Get-ChildItem -LiteralPath $Destination -Recurse -File).Count
    Write-Host "Payload restored ($count files): $Destination"
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
