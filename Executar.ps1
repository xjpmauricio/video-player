# Compila o TV Player (Release) e abre-o.
# Uso: duplo clique em "Executar.cmd" (ou: powershell -File Executar.ps1 [filme.mkv])

$ErrorActionPreference = 'Stop'
$root = if (Test-Path (Join-Path $PSScriptRoot 'TvPlayer.csproj')) { $PSScriptRoot } else { 'C:\Users\bluem\WORK\player\src' }
$exe  = Join-Path $root 'bin\Release\net8.0-windows\win-x64\TvPlayer.exe'

function Fail($msg) {
    Write-Host ""
    Write-Host $msg -ForegroundColor Red
    Read-Host "Carrega em Enter para fechar"
    exit 1
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Fail "Não encontrei o .NET SDK (dotnet). Instala o .NET 8 SDK."
}
if (-not (Test-Path (Join-Path $root 'tools\ffmpeg.exe'))) {
    Write-Host "Aviso: falta tools\ffmpeg.exe — o player funciona, mas não consegue transmitir para a TV." -ForegroundColor Yellow
}

# O executável fica bloqueado enquanto a app está aberta: fecha-a antes de compilar.
$running = Get-Process TvPlayer -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "A fechar o TV Player que está aberto..." -ForegroundColor DarkGray
    $running | ForEach-Object { $_.CloseMainWindow() | Out-Null }
    $running | Wait-Process -Timeout 6 -ErrorAction SilentlyContinue
    Get-Process TvPlayer -ErrorAction SilentlyContinue | Stop-Process -Force
}

Write-Host "A compilar o TV Player..." -ForegroundColor Cyan
Push-Location $root
try {
    dotnet build -c Release --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { Fail "A compilação falhou (ver erros acima)." }
}
finally { Pop-Location }

if (-not (Test-Path $exe)) { Fail "Não encontrei $exe" }

Write-Host "A abrir o TV Player..." -ForegroundColor Green
if ($args.Count -gt 0) { Start-Process $exe -ArgumentList ('"{0}"' -f $args[0]) }
else { Start-Process $exe }
