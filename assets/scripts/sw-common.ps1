# Shared helpers for the SolidWorks UI-automation scripts.
# ASCII only: Windows PowerShell reads .ps1 files as ANSI unless they carry a BOM.
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}
$script:SwStartedAt = Get-Date
$script:SwDefaultExe = 'E:\sw2025\SOLIDWORKS\SLDWORKS.exe'
$script:SwTimingsOn = $false
$script:SwMarks = New-Object System.Collections.ArrayList

# Optional phase timing (scripts expose -Timings); off by default so the JSON stays small.
function Mark([string] $name) {
  if (-not $script:SwTimingsOn) { return }
  [void]$script:SwMarks.Add(('{0}={1}s' -f $name, [math]::Round(((Get-Date) - $script:SwStartedAt).TotalSeconds, 1)))
}

function Initialize-SwWin32 {
  if ($script:swWin32Ready) { return }
  Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Text;
using System.Runtime.InteropServices;
public class SwWin32 {
  public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
  [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc cb, IntPtr lParam);
  [DllImport("oleacc.dll")] public static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint id, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object obj);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hwnd, StringBuilder buf, int max);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hwnd, StringBuilder buf, int max);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
  public static string Text(IntPtr h) { var sb = new StringBuilder(512); GetWindowText(h, sb, 512); return sb.ToString(); }
  public static string Cls(IntPtr h) { var sb = new StringBuilder(256); GetClassName(h, sb, 256); return sb.ToString(); }
  public static List<IntPtr> WindowsOf(uint pid) {
    var list = new List<IntPtr>();
    EnumWindows(delegate(IntPtr h, IntPtr l) {
      uint p; GetWindowThreadProcessId(h, out p);
      if (p == pid && IsWindowVisible(h)) list.Add(h);
      return true;
    }, IntPtr.Zero);
    return list;
  }
  public static List<IntPtr> ChildrenOf(IntPtr parent) {
    var list = new List<IntPtr>();
    EnumChildWindows(parent, delegate(IntPtr h, IntPtr l) { list.Add(h); return true; }, IntPtr.Zero);
    return list;
  }
  public static object GetAccessible(IntPtr hwnd) {
    Guid iid = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71");
    object obj = null;
    int hr = AccessibleObjectFromWindow(hwnd, 0xFFFFFFFC, ref iid, out obj);
    if (hr != 0) return null;
    return obj;
  }
}
"@
  try { [SwWin32]::SetProcessDPIAware() | Out-Null } catch {}
  $script:swWin32Ready = $true
}

function Initialize-SwUia {
  if ($script:swUiaReady) { return }
  Add-Type -AssemblyName UIAutomationClient
  Add-Type -AssemblyName UIAutomationTypes
  $script:swUiaReady = $true
}

function Get-SwProcess {
  Get-Process -Name SLDWORKS -ErrorAction SilentlyContinue | Select-Object -First 1
}

# The frame window is the MFC frame (class starts with "Afx:") whose title starts with
# "SOLIDWORKS". Process.MainWindowHandle is not reliable here: while the start page
# (class "swWelcomeScreen") is up, .NET reports a shadow helper window instead, whose title
# is empty and which ignores posted commands.
function Get-SwFrameWindow([int] $procId) {
  Initialize-SwWin32
  $fallback = [intptr]::Zero
  foreach ($h in [SwWin32]::WindowsOf([uint32]$procId)) {
    $cls = [SwWin32]::Cls($h)
    $txt = [SwWin32]::Text($h)
    if ($txt -match '^\s*SOLIDWORKS' -and $cls -match '^Afx:') { return $h }
    if ($fallback -eq [intptr]::Zero -and $cls -match '^Afx:') { $fallback = $h }
  }
  if ($fallback -ne [intptr]::Zero) { return $fallback }
  foreach ($h in [SwWin32]::WindowsOf([uint32]$procId)) {
    if ([SwWin32]::Text($h) -match '^\s*SOLIDWORKS') { return $h }
  }
  return [intptr]::Zero
}

