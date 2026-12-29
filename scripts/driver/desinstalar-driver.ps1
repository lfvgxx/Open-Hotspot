# Desinstala el driver ohfilter.sys (Open Hotspot, fase 3 v0) y deja
# el PC como estaba: desinstala el componente NetService con
# netcfg -u nt_ohfilter (INetCfg, la via de Microsoft para filtros
# NDIS; desenlaza el filtro y borra su servicio) y, si el paquete
# tambien estaba en el almacen, lo borra con pnputil /delete-driver.
# Verifica que el
# dispositivo ya no responde y compara la foto de red antes/despues.
# Es idempotente: si no hay nada instalado, lo dice y sale con 0.
#
# Por defecto NO toca el arranque ni los certificados. Solo si lo
# pides expresamente:
#   -QuitarTestSigning    bcdedit /set testsigning off (pide
#                         confirmacion y requiere reinicio)
#   -QuitarCertificado    quita el certificado de prueba de Raiz de
#                         confianza y Editores de confianza; indica
#                         cual con -RutaCertificado o -HuellaCertificado
#
# Uso (PowerShell como administrador, desde la raiz del proyecto):
#   powershell -ExecutionPolicy Bypass -File .\scripts\driver\desinstalar-driver.ps1
#   ... -WhatIf           solo muestra lo que haria
#   ... -Si               no pide confirmaciones
#
# No toca ICS, no deshabilita adaptadores y no cambia IPs. Al
# desenlazar el filtro puede haber un corte de red de unos segundos.
#
# Codigos de salida: 0 = desinstalado (o no habia nada) y red
# verificada; 1 = error o red no recuperada (mensaje accionable);
# 3 = hace falta reiniciar para completar.
#
# Nota: texto sin acentos a proposito, para que Windows PowerShell 5.1
# lo lea bien sea cual sea la codificacion del archivo. Si este script
# te llego como desinstalar-driver.ps1.txt, renombralo quitando el .txt.

[CmdletBinding(SupportsShouldProcess = $true)]
param(
    # Quitar tambien test-signing del arranque (requiere reinicio).
    [switch]$QuitarTestSigning,
    # Quitar tambien el certificado de prueba de los almacenes.
    [switch]$QuitarCertificado,
    # .cer del certificado a quitar (para identificarlo por su huella).
    [string]$RutaCertificado,
    # Huella (thumbprint) del certificado a quitar, sin espacios.
    [string]$HuellaCertificado,
    # Ruta a ohfilterctl.exe si no esta en la ruta habitual de build.
    [string]$RutaCtl,
    # No pedir confirmaciones (los cambios de arranque incluidos).
    [switch]$Si
)

$ErrorActionPreference = 'Stop'
$script:System32 = Join-Path $env:SystemRoot 'System32'
$script:Bcdedit = Join-Path $script:System32 'bcdedit.exe'
$script:Pnputil = Join-Path $script:System32 'pnputil.exe'
$script:Netcfg = Join-Path $script:System32 'netcfg.exe'
$script:Sc = Join-Path $script:System32 'sc.exe'
$script:Ipconfig = Join-Path $script:System32 'ipconfig.exe'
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
    if ($WhatIfPreference) { return $true }
    $respuesta = Read-Host "$pregunta [s/N]"
    return ($respuesta -match '^(s|si|y|yes)$')
}

function Obtener-TestSigning {
    try {
        $salida = & $script:Bcdedit /enum '{current}' 2>$null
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
    # Lista de oemXX.inf cuyo nombre original es ohfilter.inf, o $null
    # si pnputil no se pudo ejecutar. Parseo por bloques: funciona sea
    # cual sea el idioma de Windows.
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
        $lineas += (& $script:Ipconfig | ForEach-Object { "  $_" })
    }
    return $lineas
}

function Hay-PuertaDeEnlace {
    try {
        $rutas = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction Stop
        return ($null -ne $rutas)
    } catch {
        if (Get-Command Get-NetRoute -ErrorAction SilentlyContinue) {
            return $false
        }
        return $null
    }
}

# --- Estado actual ----------------------------------------------------------------

Write-Host '=== Open Hotspot - desinstalar driver ohfilter (fase 3 v0) ==='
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

if ($QuitarCertificado -and -not $RutaCertificado -and -not $HuellaCertificado) {
    Salir-ConError ('-QuitarCertificado necesita saber que certificado quitar: pasa ' +
        '-RutaCertificado C:\ruta\ohfilter-test.cer o -HuellaCertificado <huella>. ' +
        'No se ha cambiado nada.')
}

$servicio = Obtener-ServicioDriver
$paquetes = Obtener-PaquetesDriver

