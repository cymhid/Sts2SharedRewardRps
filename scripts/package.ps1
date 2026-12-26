[CmdletBinding()]
param([string]$Sts2GameDir, [string]$RitsuLibDir)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dist = Join-Path $root 'dist'
$version = (Get-Content -LiteralPath (Join-Path $root 'SharedRewardRps.json') -Raw -Encoding UTF8 | ConvertFrom-Json).version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid version.' }
$buildParams = @()
if ($Sts2GameDir) { $buildParams += "-p:Sts2GameDir=$Sts2GameDir" }
if ($RitsuLibDir) { $buildParams += "-p:RitsuLibDir=$RitsuLibDir" }
dotnet build (Join-Path $root 'SharedRewardRps.csproj') -c Release -p:NuGetAudit=false @buildParams
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
$bin = Join-Path $root 'bin\Release\net9.0'
$dll = Join-Path $bin 'SharedRewardRps.dll'
if ([Reflection.AssemblyName]::GetAssemblyName($dll).Version.ToString(3) -ne $version) { throw 'Assembly/manifest mismatch.' }
[IO.Directory]::CreateDirectory($dist) | Out-Null
$player = "SharedRewardRps_v$version"
$project = "Sts2SharedRewardRps_Project_Handoff_v$version"
$playerZip = Join-Path $dist "$player.zip"
$projectZip = Join-Path $dist "$project.zip"
function Write-StsArchive([string]$dest, [scriptblock]$fill) {
    $temp = "$dest.$([Guid]::NewGuid().ToString('N')).tmp"
    $zip = [IO.Compression.ZipFile]::Open($temp, [IO.Compression.ZipArchiveMode]::Create)
    try { & $fill $zip }
    finally { $zip.Dispose() }
    if ([IO.File]::Exists($dest)) { [IO.File]::Delete($dest) }
    [IO.File]::Move($temp, $dest)
}
function Add-StsFile($zip, [string]$file, [string]$key) {
    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file, $key, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
}
function Normalize-Crlf([string]$text) {
    return ($text -replace "`r`n", "`n" -replace "`r", "`n" -replace "`n", "`r`n")
}
Write-StsArchive $playerZip {
    param($archive)
    foreach ($name in 'SharedRewardRps.dll','SharedRewardRps.json') {
        Add-StsFile $archive (Join-Path $bin $name) "$player/mod/$name"
    }
    foreach ($name in '一键安装.bat','一键卸载.bat','安装说明.txt','Manage-Mod.ps1') {
        $path = Join-Path $root "installer\$name"
        $text = Normalize-Crlf ([IO.File]::ReadAllText($path, [Text.Encoding]::UTF8))
        $stream = $archive.CreateEntry("$player/$name").Open()
        $writer = [IO.StreamWriter]::new($stream, [Text.UTF8Encoding]::new($name.EndsWith('.ps1')))
        try { $writer.Write($text) }
        finally { $writer.Dispose() }
    }
}
Write-StsArchive $projectZip {
    param($archive)
    foreach ($name in '.gitignore','AGENTS.md','HANDOFF.md','README.md','SharedRewardRps.csproj','SharedRewardRps.json') {
        $full = Join-Path $root $name
        if ([IO.File]::Exists($full)) { Add-StsFile $archive $full "$project/repo/$name" }
    }
    foreach ($dir in 'src','docs','scripts','installer','tests') {
        $dirPath = Join-Path $root $dir
        if (-not [IO.Directory]::Exists($dirPath)) { continue }
        foreach ($file in (Get-ChildItem -LiteralPath $dirPath -File -Recurse | Sort-Object FullName)) {
            $rel = $file.FullName.Substring($root.Length + 1).Replace('\','/')
            if ($rel -match '(^|/)(bin|obj|dist|__pycache__|\.git)/' -or $file.Extension -notin @('.cs','.csproj','.md','.txt','.py','.ps1','.bat')) { continue }
            Add-StsFile $archive $file.FullName "$project/repo/$rel"
        }
    }
    Add-StsFile $archive $playerZip "$project/release/$player.zip"
}
Get-FileHash -LiteralPath $playerZip, $projectZip | Format-List Path,Hash
