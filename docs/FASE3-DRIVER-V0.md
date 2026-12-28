# Fase 3 v0 — Driver NDIS propio `ohfilter.sys` (pass-through)

Guía de la primera versión del driver propio de Open Hotspot: qué es,
qué riesgos tiene, cómo instalarlo, cómo probarlo con puertas de
verificación y cómo revertirlo todo. El modo ICS actual (fases 1-2)
sigue siendo el modo estable y **ningún paso de esta guía lo toca**:
si algo sale mal, se desinstala el driver y el PC queda como estaba.

## Por qué un driver propio

El objetivo final es el modo «red propia» completo (NAT, DHCP y DNS
propios, límites y firewall por cliente), como hacen los productos
comerciales de hotspot con su propio driver de filtro. Las vías sin
driver quedaron descartadas para el PC de Leo:

- **ICS** funciona y es el modo estable, pero su DHCP/DNS no se
  pueden apagar conservando su NAT (spike D, [SPIKE-D.md](historico/SPIKE-D.md)):
  no hay nombres de dispositivo fiables, reservas ni bloqueo DNS.
- **WinNAT** (modo «red propia» experimental) exige el proveedor
  NetNat de Hyper-V, y el PC de Leo corre MiniOS (Windows 10 Pro
  19045 recortado) **sin Hyper-V ni WinNAT**: en ese PC ese modo no
  puede arrancar.

Queda la vía del driver propio: un filtro ligero NDIS (LWF) escrito
desde cero (clean-room, sobre documentación pública de Microsoft)
que con el tiempo hará el NAT. La v0 es deliberadamente el paso más
pequeño y seguro posible.

## Qué hace y qué no hace la v0

**Hace:**

- Se enlaza como filtro ligero NDIS a los adaptadores de red y deja
  pasar todo el tráfico **sin modificarlo** (pass-through).
- Cuenta paquetes y bytes TX/RX por adaptador. «Paquetes» = número
  de `NET_BUFFER` que atravesaron el filtro; «bytes» = suma de
  `NET_BUFFER_DATA_LENGTH` (incluye cabecera L2, excluye FCS). Con
  LSO un `NET_BUFFER` puede representar varios segmentos TCP: los
  bytes son exactos, los paquetes cuentan `NET_BUFFER`s.
- Expone un dispositivo de control `\\.\OpenHotspotFilter` con tres
  IOCTLs (versión, contadores, reset) que usa `ohfilterctl.exe`.

**No hace (todavía):**

- No hace NAT, no bloquea ni inyecta paquetes, no limita velocidad,
  no conoce clientes del hotspot ni toca DHCP/DNS.
- No sustituye a ICS: el hotspot sigue funcionando igual que antes,
  con el driver contando de fondo. Si el driver se desinstala, no
  cambia nada funcional.

La gracia de la v0 es probar en el PC real todo el ciclo de vida —
firma de prueba, instalación con `netcfg` (INetCfg), enlace a los
adaptadores (incluido el virtual Wi-Fi Direct y el Realtek USB),
contadores subiendo con tráfico real y desinstalación limpia —
antes de escribir una sola línea de NAT en kernel.

## Contrato IOCTL (resumen)

Definido en `driver/ohfilter/ohfilter_ioctl.h` y espejado en
`src/OpenHotspot.FilterCtl/Contract.cs`. Si cambia uno, cambia el
otro.

| IOCTL | Código | Entrada | Salida |
|---|---|---|---|
| `OHFILTER_IOCTL_GET_VERSION` | `0x00126000` | `OHFILTER_REQUEST` (8 B) | `OHFILTER_VERSION_INFO` (24 B) |
| `OHFILTER_IOCTL_GET_COUNTERS` | `0x00126004` | `OHFILTER_REQUEST` (8 B) | `OHFILTER_COUNTERS` (10520 B) |
| `OHFILTER_IOCTL_RESET_COUNTERS` | `0x0012A008` | `OHFILTER_REQUEST` (8 B) | — (pone a cero todo) |

- `CTL_CODE(FILE_DEVICE_NETWORK, 0x800..0x802, METHOD_BUFFERED, …)`;
  lectura para GET_*, escritura para RESET.
- Toda petición lleva `{ Size = 8, Version = 1 }`
  (`OHFILTER_PROTOCOL_VERSION`); el driver rechaza tamaños o
  versiones que no sean los exactos. Estructuras de tamaño fijo, sin
  punteros, alineación Pack=8, con aserciones de tamaño en la
  cabecera.
- `GET_COUNTERS` devuelve hasta 32 adaptadores (`AdapterCount`,
  `TotalAdapters` y bandera de truncado si hay más), cada uno con
  nombre visible, `\DEVICE\{GUID}`, NetLuid, IfIndex, estado del
  filtro, estado de enlace, MAC y contadores TX/RX de 64 bits.
- El dispositivo `\\.\OpenHotspotFilter` solo lo pueden abrir
  administradores y SYSTEM (ACL del driver); `ohfilterctl` sin
  elevar explica que falta administrador en vez de fallar en seco.
  El servicio del driver se llama `OpenHotspotFilter`
  (`sc.exe query OpenHotspotFilter`) y el ComponentId del INF es
  `nt_ohfilter`.

## Riesgos reales

- **BSOD posible.** Es código en kernel: un fallo del driver puede
  tumbar Windows entero (pantallazo azul y reinicio), no solo la
  app. Por eso la v0 es pass-through: no modifica, no retiene y no
  inyecta `NET_BUFFER`s, no completa peticiones por su cuenta y no
  toca memoria de user-mode (IOCTLs `METHOD_BUFFERED`). Es la
  superficie de riesgo mínima que aún prueba enlace, conteo e
  IOCTLs; el NAT (pasos siguientes) es donde el riesgo crece y por
  eso va después, con esta base ya probada.
