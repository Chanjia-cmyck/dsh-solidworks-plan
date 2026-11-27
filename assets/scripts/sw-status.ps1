# Read the current SolidWorks desktop state without taking any screenshot.
# Prints one compact JSON line: state, process, title, pid, dialog, detail, elapsedSeconds.
# ASCII only: Windows PowerShell reads .ps1 files as ANSI unless they carry a BOM.
. (Join-Path $PSScriptRoot 'sw-common.ps1')

$snap = Get-SwSnapshot
$detail = switch ($snap.state) {
  'not-started'     { 'SLDWORKS.exe is not running' }
  'starting'        { 'the process is up but has no main window yet; it is still loading' }
  'shell-only'      { 'SolidWorks is idle with no document open' }
  'template-dialog' { 'the New SOLIDWORKS Document dialog is open' }
  'document-open'   { 'a document is open' }
  'blocked-dialog'  { 'a modal dialog is open over the document window' }
  default           { 'unrecognized window state' }
}
Write-SwJson @{
  state   = $snap.state
  process = $snap.process
  title   = $snap.title
  pid     = $snap.pid
  dialog  = $snap.dialog
  detail  = $detail
}
