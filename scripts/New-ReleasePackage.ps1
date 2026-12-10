[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$PortableDirectory,
    [Parameter(Mandatory)][string]$SingleExe,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$NotesPath,
    [string]$SevenZipPath = ''
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseCommon.ps1')

$Version = $Version.Trim()
if ($Version.StartsWith('v')) {
    $Version = $Version.Substring(1)
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must use X.Y.Z format, got: $Version"
}

$repoRoot = Split-Path $PSScriptRoot -Parent
$templates = Join-Path $PSScriptRoot 'release'
$PortableDirectory = [IO.Path]::GetFullPath($PortableDirectory)
$SingleExe = [IO.Path]::GetFullPath($SingleExe)
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$NotesPath = [IO.Path]::GetFullPath($NotesPath)
$sevenZip = Resolve-SevenZip -Path $SevenZipPath

$outputPrefix = $OutputDirectory.TrimEnd('\') + '\'
if ($NotesPath.StartsWith($outputPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "NotesPath must be outside the release output directory: $NotesPath"
}

if (-not (Test-Path -LiteralPath $PortableDirectory -PathType Container)) {
    throw "Portable directory not found: $PortableDirectory"
}
if (-not (Test-Path -LiteralPath $SingleExe -PathType Leaf)) {
    throw "Single executable not found: $SingleExe"
}
if (-not (Test-Path -LiteralPath (Join-Path $repoRoot 'LICENSE') -PathType Leaf)) {
    throw "LICENSE not found in the repository root."
}
if (-not (Test-Path -LiteralPath (Join-Path $repoRoot 'THIRD-PARTY-NOTICES.md') -PathType Leaf)) {
    throw "THIRD-PARTY-NOTICES.md not found in the repository root."
}

$portableExe = Join-Path $PortableDirectory 'ZteToolbox.exe'
$payloadDirectory = Join-Path $PortableDirectory 'payload'
$allowedRootEntries = @('ZteToolbox.exe', 'payload', 'README.txt', 'LICENSE', 'THIRD-PARTY-NOTICES.md')
$allowedAssets = @(
    "ZTE-Toolbox-$Version-win-x64.7z",
    "ZTE-Toolbox-$Version-single.exe",
    'SHA256SUMS.txt'
)

if (-not (Test-Path -LiteralPath $portableExe -PathType Leaf)) {
    throw "Portable ZteToolbox.exe not found: $portableExe"
}
if (-not (Test-Path -LiteralPath $payloadDirectory -PathType Container)) {
    throw "Portable payload directory not found: $payloadDirectory"
}

$unexpectedRoot = @(Get-ChildItem -LiteralPath $PortableDirectory -Force | Where-Object {
    $_.Name -notin $allowedRootEntries
})
if ($unexpectedRoot.Count -gt 0) {
    $names = ($unexpectedRoot | ForEach-Object Name) -join ', '
    throw "Unexpected files in the portable publish root: $names"
}

$payloadMarkers = @(
    'tools\adb.exe',
    'tools\fh_loader.exe',
    'db\dev.csv',
    'res',
    'Magisk29.0.apk'
)
foreach ($marker in $payloadMarkers) {
    if (-not (Test-Path -LiteralPath (Join-Path $payloadDirectory $marker))) {
        throw "Payload is incomplete; missing: $marker"
    }
}

$forbiddenDirectories = @(Get-ChildItem -LiteralPath $PortableDirectory -Recurse -Directory | Where-Object {
    $_.Name -in @('bin', 'obj', '.vs', 'TestResults')
})
if ($forbiddenDirectories.Count -gt 0) {
    $paths = ($forbiddenDirectories | ForEach-Object FullName) -join ', '
    throw "Build directories must not be packaged: $paths"
}

$pdbFiles = @(Get-ChildItem -LiteralPath $PortableDirectory -Recurse -File -Filter '*.pdb')
if ($pdbFiles.Count -gt 0) {
    $paths = ($pdbFiles | ForEach-Object FullName) -join ', '
    throw "PDB files must not be packaged: $paths"
}

foreach ($binary in @($portableExe, $SingleExe)) {
    $item = Get-Item -LiteralPath $binary
    $fileVersion = $item.VersionInfo.FileVersion
    $productVersion = $item.VersionInfo.ProductVersion
    if (($fileVersion -notlike "$Version*") -and ($productVersion -notlike "$Version*")) {
        throw "Binary version does not match $($Version): $binary (file: $fileVersion, product: $productVersion)"
    }
}

if (Test-Path -LiteralPath $OutputDirectory) {
    $existingOutput = @(Get-ChildItem -LiteralPath $OutputDirectory -Force)
    if ($existingOutput.Count -gt 0) {
        throw "Output directory must be empty: $OutputDirectory"
    }
}
else {
    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
}

$stageRoot = Join-Path ([IO.Path]::GetTempPath()) ('zte-release-' + [Guid]::NewGuid().ToString('N'))
$stagePortable = Join-Path $stageRoot 'portable'
$extractPath = Join-Path $stageRoot 'archive-check'
$archivePath = Join-Path $OutputDirectory "ZTE-Toolbox-$Version-win-x64.7z"
$singleAssetPath = Join-Path $OutputDirectory "ZTE-Toolbox-$Version-single.exe"
$checksumPath = Join-Path $OutputDirectory 'SHA256SUMS.txt'

New-Item -ItemType Directory -Path $stagePortable -Force | Out-Null

try {
    Get-ChildItem -LiteralPath $PortableDirectory -Force | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $stagePortable -Recurse -Force
    }

    if (Get-ChildItem -LiteralPath $stagePortable -Recurse -Directory | Where-Object {
        $_.Name -in @('bin', 'obj', '.vs', 'TestResults')
    }) {
        throw "Build directories were copied into the portable staging directory."
    }
    if (Get-ChildItem -LiteralPath $stagePortable -Recurse -File -Filter '*.pdb') {
        throw "PDB files were copied into the portable staging directory."
    }

    $readmeTemplate = [IO.File]::ReadAllText((Join-Path $templates 'README.txt'), [Text.Encoding]::UTF8)
    $readmeText = $readmeTemplate.Replace('{{VERSION}}', $Version)
    $readmeText = $readmeText -replace "\r?\n", [Environment]::NewLine
    if ($readmeText.Contains('{{')) {
        throw "Unreplaced placeholder in the portable README template."
    }
    Write-Utf8NoBom -Path (Join-Path $stagePortable 'README.txt') -Text $readmeText
    Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination (Join-Path $stagePortable 'LICENSE') -Force
    Copy-Item -LiteralPath (Join-Path $repoRoot 'THIRD-PARTY-NOTICES.md') -Destination (Join-Path $stagePortable 'THIRD-PARTY-NOTICES.md') -Force

    Push-Location $stagePortable
    try {
        & $sevenZip a -t7z -mx=9 -m0=lzma2 -md=64m -mfb=64 -ms=on -bd -y $archivePath '.\*' | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "7-Zip failed to create the portable archive (exit code $LASTEXITCODE)."
        }
    }
    finally {
        Pop-Location
    }

    $archiveEntries = @()
    $inEntryList = $false
    $listing = & $sevenZip l -slt $archivePath
    if ($LASTEXITCODE -ne 0) {
        throw "7-Zip failed to list the created archive."
    }
    foreach ($line in $listing) {
        if ($line -eq '----------') {
            $inEntryList = $true
            continue
        }
        if ($inEntryList -and $line -match '^Path = (.+)$') {
            $archiveEntries += $Matches[1].Replace('\', '/')
        }
    }
    if ($archiveEntries.Count -eq 0) {
        throw "The portable archive contains no entries."
    }

    foreach ($entry in $archiveEntries) {
        $first = ($entry -split '/')[0]
        if ($first -notin $allowedRootEntries) {
            throw "Unexpected root entry in the portable archive: $entry"
        }
        if ($entry -match '(^|/)(bin|obj|\.vs|TestResults)(/|$)') {
            throw "Build directory found in the portable archive: $entry"
        }
        if ($entry -match '\.pdb$') {
            throw "PDB file found in the portable archive: $entry"
        }
    }

    $requiredArchiveEntries = @(
        'ZteToolbox.exe',
        'README.txt',
        'LICENSE',
        'THIRD-PARTY-NOTICES.md',
        'payload/tools/adb.exe',
        'payload/tools/fh_loader.exe',
        'payload/db/dev.csv',
        'payload/Magisk29.0.apk'
    )
    foreach ($required in $requiredArchiveEntries) {
        if ($archiveEntries -notcontains $required) {
            throw "Required archive entry is missing: $required"
        }
    }

    New-Item -ItemType Directory -Path $extractPath -Force | Out-Null
    & $sevenZip x -y "-o$extractPath" $archivePath | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "7-Zip failed to extract the archive for verification."
    }

    $sourceFiles = @(Get-ChildItem -LiteralPath $stagePortable -Recurse -File)
    $extractedFiles = @(Get-ChildItem -LiteralPath $extractPath -Recurse -File)
    if ($sourceFiles.Count -ne $extractedFiles.Count) {
        throw "Archive verification failed: file count differs ($($sourceFiles.Count) staged, $($extractedFiles.Count) extracted)."
    }

    $sourceHashes = @{}
    foreach ($file in $sourceFiles) {
        $relative = Get-RelativeFilePath -BaseDirectory $stagePortable -Path $file.FullName
        $sourceHashes[$relative] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    foreach ($file in $extractedFiles) {
        $relative = Get-RelativeFilePath -BaseDirectory $extractPath -Path $file.FullName
        if (-not $sourceHashes.ContainsKey($relative)) {
            throw "Archive verification failed: unexpected extracted file $relative"
        }
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        if ($hash -ne $sourceHashes[$relative]) {
            throw "Archive verification failed: hash mismatch for $relative"
        }
    }

    Copy-Item -LiteralPath $SingleExe -Destination $singleAssetPath -Force

    $size7z = (Get-Item -LiteralPath $archivePath).Length
    $sizeSingle = (Get-Item -LiteralPath $singleAssetPath).Length
    $formatSize = {
        param([long]$Bytes)
        $value = ($Bytes / 1MB).ToString('N1', [Globalization.CultureInfo]::InvariantCulture)
        return "$value MB"
    }

    $hash7z = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $hashSingle = (Get-FileHash -LiteralPath $singleAssetPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumLines = @(
        "$hash7z  $(Split-Path -Leaf $archivePath)",
        "$hashSingle  $(Split-Path -Leaf $singleAssetPath)"
    )
    [IO.File]::WriteAllLines($checksumPath, $checksumLines, (New-Object System.Text.ASCIIEncoding))

    $verifiedHashes = @{}
    foreach ($line in [IO.File]::ReadAllLines($checksumPath, [Text.Encoding]::ASCII)) {
        if ($line -notmatch '^([0-9a-f]{64})  (.+)$') {
            throw "Invalid checksum line: $line"
        }
        $verifiedHashes[$Matches[2]] = $Matches[1]
    }
    foreach ($asset in @($archivePath, $singleAssetPath)) {
        $name = Split-Path -Leaf $asset
        $actual = (Get-FileHash -LiteralPath $asset -Algorithm SHA256).Hash.ToLowerInvariant()
        if (-not $verifiedHashes.ContainsKey($name) -or $verifiedHashes[$name] -ne $actual) {
            throw "Checksum verification failed for $name"
        }
    }

    $notesTemplate = [IO.File]::ReadAllText((Join-Path $templates 'RELEASE-NOTES.md'), [Text.Encoding]::UTF8)
    $notesText = $notesTemplate
    $replacements = @{
        '{{VERSION}}' = $Version
        '{{SIZE_7Z}}' = (& $formatSize $size7z)
        '{{SIZE_SINGLE}}' = (& $formatSize $sizeSingle)
        '{{SHA256_7Z}}' = $hash7z
        '{{SHA256_SINGLE}}' = $hashSingle
    }
    foreach ($key in $replacements.Keys) {
        $notesText = $notesText.Replace($key, [string]$replacements[$key])
    }
    if ($notesText.Contains('{{')) {
        throw "Unreplaced placeholder in the release notes template."
    }
    $notesParent = Split-Path -Parent $NotesPath
    if ($notesParent) {
        New-Item -ItemType Directory -Path $notesParent -Force | Out-Null
    }
    Write-Utf8NoBom -Path $NotesPath -Text $notesText

    $actualAssets = @(Get-ChildItem -LiteralPath $OutputDirectory -File | ForEach-Object Name | Sort-Object)
    $expectedAssets = @($allowedAssets | Sort-Object)
    $difference = Compare-Object -ReferenceObject $expectedAssets -DifferenceObject $actualAssets
    if ($difference) {
        $details = ($difference | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }) -join ', '
        throw "Release staging allowlist mismatch: $details"
    }
    if (@(Get-ChildItem -LiteralPath $OutputDirectory -Directory).Count -gt 0) {
        throw "Release staging directory must not contain subdirectories."
    }

    Write-Host ''
    Write-Host "Release package created for $Version"
    Write-Host "  $($allowedAssets[0]) ($(& $formatSize $size7z))"
    Write-Host "  $($allowedAssets[1]) ($(& $formatSize $sizeSingle))"
    Write-Host "  $($allowedAssets[2])"
    Write-Host "  notes: $NotesPath"
}
finally {
    if (Test-Path -LiteralPath $stageRoot) {
        Remove-Item -LiteralPath $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