function Get-SwTitle($proc) {
  if (-not $proc) { return '' }
  Initialize-SwWin32
  $h = Get-SwFrameWindow ([int] $proc.Id)
  if ($h -ne [intptr]::Zero) { return [SwWin32]::Text($h) }
  try { $proc.Refresh(); return [string]$proc.MainWindowTitle } catch { return '' }
}

# The start page is a separate top-level window ("swWelcomeScreen"). It covers the frame,
# steals the eye and makes the first click land on it, so close it once SolidWorks is up.
function Close-SwWelcomeScreen([int] $procId) {
  Initialize-SwWin32
  $closed = $false
  foreach ($h in [SwWin32]::WindowsOf([uint32]$procId)) {
    if ([SwWin32]::Cls($h) -eq 'swWelcomeScreen') {
      [SwWin32]::PostMessage($h, 0x0010, [intptr]::Zero, [intptr]::Zero) | Out-Null   # WM_CLOSE
      $closed = $true
    }
  }
  return $closed
}

# Document presence is read from the title structure, so it works on any UI language:
#   "... - [Part1]"  -> a document window is up
#   "SOLIDWORKS ..." -> shell without a document
# Anything else ("splash", "" while the splash screen is up) means it is still loading.
function Get-SwState([string] $title) {
  if ([string]::IsNullOrWhiteSpace($title)) { return 'starting' }
  if ($title -match '-\s*\[[^\]]+\]\s*$') { return 'document-open' }
  if ($title -match '^\s*SOLIDWORKS') { return 'shell-only' }
  if ($title -match 'SOLIDWORKS') { return 'dialog-open' }
  return 'starting'
}

# Top-level dialog windows of the SolidWorks process. The New Document dialog is a "#32770"
# window that owns a pane literally named "List2" (structural, language free). Any other
# "#32770" is a modal prompt: add-in confirmation on cold start, document recovery, a unit or
# license warning, and so on. Those block the main window forever until someone clicks them.
function Get-SwDialogs([int] $procId) {
  Initialize-SwWin32
  $out = New-Object System.Collections.ArrayList
  foreach ($h in [SwWin32]::WindowsOf([uint32]$procId)) {
    if ([SwWin32]::Cls($h) -ne '#32770') { continue }
    $kind = 'other-dialog'
    try {
      Initialize-SwUia
      $el = [System.Windows.Automation.AutomationElement]::FromHandle($h)
      $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'List2')
      if ($el.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)) { $kind = 'template-dialog' }
    } catch { }
    [void]$out.Add([pscustomobject]@{ Handle = $h; Kind = $kind; Name = [SwWin32]::Text($h) })
  }
  return $out.ToArray()
}

function Get-SwDialog([int] $procId) {
  $all = Get-SwDialogs $procId
  if ($all.Count -eq 0) { return $null }
  foreach ($d in $all) { if ($d.Kind -eq 'template-dialog') { return $d } }
  return $all[0]
}

# Answer a modal prompt without reading its localized text whenever possible: click the
# "No / Cancel / Close / Disable" button (that is what a startup add-in prompt wants), else
# the lowest button, which is the secondary action in every Windows task dialog.
function Dismiss-SwDialog([intptr] $dialogHandle) {
  Initialize-SwWin32
  if ($dialogHandle -eq [intptr]::Zero) { return $null }
  $buttons = New-Object System.Collections.ArrayList
  foreach ($c in [SwWin32]::ChildrenOf($dialogHandle)) {
    if ([SwWin32]::Cls($c) -ne 'Button') { continue }
    $t = [SwWin32]::Text($c)
    if ([string]::IsNullOrWhiteSpace($t)) { continue }
    [void]$buttons.Add([pscustomobject]@{ Handle = $c; Text = $t })
  }
  if ($buttons.Count -eq 0) { return $null }
  $pick = $null
  $noLike = '(?i)^\s*(no\b|disable|cancel|close|dismiss)|^\s*(否|禁用|取消|关闭)'
  foreach ($b in $buttons) { if ($b.Text -match $noLike) { $pick = $b; break } }
  if (-not $pick) { $pick = $buttons[$buttons.Count - 1] }
  [SwWin32]::PostMessage($pick.Handle, 0x00F5, [intptr]::Zero, [intptr]::Zero) | Out-Null   # BM_CLICK
  return $pick.Text
}

