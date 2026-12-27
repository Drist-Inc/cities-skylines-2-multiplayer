param(
    [Parameter(Mandatory = $true)][string]$ZipPath,
    [Parameter(Mandatory = $true)][string]$Version
)

# The external build can omit the standalone helper. Complete a local copy
# before publishing, using the same preflight as the installed game.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = (Resolve-Path -LiteralPath $ZipPath).Path
$name = "CS2M-$Version-win-x64.zip"
if ([IO.Path]::GetFileName($zip) -cne $name) { throw 'Unexpected release filename' }
$repo = Split-Path -Parent $PSScriptRoot
$helper = Join-Path $repo 'CS2M.Updater/bin/Release/net472/CS2M.Updater.exe'
if ([Reflection.AssemblyName]::GetAssemblyName($helper).Version.ToString() -ne "$Version.0") {
    throw 'Build the matching release updater first'
}

# Load only the updater compiled from this checkout. Downloaded assemblies
# are inspected as data by UpdatePackage.Validate, never loaded as code.
$type = [Reflection.Assembly]::LoadFile($helper).GetType('CS2M.Helpers.UpdatePackage', $true)
$validate = $type.GetMethod('Validate', [Reflection.BindingFlags]'Static,NonPublic')
$profile = Join-Path $repo ('artifacts/verify-' + [guid]::NewGuid().ToString('N') + '/profile')
$mod = Join-Path $profile 'Mods/CS2M'
New-Item -ItemType Directory -Path $mod -Force | Out-Null
# The validator checks that the installed paths are ordinary files.
New-Item -ItemType File -Path (Join-Path $mod 'CS2M.dll'),(Join-Path $mod 'CS2M.Updater.exe') | Out-Null
$create = $type.GetMethod('CreateWorkspace', [Reflection.BindingFlags]'Static,NonPublic')
$work = $create.Invoke($null, [string[]]@($profile))
$candidate = Join-Path $work 'update.zip'
Copy-Item -LiteralPath $zip -Destination $candidate
$archive = [IO.Compression.ZipFile]::OpenRead($candidate)
try {
    $missing = !($archive.Entries | Where-Object { $_.FullName.Replace('\','/') -ceq 'CS2M/CS2M.Updater.exe' })
} finally { $archive.Dispose() }
if ($missing) {
    $archive = [IO.Compression.ZipFile]::Open($candidate, [IO.Compression.ZipArchiveMode]::Update)
    try {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $helper, 'CS2M/CS2M.Updater.exe') | Out-Null
    } finally { $archive.Dispose() }
}
$hash = (Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash.ToLowerInvariant()
$validate.Invoke($null, [string[]]@($candidate, $Version, $hash))
if ($missing) { Copy-Item -LiteralPath $candidate -Destination $zip -Force }
$sums = Join-Path (Split-Path -Parent $zip) 'SHA256SUMS.txt'
Set-Content -LiteralPath $sums -Value "$hash  $name" -Encoding Ascii
Write-Host "Verified $name, SHA256 $hash"
