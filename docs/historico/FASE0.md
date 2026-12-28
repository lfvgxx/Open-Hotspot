# Fase 0 — Guía paso a paso

Objetivo: comprobar en tu PC que (1) conocemos tu adaptador Wi-Fi,
(2) podemos levantar un punto de acceso con SSID propio desde C# y
(3) Windows puede compartir internet hacia ese AP con ICS.

Estado: spike C (inventario) hecho el 2026-12-23; spike A (AP
Wi-Fi Direct) **funcionó** el 2026-12-23: el celular se conectó a
`OpenHotspot-Test`, sin internet, como se esperaba. Sigue el spike B
(paso 4 en adelante).

Todo se hace desde PowerShell en la carpeta del proyecto:
`D:\Programacion\Mis Proyectos\Open Hotspot`

Para abrir PowerShell ahí: abre la carpeta en el Explorador, haz clic
en la barra de direcciones, escribe `powershell` y pulsa Enter.

## Paso 0 — Renombrar los scripts (una sola vez)

Muse no puede escribir scripts `.ps1` directamente en tu PC, así que
llegaron como `.txt`. Renómbralos quitando el `.txt` final:

- `build.ps1.txt` → `build.ps1`
- `scripts\inventario-adaptador.ps1.txt` → `scripts\inventario-adaptador.ps1`
- `gitignore.txt` → `.gitignore`

En PowerShell, desde la carpeta del proyecto:

```powershell
Rename-Item .\build.ps1.txt build.ps1
Rename-Item .\scripts\inventario-adaptador.ps1.txt inventario-adaptador.ps1
Rename-Item .\gitignore.txt .gitignore
```

