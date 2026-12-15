<#
.SYNOPSIS
    Cài đặt SmartCampus.Agent làm Windows Service chạy nền trên máy đích (KHÔNG cần mã nguồn hay .NET SDK).
.DESCRIPTION
    Mặc định kịch bản tìm file thực thi độc lập SmartCampus.Agent.exe nằm cùng thư mục (hoặc qua -BinaryPath)
    được tạo sẵn từ lệnh .\scripts\build-agent-package.ps1 trên máy quản trị.
    Nếu chạy trực tiếp từ thư mục mã nguồn dev có .NET SDK, có thể bật thêm cờ -FromSource.
.EXAMPLE
    .\install-agent.ps1 -ServerUrl "http://10.10.1.10:5080" -ApiKey "scm_xxx"
.EXAMPLE
    .\install-agent.ps1 -ServerUrl "http://10.10.1.10:5080" -ApiKey "scm_xxx" -MonitoredServices @("MSSQLSERVER","W3SVC") -IntervalSeconds 15
#>
param(
    [Parameter(Mandatory = $true)][string]$ServerUrl,
    [Parameter(Mandatory = $true)][string]$ApiKey,
    [string]$InstallDir = "C:\Program Files\SmartCampusAgent",
    [int]$IntervalSeconds = 20,
    [string[]]$MonitoredServices = @("MSSQLSERVER"),
    [string]$BinaryPath = "",
    [switch]$FromSource
)

$ErrorActionPreference = "Stop"
$serviceName = "SmartCampusMonitorAgent"

# Kiểm tra quyền Administrator
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Vui lòng chạy PowerShell bằng quyền Administrator (Run as Administrator) để cài đặt Windows Service."
}

# Dừng service cũ trước khi ghi đè file thực thi
if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
    Write-Host "0. Dừng dịch vụ '$serviceName' hiện có..." -ForegroundColor Yellow
    Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
    sc.exe delete $serviceName | Out-Null
    Start-Sleep -Seconds 2
}

if (-not (Test-Path $InstallDir)) {
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
}

if ($FromSource) {
    $agentProj = Join-Path $PSScriptRoot "..\src\SmartCampus.Agent\SmartCampus.Agent.csproj"
    if (-not (Test-Path $agentProj)) {
        throw "Không tìm thấy mã nguồn '$agentProj'. Hãy bỏ cờ -FromSource và dùng gói SmartCampus.Agent.exe đóng gói sẵn."
    }
    Write-Host "1. Build & Publish SmartCampus.Agent (win-x64, single-file) từ mã nguồn..." -ForegroundColor Cyan
    dotnet publish $agentProj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $InstallDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish thất bại." }
}
else {
    if ([string]::IsNullOrWhiteSpace($BinaryPath)) {
        $BinaryPath = Join-Path $PSScriptRoot "SmartCampus.Agent.exe"
    }
    if (-not (Test-Path $BinaryPath)) {
        throw "Không tìm thấy file thực thi '$BinaryPath'. Hãy chạy '.\scripts\build-agent-package.ps1' trên máy quản trị để đóng gói SmartCampus.Agent.exe rồi copy toàn bộ thư mục gói sang máy này."
    }

    Write-Host "1. Sao chép file thực thi độc lập vào '$InstallDir'..." -ForegroundColor Cyan
    $sourceDir = Split-Path -Parent (Resolve-Path $BinaryPath)
    $destExe = Join-Path $InstallDir "SmartCampus.Agent.exe"
    if ((Resolve-Path $BinaryPath).Path -ne $destExe) {
        Copy-Item -Path $BinaryPath -Destination $destExe -Force
        # Hỗ trợ trường hợp gói được đóng gói dạng -FrameworkDependent có kèm .dll/.runtimeconfig.json
        Get-ChildItem -Path $sourceDir -File | Where-Object {
            $_.Name -like "SmartCampus.*" -and $_.Extension -in @(".dll", ".json") -and $_.Name -notlike "appsettings*"
        } | ForEach-Object {
            Copy-Item -Path $_.FullName -Destination (Join-Path $InstallDir $_.Name) -Force
        }
    }
}

Write-Host "2. Ghi cấu hình appsettings.json (UTF-8)..." -ForegroundColor Cyan
$cleanServices = @($MonitoredServices | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
$cfg = @{
    Logging = @{
        LogLevel = @{
            Default = "Information"
        }
    }
    SmartCampusAgent = @{
        ServerUrl = $ServerUrl.TrimEnd("/")
        ApiKey = $ApiKey.Trim()
        IntervalSeconds = [math]::Max(5, $IntervalSeconds)
        MonitoredServices = $cleanServices
    }
} | ConvertTo-Json -Depth 4

$cfgPath = Join-Path $InstallDir "appsettings.json"
[System.IO.File]::WriteAllText($cfgPath, $cfg, [System.Text.UTF8Encoding]::new($false))

Write-Host "3. Đăng ký Windows Service '$serviceName' (tự khởi động & tự khôi phục khi lỗi)..." -ForegroundColor Cyan
$exePath = Join-Path $InstallDir "SmartCampus.Agent.exe"
New-Service `
    -Name $serviceName `
    -BinaryPathName "`"$exePath`"" `
    -DisplayName "Smart Campus Monitor Agent" `
    -Description "Thu thập CPU, RAM, từng phân vùng ổ đĩa, lưu lượng NIC và trạng thái dịch vụ gửi về Smart Campus Monitor." `
    -StartupType Automatic | Out-Null

sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
Start-Service -Name $serviceName
Start-Sleep -Seconds 2

$svc = Get-Service -Name $serviceName
Write-Host "4. Trạng thái dịch vụ: $($svc.Status)" -ForegroundColor Green
Write-Host "   Thư mục cài đặt : $InstallDir" -ForegroundColor Gray
Write-Host "   Máy chủ NOC     : $($ServerUrl.TrimEnd('/'))" -ForegroundColor Gray
Write-Host "   Chu kỳ gửi mẫu  : $([math]::Max(5, $IntervalSeconds)) giây" -ForegroundColor Gray
