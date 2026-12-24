# Decisiones y resultados — Fase 0

Se rellena con los resultados reales de los spikes en el PC de Leo.

| Pregunta | Resultado | Fecha |
|---|---|---|
| ¿El adaptador soporta Wi-Fi Direct legacy (spike A)? | **Sí**: AP arrancó (Estado: Started) en el Realtek RTL8188FTV | 2026-12-23 |
| ¿El móvil ve el SSID y se asocia? | **Sí**: el celular se conectó a OpenHotspot-Test sin problemas; petición de conexión registrada 22:11. Sin internet, como se esperaba (spike B) | 2026-12-23 |
| ¿ICS comparte internet hacia el AP (spike B)? | **Sí**: con upstream USB tethering (Ethernet 2, 192.168.224.x) el celular cliente navegó vía ICS. Ojo: con Connectify instalado su driver LWF (nt_cnnctfy4) bloqueaba el NAT de ICS aunque se parara el servicio y se deshabilitara el binding; tras desinstalar Connectify y reiniciar, funcionó a la primera. SharingInstalled=false si no se ejecuta como administrador | 2026-12-23 |
| ¿Modo repetidor (AP + cliente a la vez)? | **Sí**: upstream Wi-Fi (red «Microsoft», 192.168.137.x) compartido al AP del mismo adaptador; cliente con IP automática 192.168.138.161 y navegación OK. Requirió mover la subred ICS a 192.168.138.1 en el registro (ScopeAddress/ScopeAddressBackup/StandaloneDHCPAddress) + reinicio, limpiar la bandera residual IsIcsPublic en WMI root/Microsoft/HomeNet (Get-WmiObject + Put(); Set-CimInstance no sirve) tras el error 0x80040201 al cambiar de upstream, y reiniciar el servicio SharedAccess | 2026-12-23 |
| ¿Basta la proyección C# de WinRT o hace falta helper nativo? | **Sí, basta C#**: spikes y MVP fase 1 funcionan sin helper nativo | 2026-12-23 |
| MVP fase 1 (app WPF + CLI + Core) | **Probado por Leo en su PC: funcionó de maravilla** | 2026-12-23 |
| Inventario (spike C): SO y SDK | Windows 10 Pro 19045 x64; SDK .NET 10.0.115 (único) | 2026-12-23 |
| Inventario (spike C): adaptador Wi-Fi | Realtek RTL8188FTV USB 802.11n, driver 1030.38.712.2019; red hospedada clásica NO soportada; adaptadores virtuales Wi-Fi Direct presentes (buena señal para el spike A) | 2026-12-23 |
| Inventario (spike C): red actual | Wi-Fi conectado a SSID «Microsoft», puerta 192.168.137.1; Ethernet Intel I219-LM desconectado | 2026-12-23 |
| Fase 2 bloque 1: ¿ServiceBase sin NuGet? | **No**: `System.ServiceProcess.ServiceBase` no está en el ref pack de .NET 10 (reenviado al paquete NuGet). Servicio implementado a mano por P/Invoke a advapi32 (SCM) en `WindowsServiceRunner.cs` | 2026-12-23 |
| Fase 2 bloque 1: DPAPI | Ámbito **máquina** (servicio LocalSystem + app usuario) por P/Invoke a crypt32 (`ProtectedData` tampoco está en el ref pack sin NuGet), + ACL restrictiva en settings.json/clients.json porque DPAPI máquina no distingue usuarios locales. Migración automática desde clave en claro de la fase 1 | 2026-12-23 |
| Fase 2 bloque 1: IPC | Named pipe `OpenHotspot.Service.v1`, JSON por líneas, ACL SYSTEM+Administradores+usuario interactivo local; cliente verifica que el servidor del pipe es SYSTEM o su propio usuario (anti-suplantación) | 2026-12-23 |
| Fase 2 bloque 1: QR | Codificador propio byte UTF-8, nivel M, versiones 1-10 (213 bytes; el payload Wi-Fi máximo ASCII son 208). Verificado en VM extrayendo codewords, síndromes RS a cero y decodificando el payload; falta escaneo real con móvil | 2026-12-23 |
| Fase 2: nombre de cliente no aparecía | ICS no expone concesiones DHCP y ARP solo da MAC/IP. Añadido `ClientNameResolver` en Core: mDNS inverso (PTR 224.0.0.251:5353, bit QU, atado a ScopeAddress), NetBIOS NBSTAT (UDP 137), LLMNR inverso (224.0.0.252:5355) y DNS inverso, en paralelo con timeout 1,5 s, en segundo plano desde `ClientTracker.Refresh`, reintentos 30 s/60 s, persistido en clients.json sin pisar el nombre personalizado. Parseo NBSTAT/PTR y limpieza de nombre verificados en VM con paquetes sintéticos (21 casos); falta la prueba real con el móvil de Leo | 2026-12-24 |
