[CmdletBinding()]
param(
    [string]$ManagedPath = $env:CSII_MANAGED_PATH,
    [string]$ModPath
)
$ErrorActionPreference = 'Stop'
if (!$ManagedPath) { throw 'Pass -ManagedPath pointing to Cities2_Data/Managed or set CSII_MANAGED_PATH.' }
if (!$ModPath) { $ModPath = Join-Path $PSScriptRoot '../CS2M/bin/Release/net472/CS2M.dll' }
$ManagedPath = (Resolve-Path -LiteralPath $ManagedPath).Path
$cecil = Join-Path $ManagedPath 'Colossal.Mono.Cecil.dll'
[void][System.Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $cecil).Path)

# Mode, or State when the tool has no Mode. Selection uses a separate enum.
$expected = @{
    AreaToolSystem      = 'Edit Generate Replace'
    BulldozeToolSystem  = 'MainElements SubElements Everything'
    DefaultToolSystem   = 'Default MouseDownPrepare MouseDown Dragging'
    NetToolSystem       = 'Straight SimpleCurve ComplexCurve Continuous Grid Replace Point'
    ObjectToolSystem    = 'Create Upgrade Move Brush Stamp Line Curve'
    RouteToolSystem     = 'Default Create Modify Remove'
    SelectionToolSystem = 'None ServiceDistrict MapTiles'
    TerrainToolSystem   = 'Default Adding Removing'
    UpgradeToolSystem   = ''
    WaterToolSystem     = 'EditSource AddSource'
    ZoneToolSystem      = 'FloodFill Marquee Paint'
}

# Track known UI and editor components separately from replayable definitions.
$excluded = @{
    DefaultToolSystem   = 'Game.Net.AggregateElement', 'Game.Tools.Debug', 'Game.Tools.IconDefinition'
    SelectionToolSystem = 'Game.Common.Owner'
    WaterToolSystem     = 'Game.Tools.WaterSourceDefinition'
}

function Get-GenericTypes($Methods, $Calls) {
    foreach ($method in $Methods) {
        foreach ($instruction in $method.Body.Instructions) {
            $call = $instruction.Operand
            if ($call -is [Colossal.Mono.Cecil.GenericInstanceMethod] -and $call.Name -in $Calls) {
                $call.GenericArguments.FullName
            }
        }
    }
}

function Get-ToolComponents($Tool) {
    # Object and Upgrade share ObjectToolBaseSystem. Roadside trees also use Net's job.
    while ($Tool.FullName -ne 'Game.Tools.ToolBaseSystem') {
        $methods = @($Tool.Methods) + @($Tool.NestedTypes.Methods)
        foreach ($job in Get-GenericTypes $Tool.Methods @('Schedule', 'ScheduleParallel')) {
            if ($job -like '*/CreateDefinitionsJob' -and $job -notin $Tool.NestedTypes.FullName) {
                $methods += $types[$job].Methods
            }
        }
        Get-GenericTypes $methods @('AddComponent', 'AddComponentData', 'AddBuffer')
        $Tool = $types[$Tool.BaseType.FullName]
    }
}

function Get-ToolSystems($BaseType) {
    foreach ($type in $children[$BaseType]) {
        if (!$type.IsAbstract) { $type }
        Get-ToolSystems $type.FullName
    }
}

function Get-CodecMethods($TypeName, $Names) {
    $mod.GetType("CS2M.Systems.$TypeName").Methods | Where-Object { $_.Name -in $Names }
}

