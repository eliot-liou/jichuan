# 疾传 — 自包含单文件 exe 构建脚本
# 需要联网一次（下载 .NET 运行时包），产物可脱离本机运行时直接运行。

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

$env:DOTNET_CLI_HOME = Join-Path $root ".dotnet-home"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:DOTNET_NOLOGO = "1"

Write-Host "正在发布自包含单文件 exe（首次需下载运行时包，约 100MB）…"
dotnet publish src\Jichuan.App\Jichuan.App.csproj `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    --source https://api.nuget.org/v3/index.json `
    -o publish\selfcontained

Write-Host ""
Write-Host "完成。产物："
Get-ChildItem publish\selfcontained -File | Select-Object Name, @{n = "MB"; e = { [math]::Round($_.Length / 1MB, 2) } }
