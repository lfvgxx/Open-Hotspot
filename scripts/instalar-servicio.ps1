# Instala (o actualiza) el servicio Windows de Open Hotspot.
#
# Uso (PowerShell como administrador, desde la raiz del proyecto):
#   powershell -ExecutionPolicy Bypass -File .\scripts\instalar-servicio.ps1
#
# Seguridad (auditoria 2026-12-28, A-01/A-02/A-05): el servicio corre
# como LocalSystem, asi que NO apunta ya al arbol del proyecto (escribible
# por el usuario: cualquier proceso de ese usuario podria reemplazar el
# exe y ejecutarse como SYSTEM al reiniciar el servicio). Este script:
#   1. Copia la salida de build a %ProgramFiles%\OpenHotspot\Service,
#      verifica el hash SHA-256 de cada archivo copiado y deja la carpeta
#      con DACL protegida (SYSTEM/Administradores control total, Usuarios
#      solo lectura/ejecucion: nadie sin elevar puede tocar los binarios).
#   2. Registra el SID del usuario que instala como propietario en
#      %ProgramData%\OpenHotspot\owner-sid.txt y deja la carpeta de datos
#      con DACL protegida (SYSTEM/Administradores/propietario). Ese
#      usuario controla el servicio por IPC sin elevar; otros usuarios
#      interactivos locales, no.
#   3. Registra el servicio apuntando a ProgramFiles y le pone una DACL
#      de servicio restrictiva (sc.exe sdset): SYSTEM/Administradores
#      todo, usuarios interactivos solo consultar estado/configuracion.
#   4. Usa rutas absolutas de System32 para sc.exe.
#
# Opcional: -RutaExe "C:\ruta\OpenHotspot.Service.exe" si el exe de origen
# no esta en la ruta habitual de build. El destino sigue siendo
# ProgramFiles; se rechazan origenes UNC/de red.
#
# Es idempotente. Para volver atras: desinstalar-servicio.ps1 (con
# -QuitarArchivos borra tambien la copia de ProgramFiles); los ajustes y
# logs de %ProgramData%\OpenHotspot no se tocan nunca.
#
# Nota: texto sin acentos a proposito, para que Windows PowerShell 5.1
# lo lea bien sea cual sea la codificacion del archivo.

param(
    [string]$RutaExe
)

$ErrorActionPreference = 'Stop'
$nombreServicio = 'OpenHotspot'
$nombreVisible = 'Open Hotspot'
$descripcion = 'Punto de acceso Wi-Fi de Open Hotspot.'
$sc = Join-Path $env:SystemRoot 'System32\sc.exe'
$carpetaDestino = Join-Path $env:ProgramFiles 'OpenHotspot\Service'
$exeDestino = Join-Path $carpetaDestino 'OpenHotspot.Service.exe'
$carpetaDatos = Join-Path $env:ProgramData 'OpenHotspot'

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
$sidPropietario = $identidad.User.Value

# --- Localizar el exe de origen ----------------------------------------------
if (-not $RutaExe) {
    $raiz = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
    $RutaExe = Join-Path $raiz 'src\OpenHotspot.Service\bin\Release\net10.0-windows10.0.19041.0\OpenHotspot.Service.exe'
}
if ($RutaExe -match '^(\\\\|//)') {
    Salir-ConError 'la ruta de origen no puede ser UNC/de red: compila en local y pasa esa ruta.'
}
if (-not (Test-Path $RutaExe)) {
    Salir-ConError ("no existe el exe del servicio en:`n  $RutaExe`n" +
        'Compila primero con build.ps1 desde la raiz del proyecto ' +
        '(powershell -ExecutionPolicy Bypass -File .\build.ps1) y repite la instalacion.')
}
$RutaExe = (Resolve-Path $RutaExe).Path
if ((Split-Path -Leaf $RutaExe) -ne 'OpenHotspot.Service.exe') {
    Salir-ConError "el exe de origen debe llamarse OpenHotspot.Service.exe: $RutaExe"
}
$carpetaOrigen = Split-Path -Parent $RutaExe

Write-Host '=== Open Hotspot - instalar servicio ==='
Write-Host "Exe de origen : $RutaExe"
Write-Host "Destino       : $exeDestino"
Write-Host "Propietario   : $($identidad.Name) ($sidPropietario)"
Write-Host ''

