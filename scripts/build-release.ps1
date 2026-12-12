# ==============================================================================
# Codex Switchboard Release Build & Packaging Script
# ARCH-R6 Deterministic Packaging & Quality Gates
# ==============================================================================
[CmdletBinding()]
param(
    [string]$Version = "0.3.0",
    [switch]$SkipTests = $false,
    [switch]$PublicRelease = $false,
    [string]$OutputRoot
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "..\eng\packages\Use-IsolatedNuGetCache.ps1")

$RepoRoot = Split-Path -Parent $PSScriptRoot
$ProviderCatalogSyncScript = Join-Path $RepoRoot "eng\catalog\sync-provider-catalog.ps1"
& pwsh -NoProfile -ExecutionPolicy Bypass -File $ProviderCatalogSyncScript -RepoRoot $RepoRoot
if ($LASTEXITCODE -ne 0) { throw "Pinned provider catalog verification or materialization failed." }
$ExternalKitBootstrapScript = Join-Path $RepoRoot "eng\packages\bootstrap-external-kits.ps1"
$ExternalKitNuGetConfig = Join-Path $RepoRoot "artifacts\external-kits\NuGet.Config"
& powershell -ExecutionPolicy Bypass -File $ExternalKitBootstrapScript
if ($LASTEXITCODE -ne 0) { throw "Pinned external package bootstrap failed." }

if ($Version -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$') {
    throw "Version '$Version' is not a valid release version."
}
$publishVersionArg = "-p:Version=$Version"
$expectedFileVersion = [version](($Version -split '-', 2)[0] + '.0')

$DistDir = if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    Join-Path $RepoRoot "dist"
} else {
    [System.IO.Path]::GetFullPath($OutputRoot)
}
$ReleaseDir = Join-Path $DistDir "v$Version"
$StagingDir = Join-Path $ReleaseDir ("staging-" + [Guid]::NewGuid().ToString("N"))
$ZipName = "CodexSwitchboard-$Version-win-x64.zip"
$ZipPath = Join-Path $ReleaseDir $ZipName
$SumsPath = Join-Path $ReleaseDir "SHA256SUMS.txt"
$ManifestPath = Join-Path $ReleaseDir "manifest-sha256.txt"
$SanitizerScript = Join-Path $RepoRoot "eng\quality\Invoke-ReleaseSanitizer.ps1"
$DependencyAuditScript = Join-Path $RepoRoot "eng\quality\Invoke-DependencyAudit.ps1"

$resolvedRepoRootPath = [System.IO.Path]::GetFullPath($RepoRoot).TrimEnd([System.IO.Path]::DirectorySeparatorChar)
$resolvedRepoRoot = $resolvedRepoRootPath + [System.IO.Path]::DirectorySeparatorChar
$resolvedDistDir = [System.IO.Path]::GetFullPath($DistDir)
$resolvedReleaseDir = [System.IO.Path]::GetFullPath($ReleaseDir)
$resolvedStagingDir = [System.IO.Path]::GetFullPath($StagingDir)
$distIsFilesystemRoot = $resolvedDistDir.TrimEnd([System.IO.Path]::DirectorySeparatorChar) -eq
    [System.IO.Path]::GetPathRoot($resolvedDistDir).TrimEnd([System.IO.Path]::DirectorySeparatorChar)
