# Build de Open Hotspot: compila la solucion completa en Release
# (Core + App WPF + CLI ohctl + spikes de la fase 0).
#
# Uso (desde la raiz del proyecto):
#   powershell -ExecutionPolicy Bypass -File .\build.ps1
#
# Nota: texto sin acentos a proposito, para que Windows PowerShell 5.1
# lo lea bien sea cual sea la codificacion del archivo.

$ErrorActionPreference = 'Stop'
$raiz = Split-Path -Parent $MyInvocation.MyCommand.Path
$solucion = Join-Path $raiz 'OpenHotspot.sln'
$tfm = 'net10.0-windows10.0.19041.0'

Write-Host '=== Open Hotspot - build (fase 1 MVP) ==='
Write-Host ''

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Host 'ERROR: no se encontro "dotnet" en el PATH.'
    Write-Host 'Instala el SDK de .NET 10 desde:'
    Write-Host '  https://dotnet.microsoft.com/download'
    Write-Host 'Despues cierra y abre PowerShell, y vuelve a ejecutar este script.'
    exit 1
}

Write-Host 'SDKs de .NET instalados:'
$sdks = dotnet --list-sdks
$sdks | ForEach-Object { Write-Host "  $_" }
Write-Host ''

$hayNet10 = $false
foreach ($linea in $sdks) {
    if ($linea -match '^10\.') { $hayNet10 = $true }
}
if (-not $hayNet10) {
    Write-Host 'ERROR: se necesita el SDK de .NET 10 (los proyectos apuntan a net10.0).'
    Write-Host 'Descargalo desde https://dotnet.microsoft.com/download'
    exit 1
}

if (-not (Test-Path $solucion)) {
    Write-Host "ERROR: no existe $solucion"
    exit 1
}

Write-Host 'Compilando la solucion en Release (x64)...'
Write-Host ''

dotnet build $solucion -c Release
if ($LASTEXITCODE -ne 0) {
    Write-Host ''
    Write-Host 'ERROR: la compilacion fallo. Copia la salida completa de arriba'
    Write-Host 'y pasala para diagnosticarla (sobre todo las lineas con "error").'
    exit $LASTEXITCODE
}

$app = Join-Path $raiz "src\OpenHotspot.App\bin\Release\$tfm\OpenHotspot.exe"
$cli = Join-Path $raiz "src\OpenHotspot.Cli\bin\Release\$tfm\ohctl.exe"

Write-Host ''
Write-Host 'Compilacion correcta.'
Write-Host "App (WPF) : $app"
Write-Host "CLI       : $cli"
Write-Host ''
Write-Host 'Para probar el MVP:'
Write-Host '  1. Ejecuta la app; pedira permisos de administrador (UAC), aceptalos.'
Write-Host '  2. Elige SSID, clave y la conexion a compartir, y pulsa Iniciar.'
Write-Host '  3. Conecta el movil a tu SSID y comprueba que navega.'
Write-Host '  4. Deten el hotspot desde la app antes de cerrarla.'
Write-Host ''
Write-Host 'Guia completa: docs\FASE1.md'
