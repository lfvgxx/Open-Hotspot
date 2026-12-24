# Instala el driver ohfilter.sys (Open Hotspot, fase 3 v0 pass-through:
# solo cuenta paquetes/bytes por adaptador, no modifica el trafico y
# todavia no hace NAT). Es idempotente: ejecutarlo dos veces deja el
# mismo resultado.
#
# Uso (PowerShell como administrador, desde la raiz del proyecto):
#   powershell -ExecutionPolicy Bypass -File .\scripts\driver\instalar-driver.ps1
#   ... -WhatIf                      solo muestra lo que haria
#   ... -RutaInf C:\ruta\ohfilter.inf
#   ... -RutaCertificado C:\ruta\ohfilter-test.cer
#   ... -Si                          no pide confirmaciones
#
# Que hace, en orden:
#   1. Preflight: administrador, Secure Boot (si esta activado, aborta:
#      test-signing es incompatible con Secure Boot) y test-signing
#      (si esta desactivado, pide confirmacion, lo activa con bcdedit
#      y se detiene: hay que reiniciar y volver a ejecutar el script).
#   2. Foto de la red antes de tocar nada.
#   3. Instala el certificado de prueba si se le pasa (o si hay un
#      unico .cer junto al INF) en Raiz de confianza y Editores de
#      confianza de la maquina, solo si no estaba ya.
#   4. netcfg -l ohfilter.inf -c s -i nt_ohfilter (INetCfg: es la via
#      que Microsoft exige para filtros NDIS; SetupAPI/pnputil no
#      instala componentes NetService en Windows 10).
#   5. Verifica el servicio y el dispositivo con ohfilterctl version.
#   6. Foto de la red despues y comparacion (puerta de enlace).
#
# No toca ICS, no deshabilita adaptadores y no cambia IPs. Al enlazar
# el filtro puede haber un corte de red de unos segundos: mejor no
# hacerlo con clientes conectados al hotspot.
#
# Codigos de salida: 0 = instalado y verificado; 1 = error (mensaje
# accionable); 3 = test-signing activado, reinicia y repite el script.
#
# Nota: texto sin acentos a proposito, para que Windows PowerShell 5.1
# lo lea bien sea cual sea la codificacion del archivo. Si este script
# te llego como instalar-driver.ps1.txt, renombralo quitando el .txt.

[CmdletBinding(SupportsShouldProcess = $true)]
param(
    # Ruta al ohfilter.inf. Si no se indica, se busca junto al script y
    # en driver\ohfilter\ del proyecto.
    [string]$RutaInf,
    # Certificado de prueba (.cer) con el que esta firmado el paquete.
    [string]$RutaCertificado,
    # Ruta a ohfilterctl.exe si no esta en la ruta habitual de build.
    [string]$RutaCtl,
    # No pedir confirmaciones (los cambios de arranque incluidos).
    [switch]$Si
)

$ErrorActionPreference = 'Stop'
$script:CarpetaScript = Split-Path -Parent $MyInvocation.MyCommand.Path
$script:Raiz = Split-Path -Parent (Split-Path -Parent $script:CarpetaScript)

function Salir-ConError([string]$mensaje) {
    Write-Host ''
    Write-Host "ERROR: $mensaje"
    exit 1
}

function Es-Administrador {
    $identidad = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identidad)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Confirmar([string]$pregunta) {
    if ($Si) { return $true }
    if ($WhatIfPreference) { return $true }  # en -WhatIf no se pregunta
    $respuesta = Read-Host "$pregunta [s/N]"
    return ($respuesta -match '^(s|si|y|yes)$')
}

function Obtener-EstadoSecureBoot {
    try {
        $valor = Confirm-SecureBootUEFI -ErrorAction Stop
        if ($valor) { return 'Activado' } else { return 'Desactivado' }
    } catch { }
    try {
        $reg = Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\SecureBoot\State' -Name 'UEFISecureBootEnabled' -ErrorAction Stop
        if ($reg.UEFISecureBootEnabled -eq 1) { return 'Activado' } else { return 'Desactivado' }
    } catch {
        return 'Desconocido'
    }
}

