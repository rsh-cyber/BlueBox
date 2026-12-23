# SPDX-License-Identifier: GPL-2.0-only
[CmdletBinding()]
param([string]$OutputDir,[string]$IntermediateDir,[string]$UnicornDir,[string]$LicenseRoot,[switch]$IncludeFixtures)
$ErrorActionPreference='Stop'
$repo=Split-Path -Parent $PSScriptRoot
$toolchain='D:\gal解包\04_工具\co-emu-toolchain'
$sourceHash='EA8863F095A0136388694E5A6063AFD9BB7650E30243DD6251AF59C5CE5601F4'
$expectedPrebuiltLibHash='34EF588E3F74CD4B2148015635F449D4C800E21265FFD7C9E55E93EC7A4709C2'
if(!$UnicornDir){$UnicornDir=Join-Path $toolchain 'unicorn-x86-mt'}
if(!$OutputDir){$OutputDir=Join-Path $repo 'artifacts/co-emu'}
if(!$IntermediateDir){$IntermediateDir=Join-Path $OutputDir 'obj'}
function BuildDirectory([string]$path){
    $full=[IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($path))
    $prefix=[IO.Path]::GetFullPath((Join-Path $repo 'artifacts'))+'\'
    if(!$full.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)){throw 'Build path must be under artifacts'}
    $p=$full
    while($p.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)){
        if((Test-Path -LiteralPath $p) -and ((Get-Item -LiteralPath $p -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Reparse build directory'}
        $p=Split-Path -Parent $p
    }
    return [IO.Directory]::CreateDirectory($full).FullName
}
$dest=BuildDirectory $OutputDir
$work=BuildDirectory $IntermediateDir
$oldTemp,$oldTmp=$env:TEMP,$env:TMP
$env:TEMP=$env:TMP=$work
try {
    $vswhere=Join-Path ([Environment]::GetEnvironmentVariable('ProgramFiles(x86)')) 'Microsoft Visual Studio/Installer/vswhere.exe'
    $vs=& $vswhere -latest -products '*' -version '[17.0,18.0)' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if(!$vs){throw 'VS2022 x86/x64 C++ tools required.'}
    $vc=Get-ChildItem -LiteralPath "$vs/VC/Tools/MSVC" -Directory | Where-Object {
        (Test-Path -LiteralPath "$($_.FullName)/bin/Hostx64/x86/cl.exe") -and (Test-Path -LiteralPath "$($_.FullName)/bin/Hostx64/x64/cl.exe")
    } | Sort-Object {[version]$_.Name} -Descending | Select-Object -First 1 -ExpandProperty FullName
    if(!$vc){throw 'Missing paired Hostx64 tools.'}
    $kits=Get-ItemPropertyValue 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots' KitsRoot10 -ErrorAction SilentlyContinue
    foreach($sdk in @($kits,'D:\sdk')|Where-Object{$_}|Select-Object -Unique){
        $version=Get-ChildItem -LiteralPath "$sdk/Include" -Directory -ErrorAction SilentlyContinue | Where-Object {
            $_.Name -match '^10\.0\.\d+\.\d+$' -and (Test-Path -LiteralPath "$sdk/Lib/$($_.Name)/um/x86/kernel32.lib") -and
            (Test-Path -LiteralPath "$sdk/Lib/$($_.Name)/um/x64/kernel32.lib") -and (Test-Path -LiteralPath "$sdk/Lib/$($_.Name)/ucrt/x64/libucrt.lib")
        }|Sort-Object {[version]$_.Name} -Descending|Select-Object -First 1 -ExpandProperty Name
        if($version){break}
    }
    if(!$version){throw 'No suitable Windows SDK.'}
    $include="$sdk/Include/$version";$lib="$sdk/Lib/$version"
    $unicornLib=Join-Path $UnicornDir 'lib/unicorn.lib'
    $unicornInclude=Join-Path $UnicornDir 'include'
    $rebuiltFromSource=$false
    $licenseDir=if($LicenseRoot){$LicenseRoot}elseif(Test-Path -LiteralPath "$UnicornDir/licenses/COPYING"){"$UnicornDir/licenses"}else{Join-Path $toolchain 'unicorn-2.1.4'}
    if(!(Test-Path -LiteralPath $unicornLib) -or !(Test-Path -LiteralPath "$unicornInclude/unicorn/unicorn.h")){
        $tar=Join-Path $toolchain 'unicorn-2.1.4.tar.gz'
        if((Get-FileHash -LiteralPath $tar).Hash -ne $sourceHash){throw 'Unicorn source hash mismatch'}
        $extract=BuildDirectory "$work/unicorn-src"
        & tar.exe -xf $tar -C $extract
        if($LASTEXITCODE){throw 'Unicorn archive extraction failed'}
        $licenseDir=Join-Path $extract 'unicorn-2.1.4'
        $cmake=Join-Path $toolchain 'cmake/bin/cmake.exe'
        $build=BuildDirectory "$work/unicorn-build"
        & $cmake -S $licenseDir -B $build -G 'Visual Studio 17 2022' -A x64 '-DCMAKE_POLICY_VERSION_MINIMUM=3.5' '-DUNICORN_ARCH=x86' '-DBUILD_SHARED_LIBS=OFF' '-DUNICORN_BUILD_TESTS=OFF' '-DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded' '-DCMAKE_BUILD_TYPE=Release' '-DCMAKE_C_FLAGS_RELEASE=/MT /O2 /DNDEBUG'
        if($LASTEXITCODE){throw 'Unicorn configuration failed'}
        & $cmake --build $build --config Release --target unicorn
        if($LASTEXITCODE){throw 'Unicorn build failed'}
        $parts=@('unicorn-static.lib','x86_64-softmmu.lib','unicorn-common.lib')|ForEach-Object{
            $found=Get-ChildItem -LiteralPath $build -Recurse -Filter $_ | Select-Object -First 1 -ExpandProperty FullName
            if(!$found){throw "Missing static Unicorn archive part: $_"}
            $found
        }
        $unicornLib=Join-Path $build 'unicorn-merged.lib'
        & "$vc/bin/Hostx64/x64/lib.exe" /NOLOGO "/OUT:$unicornLib" @parts
        if($LASTEXITCODE){throw 'Unicorn static library merge failed'}
        $unicornInclude=Join-Path $licenseDir 'include'
        $rebuiltFromSource=$true
    }
    if(!(Test-Path -LiteralPath $unicornLib)){throw 'No static Unicorn library'}
    $actualLibHash=(Get-FileHash -LiteralPath $unicornLib).Hash
    if(!$rebuiltFromSource -and $actualLibHash -ne $expectedPrebuiltLibHash){throw "Prebuilt unicorn.lib hash mismatch: $actualLibHash"}
    function Compile([string]$name,[string]$arch,[string[]]$sources,[string[]]$options,[string[]]$extraLink,[string]$outDir){
        $bin="$vc/bin/Hostx64/$arch"
        $obj=BuildDirectory "$work/$name"
        $target=Join-Path $obj $name
        $platform=if($arch -eq 'x86'){'/SAFESEH'}else{'/HIGHENTROPYVA'}
        $compiler=@('/nologo','/std:c++17','/EHsc','/O2','/W4','/WX','/utf-8','/X','/DUNICODE','/D_UNICODE','/D_WIN32_WINNT=0x0A00',
            "/I$vc/include","/I$include/ucrt","/I$include/shared","/I$include/um")
        $link=@('/link','/WX',"/MACHINE:$arch",'/SUBSYSTEM:CONSOLE','/INCREMENTAL:NO','/OPT:REF','/OPT:ICF','/BREPRO','/DYNAMICBASE','/NXCOMPAT',$platform,
            "/LIBPATH:$vc/lib/$arch","/LIBPATH:$lib/um/$arch","/LIBPATH:$lib/ucrt/$arch",'kernel32.lib')
        Push-Location -LiteralPath $obj
        try{
            & "$bin/cl.exe" @compiler @options @sources "/Fe:$target" @link @extraLink | Out-Host
            if($LASTEXITCODE){throw "Compilation failed: $name ($LASTEXITCODE)"}
            $bytes=[IO.File]::ReadAllBytes($target)
            $pe=[BitConverter]::ToInt32($bytes,0x3c)
            $machine,$magic=if($arch -eq 'x86'){0x14c,0x10b}else{0x8664,0x20b}
            if([BitConverter]::ToUInt16($bytes,0) -ne 0x5a4d -or [BitConverter]::ToUInt32($bytes,$pe) -ne 0x4550 -or
                [BitConverter]::ToUInt16($bytes,$pe+4) -ne $machine -or [BitConverter]::ToUInt16($bytes,$pe+24) -ne $magic){throw 'Unexpected PE'}
            $dump=& "$bin/dumpbin.exe" /nologo /dependents $target
            if($LASTEXITCODE){throw 'dumpbin failed'}
            $deps=@($dump|ForEach-Object{if($_.Trim() -match '^[A-Za-z0-9_.-]+\.dll$'){$_.Trim().ToLowerInvariant()}}|Sort-Object -Unique)
            if($arch -eq 'x64' -and ($deps.Count -ne 1 -or $deps[0] -ne 'kernel32.dll')){throw "Unexpected CoEmu imports: $($deps -join ',')"}
            Copy-Item -LiteralPath $target -Destination (Join-Path $outDir $name) -Force
            $hash=(Get-FileHash -LiteralPath $target).Hash
            Write-Host "$name SHA256=$hash imports=$($deps -join ',')"
            return [ordered]@{fileName=$name;binarySha256=$hash;bytes=$bytes.Length;machine=$arch;dependencies=$deps}
        }finally{Pop-Location}
    }
    $src=Join-Path $repo 'src/BlueBox.CoEmu'
    $sources=@('main.cpp','json.cpp','pe_loader.cpp','runner.cpp','sha256.cpp')|ForEach-Object{Join-Path $src $_}
    # Unicorn 2.1.4 TCG executes dynamically generated JIT code via indirect jumps, which
    # triggers FAST_FAIL_GUARD_ICALL_CHECK_FAILURE (0xC0000409) under /GUARD:CF.
    # Keep /DYNAMICBASE, /NXCOMPAT, /HIGHENTROPYVA, and AppContainer + Job Object confinement.
    $receipt=Compile 'BlueBox.CoEmu.exe' 'x64' $sources @('/MT',"/external:I$unicornInclude",'/external:W0') @($unicornLib) $dest
    $receipt.license='GPL-2.0-only';$receipt.unicornVersion='2.1.4';$receipt.unicornSourceSha256=$sourceHash
    $receipt.unicornLibrarySha256=$actualLibHash
    $receipt.controlFlowGuard=$false
    $licenses=BuildDirectory "$dest/licenses"
    function CopyLicense([string]$destName,[string[]]$candidates){
        foreach($c in $candidates){
            if(Test-Path -LiteralPath $c){Copy-Item -LiteralPath $c -Destination (Join-Path $licenses $destName) -Force;return}
        }
        throw "Missing required license file for $destName"
    }
    foreach($name in 'COPYING','COPYING.LGPL2','COPYING_GLIB','AUTHORS.TXT','CREDITS.TXT'){
        CopyLicense $name @((Join-Path $licenseDir $name),(Join-Path "$toolchain/unicorn-2.1.4" $name))
    }
    CopyLicense 'COPYING.LIB' @((Join-Path $licenseDir 'COPYING.LIB'),(Join-Path $licenseDir 'qemu/COPYING.LIB'),(Join-Path "$toolchain/unicorn-2.1.4/qemu" 'COPYING.LIB'))
    CopyLicense 'QEMU-LICENSE' @((Join-Path $licenseDir 'QEMU-LICENSE'),(Join-Path $licenseDir 'qemu/LICENSE'),(Join-Path "$toolchain/unicorn-2.1.4/qemu" 'LICENSE'))
    foreach($name in 'LICENSE','THIRD_PARTY_NOTICES.txt'){Copy-Item -LiteralPath (Join-Path $src $name) -Destination $licenses -Force}
    if((Get-FileHash -LiteralPath "$licenses/LICENSE").Hash -ne (Get-FileHash -LiteralPath "$licenses/COPYING").Hash){throw 'GPL license mismatch'}
    if($IncludeFixtures){
        $fixtures=BuildDirectory "$dest/fixtures"
        $rvas=[ordered]@{}
        foreach($pair in @(@('static','CoEmuFixture.x86.dll','target_x86.cpp','/MT','/GS'),@('crt','CoEmuFixtureCrt.x86.dll','target_crt_x86.cpp','/MD','/GS-'))){
            $null=Compile $pair[1] 'x86' @((Join-Path "$repo/tests/CoEmuFixture" $pair[2])) @('/LD',$pair[3],$pair[4]) @() $fixtures
            $exports=& "$vc/bin/Hostx64/x86/dumpbin.exe" /nologo /exports (Join-Path $fixtures $pair[1])
            if($LASTEXITCODE){throw 'Exports failed'}
            $map=[ordered]@{}
            foreach($line in $exports){
                if($line -match '^\s+\d+\s+[0-9A-F]+\s+([0-9A-F]{8})\s+(\S+)'){
                    $rva=[Convert]::ToUInt32($Matches[1],16);$symbol=$Matches[2]
                    if($symbol -match '^\?(InitSbox|Decode)@CipherEngine@@'){$symbol=$Matches[1]}
                    else{$symbol=$symbol -replace '^_','' -replace '@\d+$',''}
                    $map[$symbol]=$rva
                }
            }
            if(!$map.Count){throw 'No fixture exports'}
            $rvas[$pair[0]]=$map
        }
        [IO.File]::WriteAllText("$fixtures/fixtures-rvas.json",($rvas|ConvertTo-Json -Depth 4),[Text.UTF8Encoding]::new($false))
    }
    [IO.File]::WriteAllText("$dest/source.json",($receipt|ConvertTo-Json -Depth 4),[Text.UTF8Encoding]::new($false))
}finally{$env:TEMP,$env:TMP=$oldTemp,$oldTmp}
