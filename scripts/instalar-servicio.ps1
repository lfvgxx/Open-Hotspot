# Instala (o actualiza) el servicio Windows de Open Hotspot.
#
# Uso (PowerShell como administrador, desde la raiz del proyecto):
#   powershell -ExecutionPolicy Bypass -File .\scripts\instalar-servicio.ps1
#
# Opcional: -RutaExe "C:\ruta\OpenHotspot.Service.exe" si el exe no esta
# en la ruta habitual de build (src\OpenHotspot.Service\bin\Release\...).
#
# Es idempotente: si el servicio ya existe apuntando al mismo exe, solo
# se asegura de que este en automatico y en marcha; si apunta a otra
# ruta, lo para, actualiza la ruta y lo vuelve a arrancar. No toca los
# ajustes ni los logs de %ProgramData%\OpenHotspot.
#
# Nota: texto sin acentos a proposito, para que Windows PowerShell 5.1
# lo lea bien sea cual sea la codificacion del archivo. Si este script
# te llego como instalar-servicio.ps1.txt, renombralo quitando el .txt.

param(
    [string]$RutaExe
)

$ErrorActionPreference = 'Stop'
$nombreServicio = 'OpenHotspot'
$nombreVisible = 'Open Hotspot'
$descripcion = 'Punto de acceso Wi-Fi de Open Hotspot.'

function Salir-ConError([string]$mensaje) {
    Write-Host ''
    Write-Host "ERROR: $mensaje"
    exit 1
}

# --- Comprobar administrador -------------------------------------------------
$identidad = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identidad)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Salir-ConError ('este script necesita PowerShell como administrador. ' +
        'Cierra esta consola, abre PowerShell con "Ejecutar como administrador" y repite el comando.')
}

# --- Localizar el exe del servicio -------------------------------------------
if (-not $RutaExe) {
    $raiz = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
    $RutaExe = Join-Path $raiz 'src\OpenHotspot.Service\bin\Release\net10.0-windows10.0.19041.0\OpenHotspot.Service.exe'
}
if (-not (Test-Path $RutaExe)) {
    Salir-ConError ("no existe el exe del servicio en:`n  $RutaExe`n" +
        'Compila primero con build.ps1 desde la raiz del proyecto ' +
        '(powershell -ExecutionPolicy Bypass -File .\build.ps1) y repite la instalacion.')
}
$RutaExe = (Resolve-Path $RutaExe).Path

Write-Host '=== Open Hotspot - instalar servicio ==='
Write-Host "Exe del servicio: $RutaExe"
Write-Host ''

# --- Estado actual ------------------------------------------------------------
$servicio = Get-Service -Name $nombreServicio -ErrorAction SilentlyContinue

if ($servicio) {
    # Ruta actual registrada (sc.exe qc: linea BINARY_PATH_NAME).
    $qc = & sc.exe qc $nombreServicio
    $lineaBin = $qc | Where-Object { $_ -match 'BINARY_PATH_NAME' } | Select-Object -First 1
    $rutaActual = ''
    if ($lineaBin -match ':\s*"?(.+?)"?\s*$') { $rutaActual = $Matches[1].Trim() }

    if ($rutaActual -ieq $RutaExe) {
        Write-Host "El servicio ya existe y apunta a este exe."
    } else {
        Write-Host "El servicio ya existe pero apunta a otra ruta:"
        Write-Host "  Actual: $rutaActual"
        Write-Host "  Nueva : $RutaExe"
        if ($servicio.Status -ne 'Stopped') {
            Write-Host 'Parando el servicio para actualizar la ruta (esto detiene el hotspot si estaba activo)...'
            & sc.exe stop $nombreServicio | Out-Null
            try { $servicio.WaitForStatus('Stopped', '00:01:00') } catch { }
            $servicio.Refresh()
            if ($servicio.Status -ne 'Stopped') {
                Salir-ConError 'el servicio no se paro en 60 segundos; no se ha cambiado nada. Revisa el log en %ProgramData%\OpenHotspot\logs.'
            }
        }
        & sc.exe config $nombreServicio binPath= "`"$RutaExe`"" | Out-Null
        if ($LASTEXITCODE -ne 0) { Salir-ConError "sc.exe config fallo (codigo $LASTEXITCODE)." }
        Write-Host 'Ruta actualizada.'
    }

    # Asegurar arranque automatico y descripcion (idempotente).
    & sc.exe config $nombreServicio start= auto DisplayName= $nombreVisible | Out-Null
    if ($LASTEXITCODE -ne 0) { Salir-ConError "sc.exe config fallo (codigo $LASTEXITCODE)." }
    & sc.exe description $nombreServicio $descripcion | Out-Null
} else {
    Write-Host 'Creando el servicio (LocalSystem, arranque automatico)...'
    & sc.exe create $nombreServicio binPath= "`"$RutaExe`"" start= auto DisplayName= $nombreVisible
    if ($LASTEXITCODE -ne 0) {
        Salir-ConError ("sc.exe create fallo (codigo $LASTEXITCODE). " +
            'Si dice que el servicio ya existe pero esta marcado para borrado, cierra services.msc y reinicia Windows antes de reintentar.')
    }
    & sc.exe description $nombreServicio $descripcion | Out-Null
    $servicio = Get-Service -Name $nombreServicio -ErrorAction SilentlyContinue
    if (-not $servicio) { Salir-ConError 'el servicio se creo pero no aparece; compruebalo con sc.exe query OpenHotspot.' }
}

# --- Arrancar y verificar ------------------------------------------------------
$servicio.Refresh()
if ($servicio.Status -eq 'Running') {
    Write-Host 'El servicio ya estaba en marcha.'
} else {
    Write-Host 'Arrancando el servicio...'
    & sc.exe start $nombreServicio | Out-Null
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 1056) {
        Salir-ConError ("sc.exe start fallo (codigo $LASTEXITCODE). " +
            'Revisa el log en %ProgramData%\OpenHotspot\logs y que el exe siga en la ruta de arriba.')
    }
    try { $servicio.WaitForStatus('Running', '00:00:30') } catch { }
    $servicio.Refresh()
    if ($servicio.Status -ne 'Running') {
        Salir-ConError ("el servicio no llego a RUNNING en 30 segundos (estado: $($servicio.Status)). " +
            'Compruebalo con sc.exe query OpenHotspot y revisa %ProgramData%\OpenHotspot\logs.')
    }
}

Write-Host ''
Write-Host 'Servicio instalado y en marcha: OpenHotspot (Open Hotspot), automatico.'
Write-Host 'Verificalo sin administrador con:'
Write-Host '  sc.exe query OpenHotspot'
Write-Host '  .\src\OpenHotspot.Cli\bin\Release\net10.0-windows10.0.19041.0\ohctl.exe status'
Write-Host 'La app ya no pide administrador: controla el servicio por IPC.'
Write-Host 'Guia completa de la fase 2: docs\FASE2.md'
exit 0
