#requires -Version 7.0
<#
    Screenshots for docs/screenshots. Runs the GUI against throwaway configs and
    uses only read-only UI Automation (no settings are changed on this PC).

    Example: pwsh -File .\scripts\screenshots.ps1
#>
param(
    [string]$Exe = (Join-Path $PSScriptRoot '..\src\ZnakScanBridge.App\bin\Release\net8.0-windows\ZnakScanBridge.exe'),
    [string]$OutDir = (Join-Path $PSScriptRoot '..\docs\screenshots')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class Shot32 {
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint flags);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc callback, IntPtr param);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int max);
    public delegate bool EnumProc(IntPtr hWnd, IntPtr param);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
'@

# Physical pixels for all coordinates and captures.
[Shot32]::SetThreadDpiAwarenessContext([IntPtr](-4)) | Out-Null

$Exe = (Resolve-Path -LiteralPath $Exe).Path
$OutDir = (Resolve-Path -LiteralPath (New-Item -ItemType Directory -Force $OutDir)).Path
# File names carry the build version: 1.2.7 -> main-1.2.7-connection.png
$versionInfo = (Get-Item -LiteralPath $Exe).VersionInfo
$tag = if ($versionInfo.ProductVersion) { ($versionInfo.ProductVersion -split '[+-]')[0] } else { $versionInfo.FileVersion }
if (-not $tag) { $tag = 'dev' }
$roots = New-Object System.Collections.Generic.List[string]
$procs = New-Object System.Collections.Generic.List[object]

function New-Root {
    $root = Join-Path $env:TEMP ('znakscan-shot-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
    foreach ($name in 'In', 'Out', 'Processed') {
        New-Item -ItemType Directory -Force (Join-Path $root $name) | Out-Null
    }
    $roots.Add($root)
    return $root
}

function Start-Bridge {
    param([string]$Root, [string]$Tab = '', [string]$Scale = '', [string]$TrayMenuPath = '', [string]$Scroll = '')

    foreach ($name in 'ZNAKSCAN_UI_TAB', 'ZNAKSCAN_UI_SCALE', 'ZNAKSCAN_UI_TRAY_MENU', 'ZNAKSCAN_UI_SCROLL') {
        Remove-Item "Env:\$name" -ErrorAction SilentlyContinue
    }
    if ($Tab) { $env:ZNAKSCAN_UI_TAB = $Tab }
    if ($Scale) { $env:ZNAKSCAN_UI_SCALE = $Scale }
    if ($TrayMenuPath) { $env:ZNAKSCAN_UI_TRAY_MENU = $TrayMenuPath }
    if ($Scroll) { $env:ZNAKSCAN_UI_SCROLL = $Scroll }

    $args = @(
        '--config', (Join-Path $Root 'config.json'),
        '--in', (Join-Path $Root 'In'),
        '--out', (Join-Path $Root 'Out'),
        '--processed', (Join-Path $Root 'Processed')
    )
    $proc = Start-Process -FilePath $Exe -PassThru -ArgumentList $args
    foreach ($name in 'ZNAKSCAN_UI_TAB', 'ZNAKSCAN_UI_SCALE', 'ZNAKSCAN_UI_TRAY_MENU', 'ZNAKSCAN_UI_SCROLL') {
        Remove-Item "Env:\$name" -ErrorAction SilentlyContinue
    }
    $procs.Add($proc)

    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 200
        $proc.Refresh()
        if ($proc.HasExited) { throw "Bridge exited with code $($proc.ExitCode)" }
        if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { break }
    }
    if ($proc.MainWindowHandle -eq [IntPtr]::Zero) { throw 'Bridge window did not appear' }
    # Keep the whole window on one monitor; Windows otherwise moves oversized
    # windows to the bottom-right to keep the caption visible.
    [Shot32]::SetWindowPos($proc.MainWindowHandle, [IntPtr]::Zero, 20, 20, 0, 0, 0x0001 -bor 0x0004) | Out-Null
    [Shot32]::SetForegroundWindow($proc.MainWindowHandle) | Out-Null
    Start-Sleep -Milliseconds 1500
    return $proc
}

function Stop-Bridge {
    param($Proc)
    if ($null -eq $Proc) { return }
    try { Stop-Process -Id $Proc.Id -Force -ErrorAction SilentlyContinue } catch { }
    try { $Proc.WaitForExit(3000) | Out-Null } catch { }
    Start-Sleep -Milliseconds 500
}

function Save-Window {
    param([IntPtr]$Hwnd, [string]$Path)
    $r = New-Object Shot32+RECT
    [Shot32]::GetWindowRect($Hwnd, [ref]$r) | Out-Null
    $w = $r.Right - $r.Left
    $h = $r.Bottom - $r.Top
    if ($w -le 0 -or $h -le 0) { throw "Empty window rect for $Hwnd" }
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    $ok = [Shot32]::PrintWindow($Hwnd, $hdc, 2)
    $g.ReleaseHdc($hdc)
    $g.Dispose()
    if (-not $ok) { throw "PrintWindow failed for $Hwnd" }
    $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Host "  $([IO.Path]::GetFileName($Path))  ${w}x${h}" -ForegroundColor DarkGray
}