$mod = $null
$game = [Colossal.Mono.Cecil.ModuleDefinition]::ReadModule((Join-Path $ManagedPath 'Game.dll'))
try {
    $mod = [Colossal.Mono.Cecil.ModuleDefinition]::ReadModule((Resolve-Path -LiteralPath $ModPath).Path)
    Write-Output "Game.dll $($game.Mvid) / CS2M $($mod.Assembly.Name.Version) $($mod.Mvid)"
    $children = @{}
    $types = @{}
    foreach ($type in $game.GetTypes()) {
        $types[$type.FullName] = $type
        if (!$type.BaseType) { continue }
        $base = $type.BaseType.FullName
        if (!$children[$base]) { $children[$base] = [Collections.Generic.List[object]]::new() }
        $children[$base].Add($type)
    }
    $tools = @(Get-ToolSystems 'Game.Tools.ToolBaseSystem' | Sort-Object Name)
    $capture = @(Get-CodecMethods ToolSyncCaptureSystem @('SerializeDefinition', 'SerializeCoursePos'))
    $capture += Get-CodecMethods ToolExtras Capture
    $replay = @(Get-CodecMethods ToolSyncReplaySystem @('SpawnDefinition', 'DeserializeCoursePos'))
    $replay += Get-CodecMethods ToolExtras Spawn
    $read = Get-GenericTypes $capture @('GetComponentData', 'GetBuffer')
    $written = Get-GenericTypes $replay @('SetComponentData', 'AddComponentData', 'AddBuffer')
    $checked = @{}
    foreach ($tool in $tools) {
        $name = $tool.Name
        $enum = $types["$($tool.FullName)/Mode"]
        if (!$enum) { $enum = $types["$($tool.FullName)/State"] }
        if ($name -eq 'SelectionToolSystem') { $enum = $types['Game.Tools.SelectionType'] }
        $modes = ($enum.Fields | Where-Object IsLiteral).Name -join ' '
        $id = ($tool.Methods | Where-Object Name -eq 'get_toolID').Body.Instructions |
            Where-Object { $_.OpCode.Name -eq 'ldstr' } | Select-Object -ExpandProperty Operand
        Write-Output "$($tool.FullName) [$id] $modes".TrimEnd()
        if ($tool.Namespace -cne 'Game.Tools' -or !$expected.ContainsKey($name) -or
            $modes -cne $expected[$name] -or $id -cne ($name -creplace 'ToolSystem$', ' Tool')) {
            throw "Review tool or mode changes in $name and update docs/tool-coverage.ru.md."
        }
        $components = @(Get-ToolComponents $tool | Sort-Object -Unique)
        if ('Game.Tools.CreationDefinition' -notin $components) { throw "No definition generator for $name" }
        foreach ($component in $components) {
            if ($component -eq 'Game.Common.Updated') { continue }
            if ($component -in $excluded[$name]) {
                Write-Output "  Outside shared replay: $component"
                continue
            }
            if ($component -notin $read) { throw "$name missing capture of $component" }
            if ($component -notin $written) { throw "$name missing replay of $component" }
            $checked[$component] = $true
            Write-Verbose "$name uses shared component $component"
        }
    }
    foreach ($name in $expected.Keys) {
        if ($name -cnotin $tools.Name) { throw "Missing game tool $name" }
    }
    foreach ($component in $written) {
        if (!$checked.ContainsKey($component)) { throw "No game tool emitted $component" }
    }

    # Compare complete field signatures. A new field on an existing component
    # needs review even when the generic component reads/writes still match.
    $reads = foreach ($op in $capture.Body.Instructions) {
        if ($op.OpCode.Name -in 'ldfld', 'ldflda') { $op.Operand.FullName }
    }
    $writes = foreach ($op in $replay.Body.Instructions) {
        if ($op.OpCode.Name -eq 'stfld') { $op.Operand.FullName }
        if ($op.OpCode.Name -ne 'newobj') { continue }
        # Some structs (e.g. Game.Areas.Node) are restored through a constructor.
        $type = $types[$op.Operand.DeclaringType.FullName]
        if (!$type) { continue }
        $ctor = $type.Methods | Where-Object FullName -CEQ $op.Operand.FullName
        foreach ($init in $ctor.Body.Instructions) {
            if ($init.OpCode.Name -eq 'stfld') { $init.Operand.FullName }
        }
    }
    $fieldCount = 0
    $nested = 'Game.Tools.CoursePos', 'Game.Prefabs.CompositionFlags', 'Game.Rendering.ColorSet'
    foreach ($component in @($checked.Keys) + $nested) {
        foreach ($field in $types[$component].Fields) {
            if ($field.IsStatic) { continue }
            if ($field.FullName -cnotin $reads) { throw "Missing capture of $($field.FullName)" }
            if ($field.FullName -cnotin $writes) { throw "Missing replay of $($field.FullName)" }
            $fieldCount++
        }
    }

    # On Windows PowerShell, Cecil may fail to resolve Unity's core library.
    # Inspect the serialized System.Type and string without loading the target DLLs.
    $patches = foreach ($type in $mod.Types) {
        foreach ($attr in $type.CustomAttributes) {
            if ($attr.AttributeType.FullName -eq 'HarmonyLib.HarmonyPatch') {
                [Text.Encoding]::UTF8.GetString($attr.GetBlob())
            }
        }
    }
    $targets = @(
        'Game.Tools.ToolSystem::ToolUpdate'
        'Game.Tools.ToolOutputSystem::OnUpdate'
        'Game.Tools.ZoneToolSystem::SetZoneType'
        'Game.Tools.ToolBaseSystem::InvertBrushes'
        'Game.Tools.SelectionToolSystem::UpdateServiceDistricts'
        'Game.Simulation.MapTilePurchaseSystem::UnlockTile'
        'Game.UI.InGame.DistrictsSection::RemoveServiceDistrict'
        'Game.UI.InGame.ActionsSection::OnDelete'
        'Game.UI.InGame.UpgradesSection::OnDelete'
        'Game.UI.InGame.LeisureDistrictEconomyUISystem::OnDeletePark'
        'Game.UI.InGame.TransportationOverviewUISystem::DeleteLine'
        'Game.UI.InGame.TransportationOverviewUISystem::SetLineColor'
        'Game.UI.InGame.ColorSection::OnSetColor'
    )
    foreach ($target in $targets) {
        $class, $method = $target -split '::'
        if ($method -cnotin $types[$class].Methods.Name) { throw "Missing game method $target" }
        $suffix = [char]$method.Length + $method + [char]0 + [char]0
        if (!($patches | Where-Object { $_.Contains("$class, Game,") -and $_.EndsWith($suffix, [StringComparison]::Ordinal) })) {
            throw "Missing CS2M Harmony patch for $target"
        }
    }
    Write-Output "Checked $($tools.Count) tools, $($checked.Count) components, $fieldCount fields and $($targets.Count) patch targets."
}
finally {
    if ($mod) { $mod.Dispose() }
    $game.Dispose()
}
