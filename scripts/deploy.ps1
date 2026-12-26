[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$GameDir,
    [string]$RitsuLibDir
)

$ErrorActionPreference = 'Stop'
$AppId = '2868840'
$RitsuLibWorkshopId = '3747602295'
$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot 'SharedRewardRps.csproj'

function Normalize-Path([string]$path) {
    if ([string]::IsNullOrWhiteSpace($path)) { return $null }
    try { return [IO.Path]::GetFullPath($path.Trim().Trim('"').Replace('/', '\')).TrimEnd('\') }
    catch { return $null }
}

function Get-SteamLibraries {
    $roots = New-Object 'System.Collections.Generic.List[string]'
    $seenRoots = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    function Add-Root([string]$p) {
        $n = Normalize-Path $p
        if ($n -and $seenRoots.Add($n)) { $roots.Add($n) }
    }

    try {
        foreach ($proc in (Get-Process -Name 'steam' -ErrorAction SilentlyContinue)) {
            if ($proc.Path) { Add-Root ([IO.Path]::GetDirectoryName($proc.Path)) }
        }
    } catch {}
    foreach ($entry in @(
        @{ Path = 'HKCU:\Software\Valve\Steam'; Prop = 'SteamPath'; IsFile = $false },
        @{ Path = 'HKCU:\Software\Valve\Steam'; Prop = 'SteamExe'; IsFile = $true },
        @{ Path = 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam'; Prop = 'InstallPath'; IsFile = $false },
        @{ Path = 'HKLM:\SOFTWARE\Valve\Steam'; Prop = 'InstallPath'; IsFile = $false }
    )) {
        try {
            $v = (Get-ItemProperty -LiteralPath $entry.Path -Name $entry.Prop -ErrorAction SilentlyContinue).($entry.Prop)
            if ($v) {
                if ($entry.IsFile) { $v = [IO.Path]::GetDirectoryName($v.Replace('/', '\')) }
                Add-Root $v
            }
        } catch {}
    }

    $libs = New-Object 'System.Collections.Generic.List[string]'
    $seenLibs = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    function Add-Lib([string]$p) {
        $n = Normalize-Path $p
        if ($n -and $seenLibs.Add($n)) { $libs.Add($n) }
    }

    foreach ($steam in $roots) {
        foreach ($vdfRel in @('steamapps\libraryfolders.vdf', 'config\libraryfolders.vdf')) {
            $vdf = Join-Path $steam $vdfRel
            if (-not [IO.File]::Exists($vdf)) { continue }
            foreach ($line in [IO.File]::ReadAllLines($vdf, [Text.Encoding]::UTF8)) {
                if ($line -match '^\s*"path"\s+"([^"]+)"') { Add-Lib ($Matches[1].Replace('\\', '\')) }
                elseif ($line -match '^\s*"\d+"\s+"([A-Za-z]:[^"]+)"') { Add-Lib ($Matches[1].Replace('\\', '\')) }
            }
        }
        Add-Lib $steam
    }
    return $libs.ToArray()
}

function Find-GameDir([string[]]$libs) {
    $candidates = New-Object 'System.Collections.Generic.List[string]'
    foreach ($key in @(
        "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App $AppId",
        "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Steam App $AppId",
        "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App $AppId"
    )) {
        try {
            $loc = (Get-ItemProperty -LiteralPath $key -Name 'InstallLocation' -ErrorAction SilentlyContinue).InstallLocation
            if ($loc) { $candidates.Add($loc) }
        } catch {}
    }
    foreach ($lib in $libs) {
        $sa = Join-Path $lib 'steamapps'
        $acf = Join-Path $sa "appmanifest_$AppId.acf"
        if ([IO.File]::Exists($acf)) {
            foreach ($line in [IO.File]::ReadAllLines($acf, [Text.Encoding]::UTF8)) {
                if ($line -match '^\s*"installdir"\s+"([^"]+)"') {
                    $candidates.Add((Join-Path $sa ("common\" + $Matches[1])))
                }
            }
        }
        $candidates.Add((Join-Path $sa 'common\Slay the Spire 2'))
    }
    foreach ($drive in ([IO.DriveInfo]::GetDrives() | Where-Object { $_.IsReady -and $_.DriveType -eq [IO.DriveType]::Fixed })) {
        foreach ($sub in @('Program Files (x86)\Steam', 'Program Files\Steam', 'Steam', 'SteamLibrary', 'Games\Steam', 'Games\SteamLibrary')) {
            $candidates.Add((Join-Path $drive.RootDirectory.FullName "$sub\steamapps\common\Slay the Spire 2"))
        }
    }
    foreach ($c in $candidates) {
        $n = Normalize-Path $c
        if ($n -and [IO.File]::Exists((Join-Path $n 'SlayTheSpire2.exe'))) {
            return $n
        }
    }
    return $null
}

function Find-RitsuLibDir([string]$gameRoot, [string[]]$libs) {
    $candidates = New-Object 'System.Collections.Generic.List[string]'
    if ($gameRoot) {
        $candidates.Add((Join-Path $gameRoot 'mods\STS2-RitsuLib'))
        $candidates.Add((Join-Path $gameRoot "..\..\workshop\content\$AppId\$RitsuLibWorkshopId"))
    }
    foreach ($lib in $libs) {
        $candidates.Add((Join-Path $lib "steamapps\workshop\content\$AppId\$RitsuLibWorkshopId"))
    }
    foreach ($c in $candidates) {
        $n = Normalize-Path $c
        if ($n -and [IO.File]::Exists((Join-Path $n 'RitsuLib.References.props'))) {
            return $n
        }
    }
    return $null
}

$steamLibs = Get-SteamLibraries
if ($GameDir) {
    $resolvedGameDir = Normalize-Path $GameDir
    if (-not $resolvedGameDir -or -not [IO.File]::Exists((Join-Path $resolvedGameDir 'SlayTheSpire2.exe'))) {
        throw "SlayTheSpire2.exe not found in specified -GameDir: $GameDir"
    }
} else {
    $resolvedGameDir = Find-GameDir $steamLibs
    if (-not $resolvedGameDir) {
        throw 'Unable to auto-detect Slay the Spire 2 Steam directory. Pass -GameDir "<path>" explicitly.'
    }
}

$resolvedRitsuLib = if ($RitsuLibDir) { Normalize-Path $RitsuLibDir } else { Find-RitsuLibDir $resolvedGameDir $steamLibs }
Write-Host "Detected game directory: $resolvedGameDir"
if ($resolvedRitsuLib) { Write-Host "Detected RitsuLib directory: $resolvedRitsuLib" }

$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
$dotnet = if ($dotnetCmd) { $dotnetCmd.Source } else { Join-Path $env:ProgramFiles 'dotnet\dotnet.exe' }

$buildArgs = @('build', $project, '--configuration', $Configuration, '-p:NuGetAudit=false', "-p:Sts2GameDir=$resolvedGameDir")
if ($resolvedRitsuLib) { $buildArgs += "-p:RitsuLibDir=$resolvedRitsuLib" }
& $dotnet @buildArgs
if ($LASTEXITCODE -ne 0) {
    throw "SharedRewardRps build failed with exit code $LASTEXITCODE."
}

$output = Join-Path $repoRoot "bin\$Configuration\net9.0"
$files = @('SharedRewardRps.dll', 'SharedRewardRps.json') | ForEach-Object {
    (Get-Item -LiteralPath (Join-Path $output $_)).FullName
}
$destination = Join-Path $resolvedGameDir 'mods\SharedRewardRps'
if ($PSCmdlet.ShouldProcess($destination, 'Install SharedRewardRps.dll and SharedRewardRps.json')) {
    if (Get-Process -Name 'SlayTheSpire2' -ErrorAction SilentlyContinue) {
        throw 'SlayTheSpire2.exe is currently running. Close the game before deploying.'
    }
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    Copy-Item -LiteralPath $files -Destination $destination -Force
    Write-Host "Deployed to $destination"
}
