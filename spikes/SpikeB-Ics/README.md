# Spike B — Compartir internet con ICS

**Pregunta que responde:** ¿puede Windows (ICS, Internet Connection
Sharing) compartir la conexión upstream hacia el adaptador virtual
Wi-Fi Direct del spike A, para que el móvil conectado a
`OpenHotspot-Test` tenga internet (NAT + DHCP + DNS del sistema)?

Programa de consola en C# original, sin paquetes NuGet: interop COM
late binding con `HNetCfg.HNetShare` (`INetSharingManager`), la API
pública documentada de ICS. Mismo TFM que el spike A:
`net10.0-windows10.0.19041.0`.

## Seguridad: por defecto no toca nada

| Comando | Qué hace |
|---|---|
| `SpikeB-Ics.exe` o `--status` | Solo lista conexiones, estado ICS, IPs, puertas y candidatas upstream/downstream. **No modifica nada** y no necesita administrador. |
| `SpikeB-Ics.exe --upstream "Wi-Fi" --downstream "Conexión de área local* 1"` | Activa ICS: upstream como conexión pública, downstream como privada. Requiere administrador. Antes guarda el estado previo en `spike-b-state.json` junto al `.exe`. |
| `SpikeB-Ics.exe --off` | Revierte exactamente lo que activó, según `spike-b-state.json`, y borra el archivo. Requiere administrador. |
| `SpikeB-Ics.exe --off --upstream "Wi-Fi" --downstream "..."` | Desactiva ICS en esas dos conexiones concretas. |
| `... --force` | Procede pese al conflicto de subred (ver abajo). |

Salvaguardas incorporadas:

- Si ICS ya está activo en **otra** conexión, se niega a tocar nada y
  dice en cuál.
- Si ya está activo exactamente como se pide, lo dice y no cambia nada.
- Si `EnableSharing` falla a mitad, intenta revertir lo activado.
- Sin argumentos explícitos nunca activa ni desactiva nada.

## Compilar

Desde la raíz del proyecto, en PowerShell:

```powershell
dotnet build .\spikes\SpikeB-Ics\SpikeB-Ics.csproj -c Release
```

Ejecutable resultante:
`spikes\SpikeB-Ics\bin\Release\net10.0-windows10.0.19041.0\SpikeB-Ics.exe`

## ⚠️ El conflicto 192.168.137.0/24 (importante en tu red, Leo)

ICS no deja elegir la subred del hotspot: asigna al adaptador privado
la IP de `ScopeAddress`, por defecto **192.168.137.1/24**, y reparte
DHCP/DNS en ese rango.

Tu red actual ya usa justo ese rango: el Wi-Fi está conectado a
«Microsoft» con puerta **192.168.137.1** e IP 192.168.137.197 (esa red
parece a su vez un ICS/hotspot de otro equipo: habría doble NAT, que
en sí no es problema). Si activamos ICS tal cual, el PC tendría dos
interfaces en 192.168.137.0/24 y la puerta .1 duplicada en dos
sitios: lo probable es que `EnableSharing` falle o que el PC y el
móvil pierdan internet por rutas ambiguas.

El programa detecta este conflicto: en `--status` lo avisa, y al
activar **se detiene sin tocar nada** salvo que añadas `--force`.

### Mitigación recomendada: cambiar el rango de ICS

Cambiar `ScopeAddress` a una subred libre, p. ej. **192.168.138.1**,
antes de activar. Es un ajuste conocido de Windows, reversible, pero
toca el registro: haz copia de seguridad primero. En PowerShell
**como administrador**:

```powershell
# 1. Copia de seguridad de la clave (para poder volver atrás)
reg export "HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters" "$env:USERPROFILE\Desktop\sharedaccess-backup.reg"

# 2. Ver los valores actuales (puede que no existan: entonces manda el defecto .137.1)
Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters" |
  Select-Object ScopeAddress, ScopeAddressBackup, StandaloneDHCPAddress

# 3. Cambiar el rango de ICS a 192.168.138.1
Set-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters" -Name ScopeAddress -Value "192.168.138.1"
Set-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters" -Name ScopeAddressBackup -Value "192.168.138.1"
Set-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters" -Name StandaloneDHCPAddress -Value "192.168.138.1"
```

Después reinicia el PC (lo más fiable para que el servicio ICS tome
el nuevo rango) y comprueba con `SpikeB-Ics.exe --status`: debe decir
que el adaptador privado recibirá 192.168.138.1 y ya no avisar del
conflicto.

Notas:

- Este cambio también afecta al **Mobile Hotspot de Windows**, que usa
  el mismo rango: pasaría a dar 192.168.138.1 a sus clientes. Es
  inocuo y reversible.
- Para deshacerlo: importa la copia con
  `reg import "$env:USERPROFILE\Desktop\sharedaccess-backup.reg"`
  (si los valores no existían antes, borra los tres valores creados) y
  reinicia.
- Alternativas sin tocar el registro: compartir desde otra conexión
  que no esté en 192.168.137.0/24 (p. ej. el Ethernet, si lo conectas),
  o cambiar la subred de la red «Microsoft» si es tuya y puedes.
- Probar con `--force` sin mitigar también es válido como experimento:
  es reversible con `--off`, pero espera fallo o pérdida temporal de
  internet en el PC mientras esté activo.

## Orden de la prueba combinada A+B

Primero el spike A y después el B. Motivo: el adaptador virtual
Wi-Fi Direct que hace de downstream aparece/se conecta cuando el AP
está en marcha; con el A activo, `--status` del B permite identificar
cuál de los virtuales («Conexión de área local* 1», «* 10»…) es el
del AP (estado conectado) y enlazar ICS sobre el correcto. Enlazar
ICS sobre un adaptador desconectado puede fallar o no aplicarse.

La guía completa paso a paso está en
[docs/FASE0.md](../../docs/FASE0.md), paso 4 en adelante.
