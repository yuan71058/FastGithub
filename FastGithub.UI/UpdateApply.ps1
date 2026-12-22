param(
    [Parameter(Mandatory = $true)][string]$SourceDir,
    [Parameter(Mandatory = $true)][string]$TargetDir,
    [Parameter(Mandatory = $true)][int]$WaitPid
)
$ErrorActionPreference = 'Stop'
$logDir = Join-Path $TargetDir 'logs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$logFile = Join-Path $logDir 'update.log'
function Write-Log([string]$Message) {
    try { Add-Content -LiteralPath $logFile -Value ("[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message) -Encoding UTF8 } catch { }
}
$backupDir = Join-Path $env:TEMP ("FastGithubUpdate\backup_" + (Get-Date -Format 'yyyyMMddHHmmss'))
try {
    Write-Log "开始升级，等待进程 $WaitPid 退出"
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline) {
        if ($null -eq (Get-Process -Id $WaitPid -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 300
    }
    Start-Sleep -Milliseconds 800
    $backend = Join-Path $TargetDir 'fastgithub.exe'
    $dnscrypt = Join-Path $TargetDir 'dnscrypt-proxy\dnscrypt-proxy.exe'
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        $running = @(Get-Process -Name 'fastgithub','dnscrypt-proxy' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and (($_.Path -ieq $backend) -or ($_.Path -ieq $dnscrypt)) })
        if ($running.Count -eq 0) { break }
        Start-Sleep -Milliseconds 500
    }
    $left = @(Get-Process -Name 'fastgithub','dnscrypt-proxy' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and (($_.Path -ieq $backend) -or ($_.Path -ieq $dnscrypt)) })
    foreach ($p in $left) { try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { } }
    if ($left.Count -gt 0) { Start-Sleep -Milliseconds 500 }

    New-Item -ItemType Directory -Force -Path $backupDir | Out-Null
    $files = Get-ChildItem -LiteralPath $SourceDir -Recurse -File
    $count = 0
    foreach ($f in $files) {
        $rel = $f.FullName.Substring($SourceDir.Length).TrimStart('\')
        if ($rel -is [string] -and $rel.StartsWith('appsettings', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
        $dest = Join-Path $TargetDir $rel
        $destDir = Split-Path -Parent $dest
        if (-not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory -Force -Path $destDir | Out-Null }
        if (Test-Path -LiteralPath $dest) {
            $bak = Join-Path $backupDir $rel
            $bakDir = Split-Path -Parent $bak
            if (-not (Test-Path -LiteralPath $bakDir)) { New-Item -ItemType Directory -Force -Path $bakDir | Out-Null }
            Copy-Item -LiteralPath $dest -Destination $bak -Force -ErrorAction SilentlyContinue
        }
        $ok = $false
        for ($i = 1; $i -le 10; $i++) {
            try { Copy-Item -LiteralPath $f.FullName -Destination $dest -Force -ErrorAction Stop; $ok = $true; break }
            catch { Start-Sleep -Milliseconds 500 }
        }
        if (-not $ok) { throw "替换文件失败: $rel" }
        $count++
    }
    Write-Log "文件替换完成，共 $count 个文件"
    $ui = Join-Path $TargetDir 'FastGithub.UI.exe'
    Start-Process -FilePath $ui -WorkingDirectory $TargetDir
    Write-Log "新版本已启动"
    Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
}
catch {
    Write-Log "升级失败: $($_.Exception.Message)，尝试回滚"
    try {
        if (Test-Path -LiteralPath $backupDir) {
            Get-ChildItem -LiteralPath $backupDir -Recurse -File | ForEach-Object {
                $rel = $_.FullName.Substring($backupDir.Length).TrimStart('\')
                $dest = Join-Path $TargetDir $rel
                Copy-Item -LiteralPath $_.FullName -Destination $dest -Force -ErrorAction SilentlyContinue
            }
        }
    } catch { }
    $ui = Join-Path $TargetDir 'FastGithub.UI.exe'
    if (Test-Path -LiteralPath $ui) {
        try { Start-Process -FilePath $ui -WorkingDirectory $TargetDir } catch { }
    }
}