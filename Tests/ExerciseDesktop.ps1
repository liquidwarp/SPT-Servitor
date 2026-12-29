param([string]$App, [string]$Game, [string]$Source, [switch]$FromGameFolder, [switch]$CloseDuringInstall, [switch]$IncompleteRollback, [switch]$ClientOnly, [switch]$TestLaunch, [switch]$TestRename)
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
    $visible = if ($window -and $description -ne 'archive picker') {
        ($window.FindAll($scope, $any) | ForEach-Object { $_.Current.Name } | Where-Object { $_ } | Select-Object -First 45) -join ', '
    }
    throw "Timed out waiting for $description. Controls: $visible"
}
function Named($root, [string]$name) {
    $condition = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty, $name)
    $root.FindFirst($scope, $condition)
}
function Named-Button($root, [string]$name) {
    $byName = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty, $name)
    $byType = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button)
    $root.FindFirst($scope, (New-Object Windows.Automation.AndCondition $byName, $byType))
}
function RowCheckBox([string]$path) {
    $condition = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty, $path)
    Wait-For $path { $window.FindFirst($scope, $condition) }
}
function RowToggle([string]$path) {
    (RowCheckBox $path).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
}
function Toggle-List([string]$id, [string]$expectedLabel) {
    $condition = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    $control = Wait-For "$id ($expectedLabel)" {
        $button = $window.FindFirst($scope, $condition)
        if ($button -and $button.Current.IsEnabled -and $button.Current.Name -eq $expectedLabel) { $button }
    }
    $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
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
    $control = Wait-For $name { $item = Named-Button $root $name; if ($item -and $item.Current.IsEnabled) { $item } }
    $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Test-LaunchSpt {
    $runtime = [IO.Directory]::CreateDirectory((Join-Path $Game 'SPT_Runtime')).FullName
    $server = Join-Path $runtime 'SPT.Server.exe'
    $launcher = Join-Path $runtime 'SPT.Launcher.exe'
    $checkMods = Join-Path $Game 'CheckMods-win-x64.exe'
    Add-Type -OutputAssembly $server -OutputType WindowsApplication -TypeDefinition @'
using System.Diagnostics;
using System.IO;
using System.Threading;
class Program {
    static void Main() {
        var self = Process.GetCurrentProcess();
        File.WriteAllText(self.ProcessName + ".started", self.Id.ToString());
        if (self.ProcessName == "CheckMods-win-x64") return;
        for (int i = 0; i < 600 && !File.Exists("stop"); i++) Thread.Sleep(50);
    }
}
'@
    try {
        $check = Wait-For 'CheckMods button' { Named-Button $window 'CheckMods' }
        if ($check.Current.IsEnabled -or $check.Current.HelpText -notlike '*not installed*CheckMods-win-x64.exe*') {
            throw 'Missing CheckMods should be disabled with installation instructions.'
        }
        $launch = Named-Button $window 'Launch SPT'
        if ($check.Current.BoundingRectangle.Right -gt $launch.Current.BoundingRectangle.Left) {
            throw 'CheckMods should be left of Launch SPT.'
        }
        [IO.File]::Copy($server, $checkMods)
        Invoke-Control $window 'Refresh'
        Invoke-Control $window 'CheckMods'
        $null = Wait-For 'CheckMods in the selected SPT folder' { [IO.File]::Exists((Join-Path $Game 'CheckMods-win-x64.started')) }
        Get-Process -Name 'CheckMods-win-x64' -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -eq $checkMods } | Wait-Process -Timeout 5
        [IO.File]::Delete($checkMods)
        Invoke-Control $window 'Refresh'
        $null = Wait-For 'removed CheckMods' { !$check.Current.IsEnabled -and $check.Current.HelpText -like '*not installed*' }

        Invoke-Control $window 'Launch SPT'
        $null = Wait-For 'missing launcher' { Named $window 'Could not launch SPT. SPT.Launcher.exe was not found in SPT_Runtime.' }
        [IO.File]::Copy($server, $launcher)
        Invoke-Control $window 'Launch SPT'
        $null = Wait-For 'repeated health checks' { [IO.File]::Exists((Join-Path $runtime 'poll-2')) }
        Invoke-Control $window 'Cancel wait'
        $null = Wait-For 'cancelled launch' { Named $window 'Stopped waiting. Servitor did not start the launcher.' }
        if ([IO.File]::Exists((Join-Path $runtime 'SPT.Launcher.started'))) { throw 'Launcher opened before the server was ready.' }

        Invoke-Control $window 'Launch SPT'
        $null = Wait-For 'checking the running server' { [IO.File]::Exists((Join-Path $runtime 'poll-3')) }
        [IO.File]::WriteAllText((Join-Path $runtime 'stop'), '')
        $null = Wait-For 'server exit' { Named $window 'Could not launch SPT. The SPT server exited before it was ready.' }
        if ([IO.File]::Exists((Join-Path $runtime 'SPT.Launcher.started'))) { throw 'Launcher opened after the server exited.' }
        [IO.File]::Delete((Join-Path $runtime 'stop'))

        Invoke-Control $window 'Launch SPT'
        $null = Wait-For 'checking the restarted server' { [IO.File]::Exists((Join-Path $runtime 'poll-4')) }
        [IO.File]::WriteAllText((Join-Path $runtime 'ready'), '')
        $separator = ' ' + [char]0xb7 + ' '
        $null = Wait-For 'launcher after readiness' { Named $window ("Server started" + $separator + "Launcher started") }
        foreach ($name in 'SPT.Server', 'SPT.Launcher') {
            $null = Wait-For "$name in the runtime folder" { [IO.File]::Exists((Join-Path $runtime "$name.started")) }
        }
        Invoke-Control $window 'Launch SPT'
        $null = Wait-For 'no duplicate launches' { Named $window ("Server already running" + $separator + "Launcher already running") }
    } finally {
        [IO.File]::WriteAllText((Join-Path $runtime 'stop'), '')
        Get-Process -Name 'SPT.Server','SPT.Launcher' -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -in $server, $launcher } | Wait-Process -Timeout 5
    }
}
function Wait-StoredName([string]$expected) {
    Wait-For "editable filename $expected" {
        $field = Named $window 'Stored filename'
        if ($field) {
            $value = $field.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
            if ($value.Current.Value -eq $expected) { $value }
        }
    }
}
function Keep-ArchiveNames([string[]]$paths) {
    foreach ($path in ($paths | Sort-Object)) {
        $null = Wait-StoredName ([IO.Path]::GetFileName($path))
        Invoke-Control $window 'Keep original'
    }
}
function Import-Archive([string]$path = $Source) {
    $field = Wait-For 'archive path' { $item = Named $window 'Archive path'; if ($item -and $item.Current.IsEnabled) { $item } }
    $field.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($path)
    Invoke-Control $window 'Import archive'
    if (!$TestRename) { Keep-ArchiveNames @($path) }
}