function Save-Region {
    param([int]$X, [int]$Y, [int]$Width, [int]$Height, [string]$Path)
    $bmp = New-Object System.Drawing.Bitmap($Width, $Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($X, $Y, 0, 0, (New-Object System.Drawing.Size($Width, $Height)))
    $g.Dispose()
    $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Host "  $([IO.Path]::GetFileName($Path))  ${Width}x${Height}" -ForegroundColor DarkGray
}

function Get-VisibleWindows([int]$ProcessId) {
    $result = New-Object System.Collections.Generic.List[IntPtr]
    $callback = [Shot32+EnumProc] {
        param($hWnd, $param)
        $owner = 0
        [Shot32]::GetWindowThreadProcessId($hWnd, [ref]$owner) | Out-Null
        if ($owner -eq $ProcessId -and [Shot32]::IsWindowVisible($hWnd)) {
            $text = New-Object System.Text.StringBuilder 256
            [Shot32]::GetWindowText($hWnd, $text, 256) | Out-Null
            if ($text.Length -gt 0) { $result.Add($hWnd) }
        }
        return $true
    }
    [Shot32]::EnumWindows($callback, [IntPtr]::Zero) | Out-Null
    return $result
}

function Find-Button($Window, [string]$Name) {
    $cond = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Button)),
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, $Name)))
    return $Window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

Write-Host "ZnakScan Bridge screenshots → $OutDir" -ForegroundColor Cyan
Write-Host "  exe: $Exe"

try {
    # Main pages at the current DPI. Settings is scrolled to the end so the
    # «Уведомления» block (below folders and general) is visible.
    foreach ($page in @(
            @{ Tab = ''; Name = "main-$tag-connection.png"; Scroll = '' },
            @{ Tab = 'relay'; Name = "main-$tag-relay.png"; Scroll = '' },
            @{ Tab = 'settings'; Name = "main-$tag-settings.png"; Scroll = 'end' })) {
        $root = New-Root
        $p = Start-Bridge -Root $root -Tab $page.Tab -Scroll $page.Scroll
        try {
            Save-Window $p.MainWindowHandle (Join-Path $OutDir $page.Name)
        } finally {
            Stop-Bridge $p
        }
    }

    # Tray context menu: the app renders the menu itself (no foreground race).
    $root = New-Root
    $menuPath = Join-Path $root 'tray-menu.png'
    $p = Start-Bridge -Root $root -TrayMenuPath $menuPath
    try {
        $deadline = (Get-Date).AddSeconds(10)
        while ((Get-Date) -lt $deadline -and -not (Test-Path -LiteralPath $menuPath)) {
            Start-Sleep -Milliseconds 150
        }
        if (-not (Test-Path -LiteralPath $menuPath)) { throw 'Tray menu screenshot was not produced' }
        Copy-Item -LiteralPath $menuPath -Destination (Join-Path $OutDir "tray-$tag.png") -Force
        Write-Host "  tray-$tag.png" -ForegroundColor DarkGray
    } finally {
        Stop-Bridge $p
    }

    # Close confirmation with one unfinished task.
    $root = New-Root
    $task = Join-Path $root 'In\task001.csv'
    [IO.File]::WriteAllText($task, "code,value`r`n4600000000000,ok`r`n", (New-Object System.Text.UTF8Encoding($false)))
    [IO.File]::SetLastWriteTimeUtc($task, [DateTime]::UtcNow.AddMinutes(-5))
    $p = Start-Bridge -Root $root
    try {
        [Shot32]::PostMessage($p.MainWindowHandle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
        Start-Sleep -Milliseconds 1200
        $dialogHandle = [IntPtr]::Zero
        foreach ($hWnd in Get-VisibleWindows $p.Id) {
            if ($hWnd -ne $p.MainWindowHandle) {
                $dialogHandle = $hWnd
                break
            }
        }
        if ($dialogHandle -eq [IntPtr]::Zero) { throw 'Close confirmation did not appear' }
        Save-Window $dialogHandle (Join-Path $OutDir "close-$tag.png")

        $dialogElement = [System.Windows.Automation.AutomationElement]::FromHandle($dialogHandle)
        $cancel = Find-Button $dialogElement 'Отмена'
        if ($cancel) {
            $cancel.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        }
    } finally {
        Stop-Bridge $p
    }

    # DPI checks: 150% and 200% of the design layout.
    foreach ($scale in @('1.5', '2.0')) {
        $root = New-Root
        $p = Start-Bridge -Root $root -Scale $scale
        try {
            $suffix = if ($scale -eq '1.5') { '150' } else { '200' }
            Save-Window $p.MainWindowHandle (Join-Path $OutDir "main-$tag-connection-$suffix.png")
        } finally {
            Stop-Bridge $p
        }
    }
}
finally {
    foreach ($p in $procs) { Stop-Bridge $p }
    foreach ($root in $roots) { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host 'Done.' -ForegroundColor Green



