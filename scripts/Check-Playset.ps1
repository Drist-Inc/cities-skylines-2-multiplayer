# Verify one pinned playset without launching the game, reading account settings,
# or loading a mod into PowerShell. Use -VerifyContent to also stream every COK
# payload, checking its uncompressed byte count and ZIP CRC32 without extraction.
[CmdletBinding()]
param(
    [string]$ManagedPath = $env:CSII_MANAGED_PATH,
    [string]$PdxMods = (Join-Path $env:USERPROFILE 'AppData/LocalLow/Colossal Order/Cities Skylines II/.cache/Mods/pdx_mods'),
    [string]$ModPath,
    [switch]$VerifyContent
)

$ErrorActionPreference = 'Stop'
if (!$ManagedPath) { throw 'Pass -ManagedPath pointing to Cities2_Data/Managed or set CSII_MANAGED_PATH.' }
$ManagedPath = (Resolve-Path -LiteralPath $ManagedPath).Path
$PdxMods = (Resolve-Path -LiteralPath $PdxMods).Path
$fixture = Join-Path $PSScriptRoot '../CS2M.Test/Fixtures/playset-12425800'
$entries = @(Get-Content -LiteralPath "$fixture.txt" -Encoding UTF8)
$packages = @(Import-Csv -LiteralPath "$fixture.packages.csv" -Encoding UTF8)

# Only the pinned directories are inspected. Other versions and playsets can
# legitimately coexist in the same cache.
$index = @{}
$ids = @{}
foreach ($package in $packages) {
    if ($package.Package -notmatch '^([0-9]+)_[0-9]+$') { throw "Invalid package ID '$($package.Package)'." }
    $id = $Matches[1]
    if ($ids[$id]) { throw "Duplicate package ID $id." }
    $ids[$id] = $true
    if ($package.File -cnotmatch '^[^\\/:*?"<>|]+\.(dll|cok)$') { throw "Invalid filename '$($package.File)'." }
    if ($index[$package.File]) { throw "Duplicate package file '$($package.File)'." }
    $index[$package.File] = $package
}

if ($VerifyContent) {
    # ZipArchiveEntry.Open does not check CRC on .NET Framework. Keep the
    # per-byte work in managed code and reuse one buffer across all packages.
    # The reflected field is the CRC read by Windows PowerShell from the
    # hashed central directory. Current runtimes expose it as a property.
    Add-Type -AssemblyName System.IO.Compression
    $crcMember = [IO.Compression.ZipArchiveEntry].GetProperty('Crc32')
    if (!$crcMember) {
        $crcMember = [IO.Compression.ZipArchiveEntry].GetField('_crc32', 'Instance,NonPublic')
    }
    if (!$crcMember) { throw 'This runtime does not expose ZIP CRC32.' }
    if (!('CS2M.PlaysetCrc32' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.IO;

namespace CS2M
{
    public sealed class PlaysetCrc32
    {
        private readonly byte[] buffer = new byte[256 * 1024];
        private readonly uint[] table = new uint[8 * 256];
        public long Bytes { get; private set; }

        public PlaysetCrc32()
        {
            // Reflected ZIP polynomial. Each successive table advances a
            // remainder by one additional zero byte (slicing by eight).
            for (uint i = 0; i < 256; i++)
            {
                uint r = i;
                for (int step = 0; step < 8; step++)
                {
                    for (int bit = 0; bit < 8; bit++)
                        r = (r >> 1) ^ ((r & 1) == 0 ? 0u : 0xedb88320u);
                    table[step * 256 + i] = r;
                }
            }
        }

        public void Check(Stream input, long expected, uint crc)
        {
            long total = 0;
            uint r = uint.MaxValue;
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                total += n;
                if (total > expected) throw new InvalidDataException("Entry exceeds declared size.");
                int i = 0;
                for (; i <= n - 8; i += 8)
                {
                    r ^= (uint)(buffer[i] | buffer[i + 1] << 8 | buffer[i + 2] << 16 | buffer[i + 3] << 24);
                    r = table[1792 + (r & 255)] ^ table[1536 + ((r >> 8) & 255)] ^
                        table[1280 + ((r >> 16) & 255)] ^ table[1024 + (r >> 24)] ^
                        table[768 + buffer[i + 4]] ^ table[512 + buffer[i + 5]] ^
                        table[256 + buffer[i + 6]] ^ table[buffer[i + 7]];
                }
                for (; i < n; i++) r = (r >> 8) ^ table[(r ^ buffer[i]) & 255];
            }
            if (total != expected)
                throw new InvalidDataException(string.Format("Expected {0} bytes, got {1}.", expected, total));
            if (~r != crc)
                throw new InvalidDataException(string.Format("Expected CRC32 {0:x8}, got {1:x8}.", crc, ~r));
            Bytes += total;
        }
    }
}
'@
    }
    $content = [CS2M.PlaysetCrc32]::new()
    $contentWatch = [Diagnostics.Stopwatch]::new()
}

