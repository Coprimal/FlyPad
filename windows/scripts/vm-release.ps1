<#
.SYNOPSIS
    Builds the FlyPad Windows release packages inside the Windows VM (Windows PowerShell 5.1).

.DESCRIPTION
    Run by windows/scripts/vm-release.sh build on the Mac, with -File from the tools mirror
    Z:\Downloads\FlyPadRelease-tools\windows\scripts. Extracts Z:\Downloads\FlyPadRelease-src\<Tag>-<sha7>.tar (a git
    archive of the release commit) into a fresh C:\Build\FlyPad\release\src, publishes the app per architecture
    (Release, self-contained, unpackaged), packs each with Velopack (vpk 1.2.161, installed under
    C:\Build\FlyPad\tools) and copies the Setup.exe, Portable.zip, full nupkg and feed of both architectures, with
    built-from.txt (the commit, written last), to Z:\Downloads\.FlyPadRelease-out\<Tag>.partial, renamed to <Tag>
    when complete. Unsigned. release\src and the pack output are deleted afterwards; the NuGet cache and tools stay.

    Refuses to run when the MSBuild property FlyPadUpdateOverride is set in the environment (a process, the user or
    the machine) without -Qa: a release build never carries the QA update feed override. Only -Qa passes
    -p:FlyPadUpdateOverride=true.

    Lock: C:\Build\FlyPad\.lock in vm-build.ps1's format, shared with the dev builds.

.PARAMETER Tag
    vX.Y.Z.

.PARAMETER Sha
    The 40-character commit the tar was archived from.

.PARAMETER Version
    X.Y.Z, equal to the Tag without its v.

.PARAMETER Qa
    A QA build: FlyPadUpdateOverride=true.
#>
param(
    [Parameter(Mandatory)] [string] $Tag,
    [Parameter(Mandatory)] [string] $Sha,
    [Parameter(Mandatory)] [string] $Version,
    [switch] $Qa
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$root = 'C:\Build\FlyPad'
$releaseRoot = Join-Path $root 'release'
$toolsDir = Join-Path $root 'tools'
$lock = Join-Path $root '.lock'
$tarRoot = 'Z:\Downloads\FlyPadRelease-src'
$macOut = 'Z:\Downloads\.FlyPadRelease-out'
$sdkPin = '10.0.402'
$vpkPin = '1.2.161'
$arches = @('x64', 'arm64')
$utf8 = New-Object Text.UTF8Encoding($false)

function Invoke-Step([string] $name, [scriptblock] $block) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $global:LASTEXITCODE = 0
    & $block
    if ($global:LASTEXITCODE -ne 0) { throw "$name failed (exit $global:LASTEXITCODE)" }
    '==> {0}: {1:N1} s' -f $name, $sw.Elapsed.TotalSeconds
}

function Remove-Tree([string] $path) {
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
}

function New-Dir([string] $path) { New-Item -ItemType Directory -Force -Path $path | Out-Null }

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

# Fails unless $folder holds FlyPad.exe built for $a, at least one *.pri and the editor bundle (as vm-build.ps1).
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
    if (@(Get-ChildItem -LiteralPath $folder -File -Filter '*.pri').Count -eq 0) { $errors += 'no *.pri' }
    if (-not (Test-Path -LiteralPath (Join-Path $folder 'EditorWeb\editor.html'))) { $errors += 'missing EditorWeb\editor.html' }
    if ($errors) { throw "App folder check failed for ${a}: $($errors -join '; ')" }
}

# The MSBuild property FlyPadUpdateOverride also comes from an environment variable of that name (any scope; names
# are case-insensitive here). Without -Qa any such variable fails the build.
function Assert-NoOverride {
    if ($Qa) { return }
    foreach ($scope in 'Process', 'User', 'Machine') {
        $vars = [Environment]::GetEnvironmentVariables($scope)
        foreach ($name in $vars.Keys) {
            if ($name -ieq 'FlyPadUpdateOverride') {
                throw "the environment variable $name is set ($scope scope): a release build must not carry the update override (remove it, or pass --qa for a QA build)"
            }
        }
    }
}

