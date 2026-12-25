[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$GameDir,
    [ValidateSet('Server', 'Client', 'Both')][string]$Role = 'Both',
    [string]$ModDir,
    [switch]$PrepareOnly
)
# Private local Unity test installations. Do not redistribute game content.
$ErrorActionPreference = 'Stop'
if (!$ModDir) { $ModDir = Join-Path $PSScriptRoot '..\artifacts\release130\Mods\CS2M' }
$source = (Resolve-Path -LiteralPath $GameDir).Path
$mod = (Resolve-Path -LiteralPath $ModDir).Path
$sourceData = Join-Path $source 'Cities2_Data'
$low = Join-Path ([Environment]::GetFolderPath('UserProfile')) 'AppData\LocalLow\Colossal Order'
$baseDir = Join-Path $env:LOCALAPPDATA 'CS2M\LocalPair'
$utf8 = [Text.UTF8Encoding]::new($false)
$original = 'Cities Skylines II'
$info = Get-Content -LiteralPath "$sourceData\app.info" -Encoding UTF8
if ($info[0] -ne 'Colossal Order' -or $info[1] -ne $original) { throw 'Unexpected Unity app.info' }
if (!(Test-Path -LiteralPath "$mod\CS2M.dll") -or !(Test-Path -LiteralPath "$mod\CS2M.mjs")) {
    throw 'Build CS2M and the UI first, or pass -ModDir.'
}
$sourceHash = (Get-FileHash -LiteralPath "$sourceData\globalgamemanagers").Hash
$boot = @(Get-Content -LiteralPath "$sourceData\boot.config" -Encoding UTF8 |
    Where-Object { $_ -notmatch '^\s*single-instance\s*=' })
# Only edit a private copy of the exact Unity PlayerSettings product name field.
$settings = [IO.File]::ReadAllBytes("$sourceData\globalgamemanagers")
$ascii = [Text.Encoding]::ASCII.GetString($settings)
$offset = $ascii.IndexOf($original, [StringComparison]::Ordinal)
if ($offset -lt 24 -or $offset -ne $ascii.LastIndexOf($original, [StringComparison]::Ordinal) -or
    [BitConverter]::ToInt32($settings, $offset-4) -ne $original.Length -or
    $ascii.Substring($offset-20,14) -cne 'Colossal Order') {
    throw 'Unrecognized Unity PlayerSettings. Source files left unchanged.'
}
function Start-CS2MLocalWindow([string]$Side) {
    $product = "CS2M Test $Side 1"
    if ($product.Length -ne $original.Length) {throw 'Unequal product name lengths'}
    $root = Join-Path $baseDir $Side
    $data = Join-Path $root 'Cities2_Data'
    $profile = Join-Path $low $product
    $stamp = Join-Path $root '.cs2m-local-profile'
    $profileStamp = Join-Path $profile '.cs2m-local-profile'
    $exe = Join-Path $root 'Cities2.exe'
    if (Get-Process -Name Cities2 -ErrorAction SilentlyContinue | Where-Object Path -eq $exe) {
        Write-Output "$Side already running."
        return
    }
    foreach ($path in @($baseDir, $root, $data, $profile, "$profile\Mods", "$profile\Mods\CS2M")) {
        if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected reparse point at $path"
        }
    }
    if (Test-Path -LiteralPath $profile) {
        if (!(Test-Path -LiteralPath $profileStamp) -or (Get-Content -LiteralPath $profileStamp -Raw) -ne $Side) {
            throw "Refusing to overwrite an existing profile at $profile"
        }
    }
    if (Test-Path -LiteralPath $root) {
        if (!(Test-Path -LiteralPath $stamp) -or (Get-Content -LiteralPath $stamp -Raw) -ne "$Side|$sourceHash|$source") {
            throw "Unrecognized test folder or game build at $root"
        }
    } else {
        New-Item -ItemType Directory -Path $data -Force | Out-Null
        foreach ($name in @('Cities2.exe','UnityCrashHandler64.exe','UnityPlayer.dll','NVUnityPlugin.dll','nvngx_dlss.dll','MonoBleedingEdge')) {
            if (Test-Path -LiteralPath "$source\$name") {
                Copy-Item -LiteralPath "$source\$name" -Destination $root -Recurse
            }
        }
        foreach ($file in Get-ChildItem -LiteralPath $sourceData -File) {
            if ($file.Name -notin @('boot.config','globalgamemanagers','app.info')) {
                Copy-Item -LiteralPath $file.FullName -Destination $data
            }
        }
        foreach ($folder in @('Managed','Plugins','Resources')) {
            Copy-Item -LiteralPath "$sourceData\$folder" -Destination $data -Recurse
        }
        # Reuse the installed map and asset library. Never copy, update or delete through this junction.
        New-Item -ItemType Junction -Path "$data\Content" -Target "$sourceData\Content" | Out-Null
        $bytes = [byte[]]$settings.Clone()
        [Text.Encoding]::ASCII.GetBytes($product).CopyTo($bytes, $offset)
        [IO.File]::WriteAllBytes("$data\globalgamemanagers", $bytes)
        [IO.File]::WriteAllText("$data\app.info", "Colossal Order" + [char]10 + $product, $utf8)
        [IO.File]::WriteAllLines("$data\boot.config", [string[]]$boot, $utf8)
        [IO.File]::WriteAllText($stamp, "$Side|$sourceHash|$source", $utf8)
    }
    if (!(Test-Path -LiteralPath $profile)) {
        New-Item -ItemType Directory -Path $profile | Out-Null
        [IO.File]::WriteAllText($profileStamp, $Side, $utf8)
    }
    New-Item -ItemType Directory -Path "$profile\Mods\CS2M" -Force | Out-Null
    Get-ChildItem -LiteralPath $mod | Copy-Item -Destination "$profile\Mods\CS2M" -Recurse -Force
    if ((Get-FileHash -LiteralPath "$profile\Mods\CS2M\CS2M.dll").Hash -ne (Get-FileHash -LiteralPath "$mod\CS2M.dll").Hash) {
        throw 'Test mod copy mismatch'
    }
    Write-Output "$Side profile $profile"
    if ($PrepareOnly) { return }
    $arguments = '-screen-fullscreen 0 -screen-width 1280 -screen-height 720 -logFile "' + $profile + '\Player.log"'
    $process = Start-Process -FilePath $exe -WorkingDirectory $root -ArgumentList $arguments -WindowStyle Normal -PassThru
    $process | Select-Object Id,Path,StartTime | Format-List
}
if ($Role -in 'Server','Both') { Start-CS2MLocalWindow 'Server' }
if ($Role -in 'Client','Both') { Start-CS2MLocalWindow 'Client' }
