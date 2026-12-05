param([string]$App, [string]$Game, [string]$Source, [switch]$FromGameFolder)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$scope = [Windows.Automation.TreeScope]::Descendants
$any = [Windows.Automation.Condition]::TrueCondition

function Wait-For([string]$description, [scriptblock]$find) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 15) {
        if ($process.HasExited) { throw "Servitor exited with code $($process.ExitCode) during $description." }
        try { $value = & $find; if ($null -ne $value -and $value -ne $false) { return $value } }
        catch [Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 100
    }
    $visible = if ($window) {
        ($window.FindAll($scope, $any) | ForEach-Object { $_.Current.Name } | Where-Object { $_ } | Select-Object -First 45) -join ', '
    }
    throw "Timed out waiting for $description. Controls: $visible"
}
function Named($root, [string]$name) {
    $condition = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty, $name)
    $root.FindFirst($scope, $condition)
}
function ExtraToggle([string]$path) {
    $condition = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty, $path)
    $box = Wait-For $path { $window.FindFirst($scope, $condition) }
    $box.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
}
function Find-PreviewRow([string]$name) {
    $list = Wait-For 'copy preview' { Named $window 'Copy preview' }
    $row = Named $list $name
    if ($row) { return $row }
    $condition = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::IsScrollPatternAvailableProperty, $true)
    $scroller = $list.FindFirst([Windows.Automation.TreeScope]::Subtree, $condition)
    $scroll = $scroller.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
    try {
        Wait-For $name {
            $row = Named $list $name
            if ($row) { return $row }
            if ($scroll.Current.VerticalScrollPercent -lt 100) { $scroll.ScrollVertical([Windows.Automation.ScrollAmount]::SmallIncrement) }
        }
    } finally { $scroll.SetScrollPercent(-1, 0) }
}
function Invoke-Control($root, [string]$name) {
    $control = Wait-For $name { $item = Named $root $name; if ($item -and $item.Current.IsEnabled) { $item } }
    $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Import-Archive {
    $field = Wait-For 'archive path' { Named $window 'Archive path' }
    $field.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($Source)
    Invoke-Control $window 'Import archive'
}
$launch = @{ FilePath = $App; WorkingDirectory = $PSScriptRoot; PassThru = $true; WindowStyle = 'Hidden' }
if (!$FromGameFolder) { $launch.ArgumentList = '"{0}"' -f $Game }
$process = Start-Process @launch
try {
    $window = Wait-For 'main window' {
        $process.Refresh()
        if ($process.MainWindowHandle -ne 0) { [Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle) }
    }
    foreach ($directory in 'Servitor/archives', 'Servitor/staging') {
        if (!(Test-Path -LiteralPath (Join-Path $Game $directory) -PathType Container)) {
            throw "Startup did not create $directory."
        }
    }
    Import-Archive
    $null = Wait-For 'new comparison' { Named $window 'All archive files are new.' }
    if ($FromGameFolder) {
        $null = Wait-For 'possible update notice' { Named $window 'This archive may be an update of previous.zip. Of the shared files, 1 changed and 0 stayed the same.' }
    }
    $null = Wait-For 'new copy operation' { Named $window ('Copy ' + [char]0x2192 + ' BepInEx/plugins/Fixture/Client.dll') }
    Invoke-Control $window 'Cancel'
    $client = Join-Path $Game 'BepInEx/plugins/Fixture/Client.dll'
    if (Test-Path -LiteralPath $client) { throw 'Cancel installed a file.' }
    Import-Archive
    Invoke-Control $window 'Install'
    $complete = 'Installed ' + [IO.Path]::GetFileName($Source) + '.'
    $null = Wait-For 'installation completed' { Named $window $complete }
    Import-Archive
    $null = Wait-For 'matching file skipped' { Named $window ('Skip ' + [char]0x2192 + ' BepInEx/plugins/Fixture/Client.dll') }
    $install = Wait-For 'install button' { Named $window 'Install' }
    if ($install.Current.IsEnabled) { throw 'Install is enabled when all files match.' }
    Invoke-Control $window 'Cancel'
    [IO.File]::WriteAllText($client, 'different')
    $extra = Join-Path $Game 'BepInEx/plugins/Fixture/old.dll'
    [IO.File]::WriteAllText($extra, 'old')
    $folder = 'BepInEx/plugins/Fixture/old-assets'
    $child = "$folder/preset.json"
    [void][IO.Directory]::CreateDirectory((Join-Path $Game $folder))
    [IO.File]::WriteAllText((Join-Path $Game $child), 'keep')
    Import-Archive
    $null = Wait-For 'cleanup counts shown before selection' { Named $window 'Found 2 extra files and 1 extra folder' }
    $null = Find-PreviewRow ('Overwrite ' + [char]0x2192 + ' BepInEx/plugins/Fixture/Client.dll')
    $fileToggle = ExtraToggle 'BepInEx/plugins/Fixture/old.dll'
    $folderToggle = ExtraToggle $folder
    $childToggle = ExtraToggle $child
    if ($fileToggle.Current.ToggleState -ne 'Off' -or $folderToggle.Current.ToggleState -ne 'Off') { throw 'Cleanup was selected by default.' }
    $folderToggle.Toggle()
    $null = Wait-For 'folder selects its contents' { $childToggle.Current.ToggleState -eq 'On' }
    if ($fileToggle.Current.ToggleState -ne 'Off') { throw 'Selecting a folder selected its sibling.' }
    Invoke-Control $window 'Select all'
    $null = Wait-For 'all extras selected' { $fileToggle.Current.ToggleState -eq 'On' }
    $childToggle.Toggle()
    $null = Wait-For 'kept child keeps its folder' { $folderToggle.Current.ToggleState -eq 'Off' }
    Invoke-Control $window 'Install'
    $null = Wait-For 'cleanup completed' { Named $window $complete }
    if (Test-Path -LiteralPath $extra) { throw 'Cleanup left the reviewed extra file.' }
    if ([IO.File]::ReadAllText((Join-Path $Game $child)) -ne 'keep') { throw 'Cleanup changed the kept file.' }
    Import-Archive
    Invoke-Control $window 'Select all'
    Invoke-Control $window 'Install'
    $null = Wait-For 'folder cleanup completed' { Named $window $complete }
    if (Test-Path -LiteralPath (Join-Path $Game $folder)) { throw 'Select all left the reviewed folder.' }
    [IO.File]::Delete($client)
    [void][IO.Directory]::CreateDirectory($client)
    [IO.File]::WriteAllText((Join-Path $client 'previous.txt'), 'old')
    [IO.File]::WriteAllText($extra, 'keep')
    Import-Archive
    $null = Wait-For 'required removal' { Named $window ('Remove blocking folder ' + [char]0x2192 + ' BepInEx/plugins/Fixture/Client.dll/') }
    if ((ExtraToggle 'BepInEx/plugins/Fixture/old.dll').Current.ToggleState -ne 'Off') {
        throw 'Optional cleanup should start unchecked.'
    }
    Invoke-Control $window 'Install and replace conflicts'
    $null = Wait-For 'conflict replacement completed' { Named $window $complete }
    if (![IO.File]::Exists($client) -or [IO.File]::ReadAllText($extra) -ne 'keep') { throw 'Required removal affected an optional file.' }
    [IO.File]::Delete($extra)
} finally {
    if (!$process.HasExited) { $null = $process.CloseMainWindow(); if (!$process.WaitForExit(3000)) { $process.Kill() } }
}
