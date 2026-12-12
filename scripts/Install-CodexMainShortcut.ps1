[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $ControlCenterExe,

    [Parameter(Mandatory)]
    [string] $ControlCenterHome,

    [string] $ShortcutPath = (Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) 'Codex (CCC).lnk'),

    [switch] $Force
)

$ErrorActionPreference = 'Stop'
$resolvedExe = (Resolve-Path -LiteralPath $ControlCenterExe).ProviderPath
if ((Split-Path -Leaf $resolvedExe) -ine 'CodexSwitchboard.exe' -or
    -not (Test-Path -LiteralPath $resolvedExe -PathType Leaf)) {
    throw 'Select the CodexSwitchboard.exe from the candidate directory.'
}

$resolvedHome = ([IO.Path]::GetFullPath((Resolve-Path -LiteralPath $ControlCenterHome).ProviderPath)).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
if (-not (Test-Path -LiteralPath (Join-Path $resolvedHome 'settings.json') -PathType Leaf)) {
    throw 'Select the existing settings directory used by the matching Control Center.'
}

$resolvedShortcut = [IO.Path]::GetFullPath($ShortcutPath)
if ((Split-Path -Leaf $resolvedShortcut) -ine 'Codex (CCC).lnk') {
    throw 'The installer only creates the companion Codex (CCC).lnk.'
}

$parent = Split-Path -Parent $resolvedShortcut
if (-not (Test-Path -LiteralPath $parent -PathType Container)) {
    throw 'The directory for the companion shortcut must already exist.'
}

$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($resolvedShortcut)
if ((Test-Path -LiteralPath $resolvedShortcut) -and
    (-not $Force -or $shortcut.Arguments -notmatch '^--open-main-codex "[^"]+"$')) {
    throw 'An existing shortcut can only be replaced with -Force if it is already a CCC companion.'
}

$shortcut.TargetPath = $resolvedExe
$shortcut.Arguments = '--open-main-codex "' + $resolvedHome + '"'
$shortcut.WorkingDirectory = Split-Path -Parent $resolvedExe
$shortcut.IconLocation = "$resolvedExe,0"
$shortcut.Description = 'Open the installed primary Codex through a running Codex Control Center.'
$shortcut.Save()

Write-Output "Created companion shortcut: $resolvedShortcut"