function Obtener-TestSigning {
    try {
        $salida = & bcdedit.exe /enum '{current}' 2>$null
        if ($LASTEXITCODE -ne 0 -or -not $salida) { return $null }
        foreach ($linea in $salida) {
            if ($linea -match '^\s*testsigning\s+(\S+)') {
                return ($Matches[1] -match '^(Yes|Si|True|On)$')
            }
        }
        return $false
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
    try {
        $salida = & pnputil.exe /enum-drivers 2>$null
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
    $candidatos = @(
        (Join-Path $script:CarpetaScript 'ohfilterctl.exe'),
        (Join-Path $script:Raiz 'src\OpenHotspot.FilterCtl\bin\Release\net10.0-windows10.0.19041.0\ohfilterctl.exe'),
        (Join-Path $script:Raiz 'src\OpenHotspot.FilterCtl\bin\Debug\net10.0-windows10.0.19041.0\ohfilterctl.exe')
    )
    foreach ($candidato in $candidatos) {
        if (Test-Path $candidato) { return $candidato }
    }
    return $null
}

function Obtener-FotoRed {
    $lineas = @()
    $adaptadores = $null
    try { $adaptadores = Get-NetAdapter -ErrorAction Stop } catch { }
    if ($adaptadores) {
        foreach ($a in ($adaptadores | Sort-Object Name)) {
            $lineas += ("  {0} [{1}] {2} {3}" -f $a.Name, $a.Status, $a.InterfaceDescription, $a.LinkSpeed)
        }
        try {
            foreach ($c in (Get-NetIPConfiguration -ErrorAction Stop)) {
                if ($c.IPv4Address) {
                    $ips = ($c.IPv4Address | ForEach-Object { $_.IPAddress }) -join ', '
                    $puerta = '-'
                    if ($c.IPv4DefaultGateway) {
                        $puerta = ($c.IPv4DefaultGateway | ForEach-Object { $_.NextHop }) -join ', '
                    }
                    $lineas += ("    {0}: IP {1}  puerta {2}" -f $c.InterfaceAlias, $ips, $puerta)
                }
            }
        } catch { }
    } else {
        $lineas += '  (Get-NetAdapter no disponible; salida de ipconfig:)'
        $lineas += (& ipconfig.exe | ForEach-Object { "  $_" })
    }
    return $lineas
}

function Hay-PuertaDeEnlace {
    # $true/$false, o $null si no se puede saber en este Windows.
    try {
        $rutas = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction Stop
        return ($null -ne $rutas)
    } catch {
        if (Get-Command Get-NetRoute -ErrorAction SilentlyContinue) {
            return $false  # el cmdlet existe pero no hay ruta por defecto
        }
        return $null
    }
}

function Buscar-Inf([string]$rutaIndicada) {
    if ($rutaIndicada) {
        if (Test-Path $rutaIndicada) { return (Resolve-Path $rutaIndicada).Path }
        Salir-ConError "no existe el INF indicado: $rutaIndicada"
    }
    $candidatos = @(
        (Join-Path $script:Raiz 'driver\ohfilter\package\ohfilter.inf'),
        (Join-Path $script:CarpetaScript 'ohfilter.inf'),
        (Join-Path $script:Raiz 'driver\ohfilter\ohfilter.inf'),
        (Join-Path $script:Raiz 'driver\ohfilter\x64\Release\ohfilter\ohfilter.inf'),
        (Join-Path $script:Raiz 'driver\ohfilter\x64\Release\ohfilter.inf'),
        (Join-Path $script:Raiz 'driver\ohfilter\Release\ohfilter.inf')
    )
    foreach ($candidato in $candidatos) {
        if (Test-Path $candidato) { return $candidato }
    }
    # Ultimo recurso: buscar en todo driver\ (salida de compilacion).
    $carpetaDriver = Join-Path $script:Raiz 'driver'
    if (Test-Path $carpetaDriver) {
        $encontrados = @(Get-ChildItem -Path $carpetaDriver -Recurse -Filter 'ohfilter.inf' -ErrorAction SilentlyContinue)
        if ($encontrados.Count -gt 0) {
            $release = @($encontrados | Where-Object { $_.FullName -match 'Release' })
            if ($release.Count -gt 0) { return $release[0].FullName }
            return $encontrados[0].FullName
        }
    }
    Salir-ConError ('no se encontro ohfilter.inf. Buscado junto al script y en driver\ohfilter\ del proyecto. ' +
        'Compila/empaqueta el driver primero o indica la ruta: -RutaInf C:\ruta\ohfilter.inf')
}

# --- Preflight ------------------------------------------------------------------

Write-Host '=== Open Hotspot - instalar driver ohfilter (fase 3 v0) ==='
Write-Host 'Pass-through: solo cuenta paquetes/bytes; no toca el trafico ni ICS.'
if ($WhatIfPreference) { Write-Host '(Modo -WhatIf: solo se muestra lo que se haria.)' }
Write-Host ''

if (-not (Es-Administrador)) {
    if ($WhatIfPreference) {
        Write-Host 'AVISO: sin administrador; la vista previa puede ser incompleta.'
    } else {
        Salir-ConError ('este script necesita PowerShell como administrador. ' +
            'Cierra esta consola, abre PowerShell con "Ejecutar como administrador" y repite el comando.')
    }
}

$secureBoot = Obtener-EstadoSecureBoot
Write-Host "Secure Boot : $secureBoot"
if ($secureBoot -eq 'Activado') {
    Salir-ConError ('Secure Boot esta ACTIVADO y Windows no permite test-signing con Secure Boot, ' +
        'asi que un driver firmado con certificado de prueba no cargaria. Opciones: ' +
        '(1) desactivar Secure Boot en el firmware UEFI (es una decision de seguridad tuya; ' +
        'este script no lo toca) y repetir, o (2) esperar a un driver firmado con certificado real. ' +
        'No se ha cambiado nada.')
} elseif ($secureBoot -eq 'Desconocido') {
    Write-Host 'AVISO: no se pudo determinar Secure Boot (sin UEFI o falta administrador).'
    if (-not (Confirmar 'Seguir de todos modos?')) {
        Write-Host 'Cancelado por el usuario. No se ha cambiado nada.'
        exit 1
    }
}

$testSigning = Obtener-TestSigning
if ($null -eq $testSigning) {
    Write-Host 'Test-signing: no se pudo leer el BCD.'
    if (-not $WhatIfPreference) {
        Salir-ConError ('no se pudo leer el estado de test-signing con bcdedit. ' +
            'Ejecuta como administrador y compruebalo a mano: bcdedit /enum {current}')
    }
} elseif ($testSigning) {
    Write-Host 'Test-signing: ACTIVADO (correcto para un driver de prueba).'
} else {
    Write-Host 'Test-signing: desactivado. Sin el, Windows rechazara el driver de prueba.'
    Write-Host 'Activarlo es un cambio de arranque (bcdedit /set testsigning on):'
    Write-Host '  - el escritorio mostrara "Modo de prueba" en una esquina;'
    Write-Host '  - podran cargar drivers firmados con certificados de prueba;'
    Write-Host '  - es reversible con desinstalar-driver.ps1 -QuitarTestSigning;'
    Write-Host '  - requiere REINICIAR antes de poder instalar el driver.'
    if (-not (Confirmar 'Activar test-signing ahora?')) {
        Write-Host 'Cancelado por el usuario. No se ha cambiado nada.'
        exit 1
    }
    if ($PSCmdlet.ShouldProcess('arranque de Windows', 'bcdedit /set testsigning on')) {
        & bcdedit.exe /set testsigning on
        if ($LASTEXITCODE -ne 0) {
            Salir-ConError ("bcdedit fallo (codigo $LASTEXITCODE). Comprueba que eres administrador " +
                'y que Secure Boot esta desactivado.')
        }
        Write-Host ''
        Write-Host 'Test-signing activado. AHORA REINICIA Windows y vuelve a ejecutar:'
        Write-Host '  powershell -ExecutionPolicy Bypass -File .\scripts\driver\instalar-driver.ps1'
        Write-Host 'El driver todavia NO esta instalado; este paso solo prepara el arranque.'
        exit 3
    } else {
        Write-Host '(En -WhatIf se seguiria mostrando el resto de la instalacion.)'
    }
}

# --- Foto de red antes ------------------------------------------------------------

Write-Host ''
Write-Host 'Foto de red ANTES de instalar:'
$fotoAntes = Obtener-FotoRed
$fotoAntes | ForEach-Object { Write-Host $_ }
$puertaAntes = Hay-PuertaDeEnlace

$hotspot = Get-Service -Name 'OpenHotspot' -ErrorAction SilentlyContinue
if ($hotspot -and $hotspot.Status -eq 'Running') {
    Write-Host ''
    Write-Host 'AVISO: el servicio del hotspot (OpenHotspot) esta en marcha. Al enlazar'
    Write-Host 'el filtro puede haber un corte de red de unos segundos y los clientes'
    Write-Host 'podrian desconectarse. Este script NO para el hotspot ni toca ICS.'
    if (-not (Confirmar 'Seguir con la instalacion del driver?')) {
        Write-Host 'Cancelado por el usuario. No se ha cambiado nada.'
        exit 1
    }
}

$paquetesAntes = Obtener-PaquetesDriver
if ($paquetesAntes -and $paquetesAntes.Count -gt 0) {
    Write-Host ''
    Write-Host ("Nota: ohfilter ya estaba en el almacen de drivers ({0}); reinstalar es seguro (idempotente)." -f ($paquetesAntes -join ', '))
}

# --- Certificado de prueba ----------------------------------------------------------

$rutaInf = Buscar-Inf $RutaInf
Write-Host ''
Write-Host "INF del driver: $rutaInf"

if (-not $RutaCertificado) {
    # ohfilter.cer = raiz CA de prueba; ohfilter-leaf.cer (si existe) =
    # hoja code-signing que firma .sys y .cat.
    $cerRaiz = Join-Path (Split-Path -Parent $rutaInf) 'ohfilter.cer'
    if (Test-Path $cerRaiz) {
        $RutaCertificado = $cerRaiz
        Write-Host "Certificado raiz de prueba encontrado junto al INF: $RutaCertificado"
    }
}

if ($RutaCertificado) {
    if (-not (Test-Path $RutaCertificado)) {
        Salir-ConError "no existe el certificado indicado: $RutaCertificado"
    }
    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2((Resolve-Path $RutaCertificado).Path)
    Write-Host ("Certificado: {0} (huella {1})" -f $cert.Subject, $cert.Thumbprint)
    foreach ($almacen in @('Cert:\LocalMachine\Root', 'Cert:\LocalMachine\TrustedPublisher')) {
        $yaEsta = Get-ChildItem $almacen -ErrorAction SilentlyContinue |
            Where-Object { $_.Thumbprint -eq $cert.Thumbprint }
        if ($yaEsta) {
            Write-Host "  Ya estaba en $almacen (no se duplica)."
        } elseif ($PSCmdlet.ShouldProcess($almacen, "instalar certificado de prueba $($cert.Thumbprint)")) {
            Import-Certificate -FilePath (Resolve-Path $RutaCertificado).Path -CertStoreLocation $almacen | Out-Null
            Write-Host "  Instalado en $almacen."
        }
    }
    $cerHoja = Join-Path (Split-Path -Parent $rutaInf) 'ohfilter-leaf.cer'
    if (Test-Path $cerHoja) {
        $hoja = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2((Resolve-Path $cerHoja).Path)
        Write-Host ("Certificado hoja: {0} (huella {1})" -f $hoja.Subject, $hoja.Thumbprint)
        $yaEsta = Get-ChildItem 'Cert:\LocalMachine\TrustedPublisher' -ErrorAction SilentlyContinue |
            Where-Object { $_.Thumbprint -eq $hoja.Thumbprint }
        if ($yaEsta) {
            Write-Host '  Ya estaba en TrustedPublisher (no se duplica).'
        } elseif ($PSCmdlet.ShouldProcess('Cert:\LocalMachine\TrustedPublisher', "instalar certificado hoja $($hoja.Thumbprint)")) {
            Import-Certificate -FilePath (Resolve-Path $cerHoja).Path -CertStoreLocation 'Cert:\LocalMachine\TrustedPublisher' | Out-Null
            Write-Host '  Instalado en TrustedPublisher.'
        }
    }
} else {
    Write-Host 'AVISO: sin certificado de prueba. Si el paquete esta firmado con uno que'
    Write-Host 'este PC aun no conoce, netcfg fallara o pedira confirmacion. Pasa'
    Write-Host '-RutaCertificado C:\ruta\ohfilter-test.cer si tienes el .cer.'
}

# --- Instalar con netcfg (INetCfg) ----------------------------------------------------
# Un filtro ligero NDIS es un componente NetService: Microsoft indica
# instalarlo con INetCfg (netcfg.exe), no con SetupAPI/pnputil, que en
# Windows 10 solo dejaria el paquete en el almacen sin enlazarlo.

Write-Host ''
$yaInstalado = $false
try {
    $consulta = & netcfg.exe -q nt_ohfilter 2>&1
    if ($LASTEXITCODE -eq 0) { $yaInstalado = $true }
} catch { }
if ($yaInstalado -and -not (Obtener-ServicioDriver)) {
    # Instalacion a medias: el componente consta en netcfg pero Windows
    # no creo el servicio del driver (pasa si una primera pasada registro
    # el componente y el .sys no pudo cargar). Darlo por bueno dejaba el
    # driver sin cargar para siempre, asi que se desinstala el componente
    # y se sigue con una instalacion limpia en esta misma pasada.
    Write-Host 'El componente nt_ohfilter consta instalado pero no existe el'
    Write-Host 'servicio OpenHotspotFilter: es una instalacion a medias.'
    Write-Host 'Se desinstala el componente y se reinstala limpio ahora.'
    if ($PSCmdlet.ShouldProcess('nt_ohfilter', 'netcfg -u nt_ohfilter (reparar instalacion a medias)')) {
        $salidaDes = & netcfg.exe -v -u nt_ohfilter 2>&1
        $codigoDes = $LASTEXITCODE
        $salidaDes | ForEach-Object { Write-Host "  $_" }
        if ($codigoDes -ne 0) {
            Salir-ConError ("netcfg -u fallo (codigo $codigoDes) al reparar la instalacion a medias. " +
                'Reinicia Windows y repite; si sigue fallando, pasa esta salida completa.')
        }
        $yaInstalado = $false
    }
}
if ($yaInstalado) {
    Write-Host 'El componente nt_ohfilter ya estaba instalado (idempotente: no se reinstala).'
    Write-Host 'Para actualizar el .sys, desinstala primero con desinstalar-driver.ps1 y repite.'
} elseif ($PSCmdlet.ShouldProcess($rutaInf, 'netcfg -l ohfilter.inf -c s -i nt_ohfilter')) {
    Write-Host 'Instalando el componente de red (netcfg)...'
    $salidaNetcfg = & netcfg.exe -v -l $rutaInf -c s -i nt_ohfilter 2>&1
    $codigoNetcfg = $LASTEXITCODE
    $salidaNetcfg | ForEach-Object { Write-Host "  $_" }
    if ($codigoNetcfg -ne 0) {
        Salir-ConError ("netcfg fallo (codigo $codigoNetcfg). Causas tipicas: firma/catalogo " +
            'de prueba rechazado o certificado no instalado, test-signing desactivado o sin ' +
            'reiniciar tras activarlo, Secure Boot activado, o INF de otra arquitectura. ' +
            'Guarda esta salida completa y revisa con comprobar-requisitos.ps1. ' +
            'Si la red quedo rara, revierte con desinstalar-driver.ps1. ' +
            'Plan B si el catalogo es el problema: docs\FASE3-DRIVER-V0.md, seccion del .cat.')
    }
    Write-Host 'Componente instalado.'
}

# --- Verificacion: servicio y dispositivo ----------------------------------------------

Write-Host ''
Write-Host 'Verificacion:'
$servicio = Obtener-ServicioDriver
if ($servicio) {
    Write-Host ("  Servicio {0}: estado {1}, arranque {2}" -f $servicio.Name, $servicio.Status, $servicio.StartType)
    if ($servicio.Status -ne 'Running') {
        if ($PSCmdlet.ShouldProcess($servicio.Name, 'arrancar el servicio del driver')) {
            Write-Host '  Arrancando el servicio del driver...'
            $salidaStart = & sc.exe start $servicio.Name 2>&1
            $codigoStart = $LASTEXITCODE
            if ($codigoStart -ne 0) {
                $salidaStart | ForEach-Object { Write-Host "    $_" }
                if ($codigoStart -eq 487) {
                    Write-Host '  ERROR 487 (ERROR_INVALID_ADDRESS): la firma ya paso;'
                    Write-Host '  fallo la inicializacion del driver o su carga.'
                } elseif ($codigoStart -eq 577) {
                    Write-Host '  ERROR 577: firma/catalogo rechazado (test-signing,'
                    Write-Host '  Secure Boot o paquete alterado tras firmar).'
                }
                # Etapa exacta de DriverEntry registrada por el driver.
                try {
                    $clave = Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\OpenHotspotFilter' -ErrorAction Stop
                    if ($null -ne $clave.LastInitStage) {
                        Write-Host ("  LastInitStage={0} LastInitStatus=0x{1:X8} (1=entry 2=device 3=seguridad 4=symlink 5=registro NDIS 6=OK)" -f $clave.LastInitStage, $clave.LastInitStatus)
                    }
                } catch { }
            }
            Start-Sleep -Seconds 2
            $servicio.Refresh()
            Write-Host ("  Servicio {0}: estado {1}" -f $servicio.Name, $servicio.Status)
            if ($servicio.Status -ne 'Running') {
                Write-Host '  AVISO: el servicio no llego a RUNNING. Un filtro NDIS puede'
                Write-Host '  cargarse al enlazar adaptadores; la prueba de verdad es'
                Write-Host '  ohfilterctl version, justo debajo.'
            }
        }
    }
} elseif (-not $WhatIfPreference) {
    Write-Host '  AVISO: no existe el servicio OpenHotspotFilter tras instalar. La instalacion'
    Write-Host '  puede estar incompleta; revisa la salida de pnputil de arriba.'
}

$ctl = Buscar-OhfilterCtl $RutaCtl
if ($ctl) {
    Write-Host "  ohfilterctl version ($ctl):"
    $salidaVersion = & $ctl version 2>&1
    $codigoCtl = $LASTEXITCODE
    $salidaVersion | ForEach-Object { Write-Host "    $_" }
    if ($codigoCtl -ne 0 -and -not $WhatIfPreference) {
        # Diagnostico automatico: que la salida ya traiga la causa probable
        # (firma/catalogo/enlace) sin pedir comandos extra a mano.
        Write-Host ''
        Write-Host 'Diagnostico automatico (eventos del sistema sobre ohfilter):'
        try {
            $eventos = Get-WinEvent -LogName System -MaxEvents 300 -ErrorAction Stop |
                Where-Object { $_.Message -match 'ohfilter' } | Select-Object -First 5
            if ($eventos) {
                $eventos | ForEach-Object {
                    Write-Host ("  [{0}] Id {1}: {2}" -f $_.TimeCreated, $_.Id, ($_.Message -replace '\s+', ' '))
                }
            } else {
                Write-Host '  (sin eventos recientes que mencionen ohfilter)'
            }
        } catch {
            Write-Host '  (no se pudo leer el registro de eventos)'
        }
        Write-Host 'Enlaces del filtro a adaptadores:'
        try {
            Get-NetAdapterBinding -ComponentID nt_ohfilter -ErrorAction Stop |
                ForEach-Object { Write-Host ("  {0}: Enabled={1}" -f $_.Name, $_.Enabled) }
        } catch {
            Write-Host '  (sin enlaces o no se pudieron consultar)'
        }
        Salir-ConError ('el dispositivo \\.\OpenHotspotFilter no responde tras instalar. ' +
            'Comprueba test-signing + reinicio, Secure Boot y el servicio (sc.exe query OpenHotspotFilter). ' +
            'Si la red sigue viva, puedes revertir con desinstalar-driver.ps1 y pasar esta salida completa.')
    }
} else {
    Write-Host '  AVISO: no se encontro ohfilterctl.exe; no se pudo verificar el dispositivo.'
    Write-Host '  Compila con build.ps1 y prueba: ohfilterctl.exe version'
}

# --- Foto de red despues -----------------------------------------------------------------

if (-not $WhatIfPreference) {
    Write-Host ''
    Write-Host 'Esperando unos segundos a que la red se asiente...'
    Start-Sleep -Seconds 5
}
Write-Host ''
Write-Host 'Foto de red DESPUES de instalar:'
$fotoDespues = Obtener-FotoRed
$fotoDespues | ForEach-Object { Write-Host $_ }
$puertaDespues = Hay-PuertaDeEnlace

if (($puertaAntes -eq $true) -and ($puertaDespues -eq $false)) {
    Write-Host ''
    Write-Host 'ATENCION: antes habia puerta de enlace y ahora no. Espera un minuto'
    Write-Host '(DHCP puede tardar) y comprueba la red; si no vuelve, desinstala el'
    Write-Host 'driver para revertir:'
    Write-Host '  powershell -ExecutionPolicy Bypass -File .\scripts\driver\desinstalar-driver.ps1'
} elseif (($null -ne $puertaAntes) -and ($puertaAntes -eq $puertaDespues)) {
    Write-Host ''
    Write-Host 'Comparacion: la puerta de enlace esta como antes de instalar.'
}

# Guardar las fotos para poder compararlas/reportarlas.
if (-not $WhatIfPreference) {
    try {
        $carpetaLog = Join-Path $env:ProgramData 'OpenHotspot\driver'
        if (-not (Test-Path $carpetaLog)) {
            New-Item -ItemType Directory -Path $carpetaLog -Force | Out-Null
        }
        $rutaLog = Join-Path $carpetaLog ('instalar-{0}.txt' -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
        @('Foto de red ANTES de instalar ohfilter:') + $fotoAntes +
            @('', 'Foto de red DESPUES de instalar ohfilter:') + $fotoDespues |
            Set-Content -Path $rutaLog -Encoding ASCII
        Write-Host "Fotos de red guardadas en: $rutaLog"
    } catch {
        Write-Host 'AVISO: no se pudieron guardar las fotos de red en disco (no es grave).'
    }
}

Write-Host ''
Write-Host 'Driver ohfilter instalado (pass-through: solo cuenta, sin NAT todavia).'
Write-Host 'Prueba siguiente (PowerShell como administrador):'
Write-Host '  .\src\OpenHotspot.FilterCtl\bin\Release\net10.0-windows10.0.19041.0\ohfilterctl.exe counters --watch 2'
Write-Host 'Genera trafico real (navega, conecta el movil al hotspot ICS) y mira'
Write-Host 'subir los contadores. Guia y puertas de prueba: docs\FASE3-DRIVER-V0.md'
Write-Host 'Para revertir en cualquier momento: scripts\driver\desinstalar-driver.ps1'
exit 0
