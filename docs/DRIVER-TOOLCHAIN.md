# Toolchain del driver `ohfilter.sys` — opciones y recomendación

Cómo compilar y firmar (de prueba) el driver NDIS 6.30 LWF x64 para
Windows 10 sin que Leo tenga que instalar Visual Studio/WDK en su PC
(MiniOS recortado, sin Hyper-V, internet lento). Conclusión corta:
**la compilación cruzada en la VM Linux funciona y ya está montada**;
el driver real ya compila, está firmado de prueba y tiene catálogo
SHA-256 propio; queda pendiente la primera carga real en el PC de
Leo, que es la puerta de validación de firma y catálogo.

## Opción A — Visual Studio + WDK en el PC de Leo

Vía oficial de Microsoft («Download the Windows Driver Kit»,
https://learn.microsoft.com/en-us/windows-hardware/drivers/download-the-wdk):

1. Visual Studio 2022 Community (para WDK 26100.6584; el WDK 28000
   pide VS 2026) con la carga de trabajo **«Desktop development with
   C++»** y, en Componentes individuales, **Windows Driver Kit**
   (extensión VSIX) y las libs Spectre x64/x86 que pide el WDK.
2. Windows SDK con el **mismo build** que el WDK (p. ej. 26100).
3. WDK (MSI) o el paquete NuGet `Microsoft.Windows.WDK.x64` dentro
   del proyecto.

Tamaños: Microsoft declara 850 MB–210 GB según componentes, con
instalaciones típicas de 20–50 GB; solo la carga C++ ronda ~10–12 GB
en disco y varios GB de descarga, más SDK (~2 GB instalado) y WDK.
La alternativa sin IDE, **EWDK** (Build Tools + SDK + WDK en una ISO
autocontenida), pesa ~15–20 GB de descarga. Con el internet de Leo y
un Windows recortado (MiniOS puede carecer de componentes que el
instalador de VS da por supuestos), esta vía es la más lenta y la que
más riesgo tiene de fallar a mitad de instalación. A cambio es la
única soportada oficialmente: MSVC, Inf2Cat, SignTool, WinDbg,
Driver Verifier y análisis estático del WDK.

## Opción B — Compilación cruzada en la VM Linux (montada)

En `~/workspace/tools/wdk-cross/` de la VM (README completo allí con
versiones, URLs, hashes y cómo reproducirlo con `bin/setup.sh`):

- **clang-cl + lld-link** (LLVM 23.1.8, ya presente en la VM) con
  `--target=x86_64-pc-windows-msvc /kernel /GS`.
- Cabeceras y libs **oficiales** de Microsoft vía NuGet:
  `Microsoft.Windows.WDK.x64`, `Microsoft.Windows.SDK.CPP` y
  `Microsoft.Windows.SDK.CPP.x64`, todos **10.0.26100.6584**
  (309 MB descargados en total, SHA-256 fijados en el script).
  Traen `ndis.h`, `ntoskrnl.lib`, `ndis.lib`, `hal.lib`,
  `BufferOverflowK.lib`, etc. Su licencia permite desarrollar drivers
  para Windows pero no redistribuir el kit: los kits no van al repo,
  solo se entrega el `.sys` compilado de código propio. Microsoft
  documenta el NuGet para VS en Windows; usarlo desde Linux no es un
  escenario soportado oficialmente.
- **llvm-mingw** evaluado y descartado: aporta el mismo LLVM y
  cabeceras mingw de modo usuario, no las kernel NDIS oficiales.

Demostrado el 2026-12-24 con un LWF mínimo pass-through de prueba
(fuera del repo): compila a `.sys` PE32+ nativo x64 (subsistema NT
native, entry `DriverEntry`, imports solo `ntoskrnl.exe` y
`NDIS.SYS`) y se firma en Linux con Authenticode SHA-256 embebida y
certificado autofirmado de prueba, verificado localmente.

Comando para compilar un driver:

```bash
~/workspace/tools/wdk-cross/bin/build-driver.sh <fuente.c> [salida.sys] [extra.lib ...]
# varios .c: OH_EXTRA_SOURCES="a.c b.c" build-driver.sh main.c ohfilter.sys
```

No hace falta `.def` (un LWF no exporta símbolos). El
`driver/ohfilter/ohfilter.c` real compila ya con 0 errores y 0
warnings propios (2026-12-24), tras corregir contra las cabeceras
oficiales: `MediaConnectState`, `OidRequestHandler` y hermanos (no
`OID…`), el OID interno de MAC sin `NdisAllocateOidRequest`/
`NdisFreeOidRequest` (no existen en el WDK: pool propio no paginado,
`Header.Size = NDIS_SIZEOF_OID_REQUEST_REVISION_1`, puntero en
`SourceReserved` copiado por bytes) y, hasta la corrección 4 (ERROR 487), el enlace con `wdmsec.lib`
(`IoCreateDeviceSecure`); desde entonces sin wdmsec y con entry
`GsDriverEntry` (cookie /GS) en `build-driver.sh`. Comando usado:

```bash
~/workspace/tools/wdk-cross/bin/build-driver.sh \
  driver/ohfilter/ohfilter.c ohfilter.sys
```

Resultado: PE32+ nativo x64, subsistema NT native, imports solo
`ntoskrnl.exe` y `NDIS.SYS`; firmado, 27 104 bytes (hashes del
paquete en docs/FASE3-DRIVER-V0.md).

## Firma de prueba y el `.cat` pendiente

Dos comprobaciones distintas en Windows:

1. **Cargador kernel**: exige la firma embebida en el `.sys`
   (o firma de Microsoft). En test-signing basta un certificado
   autofirmado si el PC lo confía: Secure Boot desactivado,
   `bcdedit /set testsigning on`, reinicio, e instalar el `.cer`
   público en Local Machine → **Trusted Root** y **Trusted
   Publishers**. Esto se genera en la VM con **osslsigncode 2.8**
   (extraído del paquete .deb oficial de Debian a
   `tools/osslsigncode-2.8/`, sin instalar en el sistema) como
   firmador principal del `.sys`, y `bin/sign-sys.py` (código
   propio) solo como respaldo: su hash Authenticode estuvo mal
   hasta el 2026-12-24 (cabecera hasta el fin de la tabla de
   secciones en vez de `SizeOfHeaders`; Windows: HashMismatch /
   0x80096002) y su verificación compartía el error. Regla desde
   entonces: **toda firma entregada pasa `osslsigncode verify`
   antes de salir de la VM**, venga del firmador que venga.
2. **Instalación del paquete INF**: `CatalogFile=ohfilter.cat` exige
   un catálogo firmado que cubra INF+SYS finales; la firma embebida
   **no** sustituye al catálogo para pnputil/INetCfg. Orden correcto:
   firmar `.sys` → generar `.cat` → firmar `.cat` → no tocar nada.

Generar el `.cat` en Linux era el hueco abierto (`Inf2Cat.exe`/
`makecat.exe` de los kits son binarios Windows; `generate-cat-file`
de LINBIT no se ejecutó por no superar la comprobación de riesgo
de la sesión y sigue sin usarse; osslsigncode sí se usa desde el
2026-12-24, ver arriba). Se
resolvió con un generador propio, `driver/tools/make-cat.py`
(código original): construye el PKCS#7 `CatalogList` SHA-256 con la
misma estructura que un catálogo oficial de los kits
(`delta.cat` del WDK, analizado campo a campo: cabecera, atributos
de miembro `File`/GUID de sujeto/`SpcIndirectDataContent`, `OSAttr
2:10.0`), firma con el certificado de prueba y verifica hashes,
`messageDigest` y firma RSA. Sin page hashes de PE (opcionales).
Confianza media hasta que Windows lo acepte en la primera
instalación; el plan B (INF sin `CatalogFile` apoyándose en la
firma embebida, o Inf2Cat en un Windows con WDK) está en
docs/FASE3-DRIVER-V0.md.

Instalación: un LWF es un componente NetService y Microsoft exige
INetCfg para instalarlo/desinstalarlo (`netcfg -l ohfilter.inf -c s
-i nt_ohfilter` / `netcfg -u nt_ohfilter`); SetupAPI/`pnputil` no lo
instala en Windows 10 (el Driver Store vía INetCfg exige build
≥ 25319). Los scripts `scripts/driver/` ya usan `netcfg` y buscan
primero el paquete en `driver/ohfilter/package/`.

## Recomendación y riesgos

- **Seguir con la opción B** para iterar: cero descarga para Leo,
  compilación en segundos, paquete `.sys`+`.inf`+`.cat`+`.cer`
  firmado de prueba en `driver/ohfilter/package/`. La primera
  instalación en el PC de Leo valida firma embebida, catálogo e
  instalación con `netcfg` de una vez, con desinstalación probada
  en la guía.
- Riesgos: escenario no soportado por Microsoft (clang puede generar
  código que MSVC no generaría; sin PREfast/SDV ni Driver Verifier en
  la VM); firma casera sin validar hasta la primera carga real
  (error 577 si Windows la rechaza); un fallo del driver es BSOD en
  el PC de Leo, así que cada entrega debe ser pass-through primero y
  con desinstalación probada.
- Para distribuir fuera del PC de Leo haría falta firma de Microsoft
  (attestation/WHQL vía Partner Center, con certificado EV/OV y
  cuenta de desarrollador): el test-signing no sirve para terceros.
- La opción A queda como plan B si la cruzada choca con un límite
  real (p. ej. depuración kernel seria o análisis estático), asumiendo
  su coste de descarga e instalación en MiniOS.

## Fuentes

- Install the WDK using NuGet — https://learn.microsoft.com/en-us/windows-hardware/drivers/install-the-wdk-using-nuget
- Download the WDK / EWDK — https://learn.microsoft.com/en-us/windows-hardware/drivers/download-the-wdk
- NDIS 6.0 Filter Driver (sample) — https://learn.microsoft.com/en-us/samples/microsoft/windows-driver-samples/ndis-60-filter-driver
- NDIS Filter Driver Installation — https://learn.microsoft.com/en-us/windows-hardware/drivers/network/ndis-filter-driver-installation
- INF Version Section (`CatalogFile`) — https://learn.microsoft.com/en-us/windows-hardware/drivers/install/inf-version-section
- Test signing — https://learn.microsoft.com/en-us/windows-hardware/drivers/install/how-to-install-test-signed-driver-for-setup-and-boot
- llvm-mingw — https://github.com/mstorsjo/llvm-mingw/releases
- osslsigncode — https://github.com/mtrojnar/osslsigncode
- generate-cat-file (LINBIT) — https://github.com/LINBIT/generate-cat-file
