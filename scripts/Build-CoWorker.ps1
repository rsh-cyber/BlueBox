[CmdletBinding()]
param(
    [string]$OutputDir,
    [string]$IntermediateDir,
    [switch]$Fixture
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$variant = if ($Fixture) { 'fixture' } else { 'worker' }
if (!$OutputDir) { $OutputDir = Join-Path $repo "artifacts/co-worker/$variant" }
if (!$IntermediateDir) { $IntermediateDir = Join-Path $repo 'artifacts/co-worker/obj' }

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if (!(Test-Path -LiteralPath $vswhere)) { throw 'The VS2022 C++ x86 tools are required.' }
$vs = & $vswhere -latest -products '*' -version '[17.0,18.0)' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Cannot find a VS2022 installation with the C++ x86 tools.' }
$vc = Get-ChildItem -LiteralPath (Join-Path $vs 'VC/Tools/MSVC') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'bin/Hostx64/x86/cl.exe') } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty FullName
if (!$vc) { throw 'Missing Hostx64/x86 compiler.' }
$bin = Join-Path $vc 'bin/Hostx64/x86'
$kits = Get-ItemPropertyValue 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots' KitsRoot10 -ErrorAction SilentlyContinue
foreach ($sdk in @($kits, 'D:\sdk') | Where-Object { $_ } | Select-Object -Unique) {
    $version = Get-ChildItem -LiteralPath (Join-Path $sdk 'Include') -Directory -ErrorAction SilentlyContinue |
        Where-Object {
            $_.Name -match '^10\.0\.\d+\.\d+$' -and
            (Test-Path -LiteralPath (Join-Path $sdk "Lib/$($_.Name)/um/x86/kernel32.lib")) -and
            (Test-Path -LiteralPath (Join-Path $sdk "Lib/$($_.Name)/ucrt/x86/libucrt.lib"))
        } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty Name
    if ($version) { break }
}
if (!$version) { throw 'Cannot find an installed Windows SDK with x86 libraries.' }

$dest = [IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)).FullName
$work = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($IntermediateDir)
$obj = [IO.Directory]::CreateDirectory((Join-Path $work $variant)).FullName
$name = 'BlueBox.CoWorker.x86.exe'
$exe = Join-Path $obj $name
$include = Join-Path $sdk "Include/$version"
$lib = Join-Path $sdk "Lib/$version"
$sources = @((Join-Path $repo 'src/BlueBox.CoWorker/main.cpp'))
$libraries = @('kernel32.lib')
$expected = @('KERNEL32.dll')
if ($Fixture) {
    $sources = @('/DBLUEBOX_TEST_FIXTURE') + $sources + (Join-Path $repo 'tests/CoWorkerFixture/probes.cpp')
    $libraries += 'ws2_32.lib'
    $expected += 'WS2_32.dll'
} else {
    $sources += (Join-Path $repo 'src/BlueBox.CoWorker/Hxv4.cpp')
}

$oldTemp = $env:TEMP
$oldTmp = $env:TMP
Push-Location -LiteralPath $obj
try {
    $env:TEMP = $obj
    $env:TMP = $obj
    & "$bin/cl.exe" /nologo /std:c++17 /MT /O1 /W4 /WX /utf-8 /guard:cf /X /DUNICODE /D_UNICODE /D_WIN32_WINNT=0x0A00 `
        "/I$vc/include" "/I$include/ucrt" "/I$include/shared" "/I$include/um" @sources "/Fe:$exe" `
        /link /WX /MACHINE:X86 /SUBSYSTEM:CONSOLE /INCREMENTAL:NO /OPT:REF /OPT:ICF /BREPRO /DYNAMICBASE /NXCOMPAT /SAFESEH /GUARD:CF `
        "/LIBPATH:$vc/lib/x86" "/LIBPATH:$lib/um/x86" "/LIBPATH:$lib/ucrt/x86" @libraries
    if ($LASTEXITCODE) { throw "x86 worker build failed: $LASTEXITCODE" }

    $bytes = [IO.File]::ReadAllBytes($exe)
    $pe = [BitConverter]::ToInt32($bytes, 0x3c)
    if ([BitConverter]::ToUInt16($bytes, 0) -ne 0x5a4d -or [BitConverter]::ToUInt32($bytes, $pe) -ne 0x4550 -or
        [BitConverter]::ToUInt16($bytes, $pe + 4) -ne 0x14c -or [BitConverter]::ToUInt16($bytes, $pe + 24) -ne 0x10b) {
        throw 'Expected an I386 PE32 worker.'
    }
    $dump = & "$bin/dumpbin.exe" /nologo /dependents $exe
    if ($LASTEXITCODE) { throw 'Could not inspect worker imports.' }
    $imports = @($dump | ForEach-Object { if ($_.Trim() -match '\.dll$') { $_.Trim() } } | Sort-Object -Unique)
    if (Compare-Object $expected $imports) { throw "Unexpected worker imports: $($imports -join ', ')" }
    $receipt = [ordered]@{
        binarySha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
        bytes = $bytes.Length
        machine = 'x86'
        dependencies = $imports
        fixture = [bool]$Fixture
    } | ConvertTo-Json
    Copy-Item -LiteralPath $exe -Destination (Join-Path $dest $name) -Force
    [IO.File]::WriteAllText((Join-Path $dest 'source.json'), $receipt, [Text.UTF8Encoding]::new($false))
    Write-Output $receipt
}
finally {
    Pop-Location
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
}
