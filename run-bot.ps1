$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$logDirectory = Join-Path $PSScriptRoot 'logs'
$logFile = Join-Path $logDirectory 'bot-runtime.log'

function Rotate-LogFile {
    $maxBytes = 5MB
    if (-not (Test-Path $logFile) -or (Get-Item $logFile).Length -lt $maxBytes) { return }

    $oldest = "$logFile.3"
    if (Test-Path $oldest) { Remove-Item -LiteralPath $oldest -Force }
    for ($index = 2; $index -ge 1; $index--) {
        $source = "$logFile.$index"
        if (Test-Path $source) { Move-Item -LiteralPath $source -Destination "$logFile.$($index + 1)" -Force }
    }
    if (Test-Path $logFile) { Move-Item -LiteralPath $logFile -Destination "$logFile.1" -Force }
}

$secretPath = Join-Path $PSScriptRoot 'smtp-password.dpapi'
if (Test-Path $secretPath) {
    $secure = Get-Content $secretPath | ConvertTo-SecureString
    $env:PERP_BOT_SMTP_PASSWORD = [System.Net.NetworkCredential]::new('', $secure).Password
}
try {
    $localDotnet = Join-Path $PSScriptRoot '..\..\.tools\dotnet\dotnet.exe'
    $runtimeDll = Join-Path $PSScriptRoot 'runtime\HyperliquidSignalBot.dll'
    if ((Test-Path $runtimeDll) -and (Test-Path $localDotnet)) {
        while ($true) {
            & $localDotnet $runtimeDll
            Rotate-LogFile
            Add-Content -Path $logFile -Value "[$(Get-Date -Format 'u')] Bot process stopped; restarting in 60 seconds."
            Start-Sleep -Seconds 60
        }
        return
    }
    $exe = Join-Path $PSScriptRoot 'HyperliquidSignalBot.exe'
    if (Test-Path $exe) {
        & $exe
    } else {
        $builtDll = Join-Path $PSScriptRoot 'bin\Release\net10.0\HyperliquidSignalBot.dll'
        if ((Test-Path $builtDll) -and (Test-Path $localDotnet)) { & $localDotnet $builtDll }
        elseif ((Test-Path $builtDll) -and (Get-Command dotnet -ErrorAction SilentlyContinue)) { dotnet $builtDll }
        elseif (Test-Path $localDotnet) { & $localDotnet run --project (Join-Path $PSScriptRoot 'HyperliquidSignalBot.csproj') }
        else { dotnet run --project (Join-Path $PSScriptRoot 'HyperliquidSignalBot.csproj') }
    }
} finally {
    Remove-Item Env:\PERP_BOT_SMTP_PASSWORD -ErrorAction SilentlyContinue
}
