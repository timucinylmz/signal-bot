$ErrorActionPreference = 'Stop'
$startupDirectory = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Startup'
New-Item -ItemType Directory -Force -Path $startupDirectory | Out-Null

$windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
if (-not (Test-Path $windowsPowerShell)) {
    throw "Windows PowerShell was not found at $windowsPowerShell"
}

$botScript = Join-Path $PSScriptRoot 'run-bot.ps1'
$shortcutPath = Join-Path $startupDirectory 'Hyperliquid Signal Bot.lnk'
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $windowsPowerShell
$shortcut.Arguments = "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$botScript`""
$shortcut.WorkingDirectory = $PSScriptRoot
$shortcut.Description = 'Starts the read-only Hyperliquid signal bot after sign-in.'
$shortcut.Save()

Write-Output "Startup shortcut created: $shortcutPath"
