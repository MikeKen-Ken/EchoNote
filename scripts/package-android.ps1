# Windows PowerShell 5.1 reads a script without a BOM as the ANSI code page: keep this file UTF-8 with BOM.
# Builds signed Android APKs for phones (arm64) and emulators (x64):
#   powershell -File scripts\package-android.ps1
#     -> artifacts\Flora-Android-arm64.apk
#     -> artifacts\Flora-Android-x64.apk
# Verifies native sherpa-onnx / onnxruntime libraries, ELF PT_LOAD alignment, and zipalign status.
param(
    [string]$Configuration = "Release",
    [string]$Version = "",
    [int]$VersionCode = 0,
    [string]$Keystore = "",
    [string]$KeystorePass = "",
    [string]$KeyAlias = "",
    [string]$KeyPass = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$projDir = [System.IO.Path]::Combine($root, "src", "Flora.Android")
$proj = [System.IO.Path]::Combine($projDir, "Flora.Android.csproj")
$artifacts = [System.IO.Path]::Combine($root, "artifacts")

function Resolve-DotNetPath {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd -and (Test-Path $cmd.Source)) { return $cmd.Source }

    $candidates = @()
    if ($env:DOTNET_ROOT) {
        $candidates += [System.IO.Path]::Combine($env:DOTNET_ROOT, "dotnet")
        $candidates += [System.IO.Path]::Combine($env:DOTNET_ROOT, "dotnet.exe")
    }
    if ($env:LOCALAPPDATA) { $candidates += [System.IO.Path]::Combine($env:LOCALAPPDATA, "Microsoft", "dotnet", "dotnet.exe") }
    if ($env:ProgramFiles) { $candidates += [System.IO.Path]::Combine($env:ProgramFiles, "dotnet", "dotnet.exe") }

    foreach ($c in $candidates) {
        if ($c -and (Test-Path $c)) { return $c }
    }
    throw "dotnet executable not found. Install .NET 10 SDK with Android workload or set DOTNET_ROOT."
}

function Resolve-ZipAlignPath {
    $cmd = Get-Command zipalign -ErrorAction SilentlyContinue
    if ($cmd -and (Test-Path $cmd.Source)) { return $cmd.Source }

    $sdkRoots = @()
    if ($env:ANDROID_SDK_ROOT) { $sdkRoots += $env:ANDROID_SDK_ROOT }
    if ($env:ANDROID_HOME) { $sdkRoots += $env:ANDROID_HOME }
    if ($env:LOCALAPPDATA) { $sdkRoots += [System.IO.Path]::Combine($env:LOCALAPPDATA, "Android", "Sdk") }

    foreach ($sdk in ($sdkRoots | Select-Object -Unique)) {
        $buildTools = [System.IO.Path]::Combine($sdk, "build-tools")
        if (-not (Test-Path $buildTools)) { continue }
        $dirs = Get-ChildItem -Path $buildTools -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending
        foreach ($d in $dirs) {
            foreach ($name in @("zipalign.exe", "zipalign")) {
                $candidate = [System.IO.Path]::Combine($d.FullName, $name)
                if (Test-Path $candidate) { return $candidate }
            }
        }
    }
    return $null
}

function Get-ElfPtLoadAlignments {
    param([byte[]]$Bytes)

    if ($Bytes.Length -lt 64 -or
        $Bytes[0] -ne 0x7F -or $Bytes[1] -ne 0x45 -or $Bytes[2] -ne 0x4C -or $Bytes[3] -ne 0x46) {
        throw "Entry is not a valid ELF binary."
    }

    $eiClass = $Bytes[4]
    $eiData = $Bytes[5]
    if ($eiData -ne 1) {
        throw "Unsupported ELF endianness (ei_data=$eiData)."
    }

    $alignments = New-Object System.Collections.Generic.List[UInt64]
    if ($eiClass -eq 2) {
        # ELF64 little-endian
        $phoff = [BitConverter]::ToUInt64($Bytes, 32)
        $phentsize = [BitConverter]::ToUInt16($Bytes, 54)
        $phnum = [BitConverter]::ToUInt16($Bytes, 56)
        if ($phentsize -lt 56) { throw "Invalid ELF64 phentsize: $phentsize" }

        for ($i = 0; $i -lt $phnum; $i++) {
            $off = [int]($phoff + ([uint64]$i * [uint64]$phentsize))
            if ($off + 56 -gt $Bytes.Length) { throw "ELF64 program header out of bounds." }
            $pType = [BitConverter]::ToUInt32($Bytes, $off)
            if ($pType -eq 1) {
                $pAlign = [BitConverter]::ToUInt64($Bytes, $off + 48)
                [void]$alignments.Add($pAlign)
            }
        }
    }
    elseif ($eiClass -eq 1) {
        # ELF32 little-endian
        $phoff = [BitConverter]::ToUInt32($Bytes, 28)
        $phentsize = [BitConverter]::ToUInt16($Bytes, 42)
        $phnum = [BitConverter]::ToUInt16($Bytes, 44)
        if ($phentsize -lt 32) { throw "Invalid ELF32 phentsize: $phentsize" }

        for ($i = 0; $i -lt $phnum; $i++) {
            $off = [int]($phoff + ($i * $phentsize))
            if ($off + 32 -gt $Bytes.Length) { throw "ELF32 program header out of bounds." }
            $pType = [BitConverter]::ToUInt32($Bytes, $off)
            if ($pType -eq 1) {
                $pAlign = [uint64][BitConverter]::ToUInt32($Bytes, $off + 28)
                [void]$alignments.Add($pAlign)
            }
        }
    }
    else {
        throw "Unsupported ELF class: $eiClass"
    }

    return ,$alignments.ToArray()
}

