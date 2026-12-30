<#
.SYNOPSIS
    Cài đặt SmartCampus.Web làm Windows Service chạy nền trên máy chủ nội bộ nhà trường.
.EXAMPLE
    .\install-web.ps1 -ConnectionString "Server=.\SQLEXPRESS;Database=SmartCampusMonitor;Trusted_Connection=True;TrustServerCertificate=True;" -ListenUrl "http://0.0.0.0:5080"
#>
param(
    [string]$InstallDir = "C:\Program Files\SmartCampusMonitor",
    [string]$ListenUrl = "http://0.0.0.0:5080",
    [string]$ConnectionString = "Server=.;Database=SmartCampusMonitor;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True"
)

$ErrorActionPreference = "Stop"
$serviceName = "SmartCampusMonitorWeb"

# Kiểm tra quyền Administrator
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Vui lòng chạy PowerShell bằng quyền Administrator (Run as Administrator) để cài đặt Windows Service."
}

Write-Host "1. Publish SmartCampus.Web (win-x64)..." -ForegroundColor Cyan
dotnet publish "$PSScriptRoot\..\src\SmartCampus.Web\SmartCampus.Web.csproj" -c Release -r win-x64 --self-contained false -o $InstallDir
if ($LASTEXITCODE -ne 0) { throw "Publish thất bại." }

Write-Host "2. Ghi cấu hình appsettings.Production.json (UTF-8 không BOM)..." -ForegroundColor Cyan
$cfg = @{
    Urls = $ListenUrl
    ConnectionStrings = @{
        DefaultConnection = $ConnectionString
    }
    AgentRateLimit = @{
        PermitLimit = 60
        WindowSeconds = 60
    }
} | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText((Join-Path $InstallDir "appsettings.Production.json"), $cfg, [System.Text.UTF8Encoding]::new($false))

Write-Host "3. Đăng ký Windows Service '$serviceName'..." -ForegroundColor Cyan
if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
    Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
    sc.exe delete $serviceName | Out-Null
    Start-Sleep -Seconds 2
}

$exePath = Join-Path $InstallDir "SmartCampus.Web.exe"
New-Service -Name $serviceName -BinaryPathName "`"$exePath`"" -DisplayName "Smart Campus Monitor Web & Collector" -StartupType Automatic
sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
Start-Service -Name $serviceName

Write-Host "Hoàn tất! Dịch vụ '$serviceName' đang chạy tại $ListenUrl" -ForegroundColor Green

