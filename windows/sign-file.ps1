param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string] $FilePath
)

$ErrorActionPreference = 'Stop'

foreach ($name in @('TIKTOKBOT_SIGNTOOL', 'TIKTOKBOT_SIGNING_CERTIFICATE', 'TIKTOKBOT_SIGNING_PASSWORD')) {
    if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name))) {
        [Console]::Error.WriteLine("Required signing setting is missing: $name")
        exit 1
    }
}

if (!(Test-Path -LiteralPath $FilePath -PathType Leaf)) {
    [Console]::Error.WriteLine('The file to sign was not found.')
    exit 1
}

$arguments = @(
    'sign', '/fd', 'SHA256',
    '/f', $env:TIKTOKBOT_SIGNING_CERTIFICATE,
    '/p', $env:TIKTOKBOT_SIGNING_PASSWORD,
    '/tr', 'http://timestamp.digicert.com',
    '/td', 'SHA256',
    $FilePath
)

& $env:TIKTOKBOT_SIGNTOOL @arguments
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$signature = Get-AuthenticodeSignature -LiteralPath $FilePath
if ($signature.Status -ne 'Valid') {
    [Console]::Error.WriteLine("Signature verification failed: $($signature.Status)")
    exit 1
}