if ($servicio) {
    Write-Host ("Servicio driver   : {0} [{1}] arranque {2}" -f $servicio.Name, $servicio.Status, $servicio.StartType)
} else {
    Write-Host 'Servicio driver   : no existe'
}
if ($null -eq $paquetes) {
    Write-Host 'Paquete en almacen: no se pudo consultar con pnputil'
} elseif ($paquetes.Count -gt 0) {
    Write-Host ("Paquete en almacen: {0} (ohfilter.inf)" -f ($paquetes -join ', '))
} else {
    Write-Host 'Paquete en almacen: ninguno'
}

$componenteInstalado = $false
try {
    $consulta = & $script:Netcfg -q nt_ohfilter 2>&1
    if ($LASTEXITCODE -eq 0) { $componenteInstalado = $true }
} catch { }
Write-Host ("Componente red    : {0}" -f $(if ($componenteInstalado) { 'nt_ohfilter instalado' } else { 'no instalado' }))

$hayDriver = $componenteInstalado -or ($null -ne $servicio) -or ($paquetes -and $paquetes.Count -gt 0)
if (-not $hayDriver -and -not $QuitarTestSigning -and -not $QuitarCertificado) {
    Write-Host ''
    Write-Host 'No hay nada que desinstalar: ohfilter no esta instalado.'
    Write-Host 'La red y el modo ICS no se han tocado.'
    exit 0
}

Write-Host ''
Write-Host 'Foto de red ANTES de desinstalar:'
$fotoAntes = Obtener-FotoRed
$fotoAntes | ForEach-Object { Write-Host $_ }
$puertaAntes = Hay-PuertaDeEnlace

if ($hayDriver) {
    Write-Host ''
    Write-Host 'Se va a desenlazar el filtro de los adaptadores y borrar su paquete'
    Write-Host 'y su servicio. Puede haber un corte de red de unos segundos. ICS y'
    Write-Host 'las IPs no se tocan.'
    if (-not (Confirmar 'Desinstalar el driver ohfilter?')) {
        Write-Host 'Cancelado por el usuario. No se ha cambiado nada.'
        exit 1
    }
}

# --- Parar el servicio (mejor esfuerzo) y borrar el paquete -------------------------

$reinicioNecesario = $false

if ($servicio -and $servicio.Status -ne 'Stopped') {
    if ($PSCmdlet.ShouldProcess($servicio.Name, 'parar el servicio del driver')) {
        Write-Host "Parando el servicio $($servicio.Name)..."
        & $script:Sc stop $servicio.Name | Out-Null
        Start-Sleep -Seconds 2
        $servicio.Refresh()
        if ($servicio.Status -ne 'Stopped') {
            Write-Host '  Sigue en marcha (normal si el filtro esta enlazado);'
            Write-Host '  netcfg lo desenlazara al desinstalar el componente.'
        }
    }
}

if ($componenteInstalado) {
    if ($PSCmdlet.ShouldProcess('nt_ohfilter', 'netcfg -u nt_ohfilter')) {
        Write-Host 'Desinstalando el componente de red (netcfg -u nt_ohfilter)...'
        $salidaNetcfg = & $script:Netcfg -v -u nt_ohfilter 2>&1
        $codigoNetcfg = $LASTEXITCODE
        $salidaNetcfg | ForEach-Object { Write-Host "  $_" }
        if ($codigoNetcfg -ne 0) {
            Salir-ConError ("netcfg -u fallo (codigo $codigoNetcfg). Prueba a reiniciar y " +
                'repetir este script; si sigue fallando, guarda esta salida completa. ' +
                'La red deberia seguir viva: el filtro v0 es pass-through.')
        }
        Start-Sleep -Seconds 2
    }
}

if ($paquetes -and $paquetes.Count -gt 0) {
    foreach ($paquete in $paquetes) {
        if ($PSCmdlet.ShouldProcess($paquete, 'pnputil /delete-driver /uninstall /force')) {
            Write-Host "Borrando el paquete $paquete del almacen de drivers..."
            $salidaPnputil = & $script:Pnputil /delete-driver $paquete /uninstall /force 2>&1
            $codigoPnputil = $LASTEXITCODE
            $salidaPnputil | ForEach-Object { Write-Host "  $_" }
            if ($codigoPnputil -eq 3010) {
                $reinicioNecesario = $true
            } elseif ($codigoPnputil -ne 0) {
                Salir-ConError ("pnputil /delete-driver $paquete fallo (codigo $codigoPnputil). " +
                    'Prueba a reiniciar y repetir este script; si sigue fallando, guarda esta ' +
                    'salida completa. La red deberia seguir viva: el filtro v0 es pass-through.')
            }
        }
    }
} elseif ($servicio -and -not $componenteInstalado) {
    # Hay servicio pero ningun paquete ohfilter.inf en el almacen:
    # instalacion a medias o paquete con otro nombre. Borrar el
    # servicio es el ultimo recurso y puede requerir reinicio.
    Write-Host ''
    Write-Host 'AVISO: existe el servicio pero ningun paquete ohfilter.inf en el almacen.'
    Write-Host 'Se borrara solo el servicio; puede hacer falta reiniciar para que el'
    Write-Host 'filtro se desenlace del todo.'
    if ($PSCmdlet.ShouldProcess($servicio.Name, 'sc.exe delete (servicio del driver)')) {
        & $script:Sc delete $servicio.Name | Out-Null
        if ($LASTEXITCODE -ne 0) {
            Salir-ConError ("sc.exe delete $($servicio.Name) fallo (codigo $LASTEXITCODE). " +
                'Reinicia y repite este script.')
        }
        $reinicioNecesario = $true
    }
}

