# Build de Open Hotspot: compila la solucion completa en Release
# (Core + App WPF + CLI ohctl + servicio Windows + ohfilterctl de la
# fase 3 v0 + spikes de la fase 0). El driver ohfilter.sys no se
# compila aqui: es codigo C en driver\ohfilter\ (ver
# docs\FASE3-DRIVER-V0.md).
#
# Uso (desde la raiz del proyecto):
#   powershell -ExecutionPolicy Bypass -File .\build.ps1
#   powershell -ExecutionPolicy Bypass -File .\build.ps1 -Test
#
# Sin argumentos compila como siempre (mismo flujo y misma rapidez).
# Con -Test, tras compilar corre ademas las 3 suites de tests
# (Nat/Dhcp/Upnp, ejecutables de consola: exit 0 = todo pasa,
# exit 1 = algo fallo; ya estan compiladas por la solucion, asi que
# van con --no-build) y sale con codigo 1 si alguna suite falla.
# Es el mismo chequeo que hace CI en .github/workflows/build-test.yml
# (auditoria 2026-12-28, B-10).
#
# Nota: texto sin acentos a proposito, para que Windows PowerShell 5.1
# lo lea bien sea cual sea la codificacion del archivo.

param(
    [switch]$Test
)

$ErrorActionPreference = 'Stop'
$raiz = Split-Path -Parent $MyInvocation.MyCommand.Path
$solucion = Join-Path $raiz 'OpenHotspot.sln'
$tfm = 'net10.0-windows10.0.19041.0'

Write-Host '=== Open Hotspot - build (fase 2: servicio + app/CLI por IPC) ==='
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
$servicio = Join-Path $raiz "src\OpenHotspot.Service\bin\Release\$tfm\OpenHotspot.Service.exe"
$filterctl = Join-Path $raiz "src\OpenHotspot.FilterCtl\bin\Release\$tfm\ohfilterctl.exe"

foreach ($exe in @($app, $cli, $servicio, $filterctl)) {
    if (-not (Test-Path $exe)) {
        Write-Host "ERROR: la compilacion dijo OK pero no aparece $exe"
        exit 1
    }
}

Write-Host ''
Write-Host 'Compilacion correcta.'
Write-Host "App (WPF) : $app"
Write-Host "CLI       : $cli"
Write-Host "Servicio  : $servicio"
Write-Host "ohfilterctl: $filterctl (prueba del driver fase 3 v0; ver docs\FASE3-DRIVER-V0.md)"
Write-Host ''

if ($Test) {
    $suites = @(
        'tests\OpenHotspot.Nat.Tests\OpenHotspot.Nat.Tests.csproj',
        'tests\OpenHotspot.Dhcp.Tests\OpenHotspot.Dhcp.Tests.csproj',
        'tests\OpenHotspot.Upnp.Tests\OpenHotspot.Upnp.Tests.csproj'
    )
    $fallos = @()
    foreach ($suite in $suites) {
        $nombre = [IO.Path]::GetFileNameWithoutExtension($suite)
        Write-Host "=== Tests: $nombre ==="
        dotnet run --project (Join-Path $raiz $suite) -c Release --no-build
        if ($LASTEXITCODE -ne 0) { $fallos += $nombre }
        Write-Host ''
    }
    if ($fallos.Count -gt 0) {
        Write-Host "ERROR: suites falladas: $($fallos -join ', ')"
        Write-Host 'La compilacion fue correcta, pero no instales/pruebes'
        Write-Host 'esta version hasta ver por que fallan los tests.'
        exit 1
    }
    Write-Host 'Las 3 suites de tests pasaron.'
    Write-Host ''
} else {
    Write-Host 'Tests (opcional): .\build.ps1 -Test corre las suites Nat/Dhcp/Upnp.'
    Write-Host ''
}
Write-Host 'Para probar la fase 2 (servicio + app/CLI por IPC):'
Write-Host '  1. Instala el servicio (PowerShell como administrador, desde la raiz):'
Write-Host '       powershell -ExecutionPolicy Bypass -File .\scripts\instalar-servicio.ps1'
Write-Host '     (si te llego como .ps1.txt, renombralo quitando el .txt). Es idempotente.'
Write-Host '     Publica los binarios en %ProgramFiles%\OpenHotspot\Service con DACL'
Write-Host '     de administradores y registra tu usuario como propietario: el servicio'
Write-Host '     LocalSystem ya no apunta al arbol del proyecto. Tras recompilar,'
Write-Host '     repite el script para publicar la nueva version.'
Write-Host '  2. Verifica sin administrador: sc.exe query OpenHotspot (RUNNING) y'
Write-Host "       & `"$cli`" status   (debe decir Modo: servicio... por IPC)"
Write-Host '  3. La app ya no pide administrador: con el servicio en marcha lo'
Write-Host '     controla por IPC y cerrarla no apaga el hotspot; sin servicio,'
Write-Host '     explica como instalarlo u ofrece el modo directo como administrador.'
Write-Host '     ohctl hace lo mismo por consola.'
Write-Host '  4. Depuracion sin instalar: ejecuta el servicio con --console'
Write-Host '     (consola de administrador si vas a arrancar el hotspot).'
Write-Host "       & `"$servicio`" --console"
Write-Host '  5. Para desinstalar el servicio (administrador; no borra ajustes/logs):'
Write-Host '       powershell -ExecutionPolicy Bypass -File .\scripts\desinstalar-servicio.ps1'
Write-Host '     O a mano: sc.exe stop OpenHotspot; sc.exe delete OpenHotspot'
Write-Host ''
Write-Host 'Guia completa de la fase 2 (instalacion y prueba paso a paso): docs\FASE2.md'
Write-Host 'Detalle tecnico del servicio/IPC: docs\FASE2-BLOQUE1.md'
Write-Host 'Modo red propia experimental (WinNAT + DHCP/DNS propios): docs\FASE-RED-PROPIA.md'
