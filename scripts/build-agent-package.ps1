<#
.SYNOPSIS
    Đóng gói SmartCampus.Agent thành file thực thi đơn độc lập (self-contained single-file)
    để triển khai hàng loạt sang các máy chủ/máy trạm mà KHÔNG cần mã nguồn hay .NET SDK/Runtime.
.EXAMPLE
    .\scripts\build-agent-package.ps1
.EXAMPLE
    .\scripts\build-agent-package.ps1 -Runtime linux-x64 -OutputDir .\publish\agent-linux
#>
param(
    [ValidateSet("win-x64", "win-arm64", "linux-x64", "linux-arm64")]
    [string]$Runtime = "win-x64",
    [string]$OutputDir = "",
    [switch]$FrameworkDependent,
    [switch]$SkipWebStage
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$agentProj = Join-Path $repoRoot "src\SmartCampus.Agent\SmartCampus.Agent.csproj"

if (-not (Test-Path $agentProj)) {
    throw "Không tìm thấy dự án SmartCampus.Agent tại '$agentProj'."
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "publish\agent-$Runtime"
}

if (Test-Path $OutputDir) {
    Remove-Item -Path $OutputDir -Recurse -Force
}
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$selfContainedVal = if ($FrameworkDependent) { "false" } else { "true" }
Write-Host "1. Đóng gói SmartCampus.Agent ($Runtime, self-contained=$selfContainedVal, single-file=true)..." -ForegroundColor Cyan

dotnet publish $agentProj `
    -c Release `
    -r $Runtime `
    --self-contained $selfContainedVal `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $OutputDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish thất bại (mã lỗi $LASTEXITCODE)."
}

# Remove dev appsettings files so operator never ships hardcoded dev key by mistake
Get-ChildItem -Path $OutputDir -Filter "appsettings*.json" -ErrorAction SilentlyContinue | Remove-Item -Force

Write-Host "2. Sao chép kịch bản cài đặt vào gói triển khai..." -ForegroundColor Cyan
if ($Runtime -like "win-*") {
    Copy-Item -Path (Join-Path $PSScriptRoot "install-agent.ps1") -Destination $OutputDir -Force
    Copy-Item -Path (Join-Path $PSScriptRoot "uninstall-agent.ps1") -Destination $OutputDir -Force

    if ($Runtime -eq "win-x64" -and -not $SkipWebStage) {
        $webTemplateDir = Join-Path $repoRoot "src\SmartCampus.Web\App_Data\agent-templates"
        New-Item -ItemType Directory -Path $webTemplateDir -Force | Out-Null
        $stagedPath = Join-Path $webTemplateDir "SmartCampus.Agent.win-x64.exe"
        Copy-Item -Path (Join-Path $OutputDir "SmartCampus.Agent.exe") -Destination $stagedPath -Force
        Write-Host "   Đã đồng bộ gói mẫu cho Web 1-click download: $stagedPath" -ForegroundColor Green
    }

    $readmeText = @"
SMART CAMPUS MONITOR AGENT — GOI CAI DAT DOC LAP ($Runtime)
============================================================
May dich KHONG can cai .NET SDK / .NET Runtime va KHONG can ma nguon.

1. Sao chep toan bo thu muc nay sang may chu / may tram Windows can giam sat.
2. Mo PowerShell voi quyen Administrator tai thu muc nay va chay:

   .\install-agent.ps1 -ServerUrl "http://<IP-MAY-CHU-WEB>:5080" -ApiKey "<API-KEY-CAP-TU-WEB>"

   (Tuy chon chi dinh dich vu Windows can giam sat:)
   .\install-agent.ps1 -ServerUrl "http://10.10.1.10:5080" -ApiKey "scm_xxx" -MonitoredServices @("MSSQLSERVER","W3SVC") -IntervalSeconds 20

3. Go bo dich vu khi khong su dung:
   .\uninstall-agent.ps1
"@
    [System.IO.File]::WriteAllText((Join-Path $OutputDir "DEPLOY-AGENT.txt"), $readmeText, [System.Text.UTF8Encoding]::new($false))
}
else {
    $linuxUnit = @"
[Unit]
Description=Smart Campus Monitor Agent
After=network-online.target
Wants=network-online.target

[Service]
Type=notify
WorkingDirectory=/opt/smartcampus-agent
ExecStart=/opt/smartcampus-agent/SmartCampus.Agent
Restart=always
RestartSec=10

[Install]
WantedBy=multi-user.target
"@
    [System.IO.File]::WriteAllText((Join-Path $OutputDir "smartcampus-agent.service"), ($linuxUnit -replace "`r`n", "`n"), [System.Text.UTF8Encoding]::new($false))

    $linuxSh = @'
#!/usr/bin/env bash
set -euo pipefail

SERVER_URL="${1:?Usage: sudo ./install-agent-linux.sh <SERVER_URL> <API_KEY> [INTERVAL_SEC]}"
API_KEY="${2:?Usage: sudo ./install-agent-linux.sh <SERVER_URL> <API_KEY> [INTERVAL_SEC]}"
INTERVAL="${3:-20}"
INSTALL_DIR="/opt/smartcampus-agent"

mkdir -p "$INSTALL_DIR"
cp -f ./SmartCampus.Agent "$INSTALL_DIR/SmartCampus.Agent"
chmod +x "$INSTALL_DIR/SmartCampus.Agent"

cat > "$INSTALL_DIR/appsettings.json" <<EOF
{
  "Logging": { "LogLevel": { "Default": "Information" } },
  "SmartCampusAgent": {
    "ServerUrl": "${SERVER_URL}",
    "ApiKey": "${API_KEY}",
    "IntervalSeconds": ${INTERVAL},
    "MonitoredServices": ["ssh", "nginx"]
  }
}
EOF

cp -f ./smartcampus-agent.service /etc/systemd/system/smartcampus-agent.service
systemctl daemon-reload
systemctl enable --now smartcampus-agent
systemctl status smartcampus-agent --no-pager
'@
    [System.IO.File]::WriteAllText((Join-Path $OutputDir "install-agent-linux.sh"), ($linuxSh -replace "`r`n", "`n"), [System.Text.UTF8Encoding]::new($false))
}

$files = Get-ChildItem -Path $OutputDir -File
Write-Host ""
Write-Host "Hoàn tất đóng gói SmartCampus.Agent tại: $OutputDir" -ForegroundColor Green
foreach ($f in $files) {
    $mb = [math]::Round($f.Length / 1MB, 2)
    Write-Host ("  - {0} ({1} MB)" -f $f.Name, $mb) -ForegroundColor Gray
}