function Read-ZipEntryBytes {
    param([System.IO.Compression.ZipArchiveEntry]$Entry)

    $stream = $Entry.Open()
    try {
        $ms = New-Object System.IO.MemoryStream
        try {
            $stream.CopyTo($ms)
            return ,$ms.ToArray()
        }
        finally {
            $ms.Dispose()
        }
    }
    finally {
        $stream.Dispose()
    }
}

function Test-AndroidApk {
    param(
        [string]$ApkPath,
        [string]$Abi,
        [string]$ZipAlignExe
    )

    if (-not (Test-Path $ApkPath)) {
        throw "Packaged APK missing: $ApkPath"
    }

    $requiredLibs = @(
        "lib/$Abi/libonnxruntime.so",
        "lib/$Abi/libsherpa-onnx-c-api.so"
    )

    $zip = [System.IO.Compression.ZipFile]::OpenRead($ApkPath)
    try {
        foreach ($entryPath in $requiredLibs) {
            $entry = $zip.GetEntry($entryPath)
            if (-not $entry) {
                throw "Required native library missing from ${ApkPath}: $entryPath"
            }

            $bytes = Read-ZipEntryBytes -Entry $entry
            $aligns = Get-ElfPtLoadAlignments -Bytes $bytes
            if ($aligns.Length -eq 0) {
                throw "No PT_LOAD program headers found in $entryPath"
            }

            $minAlign = ($aligns | Measure-Object -Minimum).Minimum
            $uniqueAligns = ($aligns | Select-Object -Unique | Sort-Object | ForEach-Object { "0x{0:X} ($($_)B)" -f $_ }) -join ", "
            $is16Kb = ($minAlign -ge 16384) -and (($minAlign % 16384) -eq 0)
            $stored = ($entry.CompressedLength -eq $entry.Length)
            $pageStatus = if ($is16Kb) { "16KB-aligned" } else { "4KB-upstream" }
            $storeMode = if ($stored) { "stored" } else { "compressed" }
            Write-Host ("  [OK] {0}  size={1:N2} MB  PT_LOAD p_align=[{2}]  elf={3}  zip={4}" -f $entryPath, ($entry.Length / 1MB), $uniqueAligns, $pageStatus, $storeMode)
        }
    }
    finally {
        $zip.Dispose()
    }

    if ($ZipAlignExe) {
        $null = & $ZipAlignExe -c -P 16 4 $ApkPath 2>$null
        $code16 = $LASTEXITCODE
        if ($code16 -eq 0) {
            Write-Host "  [OK] zipalign -c -P 16 4: PASS"
        }
        else {
            $null = & $ZipAlignExe -c 4 $ApkPath 2>$null
            $code4 = $LASTEXITCODE
            if ($code4 -ne 0) {
                throw "zipalign -c 4 failed on $ApkPath (exit $code4)"
            }
            Write-Host "  [INFO] zipalign -c -P 16 4: exit $code16 (standard 4-byte zipalign PASS; 16 KB page alignment requires uncompressed/16KB-aligned upstream .so)"
        }
    }
    else {
        Write-Host "  [INFO] zipalign.exe not found in Android SDK build-tools; skipped zipalign check."
    }
}