$distIsRepositoryRoot = $resolvedDistDir.TrimEnd([System.IO.Path]::DirectorySeparatorChar) -eq $resolvedRepoRootPath
if ($distIsFilesystemRoot -or $distIsRepositoryRoot -or
    ([string]::IsNullOrWhiteSpace($OutputRoot) -and -not $resolvedDistDir.StartsWith($resolvedRepoRoot, [System.StringComparison]::OrdinalIgnoreCase)) -or
    -not $resolvedReleaseDir.StartsWith($resolvedDistDir.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase) -or
    -not $resolvedStagingDir.StartsWith($resolvedReleaseDir.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Release output paths must stay below a dedicated output directory, not a filesystem or repository root."
}

Write-Host "==================================================" -ForegroundColor Cyan
Write-Host " Building Codex Switchboard v$Version (win-x64)" -ForegroundColor Cyan
Write-Host "==================================================" -ForegroundColor Cyan

# Check publication release gate
if ($PublicRelease) {
    if ($env:CODEX_MONITOR_REDISTRIBUTION_CONFIRMED -ne "1") {
        Write-Host "ERROR: Public release is blocked!" -ForegroundColor Red
        Write-Host "PRIVATE_UPSTREAM_PUBLICATION_RIGHTS requires explicit confirmation from @NeMoSova19." -ForegroundColor Red
        Write-Host "Set env var CODEX_MONITOR_REDISTRIBUTION_CONFIRMED=1 once written authorization is obtained." -ForegroundColor Red
        throw "Aborting public release build due to unresolved publication rights gate."
    }
    Write-Host "Mode: PUBLIC RELEASE (Authorized)" -ForegroundColor Green
} else {
    Write-Host "Mode: LOCAL RELEASE CANDIDATE ONLY" -ForegroundColor Yellow
    Write-Host "Publication Gate: PRIVATE_UPSTREAM_PUBLICATION_RIGHTS = USER_CONFIRMATION_REQUIRED" -ForegroundColor Yellow
}

# 1. Create an isolated versioned output directory without deleting previous artifacts
Write-Host "[1/8] Preparing versioned output directory..." -ForegroundColor Yellow
New-Item -Path $DistDir -ItemType Directory -Force | Out-Null
New-Item -Path $ReleaseDir -ItemType Directory -Force | Out-Null
New-Item -Path $StagingDir -ItemType Directory -Force | Out-Null

# 2. Restore and build solution
Write-Host "[2/8] Restoring and building CodexSwitcher.slnx in Release mode..." -ForegroundColor Yellow
dotnet restore "$RepoRoot\CodexSwitcher.slnx" --configfile $ExternalKitNuGetConfig --locked-mode -p:Configuration=Release -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) { throw "Locked restore failed with exit code $LASTEXITCODE" }

& powershell -ExecutionPolicy Bypass -File $DependencyAuditScript -SolutionPath "$RepoRoot\CodexSwitcher.slnx"
if ($LASTEXITCODE -ne 0) { throw "Dependency vulnerability audit failed with exit code $LASTEXITCODE" }

dotnet build "$RepoRoot\CodexSwitcher.slnx" -c Release --no-restore -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }

# 3. Run unit tests
if (-not $SkipTests) {
    Write-Host "[3/8] Executing offline test suite..." -ForegroundColor Yellow
    dotnet test "$RepoRoot\CodexSwitcher.slnx" -c Release --no-build --no-restore
    if ($LASTEXITCODE -ne 0) { throw "Tests failed with exit code $LASTEXITCODE" }
} else {
    Write-Host "[3/8] Skipping tests (-SkipTests specified)..." -ForegroundColor DarkGray
}

# 4. Publish application
Write-Host "[4/8] Publishing unpackaged application (win-x64)..." -ForegroundColor Yellow
$publishArgs = @(
    "publish",
    "$RepoRoot\src\CodexSwitcher.App\CodexSwitcher.App.csproj",
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:PublishSingleFile=false",
    "-p:PublishReadyToRun=true",
    $publishVersionArg,
    "--no-restore",
    "-o", $StagingDir
)
dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "Publish failed with exit code $LASTEXITCODE" }

Write-Host "Publishing self-contained KeyBroker payload..." -ForegroundColor Yellow
$brokerProject = "$RepoRoot\src\CodexSwitchboard.KeyBroker\CodexSwitchboard.KeyBroker.csproj"
$brokerPublishArgs = @(
    "publish",
    $brokerProject,
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:PublishSingleFile=true",
    $publishVersionArg,
    "--no-restore",
    "-o", $StagingDir
)
dotnet @brokerPublishArgs
if ($LASTEXITCODE -ne 0) { throw "Broker publish failed with exit code $LASTEXITCODE" }