function Get-SwSnapshot {
  $proc = Get-SwProcess
  if (-not $proc) {
    return [pscustomobject]@{ state = 'not-started'; process = $false; title = ''; pid = 0; dialog = 'none'; proc = $null }
  }
  $procId = [int] $proc.Id
  $title = Get-SwTitle $proc
  $state = Get-SwState $title
  $dialog = 'none'
  $dlg = Get-SwDialog $procId
  if ($dlg) {
    $dialog = $dlg.Kind
    if ($dlg.Kind -eq 'template-dialog') { $state = 'template-dialog' }
    elseif ($state -eq 'document-open') { $state = 'blocked-dialog' }
    elseif ($state -eq 'starting') { $state = 'blocked-dialog' }
    elseif ($state -eq 'shell-only') { $state = 'blocked-dialog' }
  }
  return [pscustomobject]@{ state = $state; process = $true; title = $title; pid = $procId; dialog = $dialog; dialogHandle = $(if ($dlg) { $dlg.Handle } else { [intptr]::Zero }); dialogName = $(if ($dlg) { $dlg.Name } else { '' }); proc = $proc }
}

function Write-SwJson([hashtable] $fields) {
  $fields.elapsedSeconds = [math]::Round(((Get-Date) - $script:SwStartedAt).TotalSeconds, 1)
  if ($script:SwTimingsOn -and $script:SwMarks.Count -gt 0) { $fields.phases = ($script:SwMarks -join ',') }
  [pscustomobject]$fields | ConvertTo-Json -Compress
}

function Show-SwMainWindow($proc) {
  if (-not $proc) { return }
  try {
    Initialize-SwWin32
    $h = Get-SwFrameWindow ([int] $proc.Id)
    if ($h -eq [intptr]::Zero) { return }
    [SwWin32]::ShowWindow($h, 9) | Out-Null   # SW_RESTORE
    [SwWin32]::SetForegroundWindow($h) | Out-Null
  } catch { }
}

# Bring the SolidWorks frame to the foreground. SetForegroundWindow is refused unless the
# caller owns the foreground, so the fallback is a real mouse click on the title bar: a
# click always activates the window, whatever the foreground rules say.
function Focus-SwMainWindow($proc) {
  if (-not $proc) { return $false }
  Initialize-SwWin32
  $h = Get-SwFrameWindow ([int] $proc.Id)
  if ($h -eq [intptr]::Zero) { return $false }
  [SwWin32]::ShowWindow($h, 9) | Out-Null
  Start-Sleep -Milliseconds 250
  if ([SwWin32]::GetForegroundWindow() -eq $h) { return $true }
  [SwWin32]::SetForegroundWindow($h) | Out-Null
  Start-Sleep -Milliseconds 200
  if ([SwWin32]::GetForegroundWindow() -eq $h) { return $true }
  $rect = New-Object SwWin32+RECT
  if (-not [SwWin32]::GetWindowRect($h, [ref]$rect)) { return $false }
  $x = [int](($rect.Left + $rect.Right) / 2)
  $y = [int]($rect.Top + 12)
  [SwWin32]::SetCursorPos($x, $y) | Out-Null
  Start-Sleep -Milliseconds 120
  [SwWin32]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 50
  [SwWin32]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 350
  return ([SwWin32]::GetForegroundWindow() -eq $h)
}

# Ask the running SolidWorks frame for File > New. A posted WM_COMMAND with the MFC
# ID_FILE_NEW id is deterministic and needs no keyboard focus at all (the Ctrl+N keystroke
# path is flaky: it depends on which SolidWorks window happens to be foreground).
function Send-SwNewCommand($proc) {
  Initialize-SwWin32
  if (-not $proc) { return $false }
  $h = Get-SwFrameWindow ([int] $proc.Id)
  if ($h -eq [intptr]::Zero) { return $false }
  return [SwWin32]::PostMessage($h, 0x0111, [intptr]0xE100, [intptr]::Zero)
}

