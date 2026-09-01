# ServerSync 发布脚本
# 用法: powershell -File tools/publish.ps1
# 产物: dist/ServerSync-<版本>-win-x64/  目录 + 同名 .zip

$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root "dist"

# 0. 杀掉可能占着 dist 旧 exe 的旧进程（GenerateBundle 无法覆盖）
# 临时用 Continue：前面清理步骤不能因不存在而中止
$ErrorActionPreference = "Continue"
Write-Host "`n[0/4] 清理旧进程..."
Get-Process -Name ServerSync -ErrorAction SilentlyContinue | ForEach-Object {
    try { Stop-Process -Id $_.Id -Force; Write-Host "  已停止 PID=$($_.Id)" }
    catch { }
}
Start-Sleep -Seconds 1
Remove-Item "$outDir" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item "$zipPath" -Force -ErrorAction SilentlyContinue

# 之后真正失败的步骤（publish / 压缩）才要 Stop
$ErrorActionPreference = "Stop"

# 版本号从 csproj 读取
$csproj = Get-Content "$root\src\ServerSync.App\ServerSync.App.csproj" -Raw
if ($csproj -notmatch "<Version>([\d.]+)</Version>") { throw "csproj 缺少 <Version>" }
$version = $Matches[1]

$outDir = Join-Path $dist "ServerSync-$version-win-x64"
$zipPath = "$outDir.zip"

Write-Host "=== ServerSync $version 发布 ===" -ForegroundColor Cyan

# 1. publish（self-contained 单文件，目标机无需 .NET Runtime）
Write-Host "`n[1/4] dotnet publish (self-contained, single-file)..."
dotnet publish "$root\src\ServerSync.App\ServerSync.App.csproj" `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o $outDir
if ($LASTEXITCODE -ne 0) { throw "publish 失败" }

# 2. 拷贝 Mutagen runtime（规格 §3.1 分发策略：<app>/runtime/mutagen/）
Write-Host "`n[2/4] 拷贝 Mutagen runtime..."
$mutagenSrc = Join-Path $root "runtime\mutagen"
$mutagenDst = Join-Path $outDir "runtime\mutagen"
New-Item -ItemType Directory -Force -Path $mutagenDst | Out-Null
Copy-Item "$mutagenSrc\mutagen.exe" $mutagenDst -Force
Copy-Item "$mutagenSrc\mutagen-agents.tar.gz" $mutagenDst -Force

# 生成校验和（安装与升级时校验产物完整性）
$hash = (Get-FileHash "$mutagenDst\mutagen.exe" -Algorithm SHA256).Hash
"mutagen.exe SHA256 = $hash" | Set-Content "$mutagenDst\SHA256SUMS"

# 3. 打包
Write-Host "`n[3/4] 压缩..."
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path "$outDir\*" -DestinationPath $zipPath -CompressionLevel Optimal

# 4. 报告
Write-Host "`n[4/4] 产物清单:" -ForegroundColor Cyan
$total = 0
Get-ChildItem $outDir -File | ForEach-Object {
    $mb = [math]::Round($_.Length / 1MB, 1)
    $total += $_.Length
    "  {0,-28} {1,8:N1} MB" -f $_.Name, $mb | Write-Host
}
$totalMb = [math]::Round($total / 1MB, 1)
$zipMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
""
"  目录总计: $totalMb MB   zip: $zipMb MB"
""
"  输出: $zipPath"
""
"注意: 自建 Mutagen 产物（纯 MIT）替换 runtime\mutagen\ 后才可对外分发；"
"     当前内容为官方预编译版（含 SSPL），仅限内部开发联调使用。"