## Paso 1 — Inventario del adaptador (spike C, solo lectura)

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\inventario-adaptador.ps1
```

- No cambia nada del sistema y no necesita administrador.
- Muestra la información por pantalla y la guarda en
  `scripts\inventario-<fecha>.txt`.
- Deberías ver: tu versión de Windows, los SDK de .NET instalados,
  tus adaptadores con su driver, y la salida de
  `netsh wlan show drivers` (ahí se ve si el driver soporta
  Wi-Fi Direct).

**Repórtame:** el archivo `inventario-*.txt` generado (o pega su
contenido). Con eso confirmamos también qué SDK de .NET tienes.

## Paso 2 — Compilar el spike A

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

- Comprueba que existe `dotnet`, muestra los SDK instalados y compila
  el spike en Release, adaptándose a tu versión de .NET.
- Al terminar imprime la ruta exacta del ejecutable y cómo lanzarlo.
- Si falta el SDK, el script te dice de dónde descargarlo
  (.NET 8 o superior). Con tu conexión, esa descarga puede tardar;
  avísame antes de bajar nada si el script se queja.

**Repórtame:** si compiló bien o, si falló, la salida completa del
script (sobre todo las líneas con `error`).

## Paso 3 — Ejecutar el spike A y conectar el móvil

1. Cierra Connectify y el Mobile Hotspot de Windows si están activos
   (solo puede haber un AP a la vez; si no, verás `ResourceInUse`).
2. Abre PowerShell **como administrador** (clic derecho en el icono →
   "Ejecutar como administrador") y ve a la carpeta del proyecto.
3. Ejecuta el `.exe` que indicó `build.ps1`, sin argumentos para usar
   los valores de prueba:
   - SSID: `OpenHotspot-Test`
   - Clave: `openhotspot123`
4. Deberías ver en consola `Estado del AP: Started` y el mensaje
   "AP activo".
5. En el móvil, busca la red `OpenHotspot-Test` y conéctate con la
   clave. El móvil avisará de que no hay internet: **es normal**, en
   esta fase aún no compartimos la conexión (spike B).
6. Cuando hayas comprobado que se asocia, pulsa **Enter** en la
   consola para detener el AP.

**Repórtame:**
- ¿Apareció el SSID en el móvil? ¿Se conectó con la clave?
- La salida completa de la consola del spike (estados y errores).
- Si el móvil mostró algún error al conectar, cuál.

Con eso rellenamos `docs/decisiones.md` y pasamos al spike B.

## Paso 4 — Compilar el spike B y mirar el estado (sin tocar nada)

```powershell
dotnet build .\spikes\SpikeB-Ics\SpikeB-Ics.csproj -c Release
.\spikes\SpikeB-Ics\bin\Release\net10.0-windows10.0.19041.0\SpikeB-Ics.exe --status
```

- `--status` es solo lectura: lista las conexiones, cuál tiene puerta
  de enlace (candidata upstream), cuáles son los adaptadores virtuales
  Wi-Fi Direct (candidatos downstream) y si ICS ya está activo en
  alguna. No necesita administrador.
- **Aviso esperado en tu red:** tu Wi-Fi ya está en 192.168.137.0/24
  (puerta 192.168.137.1) y ese es justo el rango que ICS quiere usar
  para el hotspot. El programa lo detecta y lo avisa. Lee la sección
  del conflicto en `spikes\SpikeB-Ics\README.md` antes del paso 5:
  la mitigación recomendada es cambiar el rango de ICS a
  192.168.138.1 en el registro (con copia de seguridad) y reiniciar.
  La alternativa es probar con `--force` sabiendo que puede fallar o
  dejarte sin internet temporalmente (reversible con `--off`).

**Repórtame:** la salida completa del `--status`.

## Paso 5 — Prueba combinada A+B (internet en el móvil)

Orden importante: **primero el A, después el B**. El adaptador virtual
Wi-Fi Direct que hace de downstream se conecta cuando el AP está en
marcha; con el A activo identificamos cuál es y enlazamos ICS sobre
el correcto.

1. Arranca el spike A como en el paso 3 (PowerShell como
   administrador, SSID `OpenHotspot-Test`) y déjalo en marcha.
   Conecta el móvil a la red (dirá "sin internet": aún es normal).
2. En **otra** PowerShell como administrador, en la carpeta del
   proyecto, mira el estado para identificar los nombres exactos:

   ```powershell
   .\spikes\SpikeB-Ics\bin\Release\net10.0-windows10.0.19041.0\SpikeB-Ics.exe --status
   ```

   El downstream es el adaptador virtual Wi-Fi Direct en estado
   conectado (p. ej. `Conexión de área local* 1`); el upstream, tu
   conexión con internet (p. ej. `Wi-Fi`).
3. Activa ICS con los nombres exactos que viste:

   ```powershell
   .\spikes\SpikeB-Ics\bin\Release\net10.0-windows10.0.19041.0\SpikeB-Ics.exe --upstream "Wi-Fi" --downstream "Conexión de área local* 1"
   ```

   (Añade `--force` solo si decidiste probar sin mitigar el conflicto
   de subred.) El programa guarda el estado previo en
   `spike-b-state.json` junto al `.exe` antes de tocar nada.
4. En el móvil, desconecta y vuelve a conectar a `OpenHotspot-Test`
   para que pida una IP nueva por DHCP. Debería recibir una IP del
   rango de ICS (192.168.138.x si aplicaste la mitigación, o
   192.168.137.x si no) con puerta .1 de ese rango.
5. Comprueba internet en el móvil: abre una web cualquiera. Revisa
   también que el PC sigue teniendo internet.

**Repórtame:**
- La salida completa del comando de activación.
- La IP que recibió el móvil (en los detalles de la red Wi-Fi).
- ¿Navegó el móvil? ¿El PC mantuvo internet?

## Paso 6 — Revertir todo

En este orden: primero ICS, después el AP.

```powershell
.\spikes\SpikeB-Ics\bin\Release\net10.0-windows10.0.19041.0\SpikeB-Ics.exe --off
.\spikes\SpikeB-Ics\bin\Release\net10.0-windows10.0.19041.0\SpikeB-Ics.exe --status
```

Y pulsa **Enter** en la consola del spike A para detener el AP.
El `--status` final debe mostrar ICS desactivado en todas las
conexiones, como al principio.

## Problemas frecuentes

| Síntoma | Causa probable y solución |
|---|---|
| `dotnet` no se reconoce | Falta el SDK de .NET o PowerShell se abrió antes de instalarlo. Instala el SDK 8+ y abre una ventana nueva. |
| El script `.ps1` no se puede ejecutar | Política de ejecución. Usa exactamente el comando con `-ExecutionPolicy Bypass` de arriba; no hace falta cambiar la política del sistema. |
| `RadioNotAvailable` | Wi-Fi apagado, modo avión, o driver sin soporte Wi-Fi Direct. Enciende el Wi-Fi y revisa el inventario del paso 1. |
| `ResourceInUse` | Otro hotspot activo (Connectify, Mobile Hotspot). Ciérralo y reintenta. |
| El AP arranca pero el SSID no aparece en el móvil | Espera unos segundos y refresca la lista Wi-Fi del móvil. Si sigue sin aparecer, anótalo: puede ser limitación del adaptador/driver y lo analizamos con el inventario. |
| El móvil se conecta y dice "sin internet" | Esperado en el spike A. Internet llega con el spike B (ICS). |
| El spike B avisa de conflicto de subred 192.168.137.0/24 | Tu red upstream ya usa el rango por defecto de ICS. Aplica la mitigación del README del spike B (ScopeAddress a 192.168.138.1 + reinicio) o prueba con `--force` sabiendo el riesgo. |
| `EnableSharing` falla al activar ICS | Sospechosos: conflicto de subred, ICS ya activo en otra conexión, downstream desconectado (¿spike A en marcha?), o consola sin administrador. El programa intenta revertir solo; pega su salida completa. |
| El móvil no recibe IP del rango ICS tras activar | Desconecta y reconecta el Wi-Fi del móvil para forzar DHCP nuevo. Si sigue con IP vieja o sin puerta .1, anota la IP que muestra y repórtala. |
| Al activar ICS el PC pierde internet | Probable conflicto de subred. Revierte con `SpikeB-Ics.exe --off` y aplica la mitigación del registro antes de reintentar. |
| Error al compilar por targeting pack / NuGet | Sin conexión no puede descargar paquetes. El `build.ps1` ya compila contra tu SDK instalado para evitarlo; si aun así pide algo, pásame el error exacto. |