# --- Verificacion ---------------------------------------------------------------------

Write-Host ''
Write-Host 'Verificacion:'
$servicioDespues = Obtener-ServicioDriver
if ($servicioDespues) {
    Write-Host ("  Servicio {0}: todavia existe [{1}] (puede estar marcado para borrado; reinicia)." -f $servicioDespues.Name, $servicioDespues.Status)
    $reinicioNecesario = $true
} else {
    Write-Host '  Servicio OpenHotspotFilter: ya no existe.'
}
$paquetesDespues = Obtener-PaquetesDriver
if ($paquetesDespues -and $paquetesDespues.Count -gt 0) {
    Write-Host ("  Paquete en almacen: todavia esta ({0})." -f ($paquetesDespues -join ', '))
    $reinicioNecesario = $true
} elseif ($null -ne $paquetesDespues) {
    Write-Host '  Paquete en almacen: ya no esta.'
}

$ctl = Buscar-OhfilterCtl $RutaCtl
if ($ctl -and $hayDriver -and -not $WhatIfPreference) {
    $salidaVersion = & $ctl version 2>&1
    if ($LASTEXITCODE -eq 0) {
        Write-Host '  Dispositivo \\.\OpenHotspotFilter: TODAVIA responde (driver aun cargado).'
        Write-Host '  Reinicia Windows para descargarlo del todo.'
        $reinicioNecesario = $true
    } else {
        Write-Host '  Dispositivo \\.\OpenHotspotFilter: ya no responde (correcto).'
    }
} elseif (-not $ctl) {
    Write-Host '  Dispositivo: no comprobado (falta ohfilterctl.exe compilado).'
}

if (-not $WhatIfPreference -and $hayDriver) {
    Write-Host ''
    Write-Host 'Esperando unos segundos a que la red se asiente...'
    Start-Sleep -Seconds 5
}
Write-Host ''
Write-Host 'Foto de red DESPUES de desinstalar:'
$fotoDespues = Obtener-FotoRed
$fotoDespues | ForEach-Object { Write-Host $_ }
$puertaDespues = Hay-PuertaDeEnlace

$redIntacta = $true
if (($puertaAntes -eq $true) -and ($puertaDespues -eq $false)) {
    $redIntacta = $false
    Write-Host ''
    Write-Host 'ATENCION: antes habia puerta de enlace y ahora no. Espera un minuto'
    Write-Host '(DHCP puede tardar), comprueba el cable/Wi-Fi y, si no vuelve,'
    Write-Host 'reinicia Windows. Guarda esta salida completa para diagnosticarlo.'
} elseif (($null -ne $puertaAntes) -and ($puertaAntes -eq $puertaDespues)) {
    Write-Host ''
    Write-Host 'Comparacion: la puerta de enlace esta como antes. Red intacta.'
}

