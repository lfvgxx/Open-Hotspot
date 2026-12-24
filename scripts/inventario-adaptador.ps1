# Inventario de red y adaptador Wi-Fi - Open Hotspot, fase 0 (spike C).
#
# Solo lectura: no cambia ninguna configuracion. Recoge informacion del
# sistema, adaptadores, driver Wi-Fi y capacidades, la muestra por pantalla
# y la guarda en un archivo de texto junto a este script.
#
# Uso:
#   powershell -ExecutionPolicy Bypass -File .\scripts\inventario-adaptador.ps1
#
# No requiere administrador para casi todo; si alguna seccion lo necesita,
# lo indica y el script sigue con el resto.
#
# Nota: texto sin acentos a proposito, para que Windows PowerShell 5.1
# lo lea bien sea cual sea la codificacion del archivo.

$ErrorActionPreference = 'Continue'

$carpeta = Split-Path -Parent $MyInvocation.MyCommand.Path
$sello = Get-Date -Format 'yyyyMMdd-HHmmss'
$salida = Join-Path $carpeta "inventario-$sello.txt"

$lineas = New-Object System.Collections.Generic.List[string]

function Agregar {
    param([string]$Texto)
    $lineas.Add($Texto)
    Write-Host $Texto
}

function Seccion {
    param(
        [string]$Titulo,
        [scriptblock]$Comando
    )
    Agregar ''
    Agregar ('=' * 70)
    Agregar $Titulo
    Agregar ('=' * 70)
    try {
        $resultado = & $Comando 2>&1 | Out-String -Width 200
        if ([string]::IsNullOrWhiteSpace($resultado)) {
            Agregar '(sin salida)'
        } else {
            foreach ($linea in ($resultado -split "`r?`n")) {
                Agregar $linea
            }
        }
    } catch {
        Agregar "No se pudo ejecutar esta seccion: $($_.Exception.Message)"
        Agregar 'Si el error menciona permisos, prueba PowerShell como administrador.'
    }
}

Agregar 'Open Hotspot - inventario de adaptador y red (fase 0)'
Agregar "Fecha: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
Agregar "Equipo: $env:COMPUTERNAME"

Seccion 'Version de Windows' {
    Get-CimInstance Win32_OperatingSystem |
        Select-Object Caption, Version, BuildNumber, OSArchitecture |
        Format-List
}

Seccion 'SDKs y runtimes de .NET (dotnet --info)' {
    if (Get-Command dotnet -ErrorAction SilentlyContinue) {
        dotnet --info
    } else {
        'dotnet no esta en el PATH. Instala el SDK de .NET 8 o superior.'
    }
}

Seccion 'Adaptadores de red (Get-NetAdapter)' {
    Get-NetAdapter -IncludeHidden |
        Sort-Object Name |
        Select-Object Name, InterfaceDescription, Status, LinkSpeed,
                      MacAddress, DriverVersion, DriverDate |
        Format-List
}

Seccion 'Configuracion IP (Get-NetIPConfiguration)' {
    Get-NetIPConfiguration -Detailed | Format-List
}

Seccion 'Driver Wi-Fi y capacidades (netsh wlan show drivers)' {
    netsh wlan show drivers
}

Seccion 'Interfaces Wi-Fi (netsh wlan show interfaces)' {
    netsh wlan show interfaces
}

Seccion 'Red hospedada clasica (netsh wlan show hostednetwork)' {
    netsh wlan show hostednetwork
}

Seccion 'Dispositivos Wi-Fi Direct / virtuales (Get-PnpDevice)' {
    Get-PnpDevice -Class Net -ErrorAction SilentlyContinue |
        Where-Object { $_.FriendlyName -match 'Wi-Fi|Wireless|Direct|Virtual' } |
        Select-Object Status, FriendlyName, InstanceId |
        Format-List
}

Agregar ''
Agregar ('=' * 70)
Agregar 'Fin del inventario.'

$lineas | Out-File -FilePath $salida -Encoding utf8

Write-Host ''
Write-Host "Inventario guardado en: $salida"
Write-Host 'Envia ese archivo (o pega su contenido) para registrar el resultado del spike C.'