function Test-CokDirectory($File, $Package, [long]$Length) {
    if ($File.Length -ne $Length) { throw "$($File.Name) expected $Length bytes, got $($File.Length)." }
    $size = [long]$Package.DirectoryBytes
    if ($size -le 22 -or $size -gt $File.Length -or $Package.DirectorySHA256 -cnotmatch '^[0-9a-f]{64}$') {
        throw "Invalid directory metadata for $($File.Name)."
    }

    # The pinned range starts at the first central directory entry and includes
    # the ZIP64 record, locator and end record when present. No extraction.
    $stream = $File.OpenRead()
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        $stream.Position = $stream.Length - $size
        $digest = [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '').ToLowerInvariant()
        if ($digest -cne $Package.DirectorySHA256) { throw "$($File.Name) ZIP directory SHA256 mismatch." }
        $stream.Position = 0
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read, $true)
        try {
            if (!$archive.Entries.Count -or $archive.Entries.Count -ne [int]$Package.Entries) {
                throw "$($File.Name) expected $($Package.Entries) ZIP entries, got $($archive.Entries.Count)."
            }
            $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            if ($VerifyContent) { $contentWatch.Start() }
            foreach ($item in $archive.Entries) {
                if (!$names.Add($item.FullName)) { throw "$($File.Name) duplicate ZIP entry '$($item.FullName)'." }
                if ($VerifyContent) {
                    try {
                        $payload = $item.Open()
                        try { $content.Check($payload, $item.Length, $crcMember.GetValue($item)) }
                        finally { $payload.Dispose() }
                    } catch {
                        throw "$($File.Name) entry '$($item.FullName)': $($_.Exception.GetBaseException().Message)"
                    }
                }
            }
            if ($VerifyContent) { $contentWatch.Stop() }
            return $archive.Entries.Count
        } finally { $archive.Dispose() }
    } finally { $hash.Dispose(); $stream.Dispose() }
}

function Assert-SingleAssembly($File, $Module, $Index) {
    # A renamed copy next to the entry point is still loaded as the same
    # assembly. Private helper DLLs and native plugins are legitimate siblings.
    foreach ($candidate in Get-ChildItem -LiteralPath $File.DirectoryName -File -Filter '*.dll') {
        if ($candidate.Name -ceq $File.Name) { continue }
        try { $other = [Colossal.Mono.Cecil.ModuleDefinition]::ReadModule($candidate.FullName) }
        catch [BadImageFormatException] { continue }
        try {
            $name = $other.Assembly.Name.Name
            if ($other.Mvid -eq $Module.Mvid -or $Index.ContainsKey("$name.dll")) {
                throw "Duplicate playset assembly '$name' in $($candidate.FullName)."
            }
        } finally { $other.Dispose() }
    }
}

