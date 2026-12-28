<#
.SYNOPSIS
  Compila ohfilter.sys y ohfilter-min.sys con MSVC (cl/link) real + WDK.
.DESCRIPTION
  Ruta principal desde 2026-12-24: las imagenes del cross clang/lld de la
  VM dan ERROR 487 al cargar en el MiniOS 19045 de Leo (matriz min1..min6,
  6/6), asi que el driver se compila con el toolchain de Microsoft en
  GitHub Actions (windows-2022) o en un PC con VS+WDK.

  El WDK/SDK se obtiene de los paquetes NuGet oficiales de Microsoft
  (Microsoft.Windows.WDK.x64 + Microsoft.Windows.SDK.CPP[.x64], version
  fijada), sin VSIX ni instaladores: solo cabeceras y .lib kernel.
  MSVC viene de Visual Studio (preinstalado en el runner de Actions).

  Salida SIN FIRMAR en artifacts\driver-msvc\: la firma de prueba se hace
  despues en la VM con osslsigncode + cadena propia, y el catalogo con
  driver\tools\make-cat.py. Sin secretos en CI.
#>
[CmdletBinding()]
param(
    [string]$KitVersion = "10.0.26100.6584",
    [string]$OutDir = ""
)
$ErrorActionPreference = "Stop"
$Repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
if (-not $OutDir) { $OutDir = Join-Path $Repo "artifacts\driver-msvc" }
$Work = Join-Path $env:TEMP "oh-wdk-nuget"
New-Item -ItemType Directory -Force $Work, $OutDir | Out-Null

# --- 1. Kits WDK/SDK desde NuGet oficial (flat container) ---
$pkgs = @(
    "microsoft.windows.wdk.x64",
    "microsoft.windows.sdk.cpp",
    "microsoft.windows.sdk.cpp.x64"
)
foreach ($p in $pkgs) {
    $dest = Join-Path $Work $p
    if (Test-Path (Join-Path $dest "c\Include")) { continue }
    $nupkg = Join-Path $Work "$p.$KitVersion.nupkg"
    $url = "https://api.nuget.org/v3-flatcontainer/$p/$KitVersion/$p.$KitVersion.nupkg"
    Write-Host "Descargando $url"
    Invoke-WebRequest -Uri $url -OutFile $nupkg
    Expand-Archive -Path $nupkg -DestinationPath $dest -Force
}
$Wdk = Join-Path $Work "microsoft.windows.wdk.x64\c"
$Sdk = Join-Path $Work "microsoft.windows.sdk.cpp\c"
$KV = "10.0.26100.0"
foreach ($d in @("$Wdk\Include\$KV\km\ndis.h", "$Sdk\Include\$KV\shared\windef.h")) {
    if (-not (Test-Path $d)) { throw "Falta $d tras desempaquetar NuGet" }
}

# --- 2. Entorno MSVC x64 (vcvars64 de la VS instalada) ---
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw "No se encontro Visual Studio con herramientas C++ x64" }
$vcvars = Join-Path $vs "VC\Auxiliary\Build\vcvars64.bat"
Write-Host "VS: $vs"

