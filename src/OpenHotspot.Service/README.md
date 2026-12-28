# OpenHotspot.Service — servicio Windows (fase 2, bloque 1)

Servicio que aloja `HotspotEngine` elevado (LocalSystem) y atiende a la app
y a `ohctl` por el named pipe local `\\.\pipe\OpenHotspot.Service.v1`, para
que la interfaz no necesite permisos de administrador y el hotspot sobreviva
a cerrar la app.

- Protocolo IPC, seguridad del pipe, DPAPI y contrato para App/CLI:
  [../../docs/historico/FASE2-BLOQUE1.md](../../docs/historico/FASE2-BLOQUE1.md).
- Sin paquetes NuGet: el protocolo SCM va a mano por P/Invoke a
  `advapi32.dll` (`ServiceBase` no está en el ref pack de .NET 10).
- Autoarranque del hotspot al iniciar el servicio solo si el ajuste
  `AutoStartOnServiceStart` está activado (apagado por defecto).
- Parada limpia del hotspot al parar el servicio o apagar Windows.
- Logs en `%ProgramData%\OpenHotspot\logs`, nunca con la clave Wi-Fi.

## Depurar en consola

```powershell
.\OpenHotspot.Service.exe --console
```

Mismo anfitrión que el servicio, en primer plano (Enter o Ctrl+C para
parar). Para arrancar el hotspot desde aquí hace falta consola de
administrador; el IPC responde sin elevar.

## Instalar

Con el script idempotente (PowerShell de administrador, desde la raíz;
guía completa en [../../docs/historico/FASE2.md](../../docs/historico/FASE2.md)):

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\instalar-servicio.ps1
```

O a mano, consola de administrador, con la ruta real del exe:

```powershell
sc.exe create OpenHotspot binPath= "C:\ruta\OpenHotspot.Service.exe" start= auto DisplayName= "Open Hotspot"
sc.exe description OpenHotspot "Punto de acceso Wi-Fi de Open Hotspot."
sc.exe start OpenHotspot
```

Desinstalar: `scripts\desinstalar-servicio.ps1` (administrador), o a
mano `sc.exe stop OpenHotspot` y `sc.exe delete OpenHotspot`; ninguno
borra ajustes ni logs de `%ProgramData%\OpenHotspot`.
Por defecto corre como LocalSystem, que es lo que necesita.
