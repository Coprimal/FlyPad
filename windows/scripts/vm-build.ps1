<#
.SYNOPSIS
    Builds the FlyPad Windows app inside the Windows VM (Windows PowerShell 5.1).

.DESCRIPTION
    Run by windows/scripts/vm-build.sh on the Mac, which first mirrors the sources to the shared
    Z:\Downloads\FlyPadBuild-src (windows\ plus App\EditorWeb\ and assets\logo.png, which the App project links).
    This script mirrors them onto C:\Build\FlyPad\src (robocopy /MIR keeps the timestamps, so MSBuild stays
    incremental, and deletes removed files; bin and obj stay), then publishes the app per architecture: an
    unpackaged, self-contained folder in C:\Build\FlyPad\app\<arch>, checked for FlyPad.exe's machine type, a
    *.pri file and EditorWeb\editor.html. NuGet packages live in C:\Build\FlyPad\nuget. Builds on C:, never on Z:.
    Refuses to run while another FlyPad build (C:\Build\FlyPad\.lock) or another project's build runs in the VM.

.PARAMETER Arch
    arm64, x64 or both. x64 is cross-built on this ARM64 host (and runs emulated).

.PARAMETER Configuration
    Debug or Release.

.PARAMETER Test
    Also run the FlyPad.Core.Tests tests.

.PARAMETER NoApp
    Skip the app publish and its folder check (with -Test: tests only).
#>
param(
    [ValidateSet('arm64', 'x64', 'both')] [string] $Arch = 'arm64',
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Debug',
    [switch] $Test,
    [switch] $NoApp
)

$ErrorActionPreference = 'Stop'
$source = 'Z:\Downloads\FlyPadBuild-src'
$root = 'C:\Build\FlyPad'
$src = Join-Path $root 'src'
$appRoot = Join-Path $root 'app'
$lock = Join-Path $root '.lock'
$sdkPin = '10.0.402'

$env:Path = "$env:Path;C:\Program Files\dotnet"
# With the trailing backslash, as NuGet's own default package root has one ($(NuGetPackageRoot) paths append to it).
$env:NUGET_PACKAGES = 'C:\Build\FlyPad\nuget\'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

function Invoke-Step([string] $name, [scriptblock] $block) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $global:LASTEXITCODE = 0
    & $block
    if ($global:LASTEXITCODE -ne 0) { throw "$name failed (exit $global:LASTEXITCODE)" }
    '==> {0}: {1:N1} s' -f $name, $sw.Elapsed.TotalSeconds
}

# The PE header's machine field (0xAA64 = ARM64, 0x8664 = x64).
function Get-PeMachine([string] $path) {
    $fs = [IO.File]::OpenRead($path)
    try {
        $br = New-Object IO.BinaryReader($fs)
        if ($br.ReadUInt16() -ne 0x5A4D) { throw "No MZ header: $path" }
        $fs.Position = 0x3C
        $fs.Position = $br.ReadInt32()
        if ($br.ReadUInt32() -ne 0x4550) { throw "No PE signature: $path" }
        return [int]$br.ReadUInt16()
    } finally { $fs.Dispose() }
}

function Invoke-Robocopy([string] $from, [string] $to, [string[]] $extra) {
    robocopy $from $to /MIR @extra /NFL /NDL /NJH /NJS /NP | Out-Null
    # robocopy: 0-7 = success (files copied, extra files removed...), 8 and up = failure.
    if ($LASTEXITCODE -ge 8) { throw "robocopy $from -> $to failed (exit $LASTEXITCODE)" }
    $global:LASTEXITCODE = 0
}

# Stops the FlyPad processes started from under $folder and waits until they have exited.
function Stop-AppUnder([string] $folder) {
    $prefix = $folder.TrimEnd('\') + '\'
    $procs = @(Get-Process -Name 'FlyPad' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) })
    if ($procs.Count -eq 0) { return }
    $procs | Stop-Process -Force
    $procs | Wait-Process -Timeout 30
    "==> stopped FlyPad ($($procs.Id -join ', '))"
}

# Fails unless $folder holds FlyPad.exe built for $a, at least one *.pri and the editor bundle.
function Test-AppFolder([string] $folder, [string] $a) {
    $expected = if ($a -eq 'arm64') { 0xAA64 } else { 0x8664 }
    $errors = @()

    $exe = Join-Path $folder 'FlyPad.exe'
    if (-not (Test-Path -LiteralPath $exe)) {
        $errors += 'missing FlyPad.exe'
    } else {
        $machine = Get-PeMachine $exe
        if ($machine -ne $expected) { $errors += ('FlyPad.exe: machine 0x{0:X4}, expected 0x{1:X4}' -f $machine, $expected) }
    }

    $pri = @(Get-ChildItem -LiteralPath $folder -File -Filter '*.pri')
    if ($pri.Count -eq 0) { $errors += 'no *.pri (resources.pri or FlyPad.pri)' }

    if (-not (Test-Path -LiteralPath (Join-Path $folder 'EditorWeb\editor.html'))) { $errors += 'missing EditorWeb\editor.html' }

    if ($errors) { throw "App folder check failed for ${a}: $($errors -join '; ')" }
}