- **Corte de red breve al instalar/desinstalar.** Enlazar o
  desenlazar un filtro NDIS reinicia la pila del adaptador: unos
  segundos sin red y los clientes del hotspot pueden desconectarse.
  No lo pruebes con clientes conectados ni con trabajo sin guardar.
- **Test-signing.** Un driver firmado con certificado de prueba solo
  carga si Windows está en modo test-signing: el escritorio muestra
  «Modo de prueba» y **cualquier** driver firmado con un certificado
  de prueba de confianza podría cargar. Es reversible
  (`desinstalar-driver.ps1 -QuitarTestSigning` + reinicio), pero
  mientras esté activo la postura de seguridad del PC es menor.
- **Secure Boot.** Es incompatible con test-signing: si está
  activado, hay que desactivarlo en el firmware UEFI para probar
  (decisión de Leo; los scripts no lo tocan y abortan si lo ven
  activado). A largo plazo, la salida es firmar el driver de verdad
  (atestación/WHQL) y no necesitar ni test-signing ni tocar Secure
  Boot.
- **MiniOS.** Al ser un Windows recortado, pueden faltar piezas que
  un Windows completo trae (ya pasó con Hyper-V/WinNAT). Si
  `pnputil`, `bcdedit` o los cmdlets de red fallan de forma rara,
  guarda la salida completa: es información, no un callejón sin
  salida. Los scripts degradan con mensajes claros cuando un cmdlet
  no existe.

## Requisitos

- Windows 10 x64 (el PC de Leo: 19045), PowerShell como
  administrador para instalar/desinstalar y para `ohfilterctl`.
- Secure Boot **desactivado** (o arranque BIOS clásico).
- Test-signing activado **y reinicio** antes de instalar (el script
  de instalación lo activa con tu confirmación y se detiene para
  que reinicies).
- El paquete del driver ya compilado y firmado de prueba en
  `driver\ohfilter\package\`: `ohfilter.inf`, `ohfilter.sys`,
  `ohfilter.cat` y `ohfilter.cer` (certificado público; la clave
  privada no viaja). Ojo: por la política de transferencia los
  archivos del paquete llegan con sufijo `.txt`
  (`ohfilter.sys.txt`, `ohfilter.inf.txt`, etc.); quita el `.txt` a
  los cuatro antes de instalar (el contenido y los hashes no cambian
  al renombrar): `Get-ChildItem driver\ohfilter\package\*.txt |
  Rename-Item -NewName { $_.Name -replace '\.txt$','' }` y luego
  `Unblock-File driver\ohfilter\package\*` por si Windows marcó
  los archivos como descargados.
  No edites el INF ni el `.sys` del paquete: el catálogo lleva sus
  hashes y Windows rechazaría el paquete.
- `ohfilterctl.exe` compilado (`build.ps1` compila la solución,
  incluida la herramienta).
- **Punto de restauración** creado antes de empezar (Panel de
  control → Recuperación → Crear un punto de restauración) y
  trabajo guardado: es la red de seguridad si algo va muy mal.
- Saber desinstalar: `scripts\driver\desinstalar-driver.ps1`
  revierte paquete, servicio y (solo si se lo pides) test-signing y
  certificado. Ver «Si algo va mal».

## Prueba paso a paso, con puertas

No sigas a la siguiente puerta si la anterior no pasa. Todo desde la
raíz del proyecto; si los scripts llegaron como `.ps1.txt`,
renómbralos quitando el `.txt`.

### Puerta 0 — Foto inicial y requisitos (sin cambios)

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\driver\comprobar-requisitos.ps1
```

Solo lectura: SO/arquitectura, administrador, Secure Boot,
test-signing, si el driver ya existe, si `ohfilterctl` responde y la
foto de red actual. **Pasa si** el veredicto no lista bloqueos (o
solo falta test-signing, que es lo esperado la primera vez) y la
foto de red es la de siempre. Crea aquí el punto de restauración.

### Puerta 1 — Test-signing + reinicio (si hacía falta)

```powershell
# PowerShell como administrador
powershell -ExecutionPolicy Bypass -File .\scripts\driver\instalar-driver.ps1
```

Si test-signing estaba desactivado, el script pide confirmación, lo
activa y se detiene con código 3. Reinicia, comprueba el aviso «Modo
de prueba» en el escritorio y que la red y el hotspot ICS siguen
funcionando como siempre. **Pasa si** tras el reinicio todo sigue
igual que antes (aún no hay driver instalado).

### Puerta 2 — Instalar el driver

```powershell
# PowerShell como administrador, tras el reinicio de la puerta 1
powershell -ExecutionPolicy Bypass -File .\scripts\driver\instalar-driver.ps1
```

El script hace foto de red antes, instala el certificado de prueba
si se le pasa (o si hay un único `.cer` junto al INF, como en el
paquete), ejecuta `netcfg -v -l ohfilter.inf -c s -i nt_ohfilter`
(INetCfg es la vía que Microsoft exige para filtros NDIS;
SetupAPI/`pnputil` no instala componentes NetService en Windows 10,
solo dejaría el paquete en el almacén sin enlazar), verifica servicio y
dispositivo con `ohfilterctl version`, espera a que la red se
asiente y hace la foto de después comparando la puerta de enlace.
Con `-WhatIf` muestra todo sin cambiar nada. **Pasa si** termina con
«Driver ohfilter instalado», `ohfilterctl version` responde
(driver 0.1, protocolo 1) y la foto de después conserva adaptadores
y puerta de enlace. Un corte de red de unos segundos durante el
enlace es normal.

### Puerta 3 — Red viva y contadores subiendo con tráfico real

```powershell
# PowerShell como administrador
.\src\OpenHotspot.FilterCtl\bin\Release\net10.0-windows10.0.19041.0\ohfilterctl.exe counters
.\src\OpenHotspot.FilterCtl\bin\Release\net10.0-windows10.0.19041.0\ohfilterctl.exe counters --watch 2
```

