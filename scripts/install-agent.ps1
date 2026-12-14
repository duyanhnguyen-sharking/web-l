<#
.SYNOPSIS
    Cài đặt SmartCampus.Agent làm Windows Service chạy nền tự khởi động cùng hệ điều hành.
.EXAMPLE
    .\install-agent.ps1 -ServerUrl "https://noc.truong.edu.vn" -ApiKey "scm_xxx"
#>
param(
    [Parameter(Mandatory = $true)][string]$ServerUrl,
    [Parameter(Mandatory = $true)][string]$ApiKey,
    [string]$InstallDir = "C:\Program Files\SmartCampusAgent",
    [int]$IntervalSeconds = 20
)

$ErrorActionPreference = "Stop"
$serviceName = "SmartCampusMonitorAgent"

Write-Host "1. Publish SmartCampus.Agent (win-x64)..." -ForegroundColor Cyan
dotnet publish "$PSScriptRoot\..\src\SmartCampus.Agent\SmartCampus.Agent.csproj" -c Release -r win-x64 --self-contained false -o $InstallDir
if ($LASTEXITCODE -ne 0) { throw "Publish thất bại." }

Write-Host "2. Ghi cấu hình appsettings.json..." -ForegroundColor Cyan
$cfg = @{
    Logging = @{ LogLevel = @{ Default = "Information" } }
    SmartCampusAgent = @{
        ServerUrl = $ServerUrl
        ApiKey = $ApiKey
        IntervalSeconds = $IntervalSeconds
        MonitoredServices = @("MSSQLSERVER")
    }
} | ConvertTo-Json -Depth 4
Set-Content -Path (Join-Path $InstallDir "appsettings.json") -Value $cfg -Encoding UTF8

Write-Host "3. Đăng ký Windows Service '$serviceName'..." -ForegroundColor Cyan
if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
    Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
    sc.exe delete $serviceName | Out-Null
    Start-Sleep -Seconds 2
}

$exePath = Join-Path $InstallDir "SmartCampus.Agent.exe"
New-Service -Name $serviceName -BinaryPathName "`"$exePath`"" -DisplayName "Smart Campus Monitor Agent" -StartupType Automatic
sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
Start-Service -Name $serviceName

Write-Host "Hoàn tất! Dịch vụ '$serviceName' đang chạy." -ForegroundColor Green

