param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [string]$Version = "1.6.0",
    [string]$ManagedPath = "",
    [string]$OutputDir = "dist",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"

$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$StageRoot = Join-Path $RepoRoot "artifacts\release-stage"
$ModDir = Join-Path $StageRoot "Mods\CS2M"
$DistDir = Join-Path $RepoRoot $OutputDir

& node (Join-Path $PSScriptRoot "check-release-version.cjs") $Version
if ($LASTEXITCODE -ne 0) { throw "Release version mismatch" }

if (Test-Path $StageRoot) { Remove-Item -Recurse -Force $StageRoot }
New-Item -ItemType Directory -Force -Path $ModDir | Out-Null
New-Item -ItemType Directory -Force -Path $DistDir | Out-Null

$BuildProps = @("-c", $Configuration, "-p:SkipUIBuild=true")
if (-not [string]::IsNullOrWhiteSpace($ManagedPath)) {
    $BuildProps += "-p:CSII_MANAGED_PATH=$ManagedPath"
}

Write-Host "[1/4] Building CS2M solution ($Configuration)..."
& dotnet build (Join-Path $RepoRoot "CS2M.sln") @BuildProps
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

if (-not $SkipTests) {
    Write-Host "[2/4] Running NUnit test suite (net8.0 & net472)..."
    $TestProj = Join-Path $RepoRoot "CS2M.Test\CS2M.Test.csproj"
    & dotnet test $TestProj -c $Configuration -f net8.0 --no-build --logger "console;verbosity=normal"
    if ($LASTEXITCODE -ne 0) { throw "net8.0 tests failed with exit code $LASTEXITCODE" }

    & dotnet test $TestProj -c $Configuration -f net472 --no-build --logger "console;verbosity=normal"
    if ($LASTEXITCODE -ne 0) { throw "net472 tests failed with exit code $LASTEXITCODE" }
} else {
    Write-Host "[2/4] Skipping unit tests (-SkipTests)."
}

Write-Host "[3/4] Building CS2M.UI (production bundle)..."
Push-Location (Join-Path $RepoRoot "CS2M.UI")
try {
    $env:CSII_USERDATAPATH = $StageRoot
    if (-not (Test-Path "node_modules")) {
        & npm.cmd ci
        if ($LASTEXITCODE -ne 0) { throw "npm ci failed with exit code $LASTEXITCODE" }
    }
    & npm.cmd run build
    if ($LASTEXITCODE -ne 0) { throw "npm run build failed with exit code $LASTEXITCODE" }
} finally {
    Pop-Location
}

Write-Host "[4/4] Packaging Windows release archive..."
$BinDir = Join-Path $RepoRoot "CS2M\bin\$Configuration\net472"
$Updater = Join-Path $RepoRoot "CS2M.Updater\bin\$Configuration\net472\CS2M.Updater.exe"
Copy-Item -LiteralPath $Updater -Destination $ModDir
foreach ($dll in @("CS2M.dll", "CS2M.API.dll", "CS2M.BaseGame.dll")) {
    $src = Join-Path $BinDir $dll
    if (-not (Test-Path $src)) { throw "Missing build output: $src" }
    Copy-Item -Force $src $ModDir
}

$LangSrc = Join-Path $BinDir "lang"
if (-not (Test-Path $LangSrc)) { throw "Missing localization directory: $LangSrc" }
Copy-Item -Recurse -Force $LangSrc (Join-Path $ModDir "lang")

foreach ($doc in @("LICENSE", "README.md")) {
    $docSrc = Join-Path $RepoRoot $doc
    if (Test-Path $docSrc) { Copy-Item -Force $docSrc $ModDir }
}

foreach ($uiFile in @("CS2M.mjs", "CS2M.css")) {
    $uiPath = Join-Path $ModDir $uiFile
    if (-not (Test-Path $uiPath)) { throw "Missing UI bundle output: $uiPath" }
}

foreach ($binary in @("CS2M.dll", "CS2M.API.dll", "CS2M.BaseGame.dll", "CS2M.Updater.exe")) {
    $identity = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $ModDir $binary))
    if ($identity.Version.ToString() -ne "$Version.0") { throw "Incorrect version in $binary" }
}

$ZipName = "CS2M-$Version-win-x64.zip"
$ZipPath = Join-Path $DistDir $ZipName
if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
Compress-Archive -Path $ModDir -DestinationPath $ZipPath -CompressionLevel Optimal

$Hash = (Get-FileHash -Path $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$SumLine = "$Hash  $ZipName"
Set-Content -Path (Join-Path $DistDir "SHA256SUMS.txt") -Value $SumLine -Encoding Ascii

Write-Host "Release archive ready: $ZipPath"
Write-Host "SHA256: $SumLine"
