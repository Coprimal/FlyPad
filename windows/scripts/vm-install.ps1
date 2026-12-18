<#
.SYNOPSIS
    Installs a FlyPad release build in the Windows QA VM (Windows PowerShell 5.1).

.DESCRIPTION
    -Setup installs from a release's FlyPad-win-<arch>-Setup.exe (Velopack, per user, into %LOCALAPPDATA%\FlyPad).
    -Portable unzips a FlyPad-win-<arch>-Portable.zip. -Uninstall removes the installed copy. -Launch starts the
    installed (or portable) FlyPad through explorer.exe, which hands the launch to the shell: the VM tool kills the
    whole process tree when its command returns, which would end a Start-Process child at once.

.PARAMETER Setup
    A Setup.exe, or a folder that holds FlyPad-win-<arch>-Setup.exe for this machine's architecture. It is copied to
    C:\FlyPadQA and run with --silent. Any running FlyPad is stopped first.

.PARAMETER Portable
    A Portable.zip, or a folder that holds FlyPad-win-<arch>-Portable.zip. Unzipped to C:\FlyPadQA\builds\<version or
    zip name>; an existing copy there is replaced.

.PARAMETER Uninstall
    Runs the installed Update.exe --uninstall --silent.

.PARAMETER Launch
    Starts FlyPad.exe: the portable copy when -Portable was given, else the installed one.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File Z:\Downloads\FlyPadBuild-src\windows\scripts\vm-install.ps1 -Setup Z:\Downloads\FlyPadQA\0.0.901 -Launch
#>
param(
    [string] $Setup,
    [string] $Portable,
    [switch] $Uninstall,
    [switch] $Launch
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$qaRoot = 'C:\FlyPadQA'
$installed = Join-Path $env:LOCALAPPDATA 'FlyPad'

function Get-Arch {
    # An emulated shell reports its own arch; PROCESSOR_ARCHITEW6432 then holds the machine's.
    $machine = $env:PROCESSOR_ARCHITEW6432
    if (-not $machine) { $machine = $env:PROCESSOR_ARCHITECTURE }
    switch ($machine) {
        'ARM64' { return 'arm64' }
        'AMD64' { return 'x64' }
        default { throw "Unsupported processor architecture '$machine' (expected ARM64 or AMD64)." }
    }
}

# $path itself, or the file $name inside it when it is a folder.
function Resolve-Package([string] $path, [string] $name) {
    $file = $path
    if (Test-Path -LiteralPath $path -PathType Container) { $file = Join-Path $path $name }
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Not found: '$file' (pass $name or the folder that holds it)." }
    return $file
}

function Stop-FlyPad {
    $p = @(Get-Process FlyPad -ErrorAction SilentlyContinue)
    if ($p.Count -eq 0) { return }
    $p | Stop-Process -Force
    $p | Wait-Process -Timeout 30
}

function Install-Setup {
    $arch = Get-Arch
    $installer = Resolve-Package $Setup "FlyPad-win-$arch-Setup.exe"
    Stop-FlyPad
    New-Item -ItemType Directory -Path $qaRoot -Force | Out-Null
    $local = Join-Path $qaRoot (Split-Path -Leaf $installer)
    Copy-Item -LiteralPath $installer -Destination $local -Force
    $proc = Start-Process -FilePath $local -ArgumentList '--silent' -PassThru -Wait
    Write-Host "Ran $local --silent, exit code $($proc.ExitCode)."
    if ($proc.ExitCode -ne 0) { throw "Setup failed (exit $($proc.ExitCode))." }
}

# Returns the folder the zip was unzipped to.
function Install-Portable {
    $arch = Get-Arch
    $zip = Resolve-Package $Portable "FlyPad-win-$arch-Portable.zip"
    Stop-FlyPad
    # The zip is read from a local copy: Z: is a network zone and elevated shells may not see it.
    New-Item -ItemType Directory -Path $qaRoot -Force | Out-Null
    $local = Join-Path $qaRoot (Split-Path -Leaf $zip)
    Copy-Item -LiteralPath $zip -Destination $local -Force
    $leaf = if ((Test-Path -LiteralPath $Portable -PathType Container)) { (Get-Item -LiteralPath $Portable).Name } else { [IO.Path]::GetFileNameWithoutExtension($zip) }
    $dest = Join-Path (Join-Path $qaRoot 'builds') $leaf
    if (Test-Path -LiteralPath $dest) { Remove-Item -LiteralPath $dest -Recurse -Force }
    New-Item -ItemType Directory -Path $dest -Force | Out-Null
    Expand-Archive -LiteralPath $local -DestinationPath $dest -Force
    Remove-Item -LiteralPath $local -Force
    Get-ChildItem -LiteralPath $dest -Recurse -File | Unblock-File
    Write-Host "Unzipped $zip to $dest."
    return $dest
}

function Invoke-Uninstall {
    $update = Join-Path $installed 'Update.exe'
    if (-not (Test-Path -LiteralPath $update -PathType Leaf)) { throw "FlyPad is not installed ($update is missing)." }
    Stop-FlyPad
    $proc = Start-Process -FilePath $update -ArgumentList '--uninstall', '--silent' -PassThru -Wait
    Write-Host "Ran $update --uninstall --silent, exit code $($proc.ExitCode)."
    if ($proc.ExitCode -ne 0) { throw "Uninstall failed (exit $($proc.ExitCode))." }
}

# Finds FlyPad.exe under $folder (the Velopack layout keeps the app in current\), or fails.
function Find-Exe([string] $folder) {
    foreach ($candidate in (Join-Path $folder 'current\FlyPad.exe'), (Join-Path $folder 'FlyPad.exe')) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }
    $found = @(Get-ChildItem -LiteralPath $folder -Recurse -File -Filter 'FlyPad.exe' | Select-Object -First 1)
    if ($found.Count -eq 0) { throw "FlyPad.exe not found under '$folder'." }
    return $found[0].FullName
}

function Start-FlyPad([string] $exe) {
    Stop-FlyPad
    $since = (Get-Date).AddSeconds(-1)
    # explorer.exe exits with 1 even when the launch works: its exit code is ignored.
    & "$env:WINDIR\explorer.exe" $exe
    $started = $null
    $deadline = (Get-Date).AddSeconds(15)
    while (-not $started -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 250
        $started = Get-Process FlyPad -ErrorAction SilentlyContinue | Where-Object { $_.StartTime -ge $since } | Select-Object -First 1
    }
    if (-not $started) { throw "FlyPad did not start within 15 s (launched through explorer.exe)." }
    Write-Host "Launched $exe, process id $($started.Id)."
}

try {
    if (-not ($Setup -or $Portable -or $Uninstall -or $Launch)) {
        throw 'Nothing to do: pass -Setup, -Portable, -Uninstall and/or -Launch.'
    }
    if ($Setup -and $Portable) { throw 'Pass either -Setup or -Portable, not both.' }
    if ($Uninstall -and ($Setup -or $Portable -or $Launch)) { throw '-Uninstall stands alone.' }
    $exe = $null
    if ($Uninstall) { Invoke-Uninstall; exit 0 }
    if ($Setup) { Install-Setup; $exe = Find-Exe $installed }
    if ($Portable) { $exe = Find-Exe (Install-Portable) }
    if ($Launch) {
        if (-not $exe) { $exe = Find-Exe $installed }
        Start-FlyPad $exe
    }
    exit 0
}
catch {
    [Console]::Error.WriteLine("vm-install: $($_.Exception.Message)")
    exit 1
}