# Ctrl+N keystroke fallback, used only when the posted command is ignored.
function Send-SwKeys([int] $procId, [string] $keys) {
  $proc = Get-Process -Id $procId -ErrorAction SilentlyContinue
  if (-not $proc) { return $false }
  $focused = Focus-SwMainWindow $proc
  if (-not $focused) {
    try {
      $shell = New-Object -ComObject WScript.Shell
      $focused = [bool]$shell.AppActivate($procId)
      Start-Sleep -Milliseconds 500
    } catch { }
  }
  if (-not $focused) { return $false }
  $shell = New-Object -ComObject WScript.Shell
  Start-Sleep -Milliseconds 200
  $shell.SendKeys($keys)
  return $true
}

# The template grid inside the New Document dialog is a real SysListView32 named "List2"
# (found with EnumChildWindows). Its items are not exposed through UI Automation, but the
# legacy MSAA layer does expose them by name with the default action "Double Click", so a
# template is opened by name - no mouse coordinates, no window z-order, no DPI math.
function Get-SwTemplateList([intptr] $dialogHandle) {
  Initialize-SwWin32
  if ($dialogHandle -eq [intptr]::Zero) { return [intptr]::Zero }
  foreach ($c in [SwWin32]::ChildrenOf($dialogHandle)) {
    if ([SwWin32]::Cls($c) -eq 'SysListView32' -and [SwWin32]::Text($c) -eq 'List2') { return $c }
  }
  return [intptr]::Zero
}

function Get-SwTemplateNames([intptr] $dialogHandle) {
  $list = Get-SwTemplateList $dialogHandle
  if ($list -eq [intptr]::Zero) { return @() }
  $acc = $null
  try { $acc = [SwWin32]::GetAccessible($list) } catch { return @() }
  if (-not $acc) { return @() }
  $names = New-Object System.Collections.ArrayList
  $count = 0
  try { $count = [int]$acc.accChildCount } catch { return @() }
  for ($i = 1; $i -le $count; $i++) {
    $n = ''
    try { $n = [string]$acc.accName($i) } catch { $n = '' }
    if ($n) { [void]$names.Add($n) }
  }
  return $names.ToArray()
}

function Invoke-SwTemplatePick([intptr] $dialogHandle, [string] $templateName = 'gb_part') {
  Initialize-SwWin32
  $list = Get-SwTemplateList $dialogHandle
  if ($list -eq [intptr]::Zero) { throw 'the New Document dialog has no template list' }
  $acc = $null
  try { $acc = [SwWin32]::GetAccessible($list) } catch { $acc = $null }
  if ($acc) {
    $count = 0
    try { $count = [int]$acc.accChildCount } catch { $count = 0 }
    $names = @()
    $match = 0
    for ($i = 1; $i -le $count; $i++) {
      $n = ''
      try { $n = [string]$acc.accName($i) } catch { $n = '' }
      if (-not $n) { continue }
      $names += $n
      if ($match -eq 0 -and $templateName -and $n.ToLowerInvariant() -eq $templateName.ToLowerInvariant()) { $match = $i }
    }
    if ($match -eq 0 -and $templateName) {
      # Localized builds may append a suffix, and a part template family shares the prefix.
      for ($i = 1; $i -le $count; $i++) {
        $n = ''
        try { $n = [string]$acc.accName($i) } catch { $n = '' }
        if ($n -and $n.ToLowerInvariant().StartsWith($templateName.ToLowerInvariant())) { $match = $i; break }
      }
    }
    if ($match -ge 1) {
      $picked = $names[$match - 1]
      try { $acc.accSelect(1, $match) } catch { }
      $acc.accDoDefaultAction($match)   # MSAA default action is "Double Click"
      return [pscustomobject]@{ Mechanism = 'msaa-default-action'; Template = $picked; Item = $match }}
  }
  throw ('no template named "' + $templateName + '" in the New Document dialog (available: ' + ($names -join ', ') + ')')
}

