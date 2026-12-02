$ErrorActionPreference = "Stop"

# Ensure running ScreenFlow instances are closed
Get-Process ScreenFlow -ErrorAction SilentlyContinue | Stop-Process -Force

$env:PATH = [System.Environment]::GetEnvironmentVariable("Path","Machine") + ";" + [System.Environment]::GetEnvironmentVariable("Path","User")

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$distDir = Join-Path $root "dist"
$publishDir = Join-Path $distDir "publish"
$csproj = Join-Path $root "src\ScreenFlow.App\ScreenFlow.App.csproj"

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

Write-Host "1. Publishing Self-Contained .NET 8 app (win-x64)..." -ForegroundColor Cyan
dotnet publish $csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $publishDir

# Bundle ffmpeg.exe so the app works out-of-the-box on any PC
$ffmpegSrc = "C:\ffmpeg\bin\ffmpeg.exe"
if (Test-Path $ffmpegSrc) {
    Copy-Item $ffmpegSrc (Join-Path $publishDir "ffmpeg.exe") -Force
    Write-Host "Bundled ffmpeg.exe into publish folder." -ForegroundColor Green
} else {
    Write-Warning "C:\ffmpeg\bin\ffmpeg.exe not found! Portable/Setup will require ffmpeg in PATH."
}

Write-Host "2. Creating Portable ZIP..." -ForegroundColor Cyan
$zipPath = Join-Path $distDir "ScreenFlow_Portable_v1.8.7.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path "$publishDir\*" -DestinationPath $zipPath -CompressionLevel Optimal

Write-Host "3. Compiling Inno Setup Installer..." -ForegroundColor Cyan
$iscc = @("C:\Program Files (x86)\Inno Setup 6\ISCC.exe", "C:\Program Files\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($iscc) {
    & $iscc (Join-Path $root "installer\ScreenFlow.iss")
} else {
    Write-Warning "Inno Setup 6 ISCC.exe not found."
}

Write-Host "Done! Artifacts in $distDir" -ForegroundColor Green
Get-ChildItem $distDir -File | Select-Object Name, @{Name="SizeMB";Expression={[math]::Round($_.Length / 1MB, 2)}}
