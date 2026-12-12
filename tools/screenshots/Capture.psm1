# Screenshot helpers for the PlanLens window.
#
# Captures with PrintWindow (PW_RENDERFULLCONTENT = 2), so whatever window happens to be on top
# is never picked up. Input is sent with SendInput after bringing the window to the front.
#
#   Import-Module ./tools/screenshots/Capture.psm1
#   $p = Start-PlanLens -Exe bin\PlanLens.exe -Arguments 'samples\orders-actual.sqlplan' -Width 1440 -Height 960
#   Send-Keys $p '^k'; Save-Window $p 'docs/screenshots/x.png'; Stop-PlanLens $p

$ErrorActionPreference = 'Stop'

if (-not ('PlanLensCapture.Native' -as [type])) {
    Add-Type -AssemblyName System.Drawing
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace PlanLensCapture
{
    public static class Native
    {
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, int data, IntPtr extra);
        [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
        [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT point);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }

        /// <summary>A left edge for a window of this width that keeps it clear of the mouse
        /// pointer, so no control is captured in its hover state.</summary>
        public static int ClearOfPointer(int width)
        {
            POINT p;
            GetCursorPos(out p);
            int screen = GetSystemMetrics(0);
            if (p.X > width + 60) return 40;
            int right = screen - width - 20;
            return p.X < right ? Math.Max(right, p.X + 20) : 40;
        }
        [DllImport("user32.dll")] public static extern void SwitchToThisWindow(IntPtr hwnd, bool altTab);
        [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern uint MapVirtualKey(uint code, uint mapType);
        public delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumProc proc, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int max);

        /// <summary>The XAML island's input window, which receives keyboard messages.</summary>
        public static IntPtr InputSite(IntPtr top)
        {
            IntPtr found = IntPtr.Zero;
            EnumChildWindows(top, (h, _) =>
            {
                var name = new System.Text.StringBuilder(256);
                GetClassName(h, name, 256);
                if (name.ToString() == "InputSiteWindowClass") { found = h; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        /// <summary>Posts a key press to one window only; it never reaches another app.</summary>
        public static void PostKey(IntPtr hwnd, byte vk)
        {
            uint scan = MapVirtualKey(vk, 0);
            PostMessage(hwnd, 0x0100, (IntPtr)vk, (IntPtr)(1 | (scan << 16)));
            PostMessage(hwnd, 0x0101, (IntPtr)vk, (IntPtr)(1 | (scan << 16) | (1u << 30) | (1u << 31)));
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        public static void Click(IntPtr hwnd, int x, int y, bool right, bool dbl)
        {
            RECT r;
            GetWindowRect(hwnd, out r);
            SetCursorPos(r.Left + x, r.Top + y);
            System.Threading.Thread.Sleep(60);
            uint down = right ? 0x0008u : 0x0002u, up = right ? 0x0010u : 0x0004u;
            int n = dbl ? 2 : 1;
            for (int i = 0; i < n; i++)
            {
                mouse_event(down, 0, 0, 0, IntPtr.Zero);
                mouse_event(up, 0, 0, 0, IntPtr.Zero);
                System.Threading.Thread.Sleep(40);
            }
        }

        public static void Move(IntPtr hwnd, int x, int y)
        {
            RECT r;
            GetWindowRect(hwnd, out r);
            SetCursorPos(r.Left + x, r.Top + y);
        }

        public static void Key(byte vk, bool ctrl, bool shift, bool alt)
        {
            if (ctrl) keybd_event(0x11, 0, 0, IntPtr.Zero);
            if (shift) keybd_event(0x10, 0, 0, IntPtr.Zero);
            if (alt) keybd_event(0x12, 0, 0, IntPtr.Zero);
            keybd_event(vk, 0, 0, IntPtr.Zero);
            keybd_event(vk, 0, 2, IntPtr.Zero);
            if (alt) keybd_event(0x12, 0, 2, IntPtr.Zero);
            if (shift) keybd_event(0x10, 0, 2, IntPtr.Zero);
            if (ctrl) keybd_event(0x11, 0, 2, IntPtr.Zero);
        }
    }
}
'@
    # Window coordinates in physical pixels throughout.
    [PlanLensCapture.Native]::SetProcessDpiAwarenessContext([IntPtr]-4) | Out-Null
}

function Start-PlanLens {
    param(
        [Parameter(Mandatory)] [string] $Exe,
        [string] $Arguments = '',
        [int] $Width = 1440,
        [int] $Height = 960,
        [hashtable] $Environment = @{},
        [int] $SettleMs = 3500,
        # A fresh settings folder (PLANLENS_DATA_DIR) with this theme, so the user's own
        # settings are never read or written.
        [ValidateSet('', 'System', 'Light', 'Dark')] [string] $Theme = '',
        [string] $ReducedMotion = 'Off'
    )
    if ($Theme) {
        $data = Join-Path ([System.IO.Path]::GetTempPath()) ("planlens-shots-" + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Force $data | Out-Null
        "{ `"Theme`": `"$Theme`", `"ReducedMotion`": `"$ReducedMotion`", `"InspectorWidth`": 360 }" | Set-Content (Join-Path $data 'settings.json')
        $Environment['PLANLENS_DATA_DIR'] = $data
    }
    $psi = [System.Diagnostics.ProcessStartInfo]::new((Resolve-Path $Exe).Path, $Arguments)
    $psi.UseShellExecute = $false
    $psi.WorkingDirectory = (Get-Location).Path
    foreach ($k in $Environment.Keys) { $psi.Environment[$k] = [string]$Environment[$k] }
    $proc = [System.Diagnostics.Process]::Start($psi)
    $deadline = [DateTime]::Now.AddSeconds(30)
    while ($proc.MainWindowHandle -eq [IntPtr]::Zero) {
        if ([DateTime]::Now -gt $deadline) { throw "PlanLens did not open a window" }
        Start-Sleep -Milliseconds 200
        $proc.Refresh()
    }
    $hwnd = $proc.MainWindowHandle
    [PlanLensCapture.Native]::ShowWindow($hwnd, 9) | Out-Null
    $x = [PlanLensCapture.Native]::ClearOfPointer($Width)
    [PlanLensCapture.Native]::SetWindowPos($hwnd, [IntPtr]::Zero, $x, 40, $Width, $Height, 0x0040) | Out-Null
    Start-Sleep -Milliseconds $SettleMs
    [pscustomobject]@{ Process = $proc; Hwnd = $hwnd }
}

function Set-WindowSize($p, [int] $Width, [int] $Height, [int] $SettleMs = 800) {
    $x = [PlanLensCapture.Native]::ClearOfPointer($Width)
    [PlanLensCapture.Native]::SetWindowPos($p.Hwnd, [IntPtr]::Zero, $x, 40, $Width, $Height, 0x0040) | Out-Null
    Start-Sleep -Milliseconds $SettleMs
}

function Enter-Window($p) {
    # Input goes to the foreground window, so never send any unless PlanLens is in front.
    for ($i = 0; $i -lt 10; $i++) {
        if ([PlanLensCapture.Native]::GetForegroundWindow() -eq $p.Hwnd) { Start-Sleep -Milliseconds 100; return }
        [PlanLensCapture.Native]::ShowWindow($p.Hwnd, 9) | Out-Null
        [PlanLensCapture.Native]::SwitchToThisWindow($p.Hwnd, $true)
        [PlanLensCapture.Native]::BringWindowToTop($p.Hwnd) | Out-Null
        [PlanLensCapture.Native]::SetForegroundWindow($p.Hwnd) | Out-Null
        Start-Sleep -Milliseconds 250
    }
    throw "PlanLens is not the foreground window; refusing to send input to another window."
}

# Keys: a single character, or a named key (Esc, Enter, Down, Up, Left, Right, Tab, F6, Home),
# with optional ^ (Ctrl), + (Shift) and % (Alt) prefixes. Several keys separated by spaces.
function Send-Keys($p, [string] $Keys, [int] $SettleMs = 500) {
    Enter-Window $p
    $named = @{ Esc = 0x1B; Enter = 0x0D; Down = 0x28; Up = 0x26; Left = 0x25; Right = 0x27; Tab = 0x09; F6 = 0x75; Home = 0x24; Space = 0x20; Comma = 0xBC; Back = 0x08 }
    foreach ($token in $Keys -split ' ') {
        if (-not $token) { continue }
        $ctrl = $false; $shift = $false; $alt = $false
        while ($token.Length -gt 1 -and '^+%'.Contains($token[0])) {
            switch ($token[0]) { '^' { $ctrl = $true } '+' { $shift = $true } '%' { $alt = $true } }
            $token = $token.Substring(1)
        }
        if ($named.ContainsKey($token)) { $vk = $named[$token] }
        else { $vk = [byte][char]$token.ToUpperInvariant() }
        [PlanLensCapture.Native]::Key([byte]$vk, $ctrl, $shift, $alt)
        Start-Sleep -Milliseconds 120
    }
    Start-Sleep -Milliseconds $SettleMs
}

# Posts unmodified keys to PlanLens's own input window (no foreground needed, no other app is
# touched). Modifier combinations need Send-Keys and the foreground.
function Send-PostedKeys($p, [string] $Keys, [int] $SettleMs = 500) {
    $site = [PlanLensCapture.Native]::InputSite($p.Hwnd)
    if ($site -eq [IntPtr]::Zero) { throw "No input window found" }
    $named = @{ Esc = 0x1B; Enter = 0x0D; Down = 0x28; Up = 0x26; Left = 0x25; Right = 0x27; Tab = 0x09; F6 = 0x75 }
    foreach ($token in $Keys -split ' ') {
        if (-not $token) { continue }
        $vk = if ($named.ContainsKey($token)) { $named[$token] } else { [byte][char]$token.ToUpperInvariant() }
        [PlanLensCapture.Native]::PostKey($site, [byte]$vk)
        Start-Sleep -Milliseconds 150
    }
    Start-Sleep -Milliseconds $SettleMs
}

function Send-Text($p, [string] $Text, [int] $SettleMs = 500) {
    Enter-Window $p
    Add-Type -AssemblyName System.Windows.Forms
    [System.Windows.Forms.SendKeys]::SendWait($Text)
    Start-Sleep -Milliseconds $SettleMs
}

function Invoke-Click($p, [int] $X, [int] $Y, [switch] $Right, [switch] $Double, [int] $SettleMs = 600) {
    Enter-Window $p
    [PlanLensCapture.Native]::Click($p.Hwnd, $X, $Y, $Right.IsPresent, $Double.IsPresent)
    Start-Sleep -Milliseconds $SettleMs
}

function Move-Pointer($p, [int] $X, [int] $Y, [int] $SettleMs = 400) {
    Enter-Window $p
    [PlanLensCapture.Native]::Move($p.Hwnd, $X, $Y)
    Start-Sleep -Milliseconds $SettleMs
}

function Save-Window($p, [string] $Path) {
    $full = [System.IO.Path]::GetFullPath($Path, (Get-Location).Path)
    New-Item -ItemType Directory -Force (Split-Path $full) | Out-Null
    $r = New-Object PlanLensCapture.Native+RECT
    [PlanLensCapture.Native]::GetWindowRect($p.Hwnd, [ref]$r) | Out-Null
    $bmp = [System.Drawing.Bitmap]::new($r.Right - $r.Left, $r.Bottom - $r.Top)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    [PlanLensCapture.Native]::PrintWindow($p.Hwnd, $hdc, 2) | Out-Null
    $g.ReleaseHdc($hdc)
    $g.Dispose()
    $bmp.Save($full, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Host "saved $Path"
}

# UI Automation: drives the app without keyboard or mouse input, so it works whichever window
# has the foreground and never touches another app.
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

function Find-Element($p, [string] $AutomationId, [string] $Name, [int] $TimeoutMs = 5000) {
    $A = [System.Windows.Automation.AutomationElement]
    $root = $A::FromHandle($p.Hwnd)
    $cond = if ($AutomationId) {
        [System.Windows.Automation.PropertyCondition]::new($A::AutomationIdProperty, $AutomationId)
    } else {
        [System.Windows.Automation.PropertyCondition]::new($A::NameProperty, $Name)
    }
    $deadline = [DateTime]::Now.AddMilliseconds($TimeoutMs)
    do {
        $all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
        foreach ($e in $all) { if (-not $e.Current.IsOffscreen -and $e.Current.IsEnabled) { return $e } }
        if ($all.Count -gt 0) { return $all[0] }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::Now -lt $deadline)
    throw "No element with $(if ($AutomationId) { "AutomationId '$AutomationId'" } else { "name '$Name'" })"
}

# Invoke a button or link, select a radio button or tab, or toggle a toggle button.
function Invoke-Element($p, [string] $AutomationId, [string] $Name, [int] $SettleMs = 800) {
    $e = Find-Element $p -AutomationId $AutomationId -Name $Name
    $P = [System.Windows.Automation.AutomationPattern]
    $pattern = $null
    if ($e.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) { $pattern.Invoke() }
    elseif ($e.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) { $pattern.Select() }
    elseif ($e.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$pattern)) { $pattern.Toggle() }
    else { throw "Element '$AutomationId$Name' has no invoke, select or toggle pattern" }
    Start-Sleep -Milliseconds $SettleMs
}

function Set-ElementValue($p, [string] $AutomationId, [string] $Name, [string] $Value, [int] $SettleMs = 500) {
    $A = [System.Windows.Automation.AutomationElement]
    $root = $A::FromHandle($p.Hwnd)
    $cond = if ($AutomationId) { [System.Windows.Automation.PropertyCondition]::new($A::AutomationIdProperty, $AutomationId) }
            else { [System.Windows.Automation.PropertyCondition]::new($A::NameProperty, $Name) }
    # The first match that takes a value: a named group (an AutoSuggestBox) hands over to its edit.
    foreach ($e in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)) {
        foreach ($candidate in @($e) + @($e.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition))) {
            $pattern = $null
            if ($candidate.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern) -and -not $pattern.Current.IsReadOnly) {
                $pattern.SetValue($Value)
                Start-Sleep -Milliseconds $SettleMs
                return
            }
        }
    }
    throw "No editable element '$AutomationId$Name'"
}

function Stop-PlanLens($p) {
    if (-not $p.Process.HasExited) { $p.Process.Kill() }
    $p.Process.WaitForExit(5000) | Out-Null
}

Export-ModuleMember -Function Start-PlanLens, Set-WindowSize, Enter-Window, Send-Keys, Send-Text, Invoke-Click, Move-Pointer, Save-Window, Stop-PlanLens, Find-Element, Invoke-Element, Set-ElementValue, Send-PostedKeys