# --- 3. Compilar + enlazar cada driver (flags espejo del build cruzado) ---
$includes = @(
    "/I`"$Wdk\Include\$KV\km`"", "/I`"$Wdk\Include\$KV\km\crt`"",
    "/I`"$Wdk\Include\$KV\shared`"", "/I`"$Sdk\Include\$KV\shared`"",
    "/I`"$Sdk\Include\$KV\um`""
) -join " "
$cflags = "/nologo /c /kernel /GS /guard:cf /O2 /W3 /Zi " +
          "/D_AMD64_ /DAMD64 /D_WIN64 /DWIN64 " +
          "/DNTDDI_VERSION=0x0A00000C /D_WIN32_WINNT=0x0A00 /DWIN32_LEAN_AND_MEAN"
$libpath = "$Wdk\Lib\$KV\km\x64"

$ohlibs = "ntoskrnl.lib ndis.lib hal.lib BufferOverflowK.lib wdmsec.lib"
$targets = @(
    @{ Src = "driver\ohfilter\ohfilter.c";         Out = "ohfilter.sys";     Libs = $ohlibs; Defs = "" },
    # Variantes de biseccion BSOD KMODE en ndis.sys (correccion 11):
    @{ Src = "driver\ohfilter\ohfilter.c";         Out = "ohfilter-nomac.sys";   Libs = $ohlibs; Defs = "/DOHF_BISECT_NO_MAC_OID" },
    @{ Src = "driver\ohfilter\ohfilter.c";         Out = "ohfilter-minimal.sys"; Libs = $ohlibs; Defs = "/DOHF_BISECT_NO_MAC_OID /DOHF_BISECT_MINIMAL_HANDLERS" },
    @{ Src = "driver\ohfilter\ohfilter.c";         Out = "ohfilter-attach.sys";  Libs = $ohlibs; Defs = "/DOHF_BISECT_ATTACH_ONLY" },
    # Biseccion de un solo grupo sobre minimal (correccion 12):
    @{ Src = "driver\ohfilter\ohfilter.c"; Out = "ohfilter-min-oid.sys";        Libs = $ohlibs; Defs = "/DOHF_BISECT_NO_MAC_OID /DOHF_BISECT_MINIMAL_HANDLERS /DOHF_BISECT_WITH_OID" },
    # min-oid2 (2026-12-28): mismos defines que min-oid; el handler OID
    # comun ahora es copia exacta del boilerplate ndislwf (RequestHandle
    # preservado, sin lista de pendientes ni CancelOidRequest). Nombre
    # nuevo para no confundir el artefacto con el min-oid que dio BSOD.
    @{ Src = "driver\ohfilter\ohfilter.c"; Out = "ohfilter-min-oid2.sys";       Libs = $ohlibs; Defs = "/DOHF_BISECT_NO_MAC_OID /DOHF_BISECT_MINIMAL_HANDLERS /DOHF_BISECT_WITH_OID" },
    @{ Src = "driver\ohfilter\ohfilter.c"; Out = "ohfilter-min-pnp.sys";        Libs = $ohlibs; Defs = "/DOHF_BISECT_NO_MAC_OID /DOHF_BISECT_MINIMAL_HANDLERS /DOHF_BISECT_WITH_PNP_STATUS" },
    @{ Src = "driver\ohfilter\ohfilter.c"; Out = "ohfilter-min-cancelsend.sys"; Libs = $ohlibs; Defs = "/DOHF_BISECT_NO_MAC_OID /DOHF_BISECT_MINIMAL_HANDLERS /DOHF_BISECT_WITH_CANCELSEND" },
    @{ Src = "driver\ohfilter\ohfilter.c"; Out = "ohfilter-min-directoid.sys";  Libs = $ohlibs; Defs = "/DOHF_BISECT_NO_MAC_OID /DOHF_BISECT_MINIMAL_HANDLERS /DOHF_BISECT_WITH_DIRECTOID" },
    @{ Src = "driver\ohfilter-min\ohfilter-min.c"; Out = "ohfilter-min.sys"; Libs = "ntoskrnl.lib hal.lib BufferOverflowK.lib"; Defs = "" }
)
foreach ($t in $targets) {
    $obj = Join-Path $Work ([IO.Path]::GetFileNameWithoutExtension($t.Out) + ".obj")
    $sys = Join-Path $OutDir $t.Out
    $pdb = [IO.Path]::ChangeExtension($sys, ".pdb")
    $src = Join-Path $Repo $t.Src
    $cmd = "call `"$vcvars`" >nul && " +
           "cl $cflags $($t.Defs) $includes /Fo:`"$obj`" `"$src`" && " +
           "link /nologo /driver /subsystem:native,10.0 /entry:GsDriverEntry " +
           "/machine:x64 /nodefaultlib /integritycheck /guard:cf /debug " +
           "/pdb:`"$pdb`" /libpath:`"$libpath`" /out:`"$sys`" `"$obj`" $($t.Libs)"
    Write-Host "== $($t.Out) =="
    & cmd.exe /c $cmd
    if ($LASTEXITCODE -ne 0) { throw "Build fallo: $($t.Out) (exit $LASTEXITCODE)" }
    $h = (Get-FileHash $sys -Algorithm SHA256).Hash
    Write-Host "$($t.Out) $((Get-Item $sys).Length) bytes SHA256 $h"
}
Write-Host "Artefactos sin firmar en $OutDir"