function Submit-ArchivePicker([string]$names) {
    if (-not ('PickerInput' -as [type])) { Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class PickerInput {
    private delegate bool Callback(IntPtr hwnd, IntPtr param);
    [DllImport("user32")] private static extern bool EnumChildWindows(IntPtr hwnd, Callback callback, IntPtr state);
    [DllImport("user32")] private static extern int GetDlgCtrlID(IntPtr hwnd);
    [DllImport("user32")] private static extern IntPtr GetDlgItem(IntPtr parent, int id);
    [DllImport("user32", CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int size);
    [DllImport("user32", CharSet=CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wparam, string text);
    [DllImport("user32")] private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wparam, IntPtr lparam);
    public static bool TrySetFileNames(IntPtr dialog, string names) {
        // Open and Save As host the filename edit in different containers.
        var field = IntPtr.Zero;
        EnumChildWindows(dialog, (edit, state) => {
            int id = GetDlgCtrlID(edit);
            if (id != 1148 && id != 1001) return true;
            var cls = new System.Text.StringBuilder(64);
            GetClassName(edit, cls, cls.Capacity);
            if (cls.ToString() != "Edit") return true;
            field = edit;
            return false;
        }, IntPtr.Zero);
        if (field == IntPtr.Zero) return false;
        SendMessage(field, 0x000C, IntPtr.Zero, names);
        return PostMessage(dialog, 0x0111, new IntPtr(1), GetDlgItem(dialog, 1)); // WM_COMMAND / IDOK
    }
}
'@
    }
    $byClass = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ClassNameProperty, '#32770')
    $null = Wait-For 'archive picker' {
        foreach ($dialog in $window.FindAll($scope, $byClass)) {
            if ([PickerInput]::TrySetFileNames([IntPtr]::new($dialog.Current.NativeWindowHandle), $names)) { return $true }
        }
    }
}

function Select-Archives([string[]]$paths, [string]$damagedPath) {
    Invoke-Control $window ('Browse' + [char]0x2026)
    $selection = if ($damagedPath) { $paths + $damagedPath } else { $paths }
    $names = ($selection | ForEach-Object { '"' + $_ + '"' }) -join ' '
    Submit-ArchivePicker $names
    if (!$TestRename) { Keep-ArchiveNames $paths }
}