Write-Host "Publishing read-only command-line client..." -ForegroundColor Yellow
$CliPublishDir = Join-Path $StagingDir "cli-publish"
$cliPublishArgs = @(
    "publish",
    "$RepoRoot\src\CodexSwitcher.Cli\CodexSwitcher.Cli.csproj",
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:PublishSingleFile=false",
    $publishVersionArg,
    "--no-restore",
    "-o", $CliPublishDir
)
dotnet @cliPublishArgs
if ($LASTEXITCODE -ne 0) { throw "CLI publish failed with exit code $LASTEXITCODE" }

# The main app already bundles the matching self-contained .NET runtime and shared
# project/package dependencies. Keep those (including its ReadyToRun assemblies)
# and add only the CLI entrypoint and its launch metadata to avoid bundling a second runtime.
$cliBundleFiles = @(
    "codex-switchboard.exe",
    "codex-switchboard.dll",
    "codex-switchboard.deps.json",
    "codex-switchboard.runtimeconfig.json"
)
foreach ($fileName in $cliBundleFiles) {
    $sourcePath = Join-Path $CliPublishDir $fileName
    if (-not (Test-Path -LiteralPath $sourcePath)) {
        throw "Expected CLI payload file '$sourcePath' not found."
    }
    Copy-Item -LiteralPath $sourcePath -Destination $StagingDir -Force
}

