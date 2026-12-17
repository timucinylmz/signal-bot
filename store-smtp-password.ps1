$ErrorActionPreference = 'Stop'

function Read-EmailAddress([string] $prompt) {
    $value = (Read-Host $prompt).Trim()
    try {
        $parsed = [System.Net.Mail.MailAddress]::new($value)
        if ($parsed.Address -ne $value) { throw 'Enter one email address without a display name.' }
    }
    catch { throw "Invalid email address: $value" }
    return $value
}

$from = Read-EmailAddress 'Sender email (From)'
$to = Read-EmailAddress 'Recipient email (To)'
$secure = Read-Host 'Gmail app password (not your normal account password)' -AsSecureString
if ($secure.Length -eq 0) { throw 'The app password cannot be empty.' }

$settingsPath = Join-Path $PSScriptRoot 'appsettings.json'
if (-not (Test-Path $settingsPath)) {
    Copy-Item (Join-Path $PSScriptRoot 'appsettings.sample.json') $settingsPath
}
$settings = Get-Content -Raw $settingsPath | ConvertFrom-Json
$settings.Email.From = $from
$settings.Email.To = $to
$json = $settings | ConvertTo-Json -Depth 100
[System.IO.File]::WriteAllText($settingsPath, $json, [System.Text.UTF8Encoding]::new($false))

$encrypted = ConvertFrom-SecureString $secure
Set-Content -NoNewline -Path (Join-Path $PSScriptRoot 'smtp-password.dpapi') -Value $encrypted
$secure.Dispose()
Write-Host 'Sender, recipient, and encrypted app password saved for this Windows user.'
