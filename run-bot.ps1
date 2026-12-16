$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$logDirectory = Join-Path $PSScriptRoot 'logs'
New-Item -ItemType Directory -Force -Path $logDirectory | Out-Null
$logFile = Join-Path $logDirectory 'bot-runtime.log'
$secretPath = Join-Path $PSScriptRoot 'smtp-password.dpapi'
if (Test-Path $secretPath) {
    $secure = Get-Content $secretPath | ConvertTo-SecureString
    $env:PERP_BOT_SMTP_PASSWORD = [System.Net.NetworkCredential]::new('', $secure).Password
}
try {
    $exe = Join-Path $PSScriptRoot 'HyperliquidSignalBot.exe'
    if (Test-Path $exe) {
        & $exe *>> $logFile
    } else {
        $localDotnet = Join-Path $PSScriptRoot '..\..\.tools\dotnet\dotnet.exe'
        $builtDll = Join-Path $PSScriptRoot 'bin\Release\net10.0\HyperliquidSignalBot.dll'
        if ((Test-Path $builtDll) -and (Test-Path $localDotnet)) { & $localDotnet $builtDll *>> $logFile }
        elseif ((Test-Path $builtDll) -and (Get-Command dotnet -ErrorAction SilentlyContinue)) { dotnet $builtDll *>> $logFile }
        elseif (Test-Path $localDotnet) { & $localDotnet run --project (Join-Path $PSScriptRoot 'HyperliquidSignalBot.csproj') *>> $logFile }
        else { dotnet run --project (Join-Path $PSScriptRoot 'HyperliquidSignalBot.csproj') *>> $logFile }
    }
} finally {
    Remove-Item Env:\PERP_BOT_SMTP_PASSWORD -ErrorAction SilentlyContinue
}
