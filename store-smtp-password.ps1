$secure = Read-Host 'SMTP app password' -AsSecureString
$secure | ConvertFrom-SecureString | Set-Content -NoNewline (Join-Path $PSScriptRoot 'smtp-password.dpapi')
Write-Host 'Password saved encrypted for this Windows user.'