function Test-AuditActions {
    $name = 'audit-copy.zip'
    $copy = Join-Path $Game "Servitor/archives/$name"
    $audit = Named $window 'Archives mode'
    function Wait-Archives {
        Wait-For 'automatic return to Archives' {
            if ($audit.Current.IsEnabled -and $audit.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) {
                Named $window 'Select stored archives'
            }
        }
    }
    $audit.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $null = Wait-For 'installed status in audit' { Named $window 'Installed' }
    $original = [IO.Path]::GetFileName($Source)
    $list = Named $window 'Select stored archives'
    (Named $list $original).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Control $window 'Install'
    $null = Wait-For 'stored archive preview' { Named $window 'Copy preview' }
    Invoke-Control $window 'Cancel'
    Copy-Item -LiteralPath $Source -Destination $copy
    foreach ($fixture in 'Batch A.zip', 'Partial.zip', 'Server.zip') {
        Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $Source) $fixture) -Destination (Split-Path -Parent $copy)
    }
    $list = Wait-Archives
    if ((Named $list $name) -or !(Named $list $original).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) {
        throw 'Returning to Archives rescanned the folder or lost the checked archive.'
    }
    Invoke-Control $window 'Refresh'
    $null = Wait-For 'external archive after refresh' { Named $list $name }
    function Choose-Selection([string]$label, [string[]]$expected) {
        $menu = Wait-For 'archive selection menu' { Named $window 'Selection' }
        $flyout = $menu.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $command = Wait-For $label {
            $item = Named $window $label
            if ($item -and !$item.Current.IsOffscreen) { return $item }
            if ($flyout.Current.ExpandCollapseState -eq 'Collapsed') { $flyout.Expand() }
        }
        $command.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Wait-ArchiveSelection $expected
    }
    function Wait-ArchiveSelection([string[]]$expected) {
        $null = Wait-For "archive selection [$($expected -join ', ')]" {
            $rows = $list.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
            $names = @($rows | ForEach-Object { $_.Current.Name } | Sort-Object)
            ($names -join '|') -eq (($expected | Sort-Object) -join '|')
        }
    }
    Toggle-List 'ToggleAudit' 'Select all'
    Wait-ArchiveSelection @($original, $name, 'Batch A.zip', 'Partial.zip', 'Server.zip')
    Toggle-List 'ToggleAudit' 'Select none'
    Wait-ArchiveSelection @()
    if ((Named-Button $window 'Delete').Current.IsEnabled) { throw 'Delete is enabled without an archive selection.' }
    $export = 'Export' + [char]0x2026
    if ((Named-Button $window $export).Current.IsEnabled) { throw 'Export is enabled without an archive selection.' }
    Choose-Selection 'Select uninstalled' @('Batch A.zip', 'Server.zip')
    Choose-Selection 'Select client-only mods' @('Partial.zip')
    Toggle-List 'ToggleAudit' 'Select none'
    Wait-ArchiveSelection @()
    Choose-Selection 'Select server-only mods' @('Server.zip')
    Choose-Selection 'Select server & client mods' @($original, $name)
    $destination = Join-Path (Split-Path -Parent $Source) 'Selected mods.zip'
    Invoke-Control $window $export
    Submit-ArchivePicker $destination
    $null = Wait-For 'export summary' { Named $window "Exported 2 archives to $destination." }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($destination)
    try {
        if ($zip.Entries.Count -ne 2 -or !$zip.GetEntry($original) -or !$zip.GetEntry($name)) { throw 'Exported the wrong archives.' }
    } finally { $zip.Dispose() }
    Choose-Selection 'Select client-only mods' @('Partial.zip')
    Choose-Selection 'Select installed' @($original, $name)
    Invoke-Control $window 'Uninstall'
    $null = Wait-For 'uninstall review of both stored archives' { Named $window 'Uninstall & next' }
    Invoke-Control $window 'Finish review'
    $list = Wait-Archives
    $separator = ' ' + [char]0xb7 + ' '
    $null = Wait-For 'summary after finishing early' {
        Named $window ("2 of 2 archives imported" + $separator + "0 uninstalled" + $separator + "0 skipped" + $separator + "2 left for later")
    }
    Invoke-Control $window 'Uninstall'
    Invoke-Control $window 'Uninstall & next'
    $null = Wait-For 'second copy already removed' { Named $window 'All archive files are already absent.' }
    Invoke-Control $window 'Skip'
    $list = Wait-Archives
    $null = Wait-For 'uninstall summary after skipping the last archive' {
        Named $window ("2 of 2 archives imported" + $separator + "1 uninstalled" + $separator + "1 skipped")
    }
    if (Named $list 'Installed') { throw 'The archive report still shows installed files.' }

    function Select-AuditCopy {
        $list = Wait-Archives
        $item = Wait-For 'copied archive' { Named $list $name }
        $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    Select-AuditCopy
    Invoke-Control $window 'Install'
    $null = Wait-For 'install review of selected copy' { Named $window 'Copy preview' }
    $pathField = Named $window 'Archive path'
    if ($pathField.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -ne [IO.Path]::GetFullPath($copy)) {
        throw 'Install opened the wrong stored copy.'
    }
    Invoke-Control $window 'Install'
    $list = Wait-Archives
    $null = Wait-For 'single install summary' { Named $window "Installed $name." }
    $null = Wait-For 'installed status after returning' { Named $list 'Installed' }
    Select-AuditCopy
    Invoke-Control $window 'Install'
    Invoke-Control $window 'Skip'
    Select-AuditCopy
    Invoke-Control $window 'Delete'
    Invoke-Control $window 'Cancel'
    if (!(Test-Path -LiteralPath $copy)) { throw 'Cancel deleted the stored copy.' }
    Invoke-Control $window 'Delete'
    Invoke-Control $window 'Delete archive'
    $null = Wait-For 'refreshed archive list' {
        $list = Named $window 'Select stored archives'
        $list -and (Named $list ([IO.Path]::GetFileName($Source))) -and !(Named $list $name)
    }
    if (Test-Path -LiteralPath $copy) { throw 'Delete kept the selected copy.' }

    $stored = Split-Path -Parent $copy
    Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $Source) 'Blocked.zip') -Destination $stored
    Invoke-Control $window 'Refresh'
    $null = Wait-For 'blocked archive' { Named $list 'Blocked.zip' }
    (Named $list 'Batch A.zip').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    (Named $list 'Blocked.zip').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).AddToSelection()
    Invoke-Control $window 'Install'
    Invoke-Control $window 'Skip'
    $list = Wait-Archives
    $null = Wait-For 'failed review details after returning' {
        $window.FindAll($scope, $any) | Where-Object { $_.Current.Name -like 'Blocked.zip*Review failed*' } | Select-Object -First 1
    }

    # Force virtualization and a new report while reviewing the bottom row.
    foreach ($i in 1..80) {
        Copy-Item -LiteralPath (Join-Path $stored 'Batch A.zip') -Destination (Join-Path $stored ('Scroll-{0:D2}.zip' -f $i))
    }
    Invoke-Control $window 'Refresh'
    $list = Wait-Archives
    $condition = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::IsScrollPatternAvailableProperty, $true)
    $scroller = $list.FindFirst([Windows.Automation.TreeScope]::Subtree, $condition)
    $scroll = $scroller.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
    $scroll.SetScrollPercent(-1, 100)
    $last = Wait-For 'bottom archive' { Named $list 'Scroll-80.zip' }
    $last.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Control $window 'Install'
    $null = Wait-For 'bottom archive preview' { Named $window 'Copy preview' }
    Invoke-Control $window 'Install'
    $list = Wait-Archives
    $null = Wait-For 'scroll position after installing' { $scroll.Current.VerticalScrollPercent -gt 99 }
    (Named $list 'Scroll-80.zip').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Control $window 'Uninstall'
    $null = Wait-For 'bottom archive removal' { Named $window 'Removal preview' }
    Invoke-Control $window 'Uninstall'
    $list = Wait-Archives
    $null = Wait-For 'single uninstall summary' { Named $window 'Uninstalled Scroll-80.zip.' }
    $null = Wait-For 'scroll position after uninstalling' { $scroll.Current.VerticalScrollPercent -gt 99 }
    (Named $window 'Install mode').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
}

