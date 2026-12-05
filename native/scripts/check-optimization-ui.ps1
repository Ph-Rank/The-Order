param(
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$Profile,
    [Parameter(Mandatory)][string]$Covers,
    [Parameter(Mandatory)][string]$Output,
    [switch]$IdentityOnly,
    [switch]$GuideGraph,
    [switch]$ImportOnly,
    [switch]$OfflinePanels,
    [ValidateRange(0,1000)][int]$ExpectedImportCandidates = 0
)
$ErrorActionPreference = 'Stop'
foreach ($path in @($Candidate,$Profile,$Covers,$Output)) {
    if (![IO.Path]::IsPathFullyQualified($path) -or [IO.Path]::GetFullPath($path) -notmatch '[\\/]\.artifacts[\\/]') { throw "Expected absolute artifact path" }
}
if (Test-Path -LiteralPath $Output) { throw 'Use a fresh output directory' }
if ($ImportOnly) {
    if ($ExpectedImportCandidates -le 0 -or (Test-Path -LiteralPath $Profile) -or
        [IO.Directory]::GetParent($Profile).Name -ne 'argon-pages-20261014') { throw 'Use a fresh isolated profile next to the synthetic scan fixture' }
    $dataset = $null
} elseif ($OfflinePanels) {
    if ((Test-Path -LiteralPath $Profile) -or [IO.Path]::GetPathRoot($Profile) -ne 'D:\') { throw 'Fresh D drive Test profile required' }
    $dataset = $null
} else {
    $dataset = Get-Content -Raw -LiteralPath (Join-Path $Profile 'performance-dataset.json') | ConvertFrom-Json
    if ($dataset.count -notin @(1000,5000,10000)) { throw 'Use a generated performance shelf' }
}
[void][IO.Directory]::CreateDirectory($Output)
$control = Join-Path $Output 'control'
[void][IO.Directory]::CreateDirectory($control)
$start = [Diagnostics.ProcessStartInfo]::new($Candidate)
$start.UseShellExecute = $false
$start.WorkingDirectory = Split-Path $Candidate
$start.WindowStyle = 'Hidden'
$start.Environment['THE_ORDER_NATIVE_PROFILE_KIND'] = 'Test'
$start.Environment['THE_ORDER_NATIVE_DATA_DIR'] = $Profile
$start.Environment['THE_ORDER_NATIVE_FIXTURE_PROFILE'] = '0'
$start.Environment['THE_ORDER_NATIVE_DIAGNOSTICS'] = '1'
$start.Environment['THE_ORDER_NATIVE_VISUAL_CONTROL'] = $control
$start.Environment['THE_ORDER_NATIVE_VISUAL_TEST'] = '1'
$start.Environment['THE_ORDER_NATIVE_SKIP_TEST_JUMP_LIST'] = '1'
$start.Environment['THE_ORDER_NATIVE_PERFORMANCE_COVERS'] = $Covers
$null = $start.Environment.Remove('THE_ORDER_NATIVE_PERFORMANCE_OUTPUT')
$start.Environment['THE_ORDER_NATIVE_ONLINE_FIXTURE'] = '1'
$start.Environment['THE_ORDER_NATIVE_UPDATE_FIXTURE'] = '1'
if ($OfflinePanels) {
    $start.Environment['THE_ORDER_NATIVE_PLAYGROUND_FIXTURE'] = '1'
    $start.Environment['THE_ORDER_NATIVE_CHATGPT_FIXTURE'] = '1'
    $start.Environment['THE_ORDER_NATIVE_CAPTURE_SKIP_TREE_PROBE'] = '1'
}
if ($GuideGraph) {
    $start.Environment['THE_ORDER_NATIVE_WALKTHROUGH_TEST'] = '1'
    $start.Environment['WEBVIEW2_USER_DATA_FOLDER'] = Join-Path $Profile 'native-guide-graph-browser-v1'
}
if ([IO.Path]::GetFileName($Candidate) -ne 'TheOrder.WinUI.exe') { throw 'Native WinUI executable required' }
Add-Type -AssemblyName UIAutomationClient
if (!('OptimizationWindowEvidence' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

public static class OptimizationWindowEvidence
{
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    delegate bool WindowVisitor(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread, WindowVisitor visit, IntPtr parameter);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    public static IntPtr FindWinUiWindow(uint pid, int[] threads)
    {
        IntPtr found = IntPtr.Zero;
        var name = new StringBuilder(256);
        foreach (int thread in threads)
        {
            EnumThreadWindows((uint)thread, (window, unused) => {
                GetWindowThreadProcessId(window, out uint owner);
                if (owner == pid && IsWindowVisible(window) && GetClassName(window, name, name.Capacity) != 0 &&
                    name.ToString() == "WinUIDesktopWin32WindowClass") { found = window; return false; }
                return true;
            }, IntPtr.Zero);
            if (found != IntPtr.Zero) break;
        }
        return found;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint QueryDosDevice(string name, StringBuilder path, int capacity);
    [DllImport("psapi.dll", CharSet = CharSet.Unicode)]
    static extern uint GetMappedFileName(IntPtr process, IntPtr address, StringBuilder path, int capacity);
    [StructLayout(LayoutKind.Sequential)]
    struct Region { public IntPtr Start, Allocation; public uint Access; public ushort Partition;
        public UIntPtr Length; public uint State, Protection, Kind; }
    [DllImport("kernel32.dll")]
    static extern UIntPtr VirtualQueryEx(IntPtr process, IntPtr address, out Region region, UIntPtr size);

    // The .NET loader can map a managed assembly as a file without listing it as a native module.
    public static string RequireMappedFile(IntPtr process, string absolutePath)
    {
        var path = new StringBuilder(2048);
        if (QueryDosDevice(absolutePath.Substring(0, 2), path, path.Capacity) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        string expected = path.ToString() + absolutePath.Substring(2);
        long address = 0; IntPtr previous = IntPtr.Zero;
        var size = new UIntPtr((uint)Marshal.SizeOf<Region>());
        while (VirtualQueryEx(process, new IntPtr(address), out var region, size) != UIntPtr.Zero)
        {
            if (region.Allocation != previous && region.Allocation != IntPtr.Zero)
            {
                path.Clear();
                if (GetMappedFileName(process, region.Allocation, path, path.Capacity) != 0 &&
                    String.Equals(expected, path.ToString(), StringComparison.OrdinalIgnoreCase)) return path.ToString();
            }
            previous = region.Allocation;
            address = checked(region.Start.ToInt64() + (long)region.Length.ToUInt64());
        }
        throw new InvalidOperationException("Requested assembly is not mapped by the launched process: " + absolutePath);
    }
}
"@
}
function Save-Identity {
    $process.Refresh()
    if ($process.MainModule.FileName -ne [IO.Path]::GetFullPath($Candidate)) { throw 'Unexpected process executable' }
    # MainWindowHandle may refer to an input-indicator overlay in this process.
    $window = [OptimizationWindowEvidence]::FindWinUiWindow($process.Id,[int[]]@($process.Threads | ForEach-Object Id))
    [uint32]$owner = 0
    [void][OptimizationWindowEvidence]::GetWindowThreadProcessId($window, [ref]$owner)
    if ($window -eq [IntPtr]::Zero -or $owner -ne $process.Id) { throw 'Window owner mismatch' }
    $element = [Windows.Automation.AutomationElement]::FromHandle($window)
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,'LibraryNavigation')
    $library = $element.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition)
    if (!$library -or $library.Current.ProcessId -ne $process.Id -or $element.Current.ProcessId -ne $process.Id) {
        throw "WinUI shelf control owner mismatch. Window $window ($($element.Current.ClassName), PID $($element.Current.ProcessId)), shelf PID $($library.Current.ProcessId), expected $($process.Id)."
    }
    $script:verifiedWindow = $window
    $dll = Join-Path (Split-Path $Candidate) 'TheOrder.WinUI.dll'
    $mapping = [OptimizationWindowEvidence]::RequireMappedFile($process.Handle,$dll)
    $application = Join-Path (Split-Path $Candidate) 'TheOrder.Application.dll'
    $applicationMapping = [OptimizationWindowEvidence]::RequireMappedFile($process.Handle,$application)
    $platform = Join-Path (Split-Path $Candidate) 'TheOrder.Platform.Windows.dll'
    $platformMapping = [OptimizationWindowEvidence]::RequireMappedFile($process.Handle,$platform)
    $runtime = @($process.Modules | Where-Object ModuleName -eq 'Microsoft.UI.Xaml.dll')
    if ($runtime.Count -ne 1) { throw 'WinUI XAML runtime module missing' }
    $manifest = Get-Content -Raw -LiteralPath (Join-Path $Profile 'native-profile.json') | ConvertFrom-Json
    if ($manifest.ProfileKind -ne 'Test') { throw 'Unexpected Test profile manifest' }
    [ordered]@{
        pid=$process.Id; startedUtc=$process.StartTime.ToUniversalTime().ToString('o'); candidate=$process.MainModule.FileName
        exeSha256=(Get-FileHash -LiteralPath $Candidate).Hash; fileVersion=$process.MainModule.FileVersionInfo.FileVersion
        managedAssembly=$dll; mappedAssembly=$mapping; assemblySha256=(Get-FileHash -LiteralPath $dll).Hash
        applicationAssembly=$application; mappedApplication=$applicationMapping; applicationSha256=(Get-FileHash -LiteralPath $application).Hash
        platformAssembly=$platform; mappedPlatform=$platformMapping; platformSha256=(Get-FileHash -LiteralPath $platform).Hash
        assemblyVersion=[Reflection.AssemblyName]::GetAssemblyName($dll).Version.ToString()
        xamlRuntime=$runtime[0].FileName; xamlRuntimeVersion=$runtime[0].FileVersionInfo.FileVersion
        hwnd=$window.ToInt64(); ownerPid=$owner; windowClass=$element.Current.ClassName; windowTitle=$element.Current.Name
        uiaControl=$library.Current.AutomationId; uiaControlOwner=$library.Current.ProcessId
        profile=[IO.Path]::GetFullPath($Profile); profileKind=$manifest.ProfileKind; datasetHash=$dataset.sourcePayloadSha256
        homeReceipt=(Get-Content -Raw -LiteralPath (Join-Path $Output 'home.json') | ConvertFrom-Json).nonce
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Output 'identity.json') -Encoding utf8
}
$process = [Diagnostics.Process]::Start($start)
function Send-Action([hashtable]$Command,[string]$Label) {
    $Command.nonce = $Label + '-' + [guid]::NewGuid().ToString('N')
    $pending = Join-Path $control 'pending.json'
    [IO.File]::WriteAllText($pending,($Command | ConvertTo-Json -Compress))
    [IO.File]::Move($pending,(Join-Path $control 'request.json'),$true)
    if ($Command.action -eq 'exit') { return }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $result = Join-Path $control 'receipt.json'
    do {
        if ($process.HasExited) { throw "Window exited during $Label" }
        Start-Sleep -Milliseconds 100
        if (!(Test-Path -LiteralPath $result)) { continue }
        try { $receipt = Get-Content -Raw -LiteralPath $result | ConvertFrom-Json } catch { continue }
        if ($receipt.nonce -eq $Command.nonce) {
            Copy-Item -LiteralPath $result -Destination (Join-Path $Output "$Label.json")
            if (!$receipt.success) { throw "Action $Label failed ($($receipt.error))" }
            return $receipt.evidence
        }
    } while ($clock.Elapsed.TotalSeconds -lt 75)
    throw "Timed out waiting for $Label"
}
function Test-ImportSelection {
    $null = Send-Action @{action='p1PagesInspect';value='scan-demo'} 'import-scan'
    $p1Report = Join-Path $control 'p1-evidence.json'
    $scan = Get-Content -Raw -LiteralPath $p1Report | ConvertFrom-Json
    if ($scan.importCandidates -ne $ExpectedImportCandidates -or $scan.importSelection -ne 0) { throw 'Unexpected synthetic scan result' }
    $null = Send-Action @{action='p1ImportInvoke';value='SelectAllImportGames'} 'import-select-all'
    $selection = Get-Content -Raw -LiteralPath $p1Report | ConvertFrom-Json
    if ($selection.importSelection -ne $ExpectedImportCandidates) { throw 'Import selection incomplete' }
    $null = Send-Action @{action='p1ImportInvoke';value='ClearImportSelection'} 'import-clear-selection'
    $cleared = Get-Content -Raw -LiteralPath $p1Report | ConvertFrom-Json
    if ($cleared.importSelection -ne 0) { throw 'Import selection not cleared' }
    @{candidates=$scan.importCandidates; selected=$selection.importSelection; cleared=$cleared.importSelection} |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Output 'import-selection.json') -Encoding utf8
}
try {
    # Initial control setup deliberately ignores requests left by an older process.
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath (Join-Path $control 'fixture-ready.json'))) {
        if ($process.HasExited -or $clock.Elapsed.TotalSeconds -gt 75) { throw 'Test window did not initialize' }
        Start-Sleep -Milliseconds 100
    }
    $first = Send-Action @{action='probe'} 'home'
    if (!$first.startup.ready -or $first.visualScreen -ne 'Library') { throw 'Home not ready' }
    if ($OfflinePanels) { . (Join-Path $PSScriptRoot 'test-offline-panels.ps1'); Test-OfflinePanels; return }
    Save-Identity
    if ($IdentityOnly) { return }
    if ($ImportOnly) { Test-ImportSelection; return }
    $detailsId = [guid]::new([byte[]]([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("game-$($dataset.seed)-9"))[0..15])).ToString()
    $details = Send-Action @{action='page';value='Details';id=$detailsId} 'details'
    if ($details.visualScreen -ne 'Details') { throw 'Details not reached' }
    $state = Send-Action @{action='statistics';value='open'} 'statistics'
    if ($state.visualScreen -ne 'Statistics') { throw 'Statistics not reached' }
    $null = Send-Action @{action='statistics';value='game-menu';operation='open'} 'menu-open'
    $menuFile = Join-Path $control 'statistics-game-menu.json'
    $menu = Get-Content -Raw -LiteralPath $menuFile | ConvertFrom-Json
    if (!$menu.expanded -or $menu.menu.items -ne $dataset.count + 1 -or $menu.menu.realized.Count -ge $dataset.count) { throw 'Game menu not virtualized' }
    Copy-Item -LiteralPath $menuFile -Destination (Join-Path $Output 'menu-initial.json')
    $null = Send-Action @{action='statistics';value='game-menu';operation='choose';id=$detailsId} 'menu-select'
    $null = Send-Action @{action='statistics';value='game-menu';operation='open'} 'menu-reopen'
    $menu = Get-Content -Raw -LiteralPath $menuFile | ConvertFrom-Json
    if ($menu.menu.first -ne $detailsId -or $menu.menu.selected -ne $detailsId -or $menu.scope -ne $detailsId) { throw 'Selection was lost' }
    Copy-Item -LiteralPath $menuFile -Destination (Join-Path $Output 'menu-selected.json')
    $null = Send-Action @{action='statistics';value='game-menu';operation='close'} 'menu-close'
    $null = Send-Action @{action='statistics';value='period';period='Last7Days'} 'period'
    $state = Send-Action @{action='page';value='Settings'} 'settings'
    if ($state.visualScreen -ne 'Settings') { throw 'Settings not reached' }
    $solid = Send-Action @{action='solid';value=$true} 'opaque'
    if ($solid.material.effectsAllowed -or !$solid.material.forcedSolid) { throw 'Opaque fallback not applied' }
    $motion = Send-Action @{action='motion';value=$true} 'reduced-motion'
    if ($motion.material.motionAllowed -or !$motion.material.reducedMotion) { throw 'Reduced-motion policy not applied' }
    $null = Send-Action @{action='theme';value='Light'} 'light'
    $null = Send-Action @{action='theme';value='Dark'} 'dark'
    $null = Send-Action @{action='page';value='Library'} 'return'
    $null = Send-Action @{action='layout';value='list'} 'list'
    $null = Send-Action @{action='selection';value=$true} 'select'
    $null = Send-Action @{action='scroll';value=.8} 'scroll'
    $null = Send-Action @{action='selection';value=$false} 'finish-selection'
    $null = Send-Action @{action='layout';value='grid'} 'grid'
    if ($ExpectedImportCandidates) { Test-ImportSelection }
    if ($GuideGraph) {
        $null = Send-Action @{action='walkthrough';value='open';work='53'} 'guide-open'
        $null = Send-Action @{action='walkthrough';value='read'} 'guide-read'
        $null = Send-Action @{action='walkthrough';value='select';guide='900001'} 'guide-select'
        $null = Send-Action @{action='walkthrough';value='graph';enabled=$true} 'guide-graph'
        $graphFile = Join-Path $control 'walkthrough-evidence.jsonl'
        $graphWait = [Diagnostics.Stopwatch]::StartNew()
        do {
            $proof = Get-Content -Tail 1 -LiteralPath $graphFile | ConvertFrom-Json
            if ($proof.surface.flow.state -eq 'ready') { break }
            if ($graphWait.Elapsed.TotalSeconds -gt 45) { throw "Graph startup timed out ($($proof.surface.flow.state))" }
            $null = Send-Action @{action='walkthrough';value='resize';width=900} 'guide-settle'
        } while ($true)
        if (!$proof.surface.flow.inPrivate -or !$proof.surface.flow.hasBrowser -or $proof.surface.flow.nodes -lt 2 -or $proof.surface.flow.edges -lt 1) { throw 'Real WebView2 did not render the synthetic diagram' }
        $proof | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath (Join-Path $Output 'guide-rendered.json') -Encoding utf8
        $null = Send-Action @{action='walkthrough';value='graph';enabled=$false} 'guide-hide'
        $closed = Get-Content -Tail 1 -LiteralPath $graphFile | ConvertFrom-Json
        if ($closed.surface.flow.hasBrowser -or $closed.surface.flow.state -ne 'idle') { throw 'Hidden graph retained its browser' }
        $null = Send-Action @{action='walkthrough';value='close'} 'guide-close'
    }
} finally {
    if (!$process.HasExited) {
        Send-Action @{action='exit'} 'exit'
        if (!$process.WaitForExit(30000)) { throw "Window has not exited (PID $($process.Id))" }
    }
    $code = $process.ExitCode
    $process.Dispose()
    if ($code -ne 0) { throw "Window exit code $code" }
}
