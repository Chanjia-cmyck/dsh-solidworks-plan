# Start SolidWorks (or answer the modal prompt that blocks an existing start) and wait until
# its main window is usable. Prints one compact JSON line:
#   state, action, title, pid, detail, dismissedPrompts, elapsedSeconds.
# ASCII only: Windows PowerShell reads .ps1 files as ANSI unless they carry a BOM.
#
# The process is created through WMI (Win32_Process.Create) on purpose: the DSH tool-call job
# object kills every process still in the calling job when the call returns, and the job
# refuses breakaway, so a Start-Process child dies right after the tool call. A WMI created
# process is a child of WmiPrvSE.exe instead and outlives the call.
param(
  [string] $ExePath = '',
  [int] $TimeoutSeconds = 180,
  [switch] $Timings
)
. (Join-Path $PSScriptRoot 'sw-common.ps1')
$script:SwTimingsOn = [bool]$Timings

if ([string]::IsNullOrWhiteSpace($ExePath)) { $ExePath = $script:SwDefaultExe }

$snap = Get-SwSnapshot
$dismissed = New-Object System.Collections.ArrayList
$answered = 0

# Already running: either report it as is, or clear the modal prompt that is holding it up.
if ($snap.process -and $snap.state -ne 'blocked-dialog') {
  Write-SwJson @{
    state = $snap.state; action = 'already-running'; title = $snap.title; pid = $snap.pid; process = $true
    detail = 'SLDWORKS.exe was already running'
  }
  exit 0
}
if ($snap.process -and $snap.state -eq 'blocked-dialog') {
  $answer = $null
  try { $answer = Dismiss-SwDialog $snap.dialogHandle } catch { $answer = $null }
  if ($null -ne $answer) { [void]$dismissed.Add($answer); $answered++ }
  Start-Sleep -Milliseconds 800
  $snap = Get-SwSnapshot
}
$wasRunning = [bool]$snap.process

if (-not $wasRunning) {
  if (-not (Test-Path -LiteralPath $ExePath)) {
    Write-SwJson @{ state = 'not-started'; action = 'none'; title = ''; pid = 0; process = $false; detail = "SolidWorks executable not found at $ExePath" }
    exit 0
  }
  $workDir = Split-Path -Parent $ExePath
  $commandLine = '"' + $ExePath + '"'
  $launchError = ''
  try {
    $r = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
      CommandLine      = $commandLine
      CurrentDirectory = $workDir
    }
    if ($r.ReturnValue -ne 0) { $launchError = "WMI Win32_Process.Create returned $($r.ReturnValue)" }
  } catch {
    $launchError = "could not launch through WMI: $($_.Exception.Message)"
  }
  if ($launchError) {
    Write-SwJson @{ state = 'not-started'; action = 'none'; title = ''; pid = 0; process = $false; detail = $launchError }
    exit 0
  }
  Mark 'launched'
  $snap = Get-SwSnapshot
}

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
while ((Get-Date) -lt $deadline) {
  Start-Sleep -Milliseconds 800
  $proc = Get-SwProcess
  if (-not $proc) {
    Write-SwJson @{ state = 'crashed'; action = 'launched'; title = ''; pid = 0; process = $false; detail = 'SLDWORKS.exe started and exited right away; do not relaunch in a loop' }
    exit 0
  }
  $snap = Get-SwSnapshot
  # A cold start raises modal prompts (add-in confirmation, recovery, licensing). They block
  # the main window and would otherwise look like "still loading" forever: answer them with
  # the safe secondary button (No / Disable / Cancel) and keep waiting.
  if ($snap.state -eq 'blocked-dialog' -and $answered -lt 6) {
    $answer = $null
    try { $answer = Dismiss-SwDialog $snap.dialogHandle } catch { $answer = $null }
    if ($null -ne $answer) { [void]$dismissed.Add($answer); $answered++ }
    Mark 'dismiss-dialog'
    Start-Sleep -Milliseconds 400
    continue
  }
  # The splash screen already has a non-empty window title, so wait for the real frame:
  # the main window title only starts with "SOLIDWORKS" once the shell is loaded.
  if ($snap.state -ne 'starting' -and $snap.state -ne 'blocked-dialog') { break }
}

$dismissedText = ''
if ($dismissed.Count -gt 0) { $dismissedText = ($dismissed -join ' | ') }
$action = 'launched'
if ($wasRunning) { $action = 'already-running' }

if ($snap.state -eq 'starting' -or $snap.state -eq 'blocked-dialog') {
  $fields = @{
    state = $snap.state; action = $action; title = $snap.title; pid = $snap.pid; process = [bool]$snap.process
    detail = 'SLDWORKS.exe is still loading; call solidworks_status again instead of relaunching'
  }
  if ($snap.state -eq 'blocked-dialog') { $fields.detail = 'a modal SolidWorks prompt is still open and could not be answered; report this once, do not relaunch' }
  if ($dismissedText) { $fields.dismissedPrompts = $dismissedText }
  Write-SwJson $fields
  exit 0
}

Show-SwMainWindow $snap.proc
$welcomeClosed = $false
if ($snap.state -eq 'shell-only') {
  try { $welcomeClosed = Close-SwWelcomeScreen $snap.pid } catch { $welcomeClosed = $false }
}
$detail = 'SolidWorks main window is up'
if ($snap.state -eq 'document-open') { $detail = 'SolidWorks is up with a document already open' }
if ($snap.state -eq 'shell-only') { $detail = 'SolidWorks is up and idle with no document open' }
if ($welcomeClosed) { $detail = $detail + '; start page closed' }
if ($dismissedText) { $detail = $detail + '; answered startup prompt: ' + $dismissedText }
Write-SwJson @{ state = $snap.state; action = $action; title = $snap.title; pid = $snap.pid; process = [bool]$snap.process; detail = $detail; dismissedPrompts = $dismissedText }
