# Make SolidWorks end up with a document window open, using only UI automation:
#   shell-only      -> ask the frame for File > New, then double-click the first template tile
#   template-dialog -> pick the template directly
#   document-open   -> nothing to do (unless -ForceNew)
# Prints one compact JSON line: state, process, title, pid, mechanism, detail, elapsedSeconds.
# ASCII only: Windows PowerShell reads .ps1 files as ANSI unless they carry a BOM.
param(
  [int] $TimeoutSeconds = 120,
  # Template (part/document template name shown in the New SOLIDWORKS Document dialog).
  [string] $TemplateName = 'gb_part',
  # Open another document even when one is already open (manual / troubleshooting use).
  [switch] $ForceNew,
  # Include per-phase timings in the JSON output (troubleshooting only).
  [switch] $Timings
)
. (Join-Path $PSScriptRoot 'sw-common.ps1')
$script:SwTimingsOn = [bool]$Timings

$snap = Get-SwSnapshot
Mark 'snapshot'
if (-not $snap.process) {
  Write-SwJson @{ state = 'not-started'; process = $false; title = ''; pid = 0; mechanism = 'none'; detail = 'SLDWORKS.exe is not running; start it first' }
  exit 0
}

$pid0 = $snap.pid
$baselineTitle = $snap.title
$mechanism = 'none'

if ($snap.state -eq 'document-open' -and -not $ForceNew) {
  Write-SwJson @{ state = 'document-open'; process = $true; title = $snap.title; pid = $pid0; mechanism = 'noop'; detail = 'a document is already open' }
  exit 0
}
if ($snap.state -eq 'blocked-dialog') {
  Write-SwJson @{ state = 'blocked-dialog'; process = $true; title = $snap.title; pid = $pid0; mechanism = 'none'; detail = 'another SolidWorks dialog is open; close it first, this script will not touch it' }
  exit 0
}
if ($snap.state -eq 'starting') {
  $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
  while ((Get-Date) -lt $deadline -and $snap.state -eq 'starting') {
    Start-Sleep -Milliseconds 800
    $snap = Get-SwSnapshot
    if (-not $snap.process) {
      Write-SwJson @{ state = 'crashed'; process = $false; title = ''; pid = 0; mechanism = 'none'; detail = 'SLDWORKS.exe exited while it was still loading' }
      exit 0
    }
  }
}

# Open the New SOLIDWORKS Document dialog. Preferred path: posted ID_FILE_NEW command, which
# needs no focus. Two retries at most, then one Ctrl+N fallback, then give up and report once.
if ($snap.state -ne 'template-dialog') {
  $proc = Get-Process -Id $pid0 -ErrorAction SilentlyContinue
  $attempt = 0
  $useKeys = $false
  while ($attempt -lt 3 -and $snap.state -ne 'template-dialog') {
    $attempt++
    $sent = $false
    if ($useKeys) {
      $sent = Send-SwKeys $pid0 '^n'
    } else {
      $sent = Send-SwNewCommand $proc
      if (-not $sent) { $useKeys = $true }
    }
    if (-not $sent) {
      $useKeys = $true
      $sent = Send-SwKeys $pid0 '^n'
    }
    $mechanism = if ($useKeys) { 'ctrl-n' } else { 'wm-command-new' }
    $deadline = (Get-Date).AddSeconds(7)
    while ((Get-Date) -lt $deadline) {
      Start-Sleep -Milliseconds 250
      $snap = Get-SwSnapshot
      if (-not $snap.process) {
        Write-SwJson @{ state = 'crashed'; process = $false; title = ''; pid = 0; mechanism = $mechanism; detail = 'SLDWORKS.exe exited right after the New command' }
        exit 0
      }
      if ($snap.state -eq 'template-dialog') { break }
      if ($snap.state -eq 'document-open' -and $snap.title -ne $baselineTitle) {
        Show-SwMainWindow $snap.proc
        Write-SwJson @{ state = 'document-open'; process = $true; title = $snap.title; pid = $snap.pid; mechanism = $mechanism; detail = 'a new document opened directly, without the template dialog' }
        exit 0
      }
    }
  }
  Mark 'new-command'
}

if ($snap.state -ne 'template-dialog') {
  Write-SwJson @{ state = $snap.state; process = $true; title = $snap.title; pid = $snap.pid; mechanism = $mechanism; detail = 'the New Document dialog did not open; report this once instead of retrying' }
  exit 0
}

$dialog = Get-SwDialog $snap.pid
Mark 'dialog'
if (-not $dialog) {
  Write-SwJson @{ state = 'template-dialog'; process = $true; title = $snap.title; pid = $snap.pid; mechanism = $mechanism; detail = 'the New Document dialog is open but its window handle was lost; report this once' }
  exit 0
}
try {
  $picked = Invoke-SwTemplatePick $dialog.Handle $TemplateName
} catch {
  Write-SwJson @{ state = 'template-dialog'; process = $true; title = $snap.title; pid = $snap.pid; mechanism = $mechanism; detail = "could not pick a template: $($_.Exception.Message)" }
  exit 0
}
$mechanism = "$mechanism+$($picked.Mechanism)"
Mark 'pick'

$deadline = (Get-Date).AddSeconds(60)
while ((Get-Date) -lt $deadline) {
  Start-Sleep -Milliseconds 400
  $snap = Get-SwSnapshot
  if (-not $snap.process) {
    Write-SwJson @{ state = 'crashed'; process = $false; title = ''; pid = 0; mechanism = $mechanism; detail = 'SLDWORKS.exe exited after the template was picked' }
    exit 0
  }
  if ($snap.state -eq 'document-open' -and $snap.title -ne $baselineTitle) {
    Mark 'document'
    Show-SwMainWindow $snap.proc
    Write-SwJson @{ state = 'document-open'; process = $true; title = $snap.title; pid = $snap.pid; mechanism = $mechanism; template = $picked.Template; detail = 'a new document is open' }
    exit 0
  }
}
Write-SwJson @{ state = $snap.state; process = $true; title = $snap.title; pid = $snap.pid; mechanism = $mechanism; detail = 'the template was clicked but no new document window appeared; report this once, do not retry' }
