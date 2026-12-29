# Comprueba si este PC puede instalar el driver ohfilter.sys
# (Open Hotspot, fase 3 v0 pass-through). SOLO LECTURA: no cambia nada,
# no toca ICS ni los adaptadores, y se puede ejecutar sin administrador
# (aunque como administrador la informacion es mas completa).
#
# Uso (desde la raiz del proyecto):
#   powershell -ExecutionPolicy Bypass -File .\scripts\driver\comprobar-requisitos.ps1
#
# Codigo de salida: 0 = listo para instalar; 1 = hay bloqueos o pasos
# previos (el veredicto final los enumera).
#
# Nota: texto sin acentos a proposito, para que Windows PowerShell 5.1
# lo lea bien sea cual sea la codificacion del archivo. Si este script
# te llego como comprobar-requisitos.ps1.txt, renombralo quitando el .txt.

param(
    # Ruta a ohfilterctl.exe si no esta en la ruta habitual de build.
    [string]$RutaCtl
)

$ErrorActionPreference = 'Stop'
$script:System32 = Join-Path $env:SystemRoot 'System32'
$script:Bcdedit = Join-Path $script:System32 'bcdedit.exe'
$script:Pnputil = Join-Path $script:System32 'pnputil.exe'
$script:Netcfg = Join-Path $script:System32 'netcfg.exe'
$script:Sc = Join-Path $script:System32 'sc.exe'
$script:Ipconfig = Join-Path $script:System32 'ipconfig.exe'
$script:CarpetaScript = Split-Path -Parent $MyInvocation.MyCommand.Path

function Es-Administrador {
    $identidad = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identidad)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Obtener-EstadoSecureBoot {
    # Devuelve: Activado / Desactivado / Desconocido.
    try {
        $valor = Confirm-SecureBootUEFI -ErrorAction Stop
        if ($valor) { return 'Activado' } else { return 'Desactivado' }
    } catch {
        # Lanza si el equipo no arranca en modo UEFI o falta administrador.
    }
    try {
        $reg = Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\SecureBoot\State' -Name 'UEFISecureBootEnabled' -ErrorAction Stop
        if ($reg.UEFISecureBootEnabled -eq 1) { return 'Activado' } else { return 'Desactivado' }
    } catch {
        return 'Desconocido'
    }
}

function Obtener-TestSigning {
    # Devuelve $true, $false o $null si no se pudo leer el BCD
    # (suele ser porque falta administrador).
    try {
        $salida = & $script:Bcdedit /enum '{current}' 2>$null
        if ($LASTEXITCODE -ne 0 -or -not $salida) { return $null }
        foreach ($linea in $salida) {
            if ($linea -match '^\s*testsigning\s+(\S+)') {
                return ($Matches[1] -match '^(Yes|Si|True|On)$')
            }
        }
        return $false  # sin linea testsigning = desactivado
    } catch {
        return $null
    }
}

function Obtener-ServicioDriver {
    foreach ($nombre in @('OpenHotspotFilter', 'ohfilter')) {
        $servicio = Get-Service -Name $nombre -ErrorAction SilentlyContinue
        if ($servicio) { return $servicio }
    }
    return $null
}

function Obtener-PaquetesDriver {
    # Lista de oemXX.inf cuyo nombre original es ohfilter.inf, o $null
    # si pnputil no se pudo ejecutar. Se parsea por bloques para que
    # funcione sea cual sea el idioma de Windows.
    try {
        $salida = & $script:Pnputil /enum-drivers 2>$null
        if ($LASTEXITCODE -ne 0 -or -not $salida) { return $null }
    } catch {
        return $null
    }
    $resultado = @()
    $bloque = @()
    foreach ($linea in (@($salida) + '')) {
        if ($linea.Trim() -eq '') {
            $texto = $bloque -join "`n"
            if (($texto -match 'ohfilter\.inf') -and ($texto -match '(oem\d+\.inf)')) {
                $resultado += $Matches[1]
            }
            $bloque = @()
        } else {
            $bloque += $linea
        }
    }
    return $resultado
}

