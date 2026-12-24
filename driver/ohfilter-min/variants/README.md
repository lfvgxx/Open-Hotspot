# ohfilter-min variants — matriz 487 (una variable por variante)

Contexto: `ohfilter-min.sys` (mismo código mínimo, etapa 99) también
dio **ERROR 487** sin etapa en el MiniOS 19045 de Leo, con firma
Valid, test-signing activo, Secure Boot desactivado y HVCI
desactivado (`Enabled=0`). Es la imagen/toolchain cruzado
(clang/lld + kits 26100) o el entorno.

Comparación contra drivers reales del kit (`busenum.sys`,
`wimmount.sys`, enlazados con link.exe WDK): diferencias en
FileAlignment (512 nuestro vs 4096), SizeOfHeaders (1024 vs 4096),
DllCharacteristics (0x81E0 con FORCE_INTEGRITY+TERMINAL_SERVER_AWARE
vs 0x4160 con GUARD_CF), subsistema 10.0 (busenum también 10.0;
wimmount 6.0), sin `.rsrc`/debug, GuardFlags load config 0x100 vs
0x51c500, DependentLoadFlags 0 vs 0xb, secciones sin
MEM_NOT_PAGED y `INIT` sin MEM_DISCARDABLE. CheckSum ya calculado
(no cero) y COFF Characteristics 0x22 idénticas.

Cada variante cambia **una** variable respecto al mínimo original.
Todas firmadas hoja+raíz, `osslsigncode verify` OK.

| Variante | Cambio único | Bytes | SHA-256 |
|---|---|---:|---|
| min1 | Sin FORCE_INTEGRITY (`/integritycheck:no`, DllChar 0x8160) | 8 040 | `123c3c288c93e33eab2b3e764f21f6bb931bbe164e6d18e717ed0547cebda27f` |
| min2 | Subsistema NATIVE 6.0 (`/subsystem:native,6.0`) | 8 040 | `6759c2c1ec5cc3eee47320a859bbcefe84077c98670c052a9a8bec25b469a952` |
| min3 | FileAlignment 4096 (`/filealign:4096`, SizeOfHeaders 4096) | 31 080 | `4250263546c912b816a9401d5d38083c6b942e77e5276884d78dcc746c7e4539` |
| min4 | Sin load config (directorio LoadConfig a cero) | 8 040 | `371add491ff96d43da6ad4a366b2ad6c947583d8b5cc511bd3977fb3eeb94471` |
| min5 | Con recurso de versión `.rsrc` (VS_VERSION_INFO) | 9 064 | `355a381665a438c4d76d1a30a2aa6f81550c358266354cf0b291e8e21c603d90` |
| min6 | `INIT` descartable (`/section:INIT,erd`, Char 0x62000020) | 8 040 | `de93a8d5dfd8b36c823a5b5192e4ee8c9826d3812a6794fd930d8cca4f3f1e71` |

## Prueba por variante (PowerShell administrador)

Sustituir `minN` por la variante. Sin INF ni bindings; no toca la red.

```powershell
cd "D:\Programacion\Mis Proyectos\Open Hotspot"
Copy-Item .\driver\ohfilter-min\variants\minN.sys C:\Windows\System32\drivers\ohfilter-min.sys -Force
sc.exe create OhFilterMin type= kernel start= demand binPath= C:\Windows\System32\drivers\ohfilter-min.sys
sc.exe start OhFilterMin
sc.exe query OhFilterMin
Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\OhFilterMin" | Format-List LastInitStage,LastInitStatus
sc.exe stop OhFilterMin
sc.exe delete OhFilterMin
Remove-Item C:\Windows\System32\drivers\ohfilter-min.sys -Force
```

Éxito: RUNNING + etapa 99. Orden recomendado: **min3, min1, min2,
min4, min6, min5** (FileAlignment es la diferencia estructural
mayor frente a link.exe WDK; FORCE_INTEGRITY la segunda). Si una
carga, esa variable es la causa y se aplica al ohfilter real. Si
ninguna carga, el siguiente paso es combinar min3+min1+min2 o
sospechar del entorno MiniOS (p. ej. política CI recortada).