# --- Parar el servicio si corre (para poder reemplazar binarios) -------------
$servicio = Get-Service -Name $nombreServicio -ErrorAction SilentlyContinue
if ($servicio -and $servicio.Status -ne 'Stopped') {
    Write-Host 'Parando el servicio para actualizar los binarios (esto detiene el hotspot si estaba activo)...'
    & $sc stop $nombreServicio | Out-Null
    try { $servicio.WaitForStatus('Stopped', '00:01:00') } catch { }
    $servicio.Refresh()
    if ($servicio.Status -ne 'Stopped') {
        Salir-ConError 'el servicio no se paro en 60 segundos; no se ha cambiado nada. Revisa el log en %ProgramData%\OpenHotspot\logs.'
    }
}

# --- Publicar en ProgramFiles con DACL protegida ------------------------------
if (-not (Test-Path $carpetaDestino)) {
    New-Item -ItemType Directory -Path $carpetaDestino -Force | Out-Null
}
$archivos = @(Get-ChildItem -Path $carpetaOrigen -File)
if ($archivos.Count -eq 0) {
    Salir-ConError "la carpeta de origen esta vacia: $carpetaOrigen"
}
foreach ($archivo in $archivos) {
    $destino = Join-Path $carpetaDestino $archivo.Name
    Copy-Item -Path $archivo.FullName -Destination $destino -Force
    $hashOrigen = (Get-FileHash -Path $archivo.FullName -Algorithm SHA256).Hash
    $hashDestino = (Get-FileHash -Path $destino -Algorithm SHA256).Hash
    if ($hashOrigen -ne $hashDestino) {
        Salir-ConError "el hash de $($archivo.Name) no coincide tras copiar a ProgramFiles; instalacion abortada."
    }
}
Write-Host "Binarios publicados en $carpetaDestino ($($archivos.Count) archivos, hashes verificados)."

# DACL protegida: SYSTEM y Administradores control total; Usuarios solo
# lectura/ejecucion. Sin herencia: nadie sin elevar puede reemplazar el
# exe que correra como SYSTEM.
$aclDestino = New-Object Security.AccessControl.DirectorySecurity
$aclDestino.SetAccessRuleProtection($true, $false)
$herencia = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
foreach ($sidTexto in @('S-1-5-18', 'S-1-5-32-544')) {
    $sid = New-Object Security.Principal.SecurityIdentifier($sidTexto)
    $regla = New-Object Security.AccessControl.FileSystemAccessRule(
        $sid, 'FullControl', $herencia, 'None', 'Allow')
    $aclDestino.AddAccessRule($regla)
}
$sidUsuarios = New-Object Security.Principal.SecurityIdentifier('S-1-5-32-545')
$reglaUsuarios = New-Object Security.AccessControl.FileSystemAccessRule(
    $sidUsuarios, 'ReadAndExecute', $herencia, 'None', 'Allow')
$aclDestino.AddAccessRule($reglaUsuarios)
Set-Acl -Path $carpetaDestino -AclObject $aclDestino
Set-Acl -Path (Split-Path -Parent $carpetaDestino) -AclObject $aclDestino
Write-Host 'DACL de ProgramFiles\OpenHotspot restringida (sin escritura para usuarios).'

# --- Carpeta de datos + propietario registrado --------------------------------
foreach ($carpeta in @($carpetaDatos, (Join-Path $carpetaDatos 'logs'))) {
    if (-not (Test-Path $carpeta)) {
        New-Item -ItemType Directory -Path $carpeta -Force | Out-Null
    }
    $aclDatos = New-Object Security.AccessControl.DirectorySecurity
    $aclDatos.SetAccessRuleProtection($true, $false)
    foreach ($sidTexto in @('S-1-5-18', 'S-1-5-32-544', $sidPropietario)) {
        $sid = New-Object Security.Principal.SecurityIdentifier($sidTexto)
        $regla = New-Object Security.AccessControl.FileSystemAccessRule(
            $sid, 'FullControl', $herencia, 'None', 'Allow')
        $aclDatos.AddAccessRule($regla)
    }
    Set-Acl -Path $carpeta -AclObject $aclDatos
}
$rutaOwner = Join-Path $carpetaDatos 'owner-sid.txt'
Set-Content -Path $rutaOwner -Value $sidPropietario -Encoding ASCII
$aclOwner = New-Object Security.AccessControl.FileSecurity
$aclOwner.SetAccessRuleProtection($true, $false)
foreach ($sidTexto in @('S-1-5-18', 'S-1-5-32-544')) {
    $sid = New-Object Security.Principal.SecurityIdentifier($sidTexto)
    $aclOwner.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
        $sid, 'FullControl', 'Allow')))
}
$sidProp = New-Object Security.Principal.SecurityIdentifier($sidPropietario)
$aclOwner.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
    $sidProp, 'Read', 'Allow')))