# Follow inheritance across the selected modules and Game.dll using only metadata.
# Use the assembly scope to distinguish identical type names in different DLLs.
function Get-MovementMethods($Type) {
    foreach ($method in $Type.Methods) {
        if ($method.IsStatic -or $method.IsAbstract -or $method.IsSpecialName -or $method.HasGenericParameters) { continue }
        $p = @($method.Parameters | ForEach-Object { $_.ParameterType.FullName })
        if ($p.Count -ge 3 -and $method.ReturnType.FullName -ceq 'Unity.Jobs.JobHandle' -and
            $p[0] -ceq 'Unity.Jobs.JobHandle' -and
            $p[1] -ceq 'Unity.Collections.NativeArray`1<Unity.Entities.Entity>' -and
            $p[2] -ceq 'Unity.Collections.NativeArray`1<Game.Objects.Transform>') { $method.Name }
        elseif ($p.Count -eq 2 -and $method.ReturnType.FullName -ceq 'System.Void' -and
            (($p[0] -ceq 'Unity.Entities.Entity' -and $p[1] -ceq 'Game.Objects.Transform') -or
             ($p[0] -ceq 'Unity.Entities.Entity[]' -and $p[1] -ceq 'Game.Objects.Transform[]'))) { $method.Name }
    }
}

function Get-ToolMethods($Module, $Modules) {
    foreach ($type in $Module.GetTypes()) {
        if ($type.IsAbstract -or !$type.BaseType) { continue }
        $chain = @($type)
        $current = $type
        while ($current.BaseType) {
            $base = $current.BaseType.GetElementType()
            $scope = $base.Scope
            $owner = if ($scope -is [Colossal.Mono.Cecil.ModuleDefinition]) { $scope.Assembly.Name.Name } else { $scope.Name }
            if ($owner -ceq 'Game' -and $base.FullName -ceq 'Game.Tools.ToolBaseSystem') {
                [pscustomobject]@{ Type = $type.FullName; Methods = @(Get-MovementMethods $type) }
                break
            }
            if (!$Modules.ContainsKey($owner)) { break }
            $current = $Modules[$owner].GetType($base.FullName)
            if (!$current -or $chain -contains $current) { throw "Invalid base chain for $($type.FullName)." }
            $chain += $current
        }
    }
}

# Walk Attach and local installers that receive the same Assembly. Resolve
# constant GetType arguments, including local functions of the form
# GetType("namespace." + name, true) called with a literal suffix.
function Get-AdapterLookups($Method, $Visited, $Suffix) {
    if (!$Visited.Add($Method.FullName + '|' + $Suffix)) { return }
    foreach ($il in $Method.Body.Instructions) {
        if ($il.OpCode.Name -notin @('call', 'callvirt', 'newobj')) { continue }
        $call = $il.Operand
        if ($call.DeclaringType.FullName -ceq 'System.Reflection.Assembly' -and $call.Name -ceq 'GetType' -and
            $call.Parameters.Count -gt 0) {
            $arg = $il.Previous
            for ($i = 1; $i -lt $call.Parameters.Count; $i++) {
                if ($arg.OpCode.Name -notin @('ldc.i4.0','ldc.i4.1')) { break }
                $arg = $arg.Previous
            }
            if ($arg.OpCode.Name -eq 'ldstr') {
                $arg.Operand
            } elseif ($Suffix -and $arg.Operand.FullName -ceq 'System.String System.String::Concat(System.String,System.String)' -and
                $arg.Previous.OpCode.Name -eq ('ldarg.' + [int]$Method.HasThis) -and $arg.Previous.Previous.OpCode.Name -eq 'ldstr') {
                $arg.Previous.Previous.Operand + $Suffix
            } else {
                Write-Verbose "Dynamic type lookup excluded in $($Method.FullName) at IL offset $($il.Offset)."
            }
            continue
        }
        # A MethodDefinition is local to CS2M. Never resolve external references.
        if ($call -isnot [Colossal.Mono.Cecil.MethodDefinition] -or !$call.HasBody) { continue }
        if ($call.Parameters.ParameterType.FullName -ccontains 'System.Reflection.Assembly') {
            Get-AdapterLookups $call $Visited $null
        } elseif ($call.Name -like '*g__*' -and $call.Parameters.Count -gt 0 -and
            $call.Parameters[0].ParameterType.FullName -ceq 'System.String') {
            $literal = $il.Previous
            if ($call.Parameters.Count -eq 2 -and $call.Parameters[1].ParameterType.IsByReference -and
                $literal.OpCode.Name -like 'ldloca*') { $literal = $literal.Previous }
            elseif ($call.Parameters.Count -ne 1) { continue }
            if ($literal.OpCode.Name -eq 'ldstr') { Get-AdapterLookups $call $Visited $literal.Operand }
        }
    }
}

