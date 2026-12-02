# Runs the Windows packages as a user would (F-8.16): on a Windows machine, with nothing else of DataSynx installed.
#   1. the portable zip holds the app and its agent;
#   2. the installer installs for this user alone, under %LOCALAPPDATA%\DataSynxClient;
#   3. the installed app starts its agent, which answers, and registers datasynx: links to itself;
#   4. the agent outlives the app;
#   5. uninstalling stops the agent and removes the login items and the link handler, but keeps the agent's data.
#
#   pwsh packaging/windows/check-windows.ps1 <Setup.exe> <portable .zip>
param([Parameter(Mandatory)] [string] $Setup, [Parameter(Mandatory)] [string] $Zip)
$ErrorActionPreference = 'Stop'
$install = Join-Path $env:LOCALAPPDATA 'DataSynxClient'
$data = Join-Path ([IO.Path]::GetTempPath()) ("dsx-check-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$linkKey = 'HKCU:\Software\Classes\datasynx'

function Fail([string] $message) { Write-Host "FAIL: $message"; exit 1 }
function Step([string] $message) { Write-Host ""; Write-Host "=== $message" }
function WaitFor([string] $what, [int] $seconds, [scriptblock] $condition) {
  $clock = [Diagnostics.Stopwatch]::StartNew()
  while ($clock.Elapsed.TotalSeconds -lt $seconds) {
    if (& $condition) { Write-Host "ok ($what) in $([int]$clock.Elapsed.TotalSeconds) s"; return }
    Start-Sleep -Seconds 1
  }
  Fail "$what`: not within $seconds s"
}

if (Test-Path $install) { Fail "$install already exists: run this where DataSynx isn't installed" }

Step 'The portable zip holds the app and its agent'
$unzipped = Join-Path ([IO.Path]::GetTempPath()) ("dsx-zip-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
Expand-Archive -Path $Zip -DestinationPath $unzipped
foreach ($file in 'DataSynx.exe', 'agent\datasynx-agent.exe', 'datasynx.png') {
  if (-not (Get-ChildItem -Path $unzipped -Recurse -File | Where-Object { $_.FullName.EndsWith("\$file") })) { Fail "the zip has no $file" }
}
Remove-Item -Recurse -Force $unzipped
Write-Host 'ok'

Step 'The installer installs for this user'
$env:DATASYNX_DATA = $data   # every DataSynx process from here on uses this scratch data folder
Start-Process -FilePath $Setup -ArgumentList '--silent' -Wait
$app = Join-Path $install 'current\DataSynx.exe'
$agent = Join-Path $install 'current\agent\datasynx-agent.exe'
WaitFor 'installed' 120 { (Test-Path $app) -and (Test-Path $agent) }
Get-Process DataSynx -ErrorAction SilentlyContinue | Stop-Process -Force   # the installer may start it; start it ourselves

Step 'The installed app starts its agent and registers datasynx: links'
$started = Start-Process -FilePath $app -ArgumentList '--background' -PassThru
WaitFor 'the agent answers' 90 { (Test-Path (Join-Path $data 'agent-ipc-pipe')) -and ((& $agent status --data $data 2>&1 | Out-String) -match 'SignedOut') }
WaitFor 'the link handler points at the installed app' 60 {
  $command = (Get-ItemProperty -Path "$linkKey\shell\open\command" -ErrorAction SilentlyContinue).'(default)'
  $command -and $command.StartsWith("`"$app`"")
}

Step 'The agent outlives the app'
Stop-Process -Id $started.Id -Force
Start-Sleep -Seconds 2
if (-not ((& $agent status --data $data 2>&1 | Out-String) -match 'SignedOut')) { Fail "the agent stopped with the app" }
Write-Host 'ok'

Step 'Uninstalling stops the agent and removes what DataSynx registered, but keeps its data'
if (-not (Test-Path $runKey)) { New-Item -Path $runKey -Force | Out-Null }   # a fresh profile may not have it yet
New-ItemProperty -Path $runKey -Name 'com.datasynx.agent' -Value "`"$agent`" `"serve`"" -Force | Out-Null   # as if start-at-login were on
New-ItemProperty -Path $runKey -Name 'com.datasynx.app' -Value "`"$app`" `"--background`"" -Force | Out-Null
Start-Process -FilePath (Join-Path $install 'Update.exe') -ArgumentList '--uninstall', '--silent' -Wait
WaitFor 'the app is gone' 120 { -not (Test-Path $app) }
WaitFor 'the agent stopped' 30 { -not (Get-Process datasynx-agent -ErrorAction SilentlyContinue) }
$run = Get-ItemProperty -Path $runKey -ErrorAction SilentlyContinue
if ($run.'com.datasynx.agent' -or $run.'com.datasynx.app') { Fail 'a login item was left behind' }
if (Test-Path $linkKey) { Fail 'the datasynx: link handler was left behind' }
if (-not (Test-Path $data)) { Fail "the agent's data was removed" }
Write-Host 'ok'

Write-Host ""
Write-Host "WINDOWS PACKAGE CHECKS PASSED"