Set-Acl -Path $rutaOwner -AclObject $aclOwner
Write-Host "Propietario registrado en $rutaOwner y carpeta de datos restringida."

# --- Crear o actualizar el servicio -------------------------------------------
$servicio = Get-Service -Name $nombreServicio -ErrorAction SilentlyContinue
if ($servicio) {
    & $sc config $nombreServicio binPath= "`"$exeDestino`"" start= auto DisplayName= $nombreVisible | Out-Null
    if ($LASTEXITCODE -ne 0) { Salir-ConError "sc.exe config fallo (codigo $LASTEXITCODE)." }
    Write-Host 'Servicio actualizado para apuntar a ProgramFiles.'
} else {
    Write-Host 'Creando el servicio (LocalSystem, arranque automatico)...'
    & $sc create $nombreServicio binPath= "`"$exeDestino`"" start= auto DisplayName= $nombreVisible
    if ($LASTEXITCODE -ne 0) {
        Salir-ConError ("sc.exe create fallo (codigo $LASTEXITCODE). " +
            'Si dice que el servicio ya existe pero esta marcado para borrado, cierra services.msc y reinicia Windows antes de reintentar.')
    }
    $servicio = Get-Service -Name $nombreServicio -ErrorAction SilentlyContinue
    if (-not $servicio) { Salir-ConError 'el servicio se creo pero no aparece; compruebalo con sc.exe query OpenHotspot.' }
}
& $sc description $nombreServicio $descripcion | Out-Null

# DACL del servicio: SYSTEM/Administradores todo; interactivos solo
# consultar (la app/ohctl no arrancan ni paran el servicio, hablan por IPC).
$sddl = 'D:(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;SY)' +
        '(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)' +
        '(A;;CCLCSWLOCRRC;;;IU)'
& $sc sdset $nombreServicio $sddl | Out-Null
if ($LASTEXITCODE -ne 0) {
    Salir-ConError "sc.exe sdset fallo (codigo $LASTEXITCODE); el servicio quedo sin DACL restrictiva."
}
Write-Host 'DACL del servicio restringida (sdset).'

# --- Arrancar y verificar ------------------------------------------------------
$servicio.Refresh()
if ($servicio.Status -eq 'Running') {
    Write-Host 'El servicio ya estaba en marcha.'
} else {
    Write-Host 'Arrancando el servicio...'
    & $sc start $nombreServicio | Out-Null
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 1056) {
        Salir-ConError ("sc.exe start fallo (codigo $LASTEXITCODE). " +
            'Revisa el log en %ProgramData%\OpenHotspot\logs.')
    }
    try { $servicio.WaitForStatus('Running', '00:00:30') } catch { }
    $servicio.Refresh()
    if ($servicio.Status -ne 'Running') {
        Salir-ConError ("el servicio no llego a RUNNING en 30 segundos (estado: $($servicio.Status)). " +
            'Compruebalo con sc.exe query OpenHotspot y revisa %ProgramData%\OpenHotspot\logs.')
    }
}

Write-Host ''
Write-Host 'Servicio instalado y en marcha desde ProgramFiles: OpenHotspot (Open Hotspot), automatico.'
Write-Host 'Verificalo sin administrador con:'
Write-Host '  sc.exe query OpenHotspot'
Write-Host '  .\src\OpenHotspot.Cli\bin\Release\net10.0-windows10.0.19041.0\ohctl.exe status'
Write-Host 'La app ya no pide administrador: controla el servicio por IPC como propietario.'
Write-Host 'Tras recompilar, repite este script para publicar la nueva version en ProgramFiles.'
exit 0