if (-not $WhatIfPreference) {
    try {
        $carpetaLog = Join-Path $env:ProgramData 'OpenHotspot\driver'
        if (-not (Test-Path $carpetaLog)) {
            New-Item -ItemType Directory -Path $carpetaLog -Force | Out-Null
        }
        $rutaLog = Join-Path $carpetaLog ('desinstalar-{0}.txt' -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
        @('Foto de red ANTES de desinstalar ohfilter:') + $fotoAntes +
            @('', 'Foto de red DESPUES de desinstalar ohfilter:') + $fotoDespues |
            Set-Content -Path $rutaLog -Encoding ASCII
        Write-Host "Fotos de red guardadas en: $rutaLog"
    } catch {
        Write-Host 'AVISO: no se pudieron guardar las fotos de red en disco (no es grave).'
    }
}

# --- Opcionales: test-signing y certificado (solo si se piden) -------------------------

if ($QuitarTestSigning) {
    $testSigning = Obtener-TestSigning
    if ($testSigning -eq $false) {
        Write-Host ''
        Write-Host 'Test-signing ya estaba desactivado; nada que quitar.'
    } elseif ($null -eq $testSigning) {
        Write-Host ''
        Write-Host 'AVISO: no se pudo leer el estado de test-signing; no se ha tocado el arranque.'
    } else {
        Write-Host ''
        Write-Host 'Quitar test-signing es un cambio de arranque (bcdedit /set testsigning off):'
        Write-Host '  - desaparecera el aviso "Modo de prueba" del escritorio;'
        Write-Host '  - ningun driver de prueba podra cargar (ohfilter incluido);'
        Write-Host '  - requiere REINICIAR para que surta efecto.'
        if (-not (Confirmar 'Desactivar test-signing ahora?')) {
            Write-Host 'Test-signing se deja como estaba.'
        } elseif ($PSCmdlet.ShouldProcess('arranque de Windows', 'bcdedit /set testsigning off')) {
            & $script:Bcdedit /set testsigning off
            if ($LASTEXITCODE -ne 0) {
                Salir-ConError "bcdedit fallo (codigo $LASTEXITCODE); test-signing sigue activado."
            }
            Write-Host 'Test-signing desactivado. Reinicia para que surta efecto.'
            $reinicioNecesario = $true
        }
    }
}

if ($QuitarCertificado) {
    # Por defecto quita raiz Y hoja del proyecto (huellas conocidas);
    # con -RutaCertificado/-HuellaCertificado, solo ese certificado.
    $huellas = @()
    if ($RutaCertificado) {
        if (-not (Test-Path $RutaCertificado)) {
            Salir-ConError "no existe el certificado indicado: $RutaCertificado"
        }
        $bytes = [IO.File]::ReadAllBytes((Resolve-Path $RutaCertificado).Path)
        $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(
            (,$bytes))
        $huellas = @($cert.Thumbprint)
        Write-Host ''
        Write-Host ("Certificado a quitar: {0} (huella {1})" -f $cert.Subject, $cert.Thumbprint)
    } elseif ($HuellaCertificado) {
        $huellas = @(($HuellaCertificado -replace '\s', '').ToUpperInvariant())
    } else {
        $huellas = @('901939E87172F757C6B1D46569B415E1AF0725C8',
                     'BC630D74058B6342DCDC9DAF48B9FF6C46BF5658')
        Write-Host ''
        Write-Host 'Certificados del proyecto a quitar (raiz y hoja de prueba).'
    }
    Write-Host 'AVISO: si otros drivers de prueba usan este mismo certificado,'
    Write-Host 'dejaran de poder instalarse/cargar al quitarlo.'
    if (-not (Confirmar 'Quitar el/los certificado(s) de Raiz de confianza y Editores de confianza?')) {
        Write-Host 'El certificado se deja como estaba.'
    } else {
        $quitadoDeAlguno = $false
        foreach ($huella in $huellas) {
            foreach ($almacen in @('Cert:\LocalMachine\Root', 'Cert:\LocalMachine\TrustedPublisher')) {
                $encontrados = @(Get-ChildItem $almacen -ErrorAction SilentlyContinue |
                    Where-Object { $_.Thumbprint -eq $huella })
                if ($encontrados.Count -eq 0) {
                    Write-Host "  $huella no estaba en $almacen."
                } elseif ($PSCmdlet.ShouldProcess($almacen, "quitar certificado $huella")) {
                    foreach ($c in $encontrados) {
                        Remove-Item -Path (Join-Path $almacen $c.Thumbprint) -Force
                    }
                    Write-Host "  $huella quitado de $almacen."
                    $quitadoDeAlguno = $true
                }
            }
        }
        if (-not $quitadoDeAlguno -and -not $WhatIfPreference) {
            Write-Host '  Ningun certificado estaba en los almacenes; nada que quitar.'
        }
    }
}

Write-Host ''
if (-not $redIntacta) {
    Write-Host 'Driver desinstalado, pero la red no se recupero del todo: revisa el aviso de arriba.'
    exit 1
}
if ($reinicioNecesario) {
    Write-Host 'Driver desinstalado. REINICIA Windows para completar la limpieza'
    Write-Host '(descargar el filtro y/o aplicar el cambio de arranque).'
    exit 3
}
Write-Host 'Driver ohfilter desinstalado y red intacta. El modo ICS no se ha tocado.'
if (-not $QuitarTestSigning) {
    Write-Host 'Nota: test-signing sigue como estaba. Para quitarlo:'
    Write-Host '  .\scripts\driver\desinstalar-driver.ps1 -QuitarTestSigning'
}
exit 0
