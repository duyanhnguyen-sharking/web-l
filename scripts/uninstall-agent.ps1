<#
.SYNOPSIS
    Gỡ bỏ Windows Service SmartCampusMonitorAgent và dọn dẹp thư mục cài đặt.
.EXAMPLE
    .\uninstall-agent.ps1
.EXAMPLE
    .\uninstall-agent.ps1 -KeepFiles
#>
param(
    [string]$InstallDir = "C:\Program Files\SmartCampusAgent",
    [switch]$KeepFiles
)

$ErrorActionPreference = "Stop"
$serviceName = "SmartCampusMonitorAgent"

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Vui lòng chạy PowerShell bằng quyền Administrator để gỡ bỏ Windows Service."
}

$svc = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($null -ne $svc) {
    Write-Host "1. Dừng và gỡ đăng ký Windows Service '$serviceName'..." -ForegroundColor Cyan
    if ($svc.Status -ne "Stopped") {
        Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
    }
    sc.exe delete $serviceName | Out-Null
    Start-Sleep -Seconds 2
}
else {
    Write-Host "Dịch vụ '$serviceName' không tồn tại trên máy này." -ForegroundColor Yellow
}

if (-not $KeepFiles -and (Test-Path $InstallDir)) {
    Write-Host "2. Xóa thư mục cài đặt '$InstallDir'..." -ForegroundColor Cyan
    Remove-Item -Path $InstallDir -Recurse -Force
}

Write-Host "Hoàn tất gỡ bỏ SmartCampus.Agent." -ForegroundColor Green
