[CmdletBinding()]
param([string]$OutputDir, [string]$IntermediateDir, [switch]$IncludeFixtures)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (!$OutputDir) { $OutputDir = Join-Path $repo 'artifacts/co-trace' }
if (!$IntermediateDir) { $IntermediateDir = Join-Path $OutputDir 'obj' }
function Resolve-BuildDirectory([string]$Path) {
    $full = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    return [IO.Directory]::CreateDirectory($full).FullName
}
$dest = Resolve-BuildDirectory $OutputDir
$work = Resolve-BuildDirectory $IntermediateDir
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -version '[17.0,18.0)' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'VS2022 x86/x64 C++ tools required.' }
$vc = Get-ChildItem -LiteralPath "$vs/VC/Tools/MSVC" -Directory | Where-Object {
    (Test-Path -LiteralPath "$($_.FullName)/bin/Hostx64/x86/cl.exe") -and
    (Test-Path -LiteralPath "$($_.FullName)/bin/Hostx64/x64/cl.exe")
} | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty FullName
if (!$vc) { throw 'Missing paired Hostx64 tools.' }
$kits = Get-ItemPropertyValue 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots' KitsRoot10 -ErrorAction SilentlyContinue
foreach ($sdk in @($kits, 'D:\sdk') | Where-Object { $_ } | Select-Object -Unique) {
    $version = Get-ChildItem -LiteralPath "$sdk/Include" -Directory -ErrorAction SilentlyContinue | Where-Object {
        $_.Name -match '^10\.0\.\d+\.\d+$' -and
        (Test-Path -LiteralPath "$sdk/Lib/$($_.Name)/um/x86/kernel32.lib") -and
        (Test-Path -LiteralPath "$sdk/Lib/$($_.Name)/um/x64/kernel32.lib") -and
        (Test-Path -LiteralPath "$sdk/Lib/$($_.Name)/ucrt/x86/libucrt.lib") -and
        (Test-Path -LiteralPath "$sdk/Lib/$($_.Name)/ucrt/x64/libucrt.lib")
    } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty Name
    if ($version) { break }
}
if (!$version) { throw 'No suitable Windows SDK.' }
$include = "$sdk/Include/$version"
$lib = "$sdk/Lib/$version"
function Build-NativeImage([string]$Arch, [bool]$Fixture) {
    $bin = "$vc/bin/Hostx64/$Arch"
    $name = "BlueBox.CoTrace.$Arch.exe"
    $src = "$repo/src/BlueBox.CoTrace"
    $sources = @("$src/main.cpp","$src/sandbox.cpp","$src/debugger.cpp")
    $libraries = @('kernel32.lib','advapi32.lib','user32.lib')
    $output = $dest
    if ($Fixture) {
        $name = "CoTraceFixture.$Arch.exe"
        $sources = @("$repo/tests/CoTraceFixture/target_sample.cpp")
        $libraries = @('kernel32.lib','ws2_32.lib','user32.lib','gdi32.lib')
        $output = Resolve-BuildDirectory "$dest/fixtures"
    }
    $obj = Resolve-BuildDirectory "$work/$Arch/$([IO.Path]::GetFileNameWithoutExtension($name))"
    $exe = Join-Path $obj $name
    $platform = if ($Arch -eq 'x86') { '/SAFESEH' } else { '/HIGHENTROPYVA' }
    $compiler = @('/nologo','/std:c++17','/EHsc','/MT','/O1','/W4','/WX','/utf-8','/guard:cf','/X',
        '/DUNICODE','/D_UNICODE','/D_WIN32_WINNT=0x0A00',"/I$vc/include","/I$include/ucrt","/I$include/shared","/I$include/um")
    $link = @('/link','/WX',"/MACHINE:$Arch",'/SUBSYSTEM:CONSOLE','/INCREMENTAL:NO','/OPT:REF','/OPT:ICF',
        '/BREPRO','/DYNAMICBASE','/NXCOMPAT','/GUARD:CF',$platform,"/LIBPATH:$vc/lib/$Arch",
        "/LIBPATH:$lib/um/$Arch","/LIBPATH:$lib/ucrt/$Arch")
    Push-Location -LiteralPath $obj
    try {
        $env:TEMP = $env:TMP = $obj
        & "$bin/cl.exe" @compiler @sources "/Fe:$exe" @link @libraries | Out-Host
        if ($LASTEXITCODE) { throw "Compilation failed: $name ($LASTEXITCODE)" }
        $bytes = [IO.File]::ReadAllBytes($exe)
        $pe = [BitConverter]::ToInt32($bytes,0x3c)
        $machine,$magic = if ($Arch -eq 'x86') { 0x14c,0x10b } else { 0x8664,0x20b }
        if ([BitConverter]::ToUInt16($bytes,0) -ne 0x5a4d -or [BitConverter]::ToUInt32($bytes,$pe) -ne 0x4550 -or
            [BitConverter]::ToUInt16($bytes,$pe+4) -ne $machine -or [BitConverter]::ToUInt16($bytes,$pe+24) -ne $magic) {
            throw "Unexpected PE: $name"
        }
        $dump = & "$bin/dumpbin.exe" /nologo /dependents $exe
        if ($LASTEXITCODE) { throw "dumpbin failed for $name" }
        $deps = @($dump | ForEach-Object { if ($_.Trim() -match '\.dll$') { $_.Trim() } } | Sort-Object -Unique)
        if (!$Fixture -and ('kernel32.dll' -notin $deps -or @($deps | Where-Object {
            $_ -notin 'kernel32.dll','advapi32.dll','user32.dll'
        }).Count)) { throw "Unexpected imports: $($deps -join ', ')" }
        Copy-Item -LiteralPath $exe -Destination (Join-Path $output $name) -Force
        $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $exe).Hash
        Write-Host "$name SHA256=$hash imports=$($deps -join ',')"
        return [ordered]@{fileName=$name; binarySha256=$hash; bytes=$bytes.Length; machine=$Arch; dependencies=$deps}
    } finally { Pop-Location }
}
$oldTemp,$oldTmp = $env:TEMP,$env:TMP
try {
    $receipt = [ordered]@{}
    foreach ($arch in 'x86','x64') { $receipt[$arch] = Build-NativeImage $arch $false }
    if ($IncludeFixtures) {
        foreach ($arch in 'x86','x64') { $null = Build-NativeImage $arch $true }
    }
    [IO.File]::WriteAllText((Join-Path $dest 'source.json'),($receipt | ConvertTo-Json -Depth 4),[Text.UTF8Encoding]::new($false))
} finally { $env:TEMP,$env:TMP = $oldTemp,$oldTmp }