function Test-ToolAdapters($Path, $Modules) {
    $mod = [Colossal.Mono.Cecil.ModuleDefinition]::ReadModule((Resolve-Path -LiteralPath $Path).Path)
    try {
        $contract = $mod.GetType('CS2M.Mods.IToolAdapter')
        if (!$contract -or !$contract.IsInterface) { throw "Missing IToolAdapter interface in $Path." }
        $count = 0
        $references = 0
        foreach ($type in $mod.GetTypes()) {
            if ($type.IsAbstract -or $type.Interfaces.InterfaceType.FullName -cnotcontains $contract.FullName) { continue }
            $getter = @($type.Methods | Where-Object Name -eq 'get_AssemblyName')
            $attach = @($type.Methods | Where-Object Name -eq 'Attach')
            $ctor = @($type.Methods | Where-Object { $_.IsConstructor -and !$_.IsStatic -and !$_.Parameters.Count })
            $body = @($getter.Body.Instructions | Where-Object { $_.OpCode.Name -ne 'nop' })
            if ($getter.Count -ne 1 -or $attach.Count -ne 1 -or !$attach[0].HasBody -or $ctor.Count -ne 1 -or
                $body.Count -ne 2 -or $body[0].OpCode.Name -ne 'ldstr' -or $body[1].OpCode.Name -ne 'ret') {
                throw "Cannot verify constructor, Attach or literal AssemblyName on $($type.FullName)."
            }
            $name = $body[0].Operand
            $target = $Modules[$name]
            if (!$target -or $name -eq 'Game' -or $target.Assembly.Name.Name -cne $name) {
                throw "Missing exact assembly '$name' for $($type.FullName)."
            }
            $visited = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            $lookups = @(Get-AdapterLookups $attach[0] $visited $null | Sort-Object -CaseSensitive -Unique)
            # Cecil's nested-name GetType overload needs a newer runtime than
            # Windows PowerShell 5.1. Compare metadata names directly instead.
            $available = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($definition in $target.GetTypes()) { [void]$available.Add($definition.FullName) }
            foreach ($lookup in $lookups) {
                if (!$available.Contains($lookup.Replace('+','/'))) {
                    throw "$($type.FullName) requires missing type '$lookup' in $name.dll."
                }
                Write-Verbose "$name.dll $lookup"
            }
            Write-Output "$($type.FullName) -> $name.dll [$($lookups.Count) static type names]"
            $references += $lookups.Count
            $count++
        }
        if (!$count) { throw "No concrete IToolAdapter implementations in $Path." }
        Write-Output "IToolAdapter: $count matched adapters, $references verified static type names."
    } finally { $mod.Dispose() }
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -LiteralPath (Join-Path $ManagedPath 'Colossal.Mono.Cecil.dll')
$modules = @{}
$seen = @{}
$mvids = @{}
$archiveCount = 0
$zipEntries = 0
try {
    $modules['Game'] = [Colossal.Mono.Cecil.ModuleDefinition]::ReadModule((Join-Path $ManagedPath 'Game.dll'))
    foreach ($line in $entries) {
        $row = $line.Split('|')
        if (!(($row[0] -ceq 'dll' -and $row.Count -eq 5) -or ($row[0] -ceq 'cok' -and $row.Count -eq 3))) {
            throw "Malformed playset entry '$line'."
        }
        $filename = $row[1] + '.' + $row[0]
        if ($seen[$filename]) { throw "Duplicate playset entry '$filename'." }
        $seen[$filename] = $true
        $package = $index[$filename]
        if (!$package -or $package.File -cne $filename) { throw "No exact package mapping for '$filename'." }
        $directory = Join-Path $PdxMods $package.Package
        $file = Get-Item -LiteralPath (Join-Path $directory $filename)
        if ($file.PSIsContainer -or $file.Name -cne $filename) { throw "Expected file '$filename' in $directory." }
        Write-Verbose "$($package.Package) $filename"
        if ($row[0] -ceq 'cok') {
            if (@(Get-ChildItem -LiteralPath $directory -File -Filter '*.cok').Count -ne 1) {
                throw "Expected one COK in $directory."
            }
            $zipEntries += Test-CokDirectory $file $package $row[2]
            $archiveCount++
            continue
        }

        $module = [Colossal.Mono.Cecil.ModuleDefinition]::ReadModule($file.FullName)
        if ($module.Assembly.Name.Name -cne $row[1] -or $modules.ContainsKey($row[1])) {
            $module.Dispose()
            throw "Unexpected or duplicate assembly for $filename."
        }
        $modules[$row[1]] = $module
        $entryPoints = @(foreach ($type in $module.GetTypes()) {
            if ($type.IsAbstract) { continue }
            foreach ($interface in $type.Interfaces) {
                if ($interface.InterfaceType.FullName -ceq 'Game.Modding.IMod' -and
                    $interface.InterfaceType.Scope.Name -ceq 'Game') { $type.FullName }
            }
        })
        if ($entryPoints.Count -ne 1 -or $entryPoints[0] -cne $row[2]) {
            throw "$filename expected one IMod '$($row[2])', got '$($entryPoints -join ', ')'."
        }
        if ($module.Assembly.Name.Version.ToString() -cne $row[3]) {
            throw "$filename expected version $($row[3]), got $($module.Assembly.Name.Version)."
        }
        $mvid = $module.Mvid.ToString()
        if ($mvids[$mvid]) { throw "Duplicate MVID $mvid in $filename and $($mvids[$mvid])." }
        if ($mvid -cne $row[4]) { throw "$filename expected MVID $($row[4]), got $mvid." }
        $mvids[$mvid] = $filename
        Assert-SingleAssembly $file $module $index
    }
    if ($entries.Count -ne 50 -or $packages.Count -ne 50) {
        throw "Expected 50 entries and 50 packages, got $($entries.Count) entries and $($packages.Count) packages."
    }
    $tools = @(foreach ($name in $modules.Keys) {
        if ($name -cne 'Game') { Get-ToolMethods $modules[$name] $modules }
    })
    $withMethods = 0
    foreach ($tool in $tools | Sort-Object Type) {
        $detail = 'none'
        if ($tool.Methods.Count) { $withMethods++; $detail = $tool.Methods -join ', ' }
        Write-Output "$($tool.Type) [$detail]"
    }
    if ($ModPath) { Test-ToolAdapters $ModPath $modules }
    Write-Output "Playset 12425800 OK: $($entries.Count) packages, $($mvids.Count) DLL, $archiveCount COK, $zipEntries ZIP entries."
    if ($VerifyContent) {
        $seconds = $contentWatch.Elapsed.TotalSeconds
        Write-Output ('Verified COK sizes and CRC32: {0} bytes in {1:F2} s ({2:F1} MiB/s).' -f
            $content.Bytes, $seconds, ($content.Bytes / 1MB / $seconds))
    }
    Write-Output "ToolBaseSystem: $($tools.Count) concrete types, $withMethods with explicit movement arguments."
} finally {
    foreach ($module in $modules.Values) { $module.Dispose() }
}