# --- refusals, before the lock and the try: they must not shut down another build's servers in finally ----------------

if ($Tag -notmatch '^v(0|[1-9]\d{0,4})\.(0|[1-9]\d{0,4})\.(0|[1-9]\d{0,4})$') { throw "Tag must be vX.Y.Z, not '$Tag'" }
if ($Version -ne $Tag.Substring(1)) { throw "Version '$Version' is not the Tag '$Tag' without its v" }
if ($Sha -notmatch '^[0-9a-f]{40}$') { throw "Sha must be 40 lowercase hex characters, not '$Sha'" }
Assert-NoOverride

$tar = Join-Path $tarRoot "$Tag-$($Sha.Substring(0, 7)).tar"
if (-not (Test-Path -LiteralPath $tar -PathType Leaf)) { throw "No sources at ${tar}: run windows/scripts/vm-release.sh build on the Mac" }

$env:Path = "$env:Path;C:\Program Files\dotnet"
# With the trailing backslash, as vm-build.ps1: the cache is shared with the dev builds.
$env:NUGET_PACKAGES = 'C:\Build\FlyPad\nuget\'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:GIT_CONFIG_COUNT = '1'
$env:GIT_CONFIG_KEY_0 = 'core.autocrlf'
$env:GIT_CONFIG_VALUE_0 = 'false'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "dotnet not found: install .NET SDK $sdkPin machine-wide (the version FlyPad pins for the Windows VM)"
}
$sdks = @(dotnet --list-sdks)
if (-not ($sdks | Where-Object { $_ -match ('^' + [regex]::Escape($sdkPin) + '\s') })) {
    throw "install .NET SDK $sdkPin machine-wide (the version FlyPad pins for the Windows VM); installed: $($sdks -join '; ')"
}
$global:LASTEXITCODE = 0

# Lock: one FlyPad build at a time. A lock whose process is gone (or that can't be read) is stale and replaced.
New-Dir $root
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

$src = Join-Path $releaseRoot 'src'
$publishRoot = Join-Path $releaseRoot 'publish'
$packRoot = Join-Path $releaseRoot 'pack'
$stage = Join-Path $releaseRoot 'out'
$partial = Join-Path $macOut "$Tag.partial"
$final = Join-Path $macOut $Tag

