param(
    [string]$Directory = (Join-Path $PSScriptRoot "..\publish"),
    [string]$KeyFile = (Join-Path $PSScriptRoot "release-signing.key.xml")
)

$ErrorActionPreference = "Stop"

$dir = (Resolve-Path -LiteralPath $Directory).Path
if (Test-Path -LiteralPath $KeyFile) {
    $keyPath = (Resolve-Path -LiteralPath $KeyFile).Path
} else {
    throw "找不到发布签名私钥：$KeyFile（请妥善保管，不要提交到公开仓库）"
}

$zips = Get-ChildItem -LiteralPath $dir -Filter *.zip | Sort-Object Name
if ($zips.Count -eq 0) {
    throw "目录 $dir 下没有找到升级包 zip"
}

$lines = foreach ($zip in $zips) {
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $zip.FullName).Hash.ToLowerInvariant()
    "$hash  $($zip.Name)"
}

$sumsPath = Join-Path $dir "SHA256SUMS.txt"
$sigPath = "$sumsPath.sig"
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($sumsPath, (($lines -join "`n") + "`n"), $utf8NoBom)

$rsa = New-Object System.Security.Cryptography.RSACryptoServiceProvider
$rsa.PersistKeyInCsp = $false
$rsa.FromXmlString([System.IO.File]::ReadAllText($keyPath))
try {
    $data = [System.IO.File]::ReadAllBytes($sumsPath)
    $signature = $rsa.SignData($data, [System.Security.Cryptography.CryptoConfig]::MapNameToOID("SHA256"))
    [System.IO.File]::WriteAllText($sigPath, [Convert]::ToBase64String($signature), $utf8NoBom)
} finally {
    $rsa.Dispose()
}

Write-Host "已生成签名校验文件："
Write-Host "  $sumsPath"
Write-Host "  $sigPath"