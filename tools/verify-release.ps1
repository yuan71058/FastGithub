param(
    [string]$Directory = (Join-Path $PSScriptRoot "..\publish"),
    [string]$PublicKeyFile = (Join-Path $PSScriptRoot "release-signing.pub.xml")
)

$ErrorActionPreference = "Stop"

$dir = (Resolve-Path -LiteralPath $Directory).Path
$pubPath = (Resolve-Path -LiteralPath $PublicKeyFile).Path
$sumsPath = Join-Path $dir "SHA256SUMS.txt"
$sigPath = "$sumsPath.sig"

if ((Test-Path -LiteralPath $sumsPath) -eq $false -or (Test-Path -LiteralPath $sigPath) -eq $false) {
    throw "缺少 SHA256SUMS.txt 或 SHA256SUMS.txt.sig"
}

$rsa = New-Object System.Security.Cryptography.RSACryptoServiceProvider
$rsa.PersistKeyInCsp = $false
$rsa.FromXmlString([System.IO.File]::ReadAllText($pubPath))
try {
    $data = [System.IO.File]::ReadAllBytes($sumsPath)
    $signature = [Convert]::FromBase64String(([System.IO.File]::ReadAllText($sigPath)).Trim())
    $valid = $rsa.VerifyData($data, [System.Security.Cryptography.CryptoConfig]::MapNameToOID("SHA256"), $signature)
} finally {
    $rsa.Dispose()
}

if (-not $valid) {
    throw "SHA256SUMS.txt 签名无效"
}

$expected = @{}
foreach ($line in [System.IO.File]::ReadAllLines($sumsPath)) {
    if ($line -match '^([0-9a-fA-F]{64})\s+\*?(.+)$') {
        $expected[$Matches[2].Trim()] = $Matches[1].ToLowerInvariant()
    }
}

$failed = $false
foreach ($name in $expected.Keys) {
    $path = Join-Path $dir $name
    if ((Test-Path -LiteralPath $path) -eq $false) {
        Write-Host "[缺失] $name" -ForegroundColor Yellow
        $failed = $true
        continue
    }

    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant()
    if ($hash -ne $expected[$name]) {
        Write-Host "[失败] $name 哈希不一致" -ForegroundColor Red
        $failed = $true
    } else {
        Write-Host "[通过] $name" -ForegroundColor Green
    }
}

if ($failed) {
    throw "升级包校验存在失败项"
}
Write-Host "全部升级包签名与SHA-256校验通过" -ForegroundColor Green