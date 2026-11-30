param([switch]$Docker, [switch]$ResetPassword)
$ErrorActionPreference = 'Stop'
$previousUsername = $env:Admin__Username
$previousPassword = $env:Admin__Password
$secret = $null
$pointer = [IntPtr]::Zero
try {
    $env:Admin__Username = (Read-Host 'Admin username').Trim()
    if ([string]::IsNullOrWhiteSpace($env:Admin__Username)) {
        throw 'Enter a non-empty admin username.'
    }
    do {
        if ($null -ne $secret) { $secret.Dispose() }
        $secret = Read-Host 'Unique passphrase (14-128 characters)' -AsSecureString
        $validLength = $secret.Length -ge 14 -and $secret.Length -le 128
        if (-not $validLength) {
            Write-Warning 'The passphrase must contain 14-128 characters. Please try again; Docker has not been started.'
        }
    } while (-not $validLength)
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secret)
    $env:Admin__Password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer)
    $operation = if ($ResetPassword) { '--reset-admin-password' } else { '--create-admin' }
    Push-Location (Split-Path $PSScriptRoot -Parent)
    try {
        if ($Docker) {
            docker compose run --rm --no-deps -e Admin__Username -e Admin__Password api $operation
        } else {
            dotnet run --project src/JobProcessing.Api --no-launch-profile -- $operation
        }
        if ($LASTEXITCODE -ne 0) { throw 'Admin provisioning failed. Review the error above.' }
    } finally { Pop-Location }
} finally {
    $env:Admin__Username = $previousUsername
    $env:Admin__Password = $previousPassword
    if ($pointer -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
    if ($null -ne $secret) { $secret.Dispose() }
}