function Buscar-OhfilterCtl([string]$rutaIndicada) {
    if ($rutaIndicada) {
        if (Test-Path $rutaIndicada) { return (Resolve-Path $rutaIndicada).Path }
        return $null
    }
    $raiz = Split-Path -Parent (Split-Path -Parent $script:CarpetaScript)
    $candidatos = @(
        (Join-Path $script:CarpetaScript 'ohfilterctl.exe'),
        (Join-Path $raiz 'src\OpenHotspot.FilterCtl\bin\Release\net10.0-windows10.0.19041.0\ohfilterctl.exe'),
        (Join-Path $raiz 'src\OpenHotspot.FilterCtl\bin\Debug\net10.0-windows10.0.19041.0\ohfilterctl.exe')
    )
    foreach ($candidato in $candidatos) {
        if (Test-Path $candidato) { return $candidato }
    }
    return $null
}

function Mostrar-FotoRed {
    $adaptadores = $null
    try { $adaptadores = Get-NetAdapter -ErrorAction Stop } catch { }
    if ($adaptadores) {
        foreach ($a in ($adaptadores | Sort-Object Name)) {
            Write-Host ("  {0} [{1}] {2} {3}" -f $a.Name, $a.Status, $a.InterfaceDescription, $a.LinkSpeed)
        }
        try {
            foreach ($c in (Get-NetIPConfiguration -ErrorAction Stop)) {
                if ($c.IPv4Address) {
                    $ips = ($c.IPv4Address | ForEach-Object { $_.IPAddress }) -join ', '
                    $puerta = '-'
                    if ($c.IPv4DefaultGateway) {
                        $puerta = ($c.IPv4DefaultGateway | ForEach-Object { $_.NextHop }) -join ', '
                    }
                    Write-Host ("    {0}: IP {1}  puerta {2}" -f $c.InterfaceAlias, $ips, $puerta)
                }
            }
        } catch { }
    } else {
        Write-Host '  (Get-NetAdapter no disponible en este Windows; salida de ipconfig:)'
        & $script:Ipconfig | ForEach-Object { Write-Host "  $_" }
    }
}

# --- Comprobaciones -----------------------------------------------------------

Write-Host '=== Open Hotspot - requisitos del driver ohfilter (fase 3 v0) ==='
Write-Host 'Solo lectura: este script no cambia nada.'
Write-Host ''

$bloqueos = @()
$avisos = @()

# Sistema operativo y arquitectura
$so = $null
try { $so = Get-CimInstance Win32_OperatingSystem -ErrorAction Stop } catch { }
if ($so) {
    Write-Host ("Sistema operativo : {0} (build {1})" -f $so.Caption, $so.BuildNumber)
} else {
    Write-Host ("Sistema operativo : Windows {0}" -f [Environment]::OSVersion.Version)
}
$esX64 = [Environment]::Is64BitOperatingSystem -and ($env:PROCESSOR_ARCHITECTURE -eq 'AMD64')
Write-Host ("Arquitectura      : {0} (proceso {1})" -f $env:PROCESSOR_ARCHITECTURE, $(if ([Environment]::Is64BitProcess) { '64 bits' } else { '32 bits' }))
if (-not $esX64) {
    $bloqueos += 'el driver ohfilter v0 es x64 y este Windows no parece x64.'
}

# Administrador
$admin = Es-Administrador
if ($admin) {
    Write-Host 'Administrador     : si (esta consola esta elevada)'
} else {
    Write-Host 'Administrador     : no (esta consola no esta elevada)'
    $avisos += 'para instalar/desinstalar y para usar ohfilterctl hace falta PowerShell como administrador.'
}