function Test-Batch {
    $downloads = Split-Path -Parent $Source
    $paths = @('Batch C.zip', 'Batch B.zip', 'Batch A.zip') | ForEach-Object { Join-Path $downloads $_ }
    Select-Archives $paths -DamagedPath (Join-Path $downloads 'Damaged.zip')
    $separator = ' ' + [char]0xb7 + ' '
    $null = Wait-For 'first batch review' { Named $window ("Archive 1 of 3" + $separator + 'Batch A.zip') }
    $stored = Join-Path $Game 'Servitor/archives'
    if (!(Test-Path -LiteralPath (Join-Path $stored 'Batch B.zip'))) { throw 'The second archive was not imported upfront.' }
    Invoke-Control $window 'Install & next'
    $null = Wait-For 'fresh comparison after first install' { Named $window ('Overwrite ' + [char]0x2192 + ' batch.ini') }
    $issue = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty, 'IssueText')
    if ($window.FindFirst($scope, $issue)) { throw 'A batch warning appeared in an individual archive review.' }
    Invoke-Control $window 'Skip'
    Invoke-Control $window 'Finish review'
    $null = Wait-For 'batch summary' { Named $window ("3 of 4 archives imported" + $separator + "1 installed" + $separator + "1 skipped" + $separator + "1 left for later") }
    $null = Wait-For 'damaged archive in summary' { $window.FindFirst($scope, $issue).Current.Name -like 'Damaged.zip*' }
    if ([IO.File]::ReadAllBytes((Join-Path $Game 'batch.ini'))[0] -ne 1) { throw 'Skipping changed the installed file.' }

    $installed = Join-Path $Game 'batch.ini'
    $copies = @('Match 1.zip', 'Match 2.zip', 'Match 3.zip', 'Tail 1.zip', 'Tail 2.zip')
    foreach ($name in $copies) {
        Copy-Item -LiteralPath (Join-Path $downloads 'Batch A.zip') -Destination (Join-Path $downloads $name)
    }
    Copy-Item -LiteralPath (Join-Path $downloads 'Batch B.zip') -Destination (Join-Path $downloads 'Mismatch.zip')
    Select-Archives (($copies + 'Mismatch.zip') | ForEach-Object { Join-Path $downloads $_ })
    Invoke-Control $window 'Skip'
    $null = Wait-For 'single skip advances one match' { Named $window ("Archive 2 of 6" + $separator + 'Match 2.zip') }
    Invoke-Control $window 'Skip consecutive matches'
    $null = Wait-For 'bulk skip stops at the first difference' { Named $window ("Archive 4 of 6" + $separator + 'Mismatch.zip') }
    Invoke-Control $window 'Skip'
    $null = Wait-For 'later matches require a new choice' { Named $window ("Archive 5 of 6" + $separator + 'Tail 1.zip') }
    Invoke-Control $window 'Skip consecutive matches'
    $null = Wait-For 'matching run finishes the batch' { Named $window ("6 of 6 archives imported" + $separator + "0 installed" + $separator + "6 skipped") }
    if ([IO.File]::ReadAllBytes($installed)[0] -ne 1) { throw 'Skipping matching archives changed the installation.' }

    [IO.File]::WriteAllText($installed, 'local edit')
    Select-Archives (@('Batch A.zip', 'Batch B.zip', 'Blocked.zip') | ForEach-Object { Join-Path $downloads $_ })
    $null = Wait-For 'second batch preview' { Named $window ("Archive 1 of 3" + $separator + 'Batch A.zip') }
    $null = Wait-For 'completed comparison' { Named $window ('Overwrite ' + [char]0x2192 + ' batch.ini') }
    [IO.File]::WriteAllText($installed, 'edited again after review')
    Invoke-Control $window 'Install & next'
    $null = Wait-For 'batch continues after an installation failure' { Named $window ("Archive 2 of 3" + $separator + 'Batch B.zip') }
    if ([IO.File]::ReadAllText($installed) -ne 'edited again after review') { throw 'The failed install overwrote the local edit.' }
    Invoke-Control $window 'Install & next'
    $null = Wait-For 'batch accounts for both failures' {
        Named $window ("3 of 3 archives imported" + $separator + "1 installed" + $separator + "0 skipped" + $separator + "2 failed during review or installation")
    }
    $issues = $window.FindFirst($scope, $issue).Current.Name
    if ($issues -notmatch 'Batch A\.zip .*Installation failed' -or $issues -notmatch 'Blocked\.zip .*Review failed') {
        throw "Missing archive failure details: $issues"
    }
    if ([IO.File]::ReadAllBytes($installed)[0] -ne 2) { throw 'The second install did not finish.' }

    $tab = Wait-For 'uninstall tab' { Named $window 'Uninstall mode' }
    $tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Select-Archives (@('Batch A.zip', 'Batch B.zip', 'Removal.zip') | ForEach-Object { Join-Path $downloads $_ })
    $null = Wait-For 'modified file in removal preview' { Named $window ('Remove modified file ' + [char]0x2192 + ' batch.ini') }
    if ((Named $window 'Install mode').Current.IsEnabled) { throw 'Mode can change during a batch.' }
    Invoke-Control $window 'Uninstall & next'
    $null = Wait-For 'overlapping archive is now absent' { Named $window 'All archive files are already absent.' }
    Invoke-Control $window 'Skip consecutive absent archives'
    $null = Wait-For 'next archive stays in uninstall mode' { Named $window ('Remove ' + [char]0x2192 + ' BepInEx/plugins/Removal/mod.ini') }
    $license = RowToggle 'BepInEx/plugins/Removal/UNLICENSE'
    if ($license.Current.ToggleState -ne 'On') { throw 'Uninstall did not select the license by default.' }
    $extra = RowToggle 'BepInEx/plugins/Removal/old.ini'
    if ($extra.Current.ToggleState -ne 'Off') { throw 'Uninstall selected cleanup by default.' }
    $extra.Toggle()
    Invoke-Control $window 'Uninstall'
    $null = Wait-For 'uninstall batch summary' { Named $window ("3 of 3 archives imported" + $separator + "2 uninstalled" + $separator + "1 skipped") }
    if (!$tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) {
        throw 'A direct uninstall left the Uninstall tab.'
    }
    if ([IO.File]::Exists($installed) -or [IO.Directory]::Exists((Join-Path $Game 'BepInEx/plugins/Removal'))) { throw 'Uninstall left selected content.' }

    (Named $window 'Install mode').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Select-Archives @(Join-Path $downloads 'Transition.zip')
    $asset = 'BepInEx/plugins/Transition/asset'
    (RowToggle "$asset/first").Toggle()
    if ((RowToggle $asset).Current.ToggleState -ne 'On') { throw 'The other selected child still needs its blocker.' }
    (RowToggle "$asset/second").Toggle()
    $null = Wait-For 'last child releases its blocker' { (RowToggle $asset).Current.ToggleState -eq 'Off' }
    Invoke-Control $window 'Install'
    $null = Wait-For 'sibling installed' { Test-Path -LiteralPath (Join-Path $Game 'selected.ini') }
    if ([IO.File]::ReadAllText((Join-Path $Game $asset)) -ne 'original') { throw 'Unchecking both children removed the blocker.' }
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
        $null = Wait-For $directory { Test-Path -LiteralPath (Join-Path $Game $directory) -PathType Container }
    }
    $tab = Wait-For 'default Archives view' {
        $item = Named $window 'Archives mode'
        if ($item -and $item.Current.IsEnabled -and $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) { $item }
    }
    $selector = Named $window 'Archive operation'
    $tabs = $selector.FindAll($scope, $any) | ForEach-Object { $_.Current.Name } | Where-Object { $_ -like '* mode' }
    if (($tabs -join ', ') -ne 'Archives mode, Install mode, Uninstall mode') {
        throw "Unexpected tabs or order: $tabs"
    }
    if ($TestLaunch) { Test-LaunchSpt; return }
    if ($TestRename) {
        $downloads = Split-Path -Parent $Source
        Select-Archives (@('Second.zip', 'Manual.zip', 'Mixed.zip', 'First.zip') | ForEach-Object { Join-Path $downloads $_ })
        $null = Wait-StoredName 'First-1.2.3.zip'
        if ([IO.Directory]::GetFiles((Join-Path $Game 'Servitor/archives')).Length) { throw 'Copied before confirmation.' }
        Invoke-Control $window 'Rename copy'
        $manual = Wait-StoredName 'Manual.zip'
        if ((Named-Button $window 'Rename copy').Current.IsEnabled) { throw 'Rename enabled before editing the original name.' }
        $manual.SetValue('Manual-4.5.6.zip')
        Invoke-Control $window 'Rename copy'
        $null = Wait-StoredName 'Mixed.zip'
        $null = Wait-For 'version conflict message' { Named $window 'Servitor detected conflicting versions in Mixed.zip.' }
        $dash = [char]0x2014
        $null = Wait-For 'client and server DLL versions' {
            Named $window ("Client $dash 1.2.3 (Client.dll)" + [Environment]::NewLine + "Server $dash 2.0.0 (Server.dll)")
        }
        Invoke-Control $window 'Keep original'
        $null = Wait-StoredName 'Second-1.2.3.zip'
        Invoke-Control $window 'Keep original'
        $null = Wait-For 'batch imported' { Named $window 'Second.zip' }

        # A download inside the mod folder must stay protected when changing review modes.
        $folder = [IO.Directory]::CreateDirectory((Join-Path $Game 'BepInEx/plugins/Fixture/downloads')).FullName
        $nested = Join-Path $folder 'Third.zip'
        [IO.File]::Copy($Source, $nested)
        $Source = $nested
        $extra = Join-Path $folder 'unused.txt'
        [IO.File]::WriteAllText($extra, 'old')
        (Named $window 'Install mode').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Import-Archive
        $value = Wait-StoredName 'Third-1.2.3.zip'
        $value.SetValue('../escape.zip')
        $null = Wait-For 'invalid edit blocked' { !(Named-Button $window 'Rename copy').Current.IsEnabled }
        $value.SetValue('Edited.zip')
        Invoke-Control $window 'Rename copy'
        $null = Wait-For 'renamed archive preview' { Named $window 'Copy preview' }
        (Named $window 'Uninstall mode').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $null = Wait-For 'reuse name without another prompt' { Named $window 'Removal preview' }
        (Named $window 'Install mode').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $null = Wait-For 'return to install' { Named $window 'Copy preview' }
        Toggle-List 'ToggleCleanup' 'Select all'
        Invoke-Control $window 'Install'
        $null = Wait-For 'installation from the edited copy' { Named $window 'Installed Edited.zip.' }
        if ([IO.File]::Exists($extra)) { throw 'Selected cleanup did not run.' }
        if (![IO.File]::Exists($nested)) { throw 'Cleanup removed the original archive after switching modes.' }
        return
    }
    if ($IncompleteRollback) {
        (Named $window 'Uninstall mode').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Select-Archives @($Source, (Join-Path (Split-Path -Parent $Source) 'Next.zip'))
        Invoke-Control $window 'Uninstall & next'
        $staging = Join-Path $Game 'Servitor/staging'
        $run = Wait-For 'active uninstall transaction' { [IO.Directory]::GetDirectories($staging) | Select-Object -First 1 }
        if (!$process.CloseMainWindow()) { throw 'Could not request close during uninstall.' }
        $null = Wait-For 'backup location and stopped batch' {
            $messages = $window.FindAll($scope, $any) | ForEach-Object { $_.Current.Name }
            ($messages -like '*1 left for later*') -and ($messages -like "*Rollback incomplete*") -and
                ($messages | Where-Object { $_ -and $_.Contains($run) })
        }
        return
    }
    if (!$CloseDuringInstall -and !$ClientOnly) {
        if ($FromGameFolder) { Import-Archive }
        else {
            $dash = [char]0x2014
            $null = Wait-For 'unmanaged folder before import' { Named $window "Unmanaged $dash BepInEx/plugins/Removal/" }
            $null = Wait-For 'orphaned config before import' { Named $window "Orphaned $dash BepInEx/config/removed.cfg" }
            $damaged = Join-Path (Split-Path -Parent $Source) 'Damaged.zip'
            Select-Archives @($Source) -DamagedPath $damaged
            $null = Wait-For 'failed import in Archives' {
                $window.FindAll($scope, $any) | Where-Object { $_.Current.Name -like 'Damaged.zip*Import failed*' } | Select-Object -First 1
            }
        }
        $null = Wait-For 'imported file in the Archives list' {
            $list = Named $window 'Select stored archives'
            if ($list) { Named $list ([IO.Path]::GetFileName($Source)) }
        }
        $null = Wait-For 'uninstalled archive after import' { Named $window 'Uninstalled' }
        $list = Named $window 'Select stored archives'
        $mixed = Named $list ([IO.Path]::GetFileName($Source))
        if (!(Named $mixed 'Server mod') -or !(Named $mixed 'Client mod')) {
            throw 'Mixed archive should have both badge letters.'
        }
        if ($FromGameFolder) {
            $client = Named $list 'previous.zip'
            if (!(Named $client 'Client mod') -or (Named $client 'Server mod')) {
                throw 'Client-only archive should have just the client badge.'
            }
        }
        if ((Named $window 'Copy preview') -or (Test-Path -LiteralPath (Join-Path $Game 'BepInEx/plugins/Fixture/Client.dll'))) {
            throw 'Archives import started an install review or copied a mod file into the game.'
        }
    }
    (Named $window 'Install mode').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    if ($CloseDuringInstall) {
        Import-Archive
        Invoke-Control $window 'Install'
        $staging = Join-Path $Game 'Servitor/staging'
        $null = Wait-For 'active staging directory' { [IO.Directory]::GetDirectories($staging).Length -gt 0 }
        if (!$process.CloseMainWindow() -or !$process.WaitForExit(30000)) { throw 'Servitor did not close after installation.' }
        return
    }
    Import-Archive
    $null = Wait-For 'new comparison' { Named $window 'All archive files are new.' }
    if ($ClientOnly) {
        $null = Wait-For 'server warning' { Named $window 'SPT.Server.exe was not found.' }
        if ((RowToggle 'SPT_Runtime/user/mods/Fixture/Server.dll').Current.ToggleState -ne 'Off') {
            throw 'Server file selected on a client-only target.'
        }
        Invoke-Control $window 'Install'
        $complete = 'Installed ' + [IO.Path]::GetFileName($Source) + '.'
        $null = Wait-For 'client-only installation' { Named $window $complete }
        if ((Test-Path -LiteralPath (Join-Path $Game 'SPT_Runtime')) -or
            !(Test-Path -LiteralPath (Join-Path $Game 'BepInEx/plugins/Fixture/Client.dll'))) {
            throw 'Client-only defaults copied unexpected files.'
        }
        Import-Archive
        Toggle-List 'ToggleInstall' 'Select all'
        Invoke-Control $window 'Install'
        $null = Wait-For 'explicit server installation' { Named $window $complete }
        return
    }
    if ($FromGameFolder) {
        $notice = 'Possible update of previous.zip. Shared files in the two archives ' + [char]0x2014 + ' 2 different, 0 identical.'
        $null = Wait-For 'possible update notice' { Named $window $notice }
    }
    $null = Wait-For 'new copy operation' { Named $window ('Copy ' + [char]0x2192 + ' BepInEx/plugins/Fixture/Client.dll') }
    if (Named $window ('Create folder ' + [char]0x2192 + ' BepInEx/config/')) { throw 'The copy preview shows a folder creation.' }
    Invoke-Control $window 'Cancel'
    $client = Join-Path $Game 'BepInEx/plugins/Fixture/Client.dll'
    if (Test-Path -LiteralPath $client) { throw 'Cancel installed a file.' }
    $tab = Wait-For 'Archives mode' { Named $window 'Archives mode' }
    $tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $null = Wait-For 'stored archive listed' { Named $window ([IO.Path]::GetFileName($Source)) }
    $null = Wait-For 'uninstalled status in archive list' { Named $window 'Uninstalled' }
    if (Named $window ('Missing ' + [char]0x2014 + ' BepInEx/plugins/Fixture/Client.dll')) {
        throw 'Audit reported a missing file for an uninstalled archive.'
    }
    $tab = Named $window 'Install mode'
    $tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Import-Archive
    (RowToggle 'BepInEx/plugins/Fixture/Client.dll').Toggle()
    Invoke-Control $window 'Install'
    $complete = 'Installed ' + [IO.Path]::GetFileName($Source) + '.'
    $null = Wait-For 'installation completed' { Named $window $complete }
    if (Test-Path -LiteralPath $client) { throw 'Install copied an unchecked file.' }
    if (!(Test-Path -LiteralPath (Join-Path $Game 'SPT_Runtime/user/mods/Fixture/Server.dll'))) { throw 'Install skipped a checked file.' }
    Import-Archive
    $matching = RowCheckBox 'SPT_Runtime/user/mods/Fixture/Server.dll'
    $matchingToggle = $matching.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($matching.Current.IsEnabled -or $matchingToggle.Current.ToggleState -ne 'Off') { throw 'An identical file must be disabled and unchecked.' }
    Toggle-List 'ToggleInstall' 'Deselect all'
    $manual = RowCheckBox 'BepInEx/plugins/Fixture/Client.dll'
    $null = Wait-For 'manually skipped client file' { $manual.Current.Name -eq ('Skip ' + [char]0x2192 + ' BepInEx/plugins/Fixture/Client.dll') }
    if (!$manual.Current.IsEnabled) { throw 'A manually skipped file must remain selectable.' }
    Toggle-List 'ToggleInstall' 'Select all'
    $null = Wait-For 'client file selected again' { $manual.Current.Name -eq ('Copy ' + [char]0x2192 + ' BepInEx/plugins/Fixture/Client.dll') }
    if ($matchingToggle.Current.ToggleState -ne 'Off') { throw 'Select all checked an identical file.' }
    Invoke-Control $window 'Install'
    $null = Wait-For 'remaining file installed' { Named $window $complete }
    if ($FromGameFolder) {
        (Named $window 'Archives mode').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $null = Wait-For 'partial status for the previous archive' { Named $window 'Partial' }
        $null = Wait-For 'modified file in audit findings' {
            Named $window ('Modified ' + [char]0x2014 + ' BepInEx/plugins/Fixture/Client.dll (differs from previous.zip)')
        }
        (Named $window 'Install mode').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    Import-Archive
    $null = Wait-For 'matching file identified' { Named $window ('Already matches ' + [char]0x2192 + ' BepInEx/plugins/Fixture/Client.dll') }
    if ($FromGameFolder -and (Named $window $notice)) { throw 'Already installed files prompted an update.' }
    Invoke-Control $window 'Skip'
    $null = Wait-For 'single matching review dismissed' { !(Named $window 'Copy preview') }
    $extra = Join-Path $Game 'BepInEx/plugins/Fixture/old.dll'
    if ($FromGameFolder) {
        $paths = 'BepInEx/plugins/Fixture/Client.dll', 'BepInEx/config/packaged.json'
        [IO.File]::WriteAllBytes($client, [byte[]]@(9))
        [IO.File]::WriteAllBytes((Join-Path $Game $paths[1]), [byte[]]@(8))
        Import-Archive
        $null = Wait-For 'update comparison' { Named $window $notice }
        foreach ($path in $paths) {
            $toggle = RowToggle $path
            $toggle.Toggle()
            $null = Wait-For "skip $path" { Named $window ('Skip ' + [char]0x2192 + ' ' + $path) }
            $toggle.Toggle()
            $null = Wait-For "reselect $path" { Named $window ('Overwrite ' + [char]0x2192 + ' ' + $path) }
        }
        Invoke-Control $window 'Install'
        $null = Wait-For 'update installed' { Named $window $complete }
        [IO.File]::WriteAllText($extra, 'old')
        Import-Archive
        $null = Wait-For 'only optional cleanup remains' { Named $window 'All archive files match the installed files.' }
        if ((Named $window $notice) -or !(Named $window 'Optional cleanup preview')) {
            throw 'Optional cleanup should remain available without an update prompt.'
        }
        Invoke-Control $window 'Cancel'
        $null = Wait-For 'cleanup dismissed' { !(Named $window 'Copy preview') }

        $duplicate = Join-Path (Split-Path -Parent $Source) 'renamed.zip'
        Copy-Item -LiteralPath $Source -Destination $duplicate
        Import-Archive $duplicate
        $null = Wait-For 'only the duplicate notice remains alongside optional cleanup' {
            Named $window ('Same files as stored archive ' + [IO.Path]::GetFileName($Source) + '.')
        }
        Invoke-Control $window 'Cancel'
        $null = Wait-For 'duplicate review dismissed' { !(Named $window 'Copy preview') }
    }
    [IO.File]::WriteAllText($client, 'different')
    [IO.File]::WriteAllText($extra, 'old')
    $folder = 'BepInEx/plugins/Fixture/old-assets'
    $child = "$folder/preset.json"
    [void][IO.Directory]::CreateDirectory((Join-Path $Game $folder))
    [IO.File]::WriteAllText((Join-Path $Game $child), 'keep')
    Import-Archive
    $null = Wait-For 'cleanup counts shown before selection' { Named $window 'Found 2 extra files and 1 extra folder' }
    $null = Find-PreviewRow ('Overwrite ' + [char]0x2192 + ' BepInEx/plugins/Fixture/Client.dll')
    $fileToggle = RowToggle 'BepInEx/plugins/Fixture/old.dll'
    $folderToggle = RowToggle $folder
    $childToggle = RowToggle $child
    if ($fileToggle.Current.ToggleState -ne 'Off' -or $folderToggle.Current.ToggleState -ne 'Off') { throw 'Cleanup was selected by default.' }
    $folderToggle.Toggle()
    $null = Wait-For 'folder selects its contents' { $childToggle.Current.ToggleState -eq 'On' }
    if ($fileToggle.Current.ToggleState -ne 'Off') { throw 'Selecting a folder selected its sibling.' }
    Toggle-List 'ToggleCleanup' 'Select all'
    $null = Wait-For 'all extras selected' { $fileToggle.Current.ToggleState -eq 'On' }
    Toggle-List 'ToggleInstall' 'Deselect all'
    $installToggle = RowToggle 'BepInEx/plugins/Fixture/Client.dll'
    if ($fileToggle.Current.ToggleState -ne 'On') { throw 'Changing installation selection changed cleanup.' }
    Toggle-List 'ToggleCleanup' 'Deselect all'
    Toggle-List 'ToggleCleanup' 'Select all'
    if ($installToggle.Current.ToggleState -ne 'Off') { throw 'Changing cleanup selection changed installation.' }
    $childToggle.Toggle()
    $null = Wait-For 'kept child keeps its folder' { $folderToggle.Current.ToggleState -eq 'Off' }
    Invoke-Control $window 'Install'
    $null = Wait-For 'cleanup completed' { Named $window $complete }
    if (Test-Path -LiteralPath $extra) { throw 'Cleanup left the reviewed extra file.' }
    if ([IO.File]::ReadAllText($client) -ne 'different') { throw 'Cleanup overwrote an unchecked file.' }
    if ([IO.File]::ReadAllText((Join-Path $Game $child)) -ne 'keep') { throw 'Cleanup changed the kept file.' }
    Import-Archive
    Toggle-List 'ToggleInstall' 'Deselect all'
    Toggle-List 'ToggleInstall' 'Select all'
    Toggle-List 'ToggleCleanup' 'Select all'
    Invoke-Control $window 'Install'
    $null = Wait-For 'folder cleanup completed' { Named $window $complete }
    if (Test-Path -LiteralPath (Join-Path $Game $folder)) { throw 'Select all left the reviewed folder.' }
    [IO.File]::Delete($client)
    [void][IO.Directory]::CreateDirectory($client)
    [IO.File]::WriteAllText((Join-Path $client 'previous.txt'), 'old')
    [IO.File]::WriteAllText($extra, 'keep')
    Import-Archive
    $null = Wait-For 'required removal' { Named $window ('Remove blocking folder ' + [char]0x2192 + ' BepInEx/plugins/Fixture/Client.dll/') }
    if ((RowToggle 'BepInEx/plugins/Fixture/old.dll').Current.ToggleState -ne 'Off') {
        throw 'Optional cleanup should start unchecked.'
    }
    $blocker = RowToggle 'BepInEx/plugins/Fixture/Client.dll/previous.txt'
    $blocker.Toggle()
    $null = Wait-For 'replacement skipped with its blocker' { Named $window ('Skip ' + [char]0x2192 + ' BepInEx/plugins/Fixture/Client.dll') }
    $install = Wait-For 'install without replacements' { Named-Button $window 'Install' }
    if ($install.Current.IsEnabled) { throw 'Install is enabled with only matching files selected.' }
    $blocker.Toggle()
    Invoke-Control $window 'Install and replace conflicts'
    $null = Wait-For 'conflict replacement completed' { Named $window $complete }
    if (![IO.File]::Exists($client) -or [IO.File]::ReadAllText($extra) -ne 'keep') { throw 'Required removal affected an optional file.' }
    [IO.File]::Delete($extra)
    if (!$FromGameFolder) { Test-AuditActions; Test-Batch }
    if (!$process.CloseMainWindow() -or !$process.WaitForExit(5000)) { throw 'Servitor did not close after review finished.' }
} finally {
    if (!$process.HasExited) { $null = $process.CloseMainWindow(); if (!$process.WaitForExit(3000)) { $process.Kill() } }
}