function Find-SignedApk {
    param(
        [string]$Rid,
        [string]$AppId
    )

    $ridDir = [System.IO.Path]::Combine($projDir, "bin", $Configuration, "net10.0-android", $Rid)
    $candidates = @(
        [System.IO.Path]::Combine($ridDir, "publish", "$AppId-Signed.apk"),
        [System.IO.Path]::Combine($ridDir, "$AppId-Signed.apk")
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { return $c }
    }

    if (Test-Path $ridDir) {
        $anySigned = Get-ChildItem -Path $ridDir -Recurse -Filter "*-Signed.apk" -File -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTimeUtc -Descending |
            Select-Object -First 1
        if ($anySigned) { return $anySigned.FullName }
    }

    throw "Signed APK not found under $ridDir"
}

$dotnet = Resolve-DotNetPath
if (-not $env:DOTNET_ROOT) {
    $env:DOTNET_ROOT = Split-Path -Parent $dotnet
}
if (-not $env:ANDROID_SDK_ROOT -and $env:ANDROID_HOME) {
    $env:ANDROID_SDK_ROOT = $env:ANDROID_HOME
}

$zipAlign = Resolve-ZipAlignPath
Add-Type -AssemblyName System.IO.Compression.FileSystem

[xml]$projXml = Get-Content $proj
$appId = ($projXml.Project.PropertyGroup | Where-Object { $_.ApplicationId } | Select-Object -First 1).ApplicationId
if (-not $appId) { $appId = "app.echonote.personal.ci" }

New-Item -ItemType Directory -Force $artifacts | Out-Null

$extraProps = @()
if ($Version) {
    $extraProps += "-p:ApplicationDisplayVersion=$Version"
}
if ($VersionCode -gt 0) {
    $extraProps += "-p:ApplicationVersion=$VersionCode"
}
$signingEnvBackup = @{}
if ($Keystore) {
    if (-not (Test-Path $Keystore)) {
        throw "Android keystore file not found: $Keystore"
    }
    if (-not $KeystorePass -or -not $KeyAlias) {
        throw "KeystorePass and KeyAlias are required when Keystore is specified."
    }
    $resolvedKeyPass = if ($KeyPass) { $KeyPass } else { $KeystorePass }
    $extraProps += "-p:AndroidKeyStore=true"
    $extraProps += "-p:AndroidSigningKeyStore=$Keystore"
    $extraProps += "-p:AndroidSigningKeyAlias=$KeyAlias"
    # Pass signing passwords via environment variables instead of CLI args so they are never exposed
    # in process listings or build command logs. MSBuild imports environment variables as properties.
    $signingEnvBackup["AndroidSigningStorePass"] = $env:AndroidSigningStorePass
    $signingEnvBackup["AndroidSigningKeyPass"] = $env:AndroidSigningKeyPass
    $env:AndroidSigningStorePass = $KeystorePass
    $env:AndroidSigningKeyPass = $resolvedKeyPass
    Write-Host "Using release signing keystore ($KeyAlias)."
}

$targets = @(
    @{ Rid = "android-arm64"; Abi = "arm64-v8a"; OutApk = [System.IO.Path]::Combine($artifacts, "Flora-Android-arm64.apk") },
    @{ Rid = "android-x64";   Abi = "x86_64";    OutApk = [System.IO.Path]::Combine($artifacts, "Flora-Android-x64.apk") }
)

try {
    foreach ($t in $targets) {
        Write-Host "Publishing Android APK ($($t.Rid), $Configuration)..."
        $publishArgs = @(
            "publish", $proj,
            "-c", $Configuration,
            "-f", "net10.0-android",
            "-p:AndroidPackageFormat=apk",
            "-p:RuntimeIdentifier=$($t.Rid)",
            "-nologo",
            "-v", "minimal"
        ) + $extraProps
        & $dotnet @publishArgs
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed for $($t.Rid) (exit $LASTEXITCODE)"
        }

        $signedApk = Find-SignedApk -Rid $t.Rid -AppId $appId
        Copy-Item -Path $signedApk -Destination $t.OutApk -Force
        Write-Host "Verifying $($t.OutApk)..."
        Test-AndroidApk -ApkPath $t.OutApk -Abi $t.Abi -ZipAlignExe $zipAlign
    }
}
finally {
    foreach ($key in $signingEnvBackup.Keys) {
        $prev = $signingEnvBackup[$key]
        if ($null -eq $prev) {
            Remove-Item "Env:$key" -ErrorAction SilentlyContinue
        }
        else {
            Set-Item "Env:$key" $prev
        }
    }
}

Write-Host ""
Write-Host "Android APKs ready:"
foreach ($t in $targets) {
    $item = Get-Item $t.OutApk
    $hash = (Get-FileHash $t.OutApk -Algorithm SHA256).Hash.ToLowerInvariant()
    "{0}  {1:N1} MB  sha256 {2}" -f $t.OutApk, ($item.Length / 1MB), $hash
}
