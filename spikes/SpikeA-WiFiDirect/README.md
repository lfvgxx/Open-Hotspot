# Spike A — AP Wi-Fi Direct legacy desde C#

Pregunta que responde: **¿puede este PC publicar un punto de acceso Wi-Fi
con SSID y contraseña propios usando la API pública
`Windows.Devices.WiFiDirect` en modo legacy, y puede un móvil asociarse?**

Es código desechable de viabilidad, no la app. No comparte internet
(eso es el spike B, con ICS): el móvil se conectará a la red pero sin
salida a internet, y eso es lo esperado en esta fase.

## Cómo funciona

- `WiFiDirectAdvertisementPublisher` con `LegacySettings` activado
  (SSID + passphrase) y `IsAutonomousGroupOwnerEnabled = true`: el PC
  actúa como grupo autónomo, es decir, como un AP WPA2 normal al que
  cualquier móvil puede unirse sin emparejamiento Wi-Fi Direct.
- Escucha `StatusChanged` y traduce los errores típicos
  (`RadioNotAvailable`, `ResourceInUse`) a mensajes accionables.
- Escucha `WiFiDirectConnectionListener.ConnectionRequested` solo para
  registrar intentos de conexión Wi-Fi Direct; los clientes legacy
  (móvil con contraseña) se asocian sin pasar por ahí, así que si no
  ves eventos de cliente pero el móvil dice "conectado", el spike
  igualmente ha funcionado.
- Se mantiene en marcha hasta pulsar Enter, y al salir detiene el
  publisher para no dejar el AP colgando.

## TFM elegido

`net8.0-windows10.0.19041.0`: .NET 8 es LTS y el sufijo
`windows10.0.19041.0` da acceso a las APIs WinRT (Wi-Fi Direct incluida)
sin paquetes NuGet adicionales. Windows 10 22H2 es build 19045, por
encima de 19041, así que es compatible. `build.ps1` adapta el major
al SDK instalado si hace falta.

## Uso

```powershell
# Valores por defecto: SSID "OpenHotspot-Test", clave "openhotspot123"
.\SpikeA-WiFiDirect.exe

# SSID y clave propios:
.\SpikeA-WiFiDirect.exe --ssid MiRed --pass clave12345
```

Ejecutarlo como administrador. Conecta el móvil a ese SSID, comprueba
que se asocia, y pulsa Enter en la consola para detener el AP.