Con `--watch` en marcha, genera tráfico real: navega, descarga algo
y, la prueba de fuego, arranca el hotspot en modo ICS y conecta el
móvil a navegar. **Pasa si**:

- la red del PC y la del cliente ICS funcionan como sin driver;
- los contadores TX/RX del adaptador upstream y del adaptador
  virtual Wi-Fi Direct suben con el tráfico, con tasas coherentes
  (descargar ⇒ RX del upstream y TX del virtual crecen a la vez);
- los adaptadores aparecen con nombre visible, estado «activo» y
  enlace «conectado» cuando tienen cable/asociación.

Después, `ohfilterctl.exe reset` pone todo a cero y los contadores
vuelven a subir desde ahí.

### Puerta 4 — Desinstalar y red intacta

```powershell
# PowerShell como administrador
powershell -ExecutionPolicy Bypass -File .\scripts\driver\desinstalar-driver.ps1
```

Foto antes, para el servicio, `netcfg -v -u nt_ohfilter` (y
`pnputil /delete-driver` si el paquete estaba en el almacén),
verifica que servicio, paquete y dispositivo ya no están, y
foto después. **Pasa si** termina con «red intacta», `ohfilterctl
version` ya dice que el driver no está instalado, y el hotspot ICS
vuelve a funcionar como siempre. Por defecto no toca test-signing ni
el certificado.

### Puerta 5 (opcional) — Dejar el arranque como estaba

```powershell
# PowerShell como administrador; solo cuando ya no vayas a probar
powershell -ExecutionPolicy Bypass -File .\scripts\driver\desinstalar-driver.ps1 -QuitarTestSigning -QuitarCertificado -RutaCertificado C:\ruta\ohfilter-test.cer
```

Pide confirmación para el cambio de arranque, desactiva
test-signing, quita el certificado de Raíz de confianza y Editores
de confianza, y avisa de que hay que reiniciar. **Pasa si** tras el
reinicio desaparece «Modo de prueba» y todo sigue funcionando.

## Si algo va mal

