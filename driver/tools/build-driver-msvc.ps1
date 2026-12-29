<#
.SYNOPSIS
  Compila ohfilter.sys (full, driver 0.5 con captura, inyeccion y consumo NAT) con MSVC (cl/link) real + WDK.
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
# Verificacion de los .nupkg descargados (auditoria 2026-12-28, B-10:
# antes se desempaquetaban sin comprobar nada). Dos capas:
#  a) Estructural, siempre: el paquete debe traer firma de NuGet
#     (.signature.p7s; los de Microsoft van firmados) y un .nuspec
#     cuyo id y version coinciden con lo pedido. Detecta descargas
#     truncadas/sustituidas por otro paquete, no un compromiso total
#     de nuget.org.
#  b) Hash fijado, cuando este relleno: $ExpectedSha256 con el
#     SHA-256 esperado por paquete+version. PENDIENTE rellenarlo:
#     en la fase 4 no habia hashes conocidos en el repo ni forma de
#     verificarlos desde el entorno de trabajo, y no se inventan.
#     El script imprime el SHA-256 de cada descarga en el log de CI;
#     para fijarlo, contrastar ese valor con el hash publicado en la
#     pagina del paquete en nuget.org (no copiarlo a ciegas de la
#     primera descarga) y anadirlo aqui. Con la tabla vacia avisa.
# La cache en $env:TEMP (paquete ya desempaquetado) no se reverifica:
# en CI el runner es efimero y siempre descarga; en local, borrar
# $env:TEMP\oh-wdk-nuget fuerza descarga + verificacion.
$ExpectedSha256 = @{
    # "microsoft.windows.wdk.x64.10.0.26100.6584"     = "<sha256>"
    # "microsoft.windows.sdk.cpp.10.0.26100.6584"     = "<sha256>"
    # "microsoft.windows.sdk.cpp.x64.10.0.26100.6584" = "<sha256>"
}
function Assert-Nupkg {
    param([string]$Path, [string]$Id, [string]$Version)
    $hash = (Get-FileHash $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "  SHA256 $hash"
    $clave = "$Id.$Version"
    if ($ExpectedSha256.ContainsKey($clave)) {
        if ($hash -ne $ExpectedSha256[$clave].ToLowerInvariant()) {
            throw "SHA-256 no coincide para $clave (esperado $($ExpectedSha256[$clave]), obtenido $hash). No se desempaqueta."
        }
        Write-Host "  Hash fijado verificado."
    } else {
        Write-Host "  AVISO B-10: sin hash fijado para $clave; solo verificacion estructural."
    }
    try { Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction Stop } catch { }
    $zip = [System.IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $nombres = @($zip.Entries | ForEach-Object { $_.FullName })
        if ($nombres -notcontains ".signature.p7s") {
            throw "$clave no trae firma de paquete NuGet (.signature.p7s). No se desempaqueta."
        }
        $nuspec = $zip.Entries | Where-Object { $_.FullName -ieq "$Id.nuspec" } | Select-Object -First 1
        if (-not $nuspec) { throw "$clave no trae $Id.nuspec. No se desempaqueta." }
        $lector = New-Object System.IO.StreamReader($nuspec.Open())
        try { [xml]$xml = $lector.ReadToEnd() } finally { $lector.Dispose() }
        $idReal = $xml.SelectSingleNode("//*[local-name()='metadata']/*[local-name()='id']").InnerText
        $verReal = $xml.SelectSingleNode("//*[local-name()='metadata']/*[local-name()='version']").InnerText
        if ($idReal -ine $Id -or $verReal -ne $Version) {
            throw "Nuspec inesperado: id=$idReal version=$verReal (pedido $Id $Version). No se desempaqueta."
        }
        Write-Host "  Firma de paquete presente; nuspec $idReal $verReal OK."
    } finally {
        $zip.Dispose()
    }
}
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
    Invoke-WebRequest -Uri $url -OutFile $nupkg -UseBasicParsing
    Assert-Nupkg -Path $nupkg -Id $p -Version $KitVersion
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
    # Unico objetivo desde 2026-12-28: la escalera de biseccion se
    # completo (full RUNNING) y los defines de biseccion se retiraron
    # del codigo al entrar en la fase de captura, asi que la variante
    # min-oid2 ya no existe como build distinto.
    @{ Src = "driver\ohfilter\ohfilter.c";         Out = "ohfilter.sys";        Libs = $ohlibs; Defs = ""; Rc = "driver\ohfilter\ohfilter.rc" }
)
# Recurso de version del .sys (B-08 parcial): rc.exe viene en el
# paquete NuGet del SDK ya descargado; el INF no se toca.
$rcExe = Join-Path $Sdk "bin\$KV\x64\rc.exe"
foreach ($t in $targets) {
    $obj = Join-Path $Work ([IO.Path]::GetFileNameWithoutExtension($t.Out) + ".obj")
    $sys = Join-Path $OutDir $t.Out
    $pdb = [IO.Path]::ChangeExtension($sys, ".pdb")
    $src = Join-Path $Repo $t.Src
    $resArg = ""
    if ($t.Rc) {
        if (-not (Test-Path $rcExe)) { throw "Falta rc.exe en $rcExe tras desempaquetar NuGet" }
        $res = Join-Path $Work ([IO.Path]::GetFileNameWithoutExtension($t.Out) + ".res")
        $rcSrc = Join-Path $Repo $t.Rc
        & $rcExe /nologo /I "$Sdk\Include\$KV\um" /I "$Sdk\Include\$KV\shared" /fo $res $rcSrc
        if ($LASTEXITCODE -ne 0) { throw "rc.exe fallo: $($t.Rc) (exit $LASTEXITCODE)" }
        $resArg = " `"$res`""
    }
    $cmd = "call `"$vcvars`" >nul && " +
           "cl $cflags $($t.Defs) $includes /Fo:`"$obj`" `"$src`" && " +
           "link /nologo /driver /subsystem:native,10.0 /entry:GsDriverEntry " +
           "/machine:x64 /nodefaultlib /integritycheck /guard:cf /debug " +
           "/pdb:`"$pdb`" /libpath:`"$libpath`" /out:`"$sys`" `"$obj`"$resArg $($t.Libs)"
    Write-Host "== $($t.Out) =="
    & cmd.exe /c $cmd
    if ($LASTEXITCODE -ne 0) { throw "Build fallo: $($t.Out) (exit $LASTEXITCODE)" }
    $h = (Get-FileHash $sys -Algorithm SHA256).Hash
    Write-Host "$($t.Out) $((Get-Item $sys).Length) bytes SHA256 $h"
}
Write-Host "Artefactos sin firmar en $OutDir"