try {
    $total = [Diagnostics.Stopwatch]::StartNew()
    foreach ($d in $src, $publishRoot, $packRoot, $stage) { Remove-Tree $d }
    New-Dir $src
    Invoke-Step 'extract sources' { & "$env:SystemRoot\System32\tar.exe" -xf $tar -C $src }
    $win = Join-Path $src 'windows'
    $project = 'src/FlyPad.App/FlyPad.App.csproj'
    if (-not (Test-Path -LiteralPath (Join-Path $win $project))) { throw "$tar has no windows/$project" }
    $icon = Join-Path $win 'src\FlyPad.App\Assets\FlyPad.ico'
    if (-not (Test-Path -LiteralPath $icon)) { throw "$tar has no windows/src/FlyPad.App/Assets/FlyPad.ico" }

    # vpk, pinned, under C:\Build\FlyPad\tools (kept between builds).
    New-Dir $toolsDir
    $vpk = Join-Path $toolsDir 'vpk.exe'
    $listed = (dotnet tool list --tool-path $toolsDir | Out-String)
    if (-not (Test-Path -LiteralPath $vpk) -or $listed -notmatch ('(?m)^vpk\s+' + [regex]::Escape($vpkPin) + '\s')) {
        Invoke-Step "install vpk $vpkPin" {
            if (Test-Path -LiteralPath $vpk) { dotnet tool uninstall vpk --tool-path $toolsDir; $global:LASTEXITCODE = 0 }
            dotnet tool install vpk --version $vpkPin --tool-path $toolsDir
        }
    }

    # From windows\, so global.json applies and the App project's ..\..\..\App\ and ..\..\..\assets\ links resolve
    # inside src\. No MSBuild node or shared compiler server outlives a call (the foreign-process check would
    # refuse the next run).
    Set-Location $win
    $msbuild = @('-nologo', '--nodeReuse:false', '-p:UseSharedCompilation=false')
    [string[]] $override = if ($Qa) { @('-p:FlyPadUpdateOverride=true') } else { @('-p:FlyPadUpdateOverride=false') }

    foreach ($a in $arches) {
        $platform = if ($a -eq 'arm64') { 'ARM64' } else { 'x64' }
        $publish = Join-Path $publishRoot $a
        $pack = Join-Path $packRoot $a
        Invoke-Step "publish FlyPad $a" {
            dotnet publish $project @msbuild -c Release -r "win-$a" --self-contained "-p:Platform=$platform" `
                "-p:Version=$Version" @override -o $publish
        }
        Test-AppFolder $publish $a
        Invoke-Step "pack FlyPad $a" {
            & $vpk pack --packId FlyPad --packVersion $Version --packDir $publish --mainExe FlyPad.exe `
                --packTitle FlyPad --icon $icon --channel "win-$a" --runtime "win-$a" --framework webview2 `
                --outputDir $pack
        }
    }

    # The 8 files, then built-from.txt last: its presence marks a complete folder.
    New-Dir $stage
    $names = foreach ($a in $arches) {
        "FlyPad-win-$a-Setup.exe", "FlyPad-win-$a-Portable.zip", "FlyPad-$Version-win-$a-full.nupkg", "releases.win-$a.json"
    }
    foreach ($a in $arches) {
        foreach ($n in $names | Where-Object { $_ -like "*win-$a*" }) {
            $from = Join-Path (Join-Path $packRoot $a) $n
            if (-not (Test-Path -LiteralPath $from -PathType Leaf)) { throw "vpk made no $n (see the pack output above)" }
            Copy-Item -LiteralPath $from -Destination (Join-Path $stage $n)
        }
    }

    Remove-Tree $partial
    Remove-Tree $final
    New-Dir $partial
    Invoke-Step "copy to $partial" {
        foreach ($n in $names) {
            $to = Join-Path $partial $n
            Copy-Item -LiteralPath (Join-Path $stage $n) -Destination $to
            if ((Get-Item -LiteralPath $to).Length -ne (Get-Item -LiteralPath (Join-Path $stage $n)).Length) { throw "Copy of $n is incomplete" }
        }
        [IO.File]::WriteAllText((Join-Path $partial 'built-from.txt'), ("sha=$Sha`nqa=" + $(if ($Qa) { '1' } else { '0' }) + "`n"), $utf8)
    }
    Move-Item -LiteralPath $partial -Destination $final
    Get-ChildItem -LiteralPath $final -File | ForEach-Object { '{0,-48} {1,14:N0}' -f $_.Name, $_.Length }
    '==> release {0}{1}: {2:N1} s' -f $Tag, $(if ($Qa) { ' (QA)' } else { '' }), $total.Elapsed.TotalSeconds
} finally {
    # Leave the sources folder first: a working directory inside it blocks its deletion.
    Set-Location $root
    # The VM's disk: the sources and every output go; the NuGet cache and tools stay.
    foreach ($d in $src, $publishRoot, $packRoot, $stage) {
        try { Remove-Tree $d } catch { Write-Host "warning: cannot delete ${d}: $($_.Exception.Message)" }
    }
    # No MSBuild or VBCSCompiler server is left behind for the next build.
    try { dotnet build-server shutdown | Out-Null } catch { }
    $global:LASTEXITCODE = 0
    if ((Test-Path -LiteralPath $lock) -and (Get-Content -LiteralPath $lock -Raw) -eq $myLock) {
        Remove-Item -LiteralPath $lock -Force
    }
}
