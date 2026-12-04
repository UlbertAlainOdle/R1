$ErrorActionPreference = 'Stop'
[Console]::InputEncoding  = [System.Text.Encoding]::UTF8
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $repoRoot

$remoteUrl = (git remote get-url origin 2>$null)
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  DearLink -> GitHub 仓库一键推送工具" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host ("本地目录 : {0}" -f $repoRoot)
Write-Host ("目标仓库 : {0}" -f $remoteUrl)
Write-Host "（若弹出 GitHub 登录窗口，请完成一次登录授权，随后将自动上传全部文件）"
Write-Host ""

& git -c credential.helper=manager push -u origin main
if ($LASTEXITCODE -ne 0) {
    Write-Host ""
    Write-Host "[未完成] 推送失败（退出码 $LASTEXITCODE）。若刚才取消了登录窗口，请重新双击运行。" -ForegroundColor Yellow
    exit 1
}

Write-Host ""
Write-Host "[成功] 已完整推送到 https://github.com/UlbertAlainOdle/R1 ！" -ForegroundColor Green
Write-Host "现在可以让 DGX Spark 上的 Agent 克隆该仓库，并按根目录 SPARK_INTEGRATION.md 接入 Dear。" -ForegroundColor Green
