[CmdletBinding()]
param(
    [ValidateSet('Install','Uninstall')] [string]$Action = 'Install',
    [string]$GameDir,
    [switch]$Auto,
    [switch]$DetectOnly
)
$ErrorActionPreference = 'Stop'
$AppId = '2868840'
$RitsuLibWorkshopId = '3747602295'
$ModNames = @('SharedRewardRps.dll', 'SharedRewardRps.json')

function Normalize-DirPath([string]$path) {
    if ([string]::IsNullOrWhiteSpace($path)) { return $null }
    $cleaned = $path.Trim().Trim('"').Replace('/', '\')
    try {
        return [IO.Path]::GetFullPath($cleaned).TrimEnd('\')
    } catch {
        return $null
    }
}

function Add-UniquePath([System.Collections.Generic.List[string]]$list, [System.Collections.Generic.HashSet[string]]$seen, [string]$path) {
    $norm = Normalize-DirPath $path
    if ($norm -and $seen.Add($norm)) {
        $list.Add($norm)
    }
}

function Get-SteamRoots {
    $roots = New-Object 'System.Collections.Generic.List[string]'
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)

    # 1. Running steam.exe process (covers portable installs and non-standard registry setups)
    try {
        foreach ($proc in (Get-Process -Name 'steam' -ErrorAction SilentlyContinue)) {
            if ($proc.Path) {
                Add-UniquePath $roots $seen ([IO.Path]::GetDirectoryName($proc.Path))
            }
        }
    } catch {}

    # 2. Windows Registry (HKCU SteamPath / SteamExe, HKLM 32/64 InstallPath)
    $regCandidates = @(
        @{ Path = 'HKCU:\Software\Valve\Steam'; Prop = 'SteamPath'; IsFile = $false }
        @{ Path = 'HKCU:\Software\Valve\Steam'; Prop = 'SteamExe'; IsFile = $true }
        @{ Path = 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam'; Prop = 'InstallPath'; IsFile = $false }
        @{ Path = 'HKLM:\SOFTWARE\Valve\Steam'; Prop = 'InstallPath'; IsFile = $false }
    )
    foreach ($entry in $regCandidates) {
        try {
            $val = (Get-ItemProperty -LiteralPath $entry.Path -Name $entry.Prop -ErrorAction SilentlyContinue).($entry.Prop)
            if ($val) {
                if ($entry.IsFile) {
                    $val = [IO.Path]::GetDirectoryName($val.Replace('/', '\'))
                }
                Add-UniquePath $roots $seen $val
            }
        } catch {}
    }

    return $roots.ToArray()
}

function Parse-LibraryFoldersVdf([string]$vdfPath) {
    $prioritized = New-Object 'System.Collections.Generic.List[string]'
    $others = New-Object 'System.Collections.Generic.List[string]'
    if (-not [IO.File]::Exists($vdfPath)) { return @() }

    $currentPath = $null
    $hasApp = $false
    try {
        foreach ($line in [IO.File]::ReadAllLines($vdfPath, [Text.Encoding]::UTF8)) {
            if ($line -match '^\s*"path"\s+"([^"]+)"') {
                if ($currentPath) {
                    if ($hasApp) { $prioritized.Add($currentPath) } else { $others.Add($currentPath) }
                }
                $currentPath = $Matches[1].Replace('\\', '\')
                $hasApp = $false
            } elseif ($line -match '^\s*"\d+"\s+"([A-Za-z]:[^"]+)"') {
                # Legacy libraryfolders.vdf format ("1" "E:\\SteamLibrary")
                $others.Add($Matches[1].Replace('\\', '\'))
            } elseif ($currentPath -and $line -match ('^\s*"' + [regex]::Escape($AppId) + '"\s+"')) {
                $hasApp = $true
            }
        }
        if ($currentPath) {
            if ($hasApp) { $prioritized.Add($currentPath) } else { $others.Add($currentPath) }
        }
    } catch {}

    return @($prioritized) + @($others)
}

function Get-SteamLibraries([string[]]$steamRoots) {
    $libs = New-Object 'System.Collections.Generic.List[string]'
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)

    foreach ($steam in $steamRoots) {
        foreach ($vdfRel in @('steamapps\libraryfolders.vdf', 'config\libraryfolders.vdf')) {
            foreach ($lib in (Parse-LibraryFoldersVdf (Join-Path $steam $vdfRel))) {
                Add-UniquePath $libs $seen $lib
            }
        }
        Add-UniquePath $libs $seen $steam
    }
    return $libs.ToArray()
}

function Get-InstallDirFromAcf([string]$steamAppsDir) {
    $acf = Join-Path $steamAppsDir "appmanifest_$AppId.acf"
    if (-not [IO.File]::Exists($acf)) { return $null }
    try {
        foreach ($line in [IO.File]::ReadAllLines($acf, [Text.Encoding]::UTF8)) {
            if ($line -match '^\s*"installdir"\s+"([^"]+)"') {
                return Join-Path $steamAppsDir ("common\" + $Matches[1])
            }
        }
    } catch {}
    return $null
}

function Read-StsFolder([string]$path) {
    if ([string]::IsNullOrWhiteSpace($path)) { return $null }
    $p = $path.Trim().Trim('"').Replace('/', '\')
    if ([IO.Path]::GetFileName($p) -ieq 'SlayTheSpire2.exe') {
        $p = [IO.Path]::GetDirectoryName($p)
    } elseif ([IO.Path]::GetFileName($p) -ieq 'SharedRewardRps') {
        $parent = [IO.Path]::GetDirectoryName($p)
        if ($parent -and [IO.Path]::GetFileName($parent) -ieq 'mods') {
            $p = [IO.Path]::GetDirectoryName($parent)
        }
    } elseif ([IO.Path]::GetFileName($p) -ieq 'mods') {
        $p = [IO.Path]::GetDirectoryName($p)
    }

    if ($p -and [IO.File]::Exists([IO.Path]::Combine($p, 'SlayTheSpire2.exe'))) {
        return Normalize-DirPath $p
    }
    return $null
}

function Find-StsFolders([string[]]$steamLibraries) {
    $found = New-Object 'System.Collections.Generic.List[string]'
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)

    function Try-Add([string]$candidate) {
        $valid = Read-StsFolder $candidate
        if ($valid -and $seen.Add($valid)) {
            $found.Add($valid)
        }
    }

    # 1. Windows Uninstall Registry for Steam App 2868840 (direct exact game path)
    foreach ($uninstallKey in @(
        "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App $AppId"
        "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Steam App $AppId"
        "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App $AppId"
    )) {
        try {
            $loc = (Get-ItemProperty -LiteralPath $uninstallKey -Name 'InstallLocation' -ErrorAction SilentlyContinue).InstallLocation
            if ($loc) { Try-Add $loc }
        } catch {}
    }

    # 2. All discovered Steam libraries (appmanifest_2868840.acf + common\Slay the Spire 2)
    foreach ($lib in $steamLibraries) {
        $steamApps = Join-Path $lib 'steamapps'
        $fromAcf = Get-InstallDirFromAcf $steamApps
        if ($fromAcf) { Try-Add $fromAcf }
        Try-Add (Join-Path $steamApps 'common\Slay the Spire 2')
    }

    # 3. Common Steam / SteamLibrary / game folder paths on all ready local drives
    $readyDrives = @()
    try {
        $readyDrives = [IO.DriveInfo]::GetDrives() | Where-Object {
            $_.IsReady -and ($_.DriveType -eq [IO.DriveType]::Fixed -or $_.DriveType -eq [IO.DriveType]::Removable)
        }
    } catch {}

    $commonSubDirs = @(
        'Program Files (x86)\Steam',
        'Program Files\Steam',
        'Steam',
        'SteamLibrary',
        'SteamGames',
        'Games\Steam',
        'Games\SteamLibrary',
        'Game\Steam',
        'Game\SteamLibrary',
        'Program Files\SteamLibrary',
        'Program Files (x86)\SteamLibrary'
    )
    foreach ($drive in $readyDrives) {
        $root = $drive.RootDirectory.FullName
        foreach ($sub in $commonSubDirs) {
            $steamApps = Join-Path $root "$sub\steamapps"
            if ([IO.Directory]::Exists($steamApps)) {
                $fromAcf = Get-InstallDirFromAcf $steamApps
                if ($fromAcf) { Try-Add $fromAcf }
                Try-Add (Join-Path $steamApps 'common\Slay the Spire 2')
            }
        }
        foreach ($direct in @('Games\Slay the Spire 2', 'Game\Slay the Spire 2', 'Slay the Spire 2')) {
            Try-Add (Join-Path $root $direct)
        }
    }

    # 4. Shallow scan (depth 1-2) on fixed drives only if still not found
    if ($found.Count -eq 0) {
        $skipTop = @('Windows', '$Recycle.Bin', 'System Volume Information', 'ProgramData', 'Recovery', 'PerfLogs', 'Intel', 'AMD', 'NVIDIA')
        foreach ($drive in ($readyDrives | Where-Object { $_.DriveType -eq [IO.DriveType]::Fixed })) {
            try {
                foreach ($dir1 in [IO.Directory]::EnumerateDirectories($drive.RootDirectory.FullName)) {
                    $name1 = [IO.Path]::GetFileName($dir1)
                    if ($skipTop -contains $name1) { continue }
                    $sa1 = Join-Path $dir1 'steamapps'
                    if ([IO.Directory]::Exists($sa1)) {
                        $fromAcf = Get-InstallDirFromAcf $sa1
                        if ($fromAcf) { Try-Add $fromAcf }
                        Try-Add (Join-Path $sa1 'common\Slay the Spire 2')
                    }
                    try {
                        foreach ($dir2 in [IO.Directory]::EnumerateDirectories($dir1)) {
                            $sa2 = Join-Path $dir2 'steamapps'
                            if ([IO.Directory]::Exists($sa2)) {
                                $fromAcf = Get-InstallDirFromAcf $sa2
                                if ($fromAcf) { Try-Add $fromAcf }
                                Try-Add (Join-Path $sa2 'common\Slay the Spire 2')
                            }
                        }
                    } catch {}
                }
            } catch {}
        }
    }

    return $found.ToArray()
}

function Select-FolderDialog {
    try {
        Add-Type -AssemblyName System.Windows.Forms -ErrorAction Stop
        $owner = New-Object System.Windows.Forms.Form
        $owner.TopMost = $true
        $owner.StartPosition = [System.Windows.Forms.FormStartPosition]::CenterScreen
        $dialog = New-Object System.Windows.Forms.FolderBrowserDialog
        $dialog.Description = '请选择《杀戮尖塔2》(Slay the Spire 2) 游戏目录（包含 SlayTheSpire2.exe）'
        $dialog.ShowNewFolderButton = $false
        $result = $dialog.ShowDialog($owner)
        $owner.Dispose()
        if ($result -eq [System.Windows.Forms.DialogResult]::OK) {
            return $dialog.SelectedPath
        }
    } catch {
        Write-Warning '无法打开图形文件夹选择窗口，请直接拖入文件夹路径。'
    }
    return $null
}

function Prompt-ForGameFolder {
    while ($true) {
        $inputPath = Read-Host '请将游戏目录或 SlayTheSpire2.exe 拖到此窗口后按回车（输入 B 打开文件夹选择框，输入 N 取消）'
        if ($inputPath -match '^(?i)N$') { return $null }
        if ($inputPath -match '^(?i)B$') {
            $picked = Select-FolderDialog
            if ($picked) {
                $valid = Read-StsFolder $picked
                if ($valid) { return $valid }
                Write-Warning "所选目录中未找到 SlayTheSpire2.exe：$picked"
            }
            continue
        }
        $valid = Read-StsFolder $inputPath
        if ($valid) { return $valid }
        Write-Warning '未在该路径找到 SlayTheSpire2.exe，请重新拖入正确的游戏目录。'
    }
}

function Show-StsDependencies([string]$root, [string[]]$steamLibraries) {
    $release = Join-Path $root 'release_info.json'
    if ([IO.File]::Exists($release)) {
        try {
            $gameVersion = (Get-Content -LiteralPath $release -Raw -Encoding UTF8 | ConvertFrom-Json).version
            Write-Host "游戏版本：$gameVersion"
            if ($gameVersion.TrimStart('v') -ne '0.115.0') {
                Write-Warning '本包在 v0.115.0 上构建，当前游戏版本未做实测。'
            }
        } catch { Write-Warning '无法读取游戏版本。' }
    }

    $manifests = New-Object 'System.Collections.Generic.List[string]'
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($candidate in @(
        (Join-Path $root 'mods\STS2-RitsuLib\mod_manifest.json'),
        (Join-Path $root "..\..\workshop\content\$AppId\$RitsuLibWorkshopId\mod_manifest.json")
    )) {
        try {
            $full = [IO.Path]::GetFullPath($candidate)
            if ($seen.Add($full)) { $manifests.Add($full) }
        } catch {}
    }
    foreach ($lib in $steamLibraries) {
        $candidate = Join-Path $lib "steamapps\workshop\content\$AppId\$RitsuLibWorkshopId\mod_manifest.json"
        if ($seen.Add($candidate)) { $manifests.Add($candidate) }
    }

    foreach ($file in $manifests) {
        if (-not [IO.File]::Exists($file)) { continue }
        try {
            $libMeta = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($libMeta.id -ne 'STS2-RitsuLib') { continue }
            Write-Host "前置模组：RitsuLib $($libMeta.version)"
            if ([version]($libMeta.version.TrimStart('v').Split('-')[0]) -lt [version]'0.6.21') {
                Write-Warning '检测到较旧的 RitsuLib，建议更新到 0.6.21 或更新版本。'
            }
            return
        } catch { Write-Warning '无法读取 RitsuLib 版本。' }
    }
    Write-Warning "未检测到前置模组 RitsuLib，请在 Steam 创意工坊订阅并启用（工坊编号 $RitsuLibWorkshopId）。"
}

function Wait-UntilGameClosed {
    while (Get-Process -Name 'SlayTheSpire2' -ErrorAction SilentlyContinue) {
        if ($Auto) {
            throw '检测到《杀戮尖塔2》(SlayTheSpire2.exe) 正在运行，请先退出游戏后再重试。'
        }
        Write-Warning '检测到《杀戮尖塔2》正在运行，文件被占用无法更新。'
        $ans = Read-Host '请先关闭游戏后按回车继续（输入 N 取消）'
        if ($ans -match '^(?i)N$') { return $false }
    }
    return $true
}

function Install-StsFiles([string]$target) {
    $source = Join-Path $PSScriptRoot 'mod'
    $dll = Join-Path $source $ModNames[0]
    $manifest = Join-Path $source $ModNames[1]
    if (-not [IO.File]::Exists($dll) -or -not [IO.File]::Exists($manifest)) {
        throw '未找到 mod 文件夹内的 SharedRewardRps.dll / SharedRewardRps.json。请先将压缩包完整解压到普通文件夹后再双击【一键安装.bat】。'
    }

    $meta = Get-Content -LiteralPath $manifest -Raw -Encoding UTF8 | ConvertFrom-Json
    $assembly = [Reflection.AssemblyName]::GetAssemblyName($dll)
    if ($meta.id -ne 'SharedRewardRps' -or $assembly.Name -ne $meta.id -or $assembly.Version.ToString(3) -ne $meta.version) {
        throw 'DLL 与版本清单不匹配，请重新完整解压安装包。'
    }

    [IO.Directory]::CreateDirectory($target) | Out-Null
    $id = [Guid]::NewGuid().ToString('N')
    $files = foreach ($name in $ModNames) {
        $dest = Join-Path $target $name
        [pscustomobject]@{
            Source = Join-Path $source $name
            Dest = $dest
            Stage = "$dest.$id.new"
            Backup = "$dest.$id.bak"
            Existing = [IO.File]::Exists($dest)
            Changed = $false
        }
    }
    $ok = $false
    try {
        foreach ($file in $files) {
            [IO.File]::Copy($file.Source, $file.Stage)
            if ((Get-FileHash -LiteralPath $file.Stage).Hash -ne (Get-FileHash -LiteralPath $file.Source).Hash) {
                throw '临时文件复制校验失败。'
            }
        }
        foreach ($file in $files) {
            if ($file.Existing) { [IO.File]::Replace($file.Stage, $file.Dest, $file.Backup) }
            else { [IO.File]::Move($file.Stage, $file.Dest) }
            $file.Changed = $true
        }
        $ok = $true
    } catch {
        foreach ($file in $files) {
            if (-not $file.Changed) { continue }
            try {
                if ($file.Existing) { [IO.File]::Copy($file.Backup, $file.Dest, $true) }
                else { [IO.File]::Delete($file.Dest) }
            } catch { Write-Warning "自动恢复失败，请检查 $($file.Dest)" }
        }
        throw "安装失败，已尝试恢复原文件。若存在 .bak 备份，请保留。$($_.Exception.Message)"
    } finally {
        foreach ($file in $files) {
            Remove-Item -LiteralPath $file.Stage -ErrorAction SilentlyContinue
            if ($ok) { Remove-Item -LiteralPath $file.Backup -ErrorAction SilentlyContinue }
        }
    }
    Write-Host ''
    Write-Host "安装成功！已安装 Shared Reward RPS v$($meta.version)。" -ForegroundColor Green
    Write-Host '提示：启动游戏后请在模组列表中启用 Shared Reward RPS，联机时全员需使用同一版本。'
}

$steamRoots = Get-SteamRoots
$steamLibraries = Get-SteamLibraries $steamRoots

if ($DetectOnly) {
    $detected = Find-StsFolders $steamLibraries
    Write-Host "Steam 根目录数量：$($steamRoots.Count)"
    foreach ($s in $steamRoots) { Write-Host "  [Steam] $s" }
    Write-Host "Steam 游戏库数量：$($steamLibraries.Count)"
    foreach ($l in $steamLibraries) { Write-Host "  [Library] $l" }
    Write-Host "识别到的游戏目录数量：$($detected.Count)"
    foreach ($g in $detected) {
        Write-Host "  [Game] $g"
        Show-StsDependencies $g $steamLibraries
    }
    return
}

if ($Action -eq 'Install') {
    $sourceCheck = Join-Path $PSScriptRoot 'mod'
    if (-not [IO.File]::Exists((Join-Path $sourceCheck $ModNames[0])) -or -not [IO.File]::Exists((Join-Path $sourceCheck $ModNames[1]))) {
        throw '未找到 mod 文件夹内的模组文件。请勿直接在压缩包预览界面运行，请先完整解压到普通文件夹后再双击【一键安装.bat】。'
    }
}

$root = $null
if ($GameDir) {
    $root = Read-StsFolder $GameDir
    if (-not $root) { throw "指定目录中找不到 SlayTheSpire2.exe：$GameDir" }
    Write-Host "使用指定游戏目录：$root"
} else {
    $candidates = @(Find-StsFolders $steamLibraries)
    if ($candidates.Count -eq 1) {
        $root = $candidates[0]
        Write-Host "已自动识别 Steam 游戏目录：$root" -ForegroundColor Cyan
        if (!$Auto) {
            $choice = Read-Host '直接按回车使用此目录，输入 M 手动更换，输入 N 取消'
            if ($choice -match '^(?i)N$') { return }
            if ($choice -match '^(?i)M$') {
                $root = Prompt-ForGameFolder
                if (-not $root) { return }
            }
        }
    } elseif ($candidates.Count -gt 1) {
        Write-Host '检测到多个《杀戮尖塔2》游戏目录：' -ForegroundColor Cyan
        for ($i = 0; $i -lt $candidates.Count; $i++) {
            Write-Host "  [$($i + 1)] $($candidates[$i])"
        }
        if ($Auto) {
            $root = $candidates[0]
        } else {
            $choice = Read-Host "请输入序号（默认 1，输入 M 手动选择，输入 N 取消）"
            if ($choice -match '^(?i)N$') { return }
            if ($choice -match '^(?i)M$') {
                $root = Prompt-ForGameFolder
                if (-not $root) { return }
            } elseif ([string]::IsNullOrWhiteSpace($choice)) {
                $root = $candidates[0]
            } elseif ($choice -match '^\d+$' -and [int]$choice -ge 1 -and [int]$choice -le $candidates.Count) {
                $root = $candidates[[int]$choice - 1]
            } else {
                throw "无效的选项：$choice"
            }
        }
    } else {
        Write-Warning '未能自动识别到《杀戮尖塔2》的 Steam 安装目录。'
        if ($Auto) { throw '未找到游戏目录。可使用 -GameDir 手动指定。' }
        $root = Prompt-ForGameFolder
        if (-not $root) { return }
    }
}

$mods = Join-Path $root 'mods'
$target = Join-Path $mods 'SharedRewardRps'
Write-Host "目标位置：$target"
foreach ($p in @($mods, $target, (Join-Path $target $ModNames[0]), (Join-Path $target $ModNames[1]))) {
    if ((Test-Path -LiteralPath $p) -and ((Get-Item -LiteralPath $p -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "此路径为符号链接，为避免覆盖其他目录请手动管理模组文件：$p"
    }
}

if ($Action -eq 'Uninstall') {
    if (!$Auto -and (Read-Host '将移除 SharedRewardRps.dll 和 SharedRewardRps.json。确认卸载请输入 Y') -notmatch '^(?i)Y$') { return }
    if (-not (Wait-UntilGameClosed)) { return }
    foreach ($name in $ModNames) {
        $file = Join-Path $target $name
        if ([IO.File]::Exists($file)) { Remove-Item -LiteralPath $file }
    }
    if ([IO.Directory]::Exists($target) -and [IO.Directory]::GetFileSystemEntries($target).Length -eq 0) {
        [IO.Directory]::Delete($target, $false)
    }
    Write-Host '已卸载 Shared Reward RPS。' -ForegroundColor Green
} else {
    Show-StsDependencies $root $steamLibraries
    if (-not (Wait-UntilGameClosed)) { return }
    Install-StsFiles $target
}
