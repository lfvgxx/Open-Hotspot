# Desinstala el servicio Windows de Open Hotspot.
#
# Uso (PowerShell como administrador, desde la raiz del proyecto):
#   powershell -ExecutionPolicy Bypass -File .\scripts\desinstalar-servicio.ps1
#
# Es idempotente: si el servicio no existe, lo dice y termina bien.
# Orden seguro: primero para el servicio (lo que detiene el hotspot
# limpiamente: ICS off, AP off, historial guardado) y despues lo borra.
# NO borra ajustes ni logs: %ProgramData%\OpenHotspot queda intacto,
# asi que al reinstalar recuperas SSID, clave e historial de clientes.
#
# Nota: texto sin acentos a proposito, para que Windows PowerShell 5.1
# lo lea bien sea cual sea la codificacion del archivo. Si este script
# te llego como desinstalar-servicio.ps1.txt, renombralo quitando el .txt.

param(
    # Borra tambien la copia publicada en %ProgramFiles%\OpenHotspot.
    [switch]$QuitarArchivos
)

$ErrorActionPreference = 'Stop'
$nombreServicio = 'OpenHotspot'
$sc = Join-Path $env:SystemRoot 'System32\sc.exe'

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

Write-Host '=== Open Hotspot - desinstalar servicio ==='
Write-Host ''

$servicio = Get-Service -Name $nombreServicio -ErrorAction SilentlyContinue
if (-not $servicio) {
    Write-Host 'El servicio OpenHotspot no esta instalado; no hay nada que desinstalar.'
    Write-Host 'Los ajustes y logs de %ProgramData%\OpenHotspot no se han tocado.'
    exit 0
}

# --- Parar primero (detiene el hotspot limpiamente) ---------------------------
if ($servicio.Status -ne 'Stopped') {
    Write-Host 'Parando el servicio (esto detiene el hotspot si estaba activo, de forma limpia)...'
    & $sc stop $nombreServicio | Out-Null
    if ($LASTEXITCODE -ne 0) {
        Salir-ConError "sc.exe stop fallo (codigo $LASTEXITCODE); no se ha borrado nada."
    }
    try { $servicio.WaitForStatus('Stopped', '00:01:00') } catch { }
    $servicio.Refresh()
    if ($servicio.Status -ne 'Stopped') {
        Salir-ConError ("el servicio no se paro en 60 segundos (estado: $($servicio.Status)); " +
            'no se ha borrado nada. Revisa el log en %ProgramData%\OpenHotspot\logs.')
    }
    Write-Host 'Servicio parado y hotspot detenido.'
} else {
    Write-Host 'El servicio ya estaba parado.'
}

# --- Borrar el servicio ---------------------------------------------------------
Write-Host 'Borrando el servicio...'
& $sc delete $nombreServicio | Out-Null
if ($LASTEXITCODE -ne 0) {
    Salir-ConError "sc.exe delete fallo (codigo $LASTEXITCODE)."
}

$queda = Get-Service -Name $nombreServicio -ErrorAction SilentlyContinue
Write-Host ''
if ($queda) {
    Write-Host 'El servicio quedo marcado para borrado: desaparecera cuando se cierren'
    Write-Host 'las consolas que lo tienen abierto (p. ej. services.msc) o al reiniciar Windows.'
    Write-Host 'No lo reinstales hasta que sc.exe query OpenHotspot diga que no existe (error 1060).'
} else {
    Write-Host 'Servicio desinstalado: OpenHotspot ya no existe.'
}
if ($QuitarArchivos) {
    $carpeta = Join-Path $env:ProgramFiles 'OpenHotspot'
    if (Test-Path $carpeta) {
        Remove-Item -Path $carpeta -Recurse -Force
        Write-Host "Archivos de $carpeta borrados."
    }
} else {
    Write-Host 'La copia de %ProgramFiles%\OpenHotspot queda en disco (usa -QuitarArchivos para borrarla).'
}
Write-Host 'No se han borrado los ajustes ni los logs: siguen en %ProgramData%\OpenHotspot.'
Write-Host 'La app y ohctl ofreceran el modo directo como administrador hasta que'
Write-Host 'reinstales el servicio (scripts\instalar-servicio.ps1 o docs\FASE2.md).'
exit 0