$resolvedCliPublishDir = [System.IO.Path]::GetFullPath($CliPublishDir)
$stagingPrefix = $resolvedStagingDir.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
if (-not $resolvedCliPublishDir.StartsWith($stagingPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "CLI temporary output path escaped the release staging directory."
}
Remove-Item -LiteralPath $resolvedCliPublishDir -Recurse -Force

# Verify the package's own binaries. Library packages keep their pinned versions.
foreach ($fileName in @('CodexSwitchboard.exe', 'CodexSwitchboard.dll', 'CodexSwitchboard.KeyBroker.exe',
        'codex-switchboard.exe', 'codex-switchboard.dll')) {
    $binaryPath = Join-Path $StagingDir $fileName
    if (-not (Test-Path -LiteralPath $binaryPath -PathType Leaf)) {
        throw "Expected binary '$binaryPath' not found in publish staging directory."
    }
    $metadata = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($binaryPath)
    $fileVersion = [version]::new($metadata.FileMajorPart, $metadata.FileMinorPart,
        $metadata.FileBuildPart, $metadata.FilePrivatePart)
    $productVersion = ($metadata.ProductVersion -split '\+', 2)[0]
    if ($fileVersion -ne $expectedFileVersion -or $productVersion -cne $Version) {
        throw "Version mismatch for '$fileName'. Expected $Version / $expectedFileVersion, found $productVersion / $fileVersion."
    }
    if ($fileName.EndsWith('.dll') -and [System.Reflection.AssemblyName]::GetAssemblyName($binaryPath).Version -ne $expectedFileVersion) {
        throw "Assembly version mismatch for '$fileName'. Expected $expectedFileVersion."
    }
}
Write-Host "Verified staged WinUI, KeyBroker, and CLI version $Version."

# 5. Bundle legal & documentation files
Write-Host "[5/8] Bundling documentation and licensing notices..." -ForegroundColor Yellow
Copy-Item -LiteralPath (Join-Path $PSScriptRoot "Install-CodexMainShortcut.ps1") -Destination $StagingDir
$docFiles = @("LICENSE", "README.md", "README_RU.md", "THIRD_PARTY_NOTICES.md", "SECURITY.md", "PRIVACY.md", "CHANGELOG.md", "schemas\codex-switchboard-cli-export-v1.schema.json", "schemas\codex-switchboard-cli-fleet-v1.schema.json", "completions\codex-switchboard.ps1", "completions\codex-switchboard.bash", "completions\codex-switchboard.zsh")
foreach ($doc in $docFiles) {
    $src = Join-Path $RepoRoot $doc
    if (Test-Path $src) {
        $destination = Join-Path $StagingDir $doc
        $destinationDirectory = Split-Path -Parent $destination
        if (-not (Test-Path -LiteralPath $destinationDirectory)) {
            New-Item -Path $destinationDirectory -ItemType Directory -Force | Out-Null
        }
        Copy-Item -LiteralPath $src -Destination $destination -Force
    } else {
        Write-Warning "Documentation file not found: $doc"
    }
}
$launchGuideSource = Join-Path $RepoRoot 'launch-guide.md'
$launchGuideName = -join ([int[]](0x0417, 0x0430, 0x043f, 0x0443, 0x0441, 0x043a, 0x002e, 0x006d, 0x0064) | ForEach-Object { [char]$_ })
if (Test-Path -LiteralPath $launchGuideSource -PathType Leaf) {
    Copy-Item -LiteralPath $launchGuideSource -Destination (Join-Path $StagingDir $launchGuideName) -Force
} else {
    Write-Warning "Documentation file not found: $launchGuideSource"
}

# Stage notices from the exact published dependency graphs, including the bundled broker.
$brokerDepsFile = (& dotnet msbuild $brokerProject -nologo -getProperty:ProjectDepsFilePath `
    -p:Configuration=Release -p:RuntimeIdentifier=win-x64 -p:SelfContained=true | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $brokerDepsFile -PathType Leaf)) {
    throw 'Could not locate the KeyBroker dependency manifest for the release notices.'
}
$dependencyManifests = @((Join-Path $StagingDir 'CodexSwitchboard.deps.json'),
    (Join-Path $StagingDir 'codex-switchboard.deps.json'), $brokerDepsFile)
$packageIdentities = foreach ($dependencyManifest in $dependencyManifests) {
    $dependencies = Get-Content -Raw -LiteralPath $dependencyManifest | ConvertFrom-Json
    $dependencies.libraries.PSObject.Properties | Where-Object { $_.Value.type -in 'package', 'runtimepack' } |
        ForEach-Object { $_.Name -replace '^runtimepack\.', '' }
}
$pinnedSources = @{}
$kitPins = Get-Content -Raw -LiteralPath (Join-Path $RepoRoot 'eng\packages\external-kits.json') | ConvertFrom-Json
foreach ($kit in $kitPins.kits) {
    $pinnedSources["$($kit.packageId)/$($kit.version)"] = Join-Path $RepoRoot "artifacts\external-kits\sources\$($kit.name)-$($kit.commit)"
}
$noticePattern = '^(licen[cs]e|(?:third[-_. ]*party[-_. ]*)?notices?|copyright|copying)(?:\.(txt|md|rtf|html?))?$'
foreach ($identity in ($packageIdentities | Sort-Object -Unique)) {
    if ($identity -notmatch '^(?<id>[A-Za-z0-9][A-Za-z0-9._-]*)/(?<version>[0-9][A-Za-z0-9.+-]*)$') {
        throw "Unexpected dependency identity '$identity' in the release manifests."
    }
    $packageId = $Matches.id
    $packageVersion = $Matches.version
    $noticePackageId = $packageId
    if ($packageId -in 'H.GeneratedIcons.System.Drawing', 'H.NotifyIcon.WinUI') { $noticePackageId = 'H.NotifyIcon' }
    $noticeSources = @((Join-Path $RepoRoot "third_party\release-licenses\$noticePackageId\$packageVersion"),
        $pinnedSources[$identity], (Join-Path $env:NUGET_PACKAGES $identity.ToLowerInvariant()))
    $notices = @(foreach ($noticeSource in $noticeSources) {
        if ($noticeSource -and (Test-Path -LiteralPath $noticeSource -PathType Container)) {
            Get-ChildItem -LiteralPath $noticeSource -File | Where-Object { $_.Name -match $noticePattern }
        }
    })
    if ($notices.Count -eq 0) { continue }
    $noticeDestination = Join-Path $StagingDir "licenses\$packageId\$packageVersion"
    New-Item -ItemType Directory -Path $noticeDestination -Force | Out-Null
    foreach ($notice in $notices) {
        Copy-Item -LiteralPath $notice.FullName -Destination (Join-Path $noticeDestination $notice.Name) -Force
    }
}

# 6. Scan staging directory for forbidden artifacts and secret leakage
Write-Host "[6/8] Running release sanitization scan on staging directory..." -ForegroundColor Yellow
& $SanitizerScript -TargetPath $StagingDir
if ($LASTEXITCODE -ne 0) { throw "Staging directory sanitization scan failed." }

# 7. Package deterministic ZIP archive
Write-Host "[7/8] Creating deterministic release archive: $ZipName..." -ForegroundColor Yellow
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

# Determine entry timestamp: repository commit timestamp or fixed epoch
$commitEpoch = $null
try {
    $gitTimestamp = & git -C $RepoRoot log -1 --format=%cI 2>$null
    if ($gitTimestamp) {
        $commitEpoch = [DateTimeOffset]::Parse($gitTimestamp.Trim())
    }
} catch {}
if (-not $commitEpoch) {
    $commitEpoch = [DateTimeOffset]::new(2026, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
}

if (Test-Path $ZipPath) {
    Remove-Item -Path $ZipPath -Force
}

# Deterministically collect and sort all staged files by relative path (ordinal)
$stagedFiles = Get-ChildItem -Path $StagingDir -Recurse -File | Sort-Object {
    $_.FullName.Substring($StagingDir.Length).TrimStart("\", "/").Replace("\", "/")
}

$zipFileStream = [System.IO.File]::Create($ZipPath)
try {
    $archive = [System.IO.Compression.ZipArchive]::new($zipFileStream, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in $stagedFiles) {
            $relPath = $file.FullName.Substring($StagingDir.Length).TrimStart("\", "/").Replace("\", "/")
            $entry = $archive.CreateEntry($relPath, [System.IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = $commitEpoch

            $entryStream = $entry.Open()
            try {
                $fileStream = [System.IO.File]::OpenRead($file.FullName)
                try {
                    $fileStream.CopyTo($entryStream)
                }
                finally {
                    $fileStream.Dispose()
                }
            }
            finally {
                $entryStream.Dispose()
            }
        }
    }
    finally {
        $archive.Dispose()
    }
}
finally {
    $zipFileStream.Dispose()
}

# 8. Sanitize packaged ZIP artifact (Order: publish -> package -> sanitize -> hash)
Write-Host "[8/8] Running release sanitization scan on packaged ZIP artifact..." -ForegroundColor Yellow
& $SanitizerScript -TargetPath $ZipPath
if ($LASTEXITCODE -ne 0) { throw "Packaged artifact sanitization scan failed." }

# Compute SHA-256 and write checksum file
$hash = (Get-FileHash -Path $ZipPath -Algorithm SHA256).Hash
$sumLine = "$hash  $ZipName"
[System.IO.File]::WriteAllText($SumsPath, "$sumLine`n", [System.Text.Encoding]::UTF8)

# Generate payload manifest (relative path + SHA256 for each staged file)
$manifestLines = @()
foreach ($file in $stagedFiles) {
    $relPath = $file.FullName.Substring($StagingDir.Length).TrimStart("\", "/").Replace("\", "/")
    $fileHash = (Get-FileHash -Path $file.FullName -Algorithm SHA256).Hash
    $manifestLines += "$fileHash  $relPath"
}
[System.IO.File]::WriteAllLines($ManifestPath, $manifestLines, [System.Text.Encoding]::UTF8)

# Clean temporary staging directory
if (Test-Path -LiteralPath $StagingDir) {
    Remove-Item -LiteralPath $resolvedStagingDir -Recurse -Force
}

$zipItem = Get-Item $ZipPath
$zipSizeMb = [math]::Round($zipItem.Length / 1MB, 2)

Write-Host "==================================================" -ForegroundColor Green
Write-Host " Release Package Created Successfully (Deterministic)" -ForegroundColor Green
Write-Host "==================================================" -ForegroundColor Green
Write-Host "Archive:  $ZipPath"
Write-Host "Size:     $zipSizeMb MB ($($zipItem.Length) bytes)"
Write-Host "SHA-256:  $hash"
Write-Host "Checksum: $SumsPath"
Write-Host "Manifest: $ManifestPath"