# Secure Boot
$secureBoot = Obtener-EstadoSecureBoot
Write-Host ("Secure Boot       : {0}" -f $secureBoot)
if ($secureBoot -eq 'Activado') {
    $bloqueos += 'Secure Boot esta activado: Windows no permite test-signing con Secure Boot. Habria que desactivarlo en el firmware UEFI (decision tuya; el script de instalacion no lo toca) o firmar el driver con un certificado real.'
} elseif ($secureBoot -eq 'Desconocido') {
    $avisos += 'no se pudo determinar Secure Boot (equipo sin UEFI o falta administrador); si el arranque es BIOS clasico, test-signing funciona igual.'
}

# Test-signing
$testSigning = Obtener-TestSigning
if ($null -eq $testSigning) {
    Write-Host 'Test-signing      : no se pudo leer (ejecuta como administrador para verlo)'
    $avisos += 'no se pudo leer el estado de test-signing; repite como administrador.'
} elseif ($testSigning) {
    Write-Host 'Test-signing      : ACTIVADO (el escritorio deberia decir "Modo de prueba")'
} else {
    Write-Host 'Test-signing      : desactivado'
    $avisos += 'test-signing esta desactivado: instalar-driver.ps1 lo activara (con tu confirmacion) y habra que reiniciar antes de instalar el driver.'
}

# Servicio y paquete del driver, si ya existe
$servicio = Obtener-ServicioDriver
if ($servicio) {
    Write-Host ("Servicio driver   : {0} [{1}] arranque {2}" -f $servicio.Name, $servicio.Status, $servicio.StartType)
} else {
    Write-Host 'Servicio driver   : no existe (ohfilter no esta instalado)'
}
$paquetes = Obtener-PaquetesDriver
if ($null -eq $paquetes) {
    Write-Host 'Paquete en almacen: no se pudo consultar con pnputil'
} elseif ($paquetes.Count -gt 0) {
    Write-Host ("Paquete en almacen: {0} (ohfilter.inf)" -f ($paquetes -join ', '))
} else {
    Write-Host 'Paquete en almacen: ninguno (ohfilter.inf no esta en el almacen de drivers)'
}

# Dispositivo de control, a traves de ohfilterctl si esta compilado
$ctl = Buscar-OhfilterCtl $RutaCtl
if ($ctl) {
    Write-Host ("ohfilterctl       : {0}" -f $ctl)
    $salidaVersion = & $ctl version 2>&1
    if ($LASTEXITCODE -eq 0) {
        Write-Host 'Dispositivo       : \\.\OpenHotspotFilter responde:'
        $salidaVersion | ForEach-Object { Write-Host "  $_" }
    } else {
        Write-Host 'Dispositivo       : \\.\OpenHotspotFilter no responde todavia:'
        $salidaVersion | ForEach-Object { Write-Host "  $_" }
    }
} else {
    Write-Host 'ohfilterctl       : no encontrado (compila con build.ps1 para poder probar el driver)'
    Write-Host 'Dispositivo       : no comprobado (falta ohfilterctl.exe)'
}

# Foto de red actual (referencia para comparar tras instalar)
Write-Host ''
Write-Host 'Red actual (foto de referencia, no se toca nada):'
Mostrar-FotoRed

# --- Veredicto ------------------------------------------------------------------

Write-Host ''
if ($bloqueos.Count -gt 0) {
    Write-Host 'VEREDICTO: NO se puede instalar todavia. Bloqueos:'
    foreach ($b in $bloqueos) { Write-Host "  - $b" }
} else {
    Write-Host 'VEREDICTO: sin bloqueos duros. Se puede seguir con la instalacion.'
}
if ($avisos.Count -gt 0) {
    Write-Host 'Avisos / pasos previos:'
    foreach ($a in $avisos) { Write-Host "  - $a" }
}
Write-Host ''
Write-Host 'Siguiente paso (PowerShell como administrador, desde la raiz):'
Write-Host '  powershell -ExecutionPolicy Bypass -File .\scripts\driver\instalar-driver.ps1'
Write-Host 'Guia completa, riesgos y prueba con puertas: docs\FASE3-DRIVER-V0.md'
Write-Host 'El modo ICS actual no se toca en ningun paso.'

if ($bloqueos.Count -gt 0) { exit 1 } else { exit 0 }