# Refusals come before the lock and the try: they must not shut down another build's servers in finally.
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "dotnet not found: install .NET SDK $sdkPin machine-wide (the version FlyPad pins for the Windows VM)"
}
$sdks = @(dotnet --list-sdks)
if (-not ($sdks | Where-Object { $_ -match ('^' + [regex]::Escape($sdkPin) + '\s') })) {
    throw "install .NET SDK $sdkPin machine-wide (the version FlyPad pins for the Windows VM); installed: $($sdks -join '; ')"
}
$global:LASTEXITCODE = 0

# Lock: one FlyPad build at a time. A lock whose process is gone (or that can't be read) is stale and replaced.
New-Item -ItemType Directory -Force -Path $root | Out-Null
$me = Get-Process -Id $PID
$myLock = "$PID $($me.StartTime.ToString('o'))"
if (Test-Path -LiteralPath $lock) {
    $other = "$(Get-Content -LiteralPath $lock -Raw)".Trim() -split ' ', 2
    $otherPid = 0
    if ([int]::TryParse($other[0], [ref]$otherPid)) {
        $otherProc = Get-Process -Id $otherPid -ErrorAction SilentlyContinue
        if ($otherProc -and $otherProc.StartTime.ToString('o') -eq $other[1]) {
            throw "busy: another FlyPad build (PID $otherPid) is running"
        }
    }
    "==> replacing stale lock ($($other -join ' '))"
}
$foreign = @(Get-CimInstance Win32_Process | Where-Object {
        $_.Name -match '^(MSBuild|dotnet|VBCSCompiler|cargo|rustc|link)\.exe$' -and
        -not ($_.CommandLine -and $_.CommandLine.IndexOf($root, [StringComparison]::OrdinalIgnoreCase) -ge 0)
    })
if ($foreign.Count -gt 0) {
    throw "busy: foreign build process(es): $(($foreign | ForEach-Object { "$($_.Name) $($_.ProcessId)" }) -join ', ')"
}
Set-Content -LiteralPath $lock -Value $myLock -NoNewline

try {
    if (-not (Test-Path -LiteralPath $source)) { throw "No sources at ${source}: run windows/scripts/vm-build.sh on the Mac" }
    New-Item -ItemType Directory -Force -Path $src, $appRoot | Out-Null
    Invoke-Step 'mirror sources' { Invoke-Robocopy $source $src @('/XD', 'bin', 'obj') }
    # From windows\, so global.json applies and the App project's ..\..\..\App\ and ..\..\..\assets\ links
    # resolve inside src\.
    Set-Location (Join-Path $src 'windows')

    # No MSBuild node or shared compiler server outlives a call: the foreign-process check would refuse the next run.
    $msbuild = @('-nologo', '--nodeReuse:false', '-p:UseSharedCompilation=false')

    $appProject = 'src/FlyPad.App/FlyPad.App.csproj'
    if (-not $NoApp) {
        $arches = if ($Arch -eq 'both') { @('arm64', 'x64') } else { @($Arch) }
        foreach ($a in $arches) {
            $platform = if ($a -eq 'arm64') { 'ARM64' } else { 'x64' }
            $app = Join-Path $appRoot $a

            # A fresh folder each time, so a file the app no longer ships does not linger; a FlyPad running from
            # it would lock its files.
            Stop-AppUnder $appRoot
            if (Test-Path -LiteralPath $app) { Remove-Item -LiteralPath $app -Recurse -Force }

            Invoke-Step "publish FlyPad $a" {
                dotnet publish $appProject @msbuild -c $Configuration -r "win-$a" --self-contained `
                    "-p:Platform=$platform" -o $app
            }

            Test-AppFolder $app $a
            "==> $a app OK: $app"
        }
    }

    if ($Test) {
        Invoke-Step 'FlyPad.Core.Tests' {
            dotnet test tests/FlyPad.Core.Tests/FlyPad.Core.Tests.csproj @msbuild
        }
    }
} finally {
    # No MSBuild or VBCSCompiler server is left behind for the next build (ours or another project's).
    try { dotnet build-server shutdown | Out-Null } catch { }
    $global:LASTEXITCODE = 0
    if ((Test-Path -LiteralPath $lock) -and (Get-Content -LiteralPath $lock -Raw) -eq $myLock) {
        Remove-Item -LiteralPath $lock -Force
    }
}