- **La red no vuelve tras instalar:** espera un minuto (DHCP),
  revisa cable/Wi-Fi y desinstala con
  `desinstalar-driver.ps1`. Si ni así, reinicia. Guarda la salida
  completa de los scripts y las fotos de
  `%ProgramData%\OpenHotspot\driver\`.
- **BSOD al instalar o al arrancar:** anota el código de parada. Si
  Windows arranca, desinstala el driver. Si entra en bucle, arranca
  en **modo seguro** (el filtro no debería cargar), desinstala desde
  ahí o restaura el punto de restauración de la puerta 0. Como
  último recurso, desde el entorno de recuperación (WinRE):
  `bcdedit /set {default} testsigning off` impide que el driver de
  prueba vuelva a cargar.
- **`ohfilterctl` dice «no instalado» con el driver puesto:**
  comprueba `sc.exe query OpenHotspotFilter`, que test-signing sigue activo
  tras el reinicio y que Secure Boot no se reactivó; repite
  `comprobar-requisitos.ps1` como administrador.
- **«Acceso denegado»:** falta PowerShell como administrador (el
  ACL del dispositivo lo exige a propósito).
- **«Versión incompatible»:** driver y `ohfilterctl` no son de la
  misma versión; recompila (`build.ps1`) y reinstala el paquete de
  esa misma versión.

## Estado real del paquete (2026-12-24)

Compilado y firmado en la VM Linux con el toolchain cruzado
(clang-cl/lld LLVM 23 contra cabeceras y libs oficiales WDK/SDK
10.0.26100.6584; detalle en [DRIVER-TOOLCHAIN.md](DRIVER-TOOLCHAIN.md)).
**Nada de esto se ha probado aún en Windows**: la puerta 2 de esta
guía es la primera validación real.

- `ohfilter.c` compila con **0 errores y 0 warnings propios** (los
  warnings restantes son de las cabeceras del WDK). Correcciones
  contra las cabeceras oficiales, sin cambiar diseño ni contrato
  IOCTL: `MediaConnectState` (no `MiniportMediaConnectState`),
  `OidRequestHandler`/`OidRequestCompleteHandler`/
  `CancelOidRequestHandler` (no `OID…`), y el OID interno de MAC ya
  no usa `NdisAllocateOidRequest`/`NdisFreeOidRequest` (no existen en
  el WDK): el `NDIS_OID_REQUEST` se asigna del pool propio no
  paginado, a cero, con `Header.Size =
  NDIS_SIZEOF_OID_REQUEST_REVISION_1`, y el puntero de contexto se
  guarda en `SourceReserved` copiando bytes (es
  `UCHAR[2*sizeof(PVOID)]`). Enlace con `wdmsec.lib` además de
  `ntoskrnl`/`ndis`/`hal`/`BufferOverflowK`.
- `ohfilter.sys` firmado: PE32+ nativo x64, subsistema NT native,
  `FORCE_INTEGRITY`+NX, imports solo `ntoskrnl.exe` y `NDIS.SYS`,
  27 104 bytes. Firma Authenticode SHA-256 embebida con el
  certificado de prueba «Open Hotspot Test Signing» (autofirmado,
  válido 2026-12-24 → 2027-12-24, huella SHA-256
  `BDEC98C5451671D6D0B4F65457DC12C9766A203D064A176E1595F92827AC1573`),
  verificada localmente (hash Authenticode, `messageDigest` y firma
  RSA correctos). Hash Authenticode del `.sys`:
  `8bc86e8dcf131047a4aa095ec00a53e0f1d3878201ec2843d4d0bfd6b365337c`.
- `ohfilter.cat`: generado y firmado con el mismo certificado por
  `driver/tools/make-cat.py`, implementación propia del formato de
  catálogo (PKCS#7 `CatalogList`) contrastada campo a campo contra un
  catálogo oficial de los kits WDK (`delta.cat`): misma cabecera,
  atributos de miembro (`File`, GUID de tipo de sujeto,
  `SpcIndirectDataContent`) y atributo `OSAttr 2:10.0`; sin page
  hashes de PE (opcionales).
  **Corrección 2026-12-24 (error 577):** la primera versión solo
  llevaba entradas SHA-256 y Windows 10 19045 la rechazó al instalar
  («Driver package INF file hash is not present in catalog file»,
  0xE000024B; `sc start` ERROR 577, Signer Score Unsigned). Un
  catálogo versión 2 (MakeCat `CatalogVersion=2`,
  `HashAlgorithms=SHA256`) lleva **cada archivo dos veces**: entrada
  SHA-256 y entrada SHA-1 replicada, porque la búsqueda del hash del
  paquete se hace también en contexto SHA-1. El generador ahora emite
  ambas (4 miembros: INF y SYS en SHA-256 y SHA-1) y el paquete se
  regeneró sin tocar `.sys` ni INF. Verificado en Linux: hashes
  recalculados presentes en ambas entradas, `messageDigest` y firma
  RSA correctos, ASN.1 comparable al oficial. Pendiente la carga real.
- Hashes SHA-256 del paquete entregado en `driver/ohfilter/package/`:

  | Archivo | Bytes | SHA-256 |
  |---|---:|---|
  **Corrección 2 (2026-12-24, 0x800B0109):** con el catálogo v2 ya
  válido, la verificación del `.sys` contra el catálogo falló con
  0x800B0109 (raíz no confiable) y 577, pese a estar el certificado
  autofirmado en Root+TrustedPublisher. Ese certificado era a la vez
  CA (`CA:TRUE`) y hoja firmante con EKU code-signing. Se regeneró
  como cadena de dos niveles estilo makecert/real: raíz CA sin EKU
  (`CN=Open Hotspot Test Root CA`, `ohfilter.cer`, va a Root) + hoja
  `CA:FALSE` con EKU code-signing y Microsoft Kernel Code Signing
  1.3.6.1.4.1.311.10.3.6 (`CN=Open Hotspot Test Signing`,
  `ohfilter-leaf.cer`, va a TrustedPublisher); `.sys` y `.cat` se
  refirmaron con la hoja incluyendo la cadena completa en el PKCS#7
  y atributo `SpcSpOpusInfo`. Verificado en Linux con openssl
  (cadena, EKU, firmas); pendiente la carga real en Windows.

  | Archivo | Bytes | SHA-256 |
  |---|---:|---|
  **Corrección 3 (2026-12-24, HashMismatch / 0x80096002):** con la
  cadena ya instalada e INF exacto (6 243 B), Windows dio
  `Get-AuthenticodeSignature` Status=HashMismatch y setupapi
  «Verifying file against specific (valid) catalog failed»
  0x80096002 (TRUST_E_BAD_DIGEST). Causa: nuestro cálculo del hash
  Authenticode del PE (`sign-sys.py` y `make-cat.py`, mismo código)
  hasheaba la cabecera solo hasta el fin de la tabla de secciones
  (624 B) en vez de hasta `SizeOfHeaders` (1 024 B, relleno
  incluido), y el contador SUM_OF_BYTES_HASHED arrancaba en 624, así
  que el paso de datos extra re-hasheaba 400 bytes duplicados de la
  última sección. Digest erróneo `8bc86e8d…`; el correcto, confirmado
  firmando una copia con osslsigncode 2.8 como referencia dorada, es
  `8f6194e74eb10c2d366471d36e16c443fa18bc7337f82c8a7da6968f5a5603cd`
  (SHA-1 Authenticode `1f75c81110f2661c24614f234c0b06ede4eb14bc`).
  La verificación local anterior daba OK porque compartía el mismo
  cálculo erróneo. Además `sign-sys.py` envolvía el
  `SpcPeImageData` en un [0] EXPLICIT que no va (osslsigncode lo
  rechazaba al parsear). Correcciones: hash hasta `SizeOfHeaders` en
  ambos scripts, sin el [0] extra, y **osslsigncode pasa a ser el
  firmador principal del `.sys`** (extraído del .deb oficial de
  Debian en el toolchain, `tools/osslsigncode-2.8/`); `sign-sys.py`
  queda como respaldo y su salida debe pasar `osslsigncode verify`.
  El `.sys` entregado está firmado con osslsigncode (hoja+raíz,
  `-n "Open Hotspot"`) y el `.cat` regenerado con el hash correcto.
  Evidencia: `osslsigncode verify -CAfile root-cert.pem ohfilter.sys`
  → digest actual = calculado = `8F6194E7…`, «Signature
  verification: ok», «Succeeded». También se añadió `.gitattributes`
  (INF y scripts `eol=lf`, binarios del paquete `binary`) para que
  un checkout Windows no vuelva a convertir el INF firmado a CRLF
  (6 392 B) e invalidar el catálogo. Pendiente la carga real.

  | Archivo | Bytes | SHA-256 |
  |---|---:|---|
  | `ohfilter.sys` | 28 008 | `1749f4b8e353531f8bad1ee1d7b6f788add6d41c3137023149e21a169abc21a7` |
  | `ohfilter.inf` | 6 243 | `be437a377a7f5edc2c19962389e4b18e70616ed40699e7db382ce3284c011d7b` |
  | `ohfilter.cat` | 3 899 | `0eeb2bdd626fab4c82e9602461f2304f59f9cc2909b244e57fc92354e9d3b905` |
  | `ohfilter.cer` (raíz) | 832 | `61e57298b52e023794b6c638d045bbfce8c271dfe781219ee99fdc88c123a36c` |
  | `ohfilter-leaf.cer` | 860 | `5c68b9dcc8f71c376ca010f7e4d52b951b9f85ec7663b32468f64e00e655bfb1` |

### Si Windows rechaza el catálogo (plan B)

Si la puerta 2 falla en `netcfg` con un error de firma/catálogo
(guarda la salida completa y el código), no insistas a ciegas: es
exactamente el riesgo conocido de arriba. Opciones, en orden:

1. **Sin catálogo (experimento documentado, no garantizado):** copia
   `driver\ohfilter\package\` a otra carpeta, borra en la copia la
   línea `CatalogFile = ohfilter.cat` del INF y el propio `.cat`, y
   repite la instalación apuntando a esa copia
   (`instalar-driver.ps1 -RutaInf <copia>\ohfilter.inf`). El paquete
   queda «sin firmar» a ojos de la instalación, pero el `.sys` sigue
   llevando su firma de prueba embebida, que es lo que exige el
   cargador kernel en test-signing (Microsoft: un driver que no es
   boot-start necesita catálogo test-firmado **o** firma embebida de
   prueba). INetCfg podría aun así pedir confirmación o rechazarlo;
   si lo acepta, la v0 se puede probar igual y el catálogo se
   regenera después con Inf2Cat.
2. **Catálogo con Inf2Cat en un Windows con WDK** (o aprobar el uso
   de una herramienta de catálogo ya existente en Linux): genera el
   `.cat` oficial sobre el mismo paquete, fírmalo con el mismo
   certificado y repite la puerta 2. Es la vía segura si el plan B1
   también falla.
3. En ningún caso desactives la comprobación de firmas más allá de
   test-signing ni uses cargadores de drivers sin firmar.


## Qué reportar

La salida completa de cada script (incluido el código de salida si
lo ves), la tabla de `counters --watch` durante tráfico real, si el
cliente ICS navegó con el driver puesto, cualquier BSOD con su
código de parada, y las fotos de red antes/después
(`%ProgramData%\OpenHotspot\driver\*.txt`). Con eso se decide si la
v0 pasa y se sigue con el NAT.

## Siguientes pasos (mapa)

1. **v0 pass-through (esto):** enlace, conteo e IOCTLs probados en
   el PC real; ciclo instalar/desinstalar limpio.
2. **Captura hacia user-mode:** exponer paquetes o eventos al
   servicio (anillo compartido o IOCTL de lectura) para observar el
   tráfico del hotspot sin procesarlo aún en kernel; validar
   clasificación por cliente (MAC/IP) contra el DHCP propio.
3. **NAT en el driver:** tabla de conexiones, reescritura de
   direcciones/puertos, checksums, fragmentación e ICMP; primero
   solo para el adaptador virtual del hotspot, con ICS como
   fallback intacto hasta que las puertas de prueba pasen.
4. **Integración red propia:** DHCP/DNS propios (ya escritos) sobre
   el NAT del driver en vez de WinNAT: nombre de dispositivo,
   reservas y bloqueo DNS funcionando en el PC de Leo.
5. **Límites y firewall por cliente** sobre la tabla de conexiones,
   y **firma real** del driver para jubilar test-signing/Secure
   Boot desactivado.

## Archivos de esta fase

- `driver/ohfilter/` — driver C e INF (`ohfilter_ioctl.h` es el
  contrato); `driver/ohfilter/package/` — paquete instalable
  compilado y firmado de prueba (`.sys`, `.inf`, `.cat`, `.cer`).
- `driver/tools/make-cat.py` — generador/firmante del catálogo
  SHA-256 (ver «Estado real del paquete» abajo).
- `src/OpenHotspot.FilterCtl/` — `ohfilterctl.exe`
  (`version` / `counters [--watch N]` / `reset`).
- `scripts/driver/comprobar-requisitos.ps1` — solo lectura, veredicto.
- `scripts/driver/instalar-driver.ps1` — preflight, certificado,
  `netcfg`, verificación y fotos de red. Idempotente, `-WhatIf`.
- `scripts/driver/desinstalar-driver.ps1` — reversión completa;
  test-signing y certificado solo con switches explícitos.

### Corrección 4 (2026-12-24, ERROR 487 con firma válida)

Con la firma ya válida (`Get-AuthenticodeSignature` Valid, sin
eventos CodeIntegrity 3004 nuevos), `sc start OpenHotspotFilter`
devolvió ERROR 487 (ERROR_INVALID_ADDRESS) y el dispositivo no
existía: el fallo ya no es de firma sino de carga/inicialización.
Auditoría de `DriverEntry`: características NDIS correctas en código
y en el binario (revisión 2, tamaño 224, NDIS 6.30, handlers
completos, UniqueName/ServiceName coincidentes con el INF, enlaces
Enabled en Wi-Fi/Ethernet). Sospechosos corregidos de una vez:
`IoCreateDeviceSecure` de wdmsec.lib (kit 26100; escribe la clase
del dispositivo en el registro) sustituido por `IoCreateDevice` +
DACL explícita SYSTEM/Administradores vía `ZwSetSecurityObject`
antes de crear el enlace simbólico; entry point `GsDriverEntry`
(cookie /GS inicializada, como en el WDK) en vez de `DriverEntry`
directo; `SetOptionsHandler` implementado; `Header.Size` con la
macro de revisión. Además el driver registra su etapa de init en
`HKLM\SYSTEM\CurrentControlSet\Services\OpenHotspotFilter`
(`LastInitStage`: 1 entry, 2 device, 3 seguridad, 4 symlink,
5 registro NDIS, 6 OK; `LastInitStatus`: NTSTATUS) y el instalador
lo imprime distinguiendo 487 (init) de 577 (firma). Paquete:
`.sys` 18 280 B SHA-256
`828580a3c5e1bb67c337c652fbf8285a6feaebded67b945059e9154f76890bb4`,
`.cat` 3 899 B SHA-256
`95f1f93040ac38dc3dc70dda99e9ef2c38e6ea6a3d1bec283ba90d31c18fed03`,
INF y certificados sin cambio. `osslsigncode verify` OK y catálogo
verificado. Pendiente la carga real; un LWF con enlaces habilitados
debe cargar al instalar/reiniciar sin `sc start` manual, y
`ohfilterctl version` es la prueba.

### Corrección 5 (2026-12-24, 487 sin LastInitStage: auditoría de carga)

Tras la corrección 4 el 487 persistió y no apareció
`LastInitStage`: o `DriverEntry` no corre, o el registro de etapa
fallaba en silencio. Auditoría de la imagen (no de la lógica NDIS):
imports solo `ntoskrnl.exe` (29) y `NDIS.SYS` (16), todos presentes
en las `.lib` del kit 26100 y antiguos salvo `ExAllocatePool2`
(Win10 2004+, 19045 lo tiene); PE32+ AMD64, subsistema NATIVE (1)
v10.0, `DllCharacteristics 0x81E0`
(HIGH_ENTROPY_VA|DYNAMIC_BASE|FORCE_INTEGRITY|NX_COMPAT|
TERMINAL_SERVER_AWARE), SectionAlignment 0x1000, FileAlignment
0x200, SizeOfImage 0x9000, secciones `.text` RX / `.rdata` R /
`.data` RW / `.pdata` R / `INIT` RX / `.reloc` R descartable,
relocaciones DIR64 presentes, entry RVA 0x7064 en `INIT`
(`GsDriverEntry` -> inicializa cookie /GS -> `DriverEntry`),
load config 0x148 B con SecurityCookie y GuardCF check/dispatch
apuntando a stubs en `.text` (GuardFlags solo CF_INSTRUMENTED).
Nada en la imagen explica un rechazo del loader de 19045; un import
no resuelto daría 127, no 487.

El punto débil era el propio diagnóstico: copiaba `RegistryPath` a
`g_Ohf` y abría con `ZwOpenKey` ignorando el error. Ahora
`OhfRecordInit` usa ruta fija
`\Registry\Machine\SYSTEM\CurrentControlSet\Services\OpenHotspotFilter`
con `ZwCreateKey` y la etapa 0 se escribe como primera acción de
`DriverEntry`, antes de tocar `g_Ohf`/`RegistryPath`.

Variante de aislamiento `driver/ohfilter-min/ohfilter-min.sys`
(8 040 B, SHA-256
`78423585a12095ab7d5f911787e5f69eae31c462bb25a79ae55cf612492d883d`,
firmada hoja+raíz, `osslsigncode verify` OK): `DriverEntry` solo
registra etapa 99 en su servicio `OhFilterMin` y devuelve éxito;
sin NDIS ni dispositivo, mismo toolchain/PE/load config. Si carga,
el loader acepta nuestras imágenes y el 487 está en el código de
ohfilter; si también da 487 sin etapa 99, el problema es la imagen/
toolchain/entorno (MiniOS) y no la lógica.

Paquete real regenerado: `.sys` 18 280 B SHA-256
`d33a5ecebbc05025e0bb73e053f876a228947d813a796656da0e612bf6a76900`,
`.cat` 3 899 B SHA-256
`7d8e3f168fd8c643ef00cbeab5f0e51b82ea3f0ac70033b26afb2370b28d1de9`,
INF/certs sin cambio, `osslsigncode verify` OK, catálogo v2 OK.

### Corrección 6 (2026-12-24, el mínimo también da 487: matriz de variantes)

Resultado en el PC de Leo: `ohfilter-min.sys` también dio ERROR
487 sin etapa 99 (HVCI `Enabled=0`). No es la lógica: es la
imagen/toolchain cruzado o el entorno MiniOS.

Comparación byte a byte contra drivers reales del kit 26100
(`busenum.sys`, `wimmount.sys`, link.exe WDK). Diferencias del
mínimo nuestro: FileAlignment 512 vs 4096; SizeOfHeaders 1024 vs
4096; DllCharacteristics 0x81E0 (FORCE_INTEGRITY +
TERMINAL_SERVER_AWARE, sin GUARD_CF) vs 0x4160 (GUARD_CF);
subsistema 10.0 (busenum también; wimmount 6.0);
MajorOperatingSystemVersion 10.0 en ambos; sin `.rsrc` ni debug
directory; SizeOfStackReserve 1 MiB vs 256 KiB; load config
0x148 en ambos pero GuardFlags 0x100 (solo CF_INSTRUMENTED) vs
0x51c500, DependentLoadFlags 0 vs 0xb, sin GuardTable/GFIDS;
secciones sin MEM_NOT_PAGED (0x08000000) y `INIT` 0x60000020 sin
MEM_DISCARDABLE vs 0x62000020; VirtualSize/SizeOfRawData
coherentes; CheckSum calculado (no cero); COFF Characteristics
0x22 idénticas; TimeDateStamp real vs reproducible 1981;
tabla de certificados alineada a 8 y al final en ambos.

Matriz en `driver/ohfilter-min/variants/` (una variable por
variante, firmadas hoja+raíz, `osslsigncode verify` OK; detalle y
secuencia en su README): min1 sin FORCE_INTEGRITY, min2
subsistema 6.0, min3 FileAlignment 4096, min4 sin load config,
min5 con recurso de versión, min6 `INIT` descartable. Orden de
prueba recomendado: min3, min1, min2, min4, min6, min5. Ninguna
diferencia es tan claramente «el estándar WDK» como para aplicar
a ciegas al ohfilter real sin saber cuál carga; el paquete real
queda como en la corrección 5 hasta el resultado de la matriz.

### Corrección 7 (2026-12-24, matriz 6/6 487: build MSVC en GitHub Actions)

Resultado de la matriz en el PC de Leo: **min1..min6 dan todas
ERROR 487** sin etapa 99 (firma Valid, test-signing activado,
HVCI off, Secure Boot off). La cabecera PE no era la causa; el
sospechoso es el toolchain cruzado clang/lld o su interacción
con MiniOS.

Nueva ruta principal: compilar con **MSVC + WDK reales en
GitHub Actions** sobre el repo privado `lfvgxx/Open-Hotspot`:

- `.github/workflows/build-driver.yml`: runner `windows-2022`,
  se dispara a mano (`workflow_dispatch`) o al tocar
  `driver/ohfilter/**`, `driver/ohfilter-min/**` o el script.
  Permisos solo `contents: read`, sin secretos.
- `driver/tools/build-driver-msvc.ps1`: descarga los NuGet
  oficiales `Microsoft.Windows.WDK.x64` +
  `Microsoft.Windows.SDK.CPP[.x64]` fijados a
  `10.0.26100.6584` (solo cabeceras/.lib kernel, sin VSIX),
  localiza VS con vswhere, compila con `cl /kernel /GS
  /guard:cf /O2` y enlaza con `link /driver
  /subsystem:native,10.0 /entry:GsDriverEntry /integritycheck
  /guard:cf /debug` contra `ntoskrnl/ndis/hal/BufferOverflowK`.
  El código no necesitó adaptación: ya era C de kernel sin
  extensiones GNU, compilable con ambos toolchains.
- Artefacto `ohfilter-msvc-unsigned`: `ohfilter.sys` y
  `ohfilter-min.sys` **sin firmar** (+ PDBs). La firma de
  prueba se sigue haciendo en la VM con osslsigncode y la
  cadena propia; el catálogo, con `driver/tools/make-cat.py`.
- Equivalente local: `driver/tools/build-driver-msvc.bat`
  (requiere VS con C++; el WDK se baja de NuGet, no se instala).

Orden tras el push: (1) descargar el artefacto del run,
(2) firmar en la VM primero `ohfilter-min.sys` y probarlo en
el PC de Leo (debe dar RUNNING + etapa 99), (3) solo si el
mínimo carga, firmar el `ohfilter.sys` real, regenerar el
catálogo y seguir la secuencia de instalación de esta guía.
Si el mínimo MSVC también diera 487, el problema es el entorno
MiniOS, no el toolchain.

### Corrección 8 (2026-12-24, el mínimo MSVC carga: paquete real MSVC)

Resultado en el PC de Leo: el `ohfilter-min.sys` compilado con
**MSVC + WDK reales en GitHub Actions** y firmado en la VM con
osslsigncode (hoja+raíz) **cargó: servicio RUNNING y
`LastInitStage` 99**. Queda confirmado que el ERROR 487 era del
binario del toolchain cruzado clang/lld (o su interacción con
MiniOS), no del código, la firma ni el entorno.

**Toolchain oficial del driver desde ahora: MSVC/WDK en GitHub
Actions** (`.github/workflows/build-driver.yml` +
`driver/tools/build-driver-msvc.ps1`); artefacto sin firmar,
firma de prueba en la VM con osslsigncode + cadena propia y
catálogo con `make-cat.py`. El build cruzado de la VM queda como
respaldo: compila, pero sus binarios dan 487 en el MiniOS de Leo
y no son ruta de entrega.

Paquete real regenerado con el `ohfilter.sys` MSVC (19 968 B sin
firmar): firmado hoja+raíz, descripción «Open Hotspot»,
`osslsigncode verify -CAfile root-cert.pem` OK (digest
`a770c11c…`); catálogo v2 regenerado (4 miembros SHA-256+SHA-1,
verify OK). INF (6 243 B) y certificados sin cambio.

| Archivo | Bytes | SHA-256 |
|---|---:|---|
| ohfilter.sys | 22 376 | `751358d8bd06ac05cf8e68a88aa02abcc21b776f229d98d305cff0461be0eba9` |
| ohfilter.cat | 3 899 | `ac64149a7d2e4aa4b78b0a516c95e0b8236cf24995c4406813583b1b656c8e1a` |
| ohfilter.inf | 6 243 | `be437a37…011d7b` (sin cambio) |

Siguiente prueba: instalar este paquete en el PC de Leo con la
secuencia habitual (limpieza del paquete anterior + reinicio +
instalador); éxito = `OpenHotspotFilter` RUNNING y
`ohfilterctl version` respondiendo, después contadores.

### Corrección 9 (2026-12-24, etapa 3: STATUS_INVALID_HANDLE)

El `ohfilter.sys` MSVC real cargó pero falló en la etapa 3
(seguridad) con `LastInitStatus` 0xC0000008
(STATUS_INVALID_HANDLE, ERROR 6). Causa: la DACL explícita de la
corrección 4 llamaba a `ZwSetSecurityObject(DeviceObject, ...)`
pasando el `PDEVICE_OBJECT`, pero esa API espera un `HANDLE`.

Corrección: vuelta a la vía estándar `IoCreateDeviceSecure` con
`SDDL_DEVOBJ_SYS_ALL_ADM_ALL`
(`D:P(A;;GA;;;SY)(A;;GA;;;BA)`: SYSTEM y administradores,
GENERIC_ALL, nadie más), `FILE_DEVICE_SECURE_OPEN` y GUID de
clase propio estable `{B5DA59F3-4D71-4331-A47C-1F09BAA4BFC5}`
para override administrativo. La DACL se aplica atómicamente al
crear el objeto; las etapas DEVICE/SECURITY registran el mismo
Status. Requiere `wdmsec.lib` (en el WDK de NuGet), añadido a
`driver/tools/build-driver-msvc.ps1`. wdmsec nunca fue el
problema: el ERROR 487 que lo hizo sospechoso era del binario
cruzado clang/lld, como confirmó el mínimo MSVC RUNNING.

Etapas 4-6 auditadas sin cambios: symlink
`\DosDevices\OpenHotspotFilter` → `\Device\OpenHotspotFilter`,
características NDIS 6.30 rev. 2 con handlers completos y
`NdisFRegisterFilterDriver` con rollback en orden inverso.

### Corrección 10 (2026-12-24, BSOD al instalar/enlazar: RESOURCES en RX)

Al instalar el paquete con `IoCreateDeviceSecure` en el MiniOS 19045
de Leo hubo pantallazo azul al enlazar. Sin minidump ni stop code
(el servicio ni siquiera quedó instalado), la auditoría
(`analysis/OHFILTER-BSOD-AUDIT.md`, contraste clean-room con
Connectify en `analysis/CONNECTIFY-DRIVER.md`) señala un bug clásico
RESOURCES en `OhfReceiveNetBufferLists`, dos manifestaciones:

1. No-Running: se llamaba a `NdisFReturnNetBufferLists` sin mirar
   `NDIS_RECEIVE_FLAGS_RESOURCES`. Con RESOURCES el contrato NDIS
   prohíbe Return (la propiedad vuelve al retornar el handler):
   doble devolución → corrupción de las listas del miniport → BSOD.
2. Running: se incrementaba `OutstandingReceives` y se indicaba con
   los flags verbatim, pero con RESOURCES NDIS no llama a
   `FilterReturnNetBufferLists`: el contador se fugaba, el siguiente
   Pause (netcfg pausa cada pila al enlazar) quedaba PENDING para
   siempre y todo RX posterior caía en la rama del punto 1.

Corrección: con `NDIS_TEST_RECEIVE_CANNOT_PEND`, en Running se
descuentan los pendientes tras retornar
`NdisFIndicateReceiveNetBufferLists` + `OhfMaybeCompletePause`
(patrón TrackReceives del sample de Microsoft); en no-Running no se
tocan los NBLs, solo se descuenta y se retorna. Sin RESOURCES, el
comportamiento no cambia (descuenta Return / Return explícito).

Además, Pause pasa a ser **síncrono** estilo sample/Connectify:
`OhfPause` espera en `PauseEvent` a que los contadores lleguen a
cero y devuelve SUCCESS; nunca PENDING ni `NdisFPauseComplete`
(elimina la ventana de completar antes de retornar PENDING).
`OhfMaybeCompletePause` solo señaliza el evento. Send/SendComplete/
Return revisados por simetría: no hay equivalente RESOURCES en
send (SendComplete siempre llega); añadidas guardas NULL en
SendComplete y Return.

Pendiente: push (dispara Actions), firmar/empaquetar en VM,
reinstalar con tráfico vivo y forzar ciclos pause/restart. Si el
BSOD persiste: build sin OID de MAC, ethernet-only vs wlan-only,
Driver Verifier sobre ohfilter.

### Corrección 11 — Segundo BSOD KMODE en ndis.sys, bisección

Con la corrección 10 instalada, segundo pantallazo:
KMODE_EXCEPTION_NOT_HANDLED, módulo erróneo ndis.sys, sin minidump
(MiniOS). Auditoría profunda: las 19 firmas de handlers coinciden
exactamente con ndis.h 26100 sin casts; PnP/Status correctos; INF
válido e identidades consistentes. Sospechosos restantes: OID de MAC
originado por el filtro tras Restart (work item, NDIS_OID_REQUEST
propio), handlers opcionales OID/directos/PnP/Status, y la ruta
Attach/Restart/Pause en sí.

Bisección por #define, compilada en la misma pasada de Actions
(build-driver-msvc.ps1 produce las 4 imágenes sin firmar):
- ohfilter-nomac.sys: OHF_BISECT_NO_MAC_OID (sin OID de MAC).
- ohfilter-minimal.sys: + OHF_BISECT_MINIMAL_HANDLERS (opcionales a
  NULL; quedan Attach/Detach/Restart/Pause/Send/SendComplete/
  Receive/Return/SetOptions).
- ohfilter-attach.sys: OHF_BISECT_ATTACH_ONLY (minimal + sin MAC).
Orden de prueba segura: attach -> minimal -> nomac -> completo,
firmando/empaquetando cada una en la VM con el mismo INF/catálogo
regenerado, desinstalando entre pruebas y sin tráfico ICS al
instalar. La primera que dé BSOD acota la causa; si ni attach
carga, el problema es Attach/INF/enlace o el entorno.

Hallazgo INF (auditoría completa): monitoring no define FilterClass
según Microsoft; un monitoring se enlaza en cada nivel de la pila
(instancia bajo NWIFI con framing 802.11 crudo y otra encima, más
alrededor de cada modifying), y con "ethernet, wlan" cada instancia
originaba su OID 802.3 al reiniciar. Connectify/sample evitan eso:
modifying/compression, sin wlan (entran por ethernet sobre NWIFI),
SYSTEM_START. Aplicado al INF: FilterType=2, FilterClass=compression,
FilterMediaTypes="ethernet", FilterRunType=2 optional, StartType=1,
DelService en Remove. INF nuevo: 6564 bytes (el catálogo debe
regenerarse con este INF exacto). Además el OID de MAC ahora lleva
RequestHandle=FilterHandle y Timeout=5 (antes NULL/0).


### Corrección 12 — Tercer BSOD: minimal carga, nomac no

Diferencia exacta minimal↔nomac: nomac activa CancelSend, OID
(Request/Complete/Cancel), DevicePnPEventNotify, NetPnPEvent, Status
y DirectOID (Request/Complete/Cancel). SetOptions y datos ya iban en
minimal. Sospechoso principal: el OID de protocolo se reenviaba sin
clonar, rompiendo el contrato de filtro NDIS. Corrección: clonado con
NdisAllocateCloneOidRequest, lista de pendientes, cancelación buscando
en la lista y copia de BytesWritten/Read/Needed al completar (patrón
ndislwf), igual para DirectOID. Variantes de un solo grupo sobre
minimal en Actions: ohfilter-min-oid, -pnp, -cancelsend, -directoid.
Orden de prueba: min-oid (ya con clonado) -> min-pnp ->
min-cancelsend -> min-directoid -> nomac -> completo.
