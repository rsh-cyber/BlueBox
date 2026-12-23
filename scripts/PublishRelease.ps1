#requires -Version 5.1
<#
.SYNOPSIS
Builds clean Windows x64 ZIPs and a signed latest.json for GitHub Releases.
.DESCRIPTION
Use a new output directory. A full package needs the extracted llama-server
Windows x64 distribution (including its accompanying DLLs and licenses) from
-LlamaDir, BLUEBOX_LLAMA_DIR, or vendor/llama-win-x64, and FFmpeg from -FFmpegDir,
BLUEBOX_FFMPEG_DIR, or the local tools directory.
Pass the production Build-CoWorker.ps1 output using -CoWorkerDir to bundle
the x86 helper and its receipt in both packages. Omit it for a build without it.

The first supported update baseline is the standalone 1.0.0 installation.
-MinSupportedVersion defaults to 1.0.0. Raise it when an older supported
installation lacks runtime or dependency files required by the patch. It must
be no later than the release version, or strictly earlier for a patch-only
release. Users of the 0.5.x test line install the formal baseline separately.

Use -IncludeTools llama,ffmpeg,e5 to include any of those tool directories in
the patch. Use -RemovedFiles to list obsolete files as slash-separated paths
relative to the installation. Both options are verified in the signed manifest.

If GitHub uses different asset filenames, provide the published names with
-PatchAssetName and -FullAssetName. This only changes the signed download URLs.
Offline builds can set BLUEBOX_RESTORE_SOURCES and BLUEBOX_RESTORE_FALLBACK_FOLDERS.
Use -PortableOnly -OutputDir <new folder> -Version <semver> -SourceRevisionId <git hash>
for a local review build. This mode never reads a key, creates ZIPs or signs a manifest.
Add -StripBlindTestDocs only for the final portable review. Keep it off for the source
passed to Update-Yi3.ps1 so the blind package retains its round instructions.
.EXAMPLE
.\scripts\PublishRelease.ps1 -NotesFile .\changes.md -MinSupportedVersion 1.0.0 -LlamaDir .\vendor\llama-win-x64
#>
[CmdletBinding()]
param(
    [AllowEmptyString()][string]$Notes = '',
    [string]$NotesFile,
    [AllowEmptyString()][string]$MinSupportedVersion = '',
    [string]$PrivateKeyPath = (Join-Path $env:USERPROFILE '.bluebox-signing\release-ecdsa-p256-private.pem'),
    [string]$OutputDir,
    [switch]$SkipFullPackage,
    [string]$LlamaDir = $env:BLUEBOX_LLAMA_DIR,
    [string]$FFmpegDir = $env:BLUEBOX_FFMPEG_DIR,
    [string]$CoWorkerDir,
    [string]$CoTraceDir,
    [string]$CoEmuDir,
    [string]$UnicornSourceArchive = 'D:\gal解包\04_工具\co-emu-toolchain\unicorn-2.1.4.tar.gz',
    [switch]$SkipOptionalTools,
    [ValidatePattern('\A[A-Za-z0-9][A-Za-z0-9._-]*\.zip\z')][string]$PatchAssetName,
    [ValidatePattern('\A[A-Za-z0-9][A-Za-z0-9._-]*\.zip\z')][string]$FullAssetName,
    [AllowEmptyCollection()][ValidateSet('llama', 'ffmpeg', 'e5')][string[]]$IncludeTools,
    [AllowEmptyCollection()][string[]]$RemovedFiles,
    [switch]$PortableOnly,
    [switch]$StripBlindTestDocs,
    [string]$Version,
    [ValidatePattern('\A[0-9A-Fa-f]{7,64}\z')][string]$SourceRevisionId
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$utf8 = [Text.UTF8Encoding]::new($false, $true)
if ($SkipOptionalTools -and !$PortableOnly) { throw 'SkipOptionalTools requires PortableOnly.' }
if ($StripBlindTestDocs -and !$PortableOnly) { throw 'StripBlindTestDocs requires PortableOnly.' }
if ($PortableOnly) {
    if (!$OutputDir -or !$Version -or !$SourceRevisionId -or $SkipFullPackage -or $PSBoundParameters.ContainsKey('PrivateKeyPath')) {
        throw 'PortableOnly requires OutputDir, Version and SourceRevisionId and precludes patch-only or signing options.'
    }
} else {
    if ($PSBoundParameters.ContainsKey('Version') -or $PSBoundParameters.ContainsKey('SourceRevisionId')) {
        throw 'Version and SourceRevisionId overrides require PortableOnly.'
    }
    $version = ([xml][IO.File]::ReadAllText((Join-Path $repo 'Directory.Build.props'), $utf8)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText.Trim()
}
$versionPattern = '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?\z'

function Read-ReleaseVersion([string]$Value, [string]$Source) {
    if ($Value -cnotmatch $versionPattern) { throw "$Source must specify a valid SemVer release version." }
    $parts = $Value -split '-', 2
    $prerelease = @()
    if ($parts.Count -eq 2) {
        $prerelease = $parts[1] -split '\.'
        if (@($prerelease | Where-Object { $_ -cmatch '\A0[0-9]+\z' }).Count) {
            throw "$Source must specify a valid SemVer release version."
        }
    }
    return [pscustomobject]@{ Core = [version]$parts[0]; Prerelease = $prerelease }
}

function Compare-ReleaseVersion($Left, $Right) {
    $order = $Left.Core.CompareTo($Right.Core)
    if ($order -ne 0) { return $order }
    $leftPre = $Left.Prerelease
    $rightPre = $Right.Prerelease
    if ($leftPre.Count -eq 0 -or $rightPre.Count -eq 0) {
        return $rightPre.Count.CompareTo($leftPre.Count)
    }
    for ($index = 0; $index -lt [Math]::Min($leftPre.Count, $rightPre.Count); $index++) {
        $a = $leftPre[$index]
        $b = $rightPre[$index]
        $aNumeric = $a -cmatch '\A[0-9]+\z'
        $bNumeric = $b -cmatch '\A[0-9]+\z'
        if ($aNumeric -and !$bNumeric) { return -1 }
        if ($bNumeric -and !$aNumeric) { return 1 }
        if ($aNumeric -and $a.Length -ne $b.Length) { return $a.Length.CompareTo($b.Length) }
        $order = [string]::CompareOrdinal($a, $b)
        if ($order -ne 0) { return $order }
    }
    return $leftPre.Count.CompareTo($rightPre.Count)
}

$formalBaseline = '1.0.0'
if (!$MinSupportedVersion) { $MinSupportedVersion = $formalBaseline }
$release = Read-ReleaseVersion $version 'Directory.Build.props'
$minimum = Read-ReleaseVersion $MinSupportedVersion 'MinSupportedVersion'
if ((Compare-ReleaseVersion $minimum (Read-ReleaseVersion $formalBaseline 'Formal baseline')) -lt 0) {
    throw "MinSupportedVersion must be at least the formal release baseline $formalBaseline."
}
$order = Compare-ReleaseVersion $minimum $release
if ($order -gt 0) { throw 'MinSupportedVersion cannot be later than the release version.' }
if ($SkipFullPackage -and $order -eq 0) { throw 'A patch-only release requires MinSupportedVersion to be lower than the release version.' }
if ($PSBoundParameters.ContainsKey('Notes') -and $PSBoundParameters.ContainsKey('NotesFile')) { throw 'Use either -Notes or -NotesFile.' }
if ($NotesFile) {
    $Notes = [IO.File]::ReadAllText($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($NotesFile), $utf8)
}
if ($utf8.GetByteCount($Notes) -gt 512KB) { throw 'Release notes exceed the 512 KiB manifest limit.' }
if (!$OutputDir) { $OutputDir = Join-Path $repo "release/publish-v$version" }
$OutputDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
$OutputDir = [IO.Path]::GetFullPath($OutputDir).TrimEnd('\', '/')
if (Test-Path -LiteralPath $OutputDir) { throw 'OutputDir already exists. Choose a new directory for the verified release assets.' }
if (!$PortableOnly) {
    $key = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PrivateKeyPath)
    if (!(Test-Path -LiteralPath $key -PathType Leaf)) { throw 'The release signing private key file is missing.' }
}

$downloadBase = "https://github.com/rsh-cyber/BlueBox/releases/download/v$version"
$releasePage = "https://github.com/rsh-cyber/BlueBox/releases/tag/v$version"
$patchFile = "BlueBox-$version-win-x64-patch.zip"
$fullFile = "BlueBox-$version-win-x64-full.zip"
$patchDownloadName = if ($PatchAssetName) { $PatchAssetName } else { $patchFile }
$fullDownloadName = if ($FullAssetName) { $FullAssetName } else { $fullFile }
if (!$SkipFullPackage -and $patchDownloadName -eq $fullDownloadName) { throw 'Patch and full package asset names must be different.' }
$normalizedTools = foreach ($tool in $IncludeTools) { $tool.ToLowerInvariant() }
$toolUpdates = @($normalizedTools | Where-Object { $_ } | Select-Object -Unique)
$needLlama = !$SkipFullPackage -or 'llama' -in $toolUpdates
$needFFmpeg = !$SkipFullPackage -or 'ffmpeg' -in $toolUpdates
$needE5 = !$SkipFullPackage -or 'e5' -in $toolUpdates
if ($PortableOnly -and $SkipOptionalTools) { $needLlama = $false; $needFFmpeg = $false; $needE5 = $false }
$traceFiles = @('tools/co-trace/BlueBox.CoTrace.x86.exe','tools/co-trace/BlueBox.CoTrace.x64.exe','tools/co-trace/source.json')
$emuFiles = @(
    'tools/co-emu/BlueBox.CoEmu.exe',
    'tools/co-emu/source.json',
    'tools/co-emu/licenses/AUTHORS.TXT',
    'tools/co-emu/licenses/COPYING',
    'tools/co-emu/licenses/COPYING.LGPL2',
    'tools/co-emu/licenses/COPYING.LIB',
    'tools/co-emu/licenses/COPYING_GLIB',
    'tools/co-emu/licenses/CREDITS.TXT',
    'tools/co-emu/licenses/LICENSE',
    'tools/co-emu/licenses/QEMU-LICENSE',
    'tools/co-emu/licenses/THIRD_PARTY_NOTICES.txt'
)
$traceRemovals = @($RemovedFiles | Where-Object { $_ -match '^tools/co-trace(?:/|$)' })
if (@($traceRemovals | Where-Object { $_ -cnotin $traceFiles }).Count -or
    @($traceFiles | Where-Object { $traceRemovals -ccontains $_ }).Count -notin 0,3) {
    throw 'Remove the three co-trace files together.'
}
$emuRemovals = @($RemovedFiles | Where-Object { $_ -match '^tools/co-emu(?:/|$)' })
if (@($emuRemovals | Where-Object { $_ -cnotin $emuFiles }).Count -or
    (@($emuFiles | Where-Object { $emuRemovals -ccontains $_ }).Count -notin 0,$emuFiles.Count)) {
    throw 'Remove all 11 co-emu files together.'
}
if (@($RemovedFiles | Where-Object { $_ -match '^tools/plugins(?:/|$)' }).Count) {
    throw 'RemovedFiles cannot target the protected tools/plugins directory.'
}
if (!$PortableOnly -and !$CoEmuDir) {
    $completeEmuRemoval = @($emuFiles | Where-Object { $emuRemovals -ccontains $_ }).Count -eq $emuFiles.Count
    if (!$completeEmuRemoval) {
        throw 'Formal release without -CoEmuDir (MIT flavor) must explicitly include all 11 tools/co-emu files in -RemovedFiles so legacy GPL sidecar files do not linger across updates.'
    }
}
if (($RemovedFiles -contains 'tools/co-worker/BlueBox.CoWorker.x86.exe') -xor
    ($RemovedFiles -contains 'tools/co-worker/source.json')) {
    throw 'Remove the co-worker and its receipt together.'
}

function Assert-SafeParents([string]$Path) {
    for ($ancestor = $Path; $ancestor; $ancestor = [IO.Path]::GetDirectoryName($ancestor)) {
        if ((Test-Path -LiteralPath $ancestor) -and
            (([IO.File]::GetAttributes($ancestor) -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
            throw "Unexpected reparse point in path: $ancestor"
        }
    }
}

function Get-PublishFiles([string]$Root) {
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($Root)
    while ($pending.Count -gt 0) {
        foreach ($entry in Get-ChildItem -LiteralPath ($pending.Pop()) -Force) {
            if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Unexpected reparse point in package input: $($entry.FullName)"
            }
            $relative = $entry.FullName.Substring($Root.Length + 1).Replace('\', '/')
            if ($relative -match '^Data(?:/|$)' -or $entry.Extension -in '.pdb', '.gguf') { continue }
            if ($entry.PSIsContainer) { $pending.Push($entry.FullName) }
            else { [pscustomobject]@{ Name = $relative; Path = $entry.FullName } }
        }
    }
}

# Only edit the disposable portable staging tree, after the desktop/CLI join.
# Keep a literal allowlist so that new round guidance requires explicit review.
function Remove-BlindTestDocs([string]$Root) {
    $remove = @{
        'SKILL.md' = @(
            '盲测仅查随包官方通用工具，禁止历史资料和本机工具读写。'
            '，盲测仍保留 `--round <本轮ID>`'
            '盲测下跳过兼容库查询，`compatibilitySkipped` 为真。'
            '，盲测须使用本轮证据目录'
            '盲测遵守指定资料边界。'
            '盲测包内启动的 MCP 使用该轮独立状态目录，以 `bluebox_workspace` 返回的 `data.blindWorkspace` 和 `data.settingsPath` 为准。'
        )
        'examples/workflows.md' = @(
            '盲测仅查官方通用工具，禁止查看本机工具和兼容性历史。'
            '，盲测保留本轮启动前缀'
            '盲测时把这两处 `--receipts $receipts` 换成同一轮的 `--round <轮次> --receipts auto`，脚本在 work 内，清单在 staging 内。'
            '盲测用 `--round <本轮ID> --receipts auto`，`$statementPath` 指向本轮 work 下的 JSON 文件。'
            '，盲测时跳过'
        )
        'references/project_schema.md' = @(
            '盲测基线须位于本轮 work 或 project 子目录内，且实际执行入口及核心指纹均匹配当前包。'
            '，盲测未命中仅代表本轮可见范围'
        )
    }
    $docs = Join-Path $Root 'skill'
    Assert-SafeParents $docs
    Assert-RequiredFiles $docs @($remove.Keys)
    $updates = [ordered]@{}
    foreach ($file in Get-PublishFiles $docs) {
        if ($file.Name -notlike '*.md') { continue }
        $original = [IO.File]::ReadAllText($file.Path, $utf8)
        $text = $original
        if ($file.Name -eq 'SKILL.md') { $text = $text.Replace('普通版与盲测版都省略', '省略') }
        foreach ($fragment in $remove[$file.Name]) { $text = $text.Replace($fragment, '') }
        if ($text -match '盲测|yi3|--round|blindWorkspace|--new-round|BLUEBOX_ROUND|blind-test') {
            throw "Unreviewed blind-test guidance in skill/$($file.Name). Review before packaging."
        }
        if ($text -cne $original) { $updates[$file.Path] = $text }
    }
    foreach ($path in $updates.Keys) {
        [IO.File]::WriteAllText($path, $updates[$path], $utf8)
        Write-Verbose "Stripped blind-test guidance from $path"
    }
}


function Get-PatchAssetInventory([string]$Root, [object[]]$Files) {
    $appAssets = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $baseAssets = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($manifestName in 'BlueBox.deps.json', 'bluebox-cli.deps.json') {
        $deps = [IO.File]::ReadAllText((Join-Path $Root $manifestName), $utf8) | ConvertFrom-Json
        $target = $deps.targets.PSObject.Properties[$deps.runtimeTarget.name].Value
        if (!$target) { throw "No published runtime target in $manifestName." }

        $foundRuntimePack = $false
        foreach ($library in $target.PSObject.Properties) {
            $isRuntimePack = $library.Name -like 'runtimepack.Microsoft.*/*'
            $foundRuntimePack = $foundRuntimePack -or $isRuntimePack
            $inventory = $appAssets
            if ($isRuntimePack -or $library.Name -match '^(Microsoft\.ML\.OnnxRuntime|Tokenizers\.HuggingFace)[^/]*/') {
                $inventory = $baseAssets
            }
            foreach ($group in 'runtime', 'native', 'resources', 'runtimeTargets') {
                foreach ($asset in $library.Value.$group.PSObject.Properties) {
                    $name = [IO.Path]::GetFileName($asset.Name)
                    if (!$name.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) { continue }
                    [void]$inventory.Add($asset.Name)
                    # Publish flattens managed DLLs but preserves subdirectories of native assets and the satellite locale.
                    if ($asset.Value.locale) { [void]$inventory.Add("$($asset.Value.locale)/$name") }
                    elseif ($asset.Name -match '^runtimes/[^/]+/native/(.+)$') { [void]$inventory.Add($Matches[1]) }
                    else { [void]$inventory.Add($name) }
                }
            }
        }
        if (!$foundRuntimePack) { throw "No .NET runtime pack in $manifestName." }
    }
    # The Windows Desktop runtime publishes satellites that are absent from its dependency manifest.
    $satelliteRoots = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $Files) {
        if ($file.Name -match '^([^/]+)/([^/]+)\.resources\.dll$' -and $baseAssets.Contains($Matches[2] + '.dll')) {
            [void]$satelliteRoots.Add($Matches[1])
        }
    }
    [pscustomobject]@{ App = $appAssets; Base = $baseAssets; SatelliteRoots = $satelliteRoots }
}

function Test-PatchFile([string]$Name, [object]$Inventory) {
    # Application assets like WebP. Older clients don't recognize new allowedToolUpdates values.
    if ($Name -in 'tools/co-worker/BlueBox.CoWorker.x86.exe','tools/co-worker/source.json') { return $true }
    if ($Name -match '^tools/co-trace(?:/|$)') {
        if ($Name -cnotin $traceFiles) { throw "Unexpected co-trace package file: $Name" }
        return $true
    }
    if ($Name -match '^tools/co-emu(?:/|$)') {
        if ($Name -cnotin $emuFiles) { throw "Unexpected co-emu package file: $Name" }
        return $true
    }
    if ($Name -match '^tools/plugins(?:/|$)') {
        throw "Protected plugin files cannot be packaged in an app release: $Name"
    }
    if ($Name -match '^(skill|licenses|引擎库|工具库|tools/webp)/') { return $true }
    if ($Name -match '^tools/student(?:/|$)') { return $false }
    if ($Name -match '^(models|tools/llama|tools/ffmpeg)(?:/|$)') {
        return ('llama' -in $toolUpdates -and $Name -like 'tools/llama/*') -or
            ('ffmpeg' -in $toolUpdates -and $Name -like 'tools/ffmpeg/*') -or
            ('e5' -in $toolUpdates -and $Name -like 'models/e5/*')
    }
    if ($Inventory.Base.Contains($Name)) { return $false }
    # VC runtime files and some native ML binaries are copied outside the dependency closure.
    $fileName = [IO.Path]::GetFileName($Name)
    if ($fileName -match '^(Microsoft\.ML\.OnnxRuntime.*|onnxruntime.*|Tokenizers(?:\.HuggingFace.*|_hf)?|(?:msvcp|vcruntime|concrt|vccorlib|vcamp|vcomp)\d[\w.]*|ucrtbase)\.dll$') {
        return $false
    }
    if ($Inventory.App.Contains($Name)) { return $true }
    $slash = $Name.IndexOf('/')
    if ($slash -ge 0 -and $Inventory.SatelliteRoots.Contains($Name.Substring(0, $slash))) { return $false }
    if ($Name -like '*.dll') { return $Name -notlike '*.resources.dll' }
    return $slash -lt 0 -and $Name -match '^(BlueBox|bluebox-cli|格式兼容清单)|^使用说明\.txt$'
}

function Copy-CoWorker([string]$Source, [string]$Desktop) {
    $sourceRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Source)
    Assert-SafeParents $sourceRoot
    $destination = Join-Path $Desktop 'tools/co-worker'
    Assert-SafeParents $destination
    [void][IO.Directory]::CreateDirectory($destination)
    foreach ($name in 'BlueBox.CoWorker.x86.exe','source.json') {
        $inputFile = Join-Path $sourceRoot $name
        Assert-SafeParents $inputFile
        [IO.File]::Copy($inputFile, (Join-Path $destination $name))
    }
}

function Copy-CoTrace([string]$Source, [string]$Desktop) {
    $sourceRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Source)
    Assert-SafeParents $sourceRoot
    $destination = Join-Path $Desktop 'tools/co-trace'
    Assert-SafeParents $destination
    [void][IO.Directory]::CreateDirectory($destination)
    foreach ($name in 'BlueBox.CoTrace.x86.exe','BlueBox.CoTrace.x64.exe','source.json') {
        $inputFile = Join-Path $sourceRoot $name
        Assert-SafeParents $inputFile
        Assert-RequiredFiles $sourceRoot @($name)
        if ((Get-Item -LiteralPath $inputFile -Force).Name -cne $name) { throw "Unexpected co-trace file name: $name" }
        [IO.File]::Copy($inputFile, (Join-Path $destination $name))
    }
}

function Copy-CoEmu([string]$Source, [string]$Desktop) {
    $sourceRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Source)
    Assert-SafeParents $sourceRoot
    $destination = Join-Path $Desktop 'tools/co-emu'
    $destLicenses = Join-Path $destination 'licenses'
    Assert-SafeParents $destination
    [void][IO.Directory]::CreateDirectory($destLicenses)
    foreach ($name in 'BlueBox.CoEmu.exe','source.json') {
        $inputFile = Join-Path $sourceRoot $name
        Assert-SafeParents $inputFile
        Assert-RequiredFiles $sourceRoot @($name)
        if ((Get-Item -LiteralPath $inputFile -Force).Name -cne $name) { throw "Unexpected co-emu file name: $name" }
        [IO.File]::Copy($inputFile, (Join-Path $destination $name))
    }
    $sourceLicenses = Join-Path $sourceRoot 'licenses'
    Assert-SafeParents $sourceLicenses
    $licenseNames = @('AUTHORS.TXT','COPYING','COPYING.LGPL2','COPYING.LIB','COPYING_GLIB','CREDITS.TXT','LICENSE','QEMU-LICENSE','THIRD_PARTY_NOTICES.txt')
    foreach ($name in $licenseNames) {
        $inputFile = Join-Path $sourceLicenses $name
        Assert-SafeParents $inputFile
        Assert-RequiredFiles $sourceLicenses @($name)
        if ((Get-Item -LiteralPath $inputFile -Force).Name -cne $name) { throw "Unexpected co-emu license file name: $name" }
        [IO.File]::Copy($inputFile, (Join-Path $destLicenses $name))
    }
    if ((Get-FileHash -LiteralPath (Join-Path $destLicenses 'LICENSE') -Algorithm SHA256).Hash -ine
        (Get-FileHash -LiteralPath (Join-Path $destLicenses 'COPYING') -Algorithm SHA256).Hash) {
        throw 'CoEmu LICENSE and COPYING files must match.'
    }
}

function New-CoEmuCorrespondingSourceZip([string]$DestinationZip, [string]$EmuDesktopDir, [string]$UnicornTar, [string]$ScratchDir, [string]$ReleaseVersion) {
    $expectedUnicornSha = 'EA8863F095A0136388694E5A6063AFD9BB7650E30243DD6251AF59C5CE5601F4'
    $tarFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($UnicornTar)
    Assert-SafeParents $tarFull
    if (!(Test-Path -LiteralPath $tarFull -PathType Leaf)) {
        throw "GPLv2 corresponding source obligation requires unicorn-2.1.4.tar.gz at: $tarFull"
    }
    $actualUnicornSha = (Get-FileHash -LiteralPath $tarFull -Algorithm SHA256).Hash
    if ($actualUnicornSha -ine $expectedUnicornSha) {
        throw "Unicorn source archive SHA-256 mismatch: $actualUnicornSha"
    }
    $srcStage = Join-Path $ScratchDir 'co-emu-src'
    [void][IO.Directory]::CreateDirectory((Join-Path $srcStage 'src/BlueBox.CoEmu'))
    [void][IO.Directory]::CreateDirectory((Join-Path $srcStage 'scripts'))
    [void][IO.Directory]::CreateDirectory((Join-Path $srcStage 'licenses'))
    [void][IO.Directory]::CreateDirectory((Join-Path $srcStage 'upstream'))
    foreach ($item in Get-ChildItem -LiteralPath (Join-Path $repo 'src/BlueBox.CoEmu') -File -Force) {
        [IO.File]::Copy($item.FullName, (Join-Path $srcStage "src/BlueBox.CoEmu/$($item.Name)"))
    }
    [IO.File]::Copy((Join-Path $repo 'scripts/Build-CoEmu.ps1'), (Join-Path $srcStage 'scripts/Build-CoEmu.ps1'))
    [IO.File]::Copy($tarFull, (Join-Path $srcStage 'upstream/unicorn-2.1.4.tar.gz'))
    foreach ($item in Get-ChildItem -LiteralPath (Join-Path $EmuDesktopDir 'licenses') -File -Force) {
        [IO.File]::Copy($item.FullName, (Join-Path $srcStage "licenses/$($item.Name)"))
    }
    $readmeText = @"
BlueBox.CoEmu $ReleaseVersion — GPLv2 Corresponding Source Archive
SPDX-License-Identifier: GPL-2.0-only

Contents:
- src/BlueBox.CoEmu/          BlueBox.CoEmu host/runner C++17 source & notices
- scripts/Build-CoEmu.ps1     Reproducible MSVC x64 + Unicorn 2.1.4 static build script
- upstream/unicorn-2.1.4.tar.gz  Upstream Unicorn 2.1.4 / QEMU source (SHA-256 $expectedUnicornSha)
- licenses/                   Full GPLv2 / LGPL / QEMU / Unicorn license set

Build prerequisites: Visual Studio 2022 (MSVC x64 C++ tools), Windows 10/11 SDK, CMake 3.20+.
Place upstream/unicorn-2.1.4.tar.gz under your offline toolchain directory and run scripts/Build-CoEmu.ps1.
"@
    [IO.File]::WriteAllText((Join-Path $srcStage 'README-BUILD.txt'), $readmeText, $utf8)
    $stageFiles = @(Get-PublishFiles $srcStage)
    $sums = foreach ($f in $stageFiles | Sort-Object -Property Name) {
        "$((Get-FileHash -LiteralPath $f.Path -Algorithm SHA256).Hash.ToLowerInvariant())  $($f.Name)"
    }
    [IO.File]::WriteAllText((Join-Path $srcStage 'SHA256SUMS.txt'), ($sums -join "`n") + "`n", $utf8)
    $finalFiles = @(Get-PublishFiles $srcStage)
    New-ReleaseZip $DestinationZip $finalFiles
}

function Assert-RequiredFiles([string]$Root, [string[]]$Names) {
    foreach ($name in $Names) {
        $file = Get-Item -LiteralPath (Join-Path $Root $name) -ErrorAction SilentlyContinue
        if (!$file -or $file.PSIsContainer -or $file.Length -eq 0) { throw "Missing or empty package file: $name" }
    }
}

function Assert-NoRemovalConflicts([object[]]$Files, [string[]]$Removals) {
    $fileNames = [Collections.Generic.HashSet[string]]::new([string[]]$Files.Name, [StringComparer]::OrdinalIgnoreCase)
    $directories = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $fileNames) {
        for ($slash = $file.IndexOf('/'); $slash -ge 0; $slash = $file.IndexOf('/', $slash + 1)) {
            [void]$directories.Add($file.Substring(0, $slash))
        }
    }
    foreach ($removed in $Removals) {
        if (!$removed) { continue }
        $conflict = $fileNames.Contains($removed) -or $directories.Contains($removed)
        for ($slash = $removed.IndexOf('/'); !$conflict -and $slash -ge 0; $slash = $removed.IndexOf('/', $slash + 1)) {
            $conflict = $fileNames.Contains($removed.Substring(0, $slash))
        }
        if ($conflict) { throw "RemovedFiles conflicts with a packaged file: $removed" }
    }
}

function New-ReleaseZip([string]$Path, [object[]]$Files) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
    try {
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true, $utf8)
        try {
            foreach ($file in $Files | Sort-Object -Property Name) {
                [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.Path, $file.Name, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
            }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
}

function Get-PackageMetadata([string]$Directory, [string]$FileName, [string]$AssetName) {
    $path = Join-Path $Directory $FileName
    [ordered]@{
        fileName = $FileName
        url = "$downloadBase/$([Uri]::EscapeDataString($AssetName))"
        size = (Get-Item -LiteralPath $path).Length
        sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}

$localSdk = $env:BLUEBOX_DOTNET_EXE
if ($localSdk -and (Test-Path -LiteralPath $localSdk -PathType Leaf)) { $dotnet = $localSdk }
else { $dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop).Source }
$fallback = @($env:BLUEBOX_RESTORE_FALLBACK_FOLDERS -split ';') + @($env:NUGET_PACKAGES)
$fallback = @($fallback | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Container) } | Select-Object -Unique)

if ($needLlama) {
    if (!$LlamaDir) {
        $vendorLlama = Join-Path $repo 'vendor/llama-win-x64'
        $releaseLlama = Join-Path $repo "release/BlueBox-$version-win-x64/tools/llama"
        $LlamaDir = if (Test-Path -LiteralPath (Join-Path $vendorLlama 'llama-server.exe') -PathType Leaf) { $vendorLlama } else { $releaseLlama }
    }
    $LlamaDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($LlamaDir).TrimEnd('\', '/')
    Assert-SafeParents $LlamaDir
    if (!(Test-Path -LiteralPath (Join-Path $LlamaDir 'llama-server.exe') -PathType Leaf)) {
        throw 'This release needs an extracted llama-server distribution. Pass -LlamaDir or set BLUEBOX_LLAMA_DIR.'
    }
}
if ($needFFmpeg) {
    if (!$FFmpegDir) { $FFmpegDir = Join-Path $repo 'vendor/ffmpeg' }
    $FFmpegDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($FFmpegDir).TrimEnd('\', '/')
    Assert-SafeParents $FFmpegDir
    Assert-RequiredFiles $FFmpegDir @('ffmpeg.exe', 'ffprobe.exe', 'LICENSE', 'README.txt', 'build-info.txt')
}

Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$parent = [IO.Path]::GetDirectoryName($OutputDir)
Assert-SafeParents $parent
$scratch = Join-Path $parent ('.bluebox-publish-' + [Guid]::NewGuid().ToString('N'))
$desktop = Join-Path $scratch 'desktop'
$cli = Join-Path $scratch 'cli'
$assets = Join-Path $scratch 'assets'
$envValues = @{
    DOTNET_CLI_HOME = (Join-Path $scratch 'dotnet-home')
    DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    DOTNET_NOLOGO = '1'
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    NUGET_PACKAGES = (Join-Path $scratch 'packages')
    NUGET_HTTP_CACHE_PATH = (Join-Path $scratch 'http-cache')
    NUGET_SCRATCH = (Join-Path $scratch 'nuget-temp')
    NUGET_PLUGINS_CACHE_PATH = (Join-Path $scratch 'plugin-cache')
    TEMP = (Join-Path $scratch 'temp')
    TMP = (Join-Path $scratch 'temp')
}
$oldEnv = @{}
[IO.Directory]::CreateDirectory($assets) | Out-Null
try {
    [IO.Directory]::CreateDirectory($envValues.TEMP) | Out-Null
    foreach ($name in $envValues.Keys) {
        $oldEnv[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $envValues[$name], 'Process')
    }

    $publishArgs = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '--nologo',
        '--disable-build-servers', '--artifacts-path', (Join-Path $scratch 'build'),
        '-p:DebugType=None', '-p:DebugSymbols=false', '-p:TreatWarningsAsErrors=true')
    if ($fallback.Count) { $publishArgs += '-p:RestoreFallbackFolders=' + ($fallback -join '%3B') }
    if ($env:BLUEBOX_RESTORE_SOURCES) { $publishArgs += '-p:RestoreSources=' + $env:BLUEBOX_RESTORE_SOURCES.Replace(';', '%3B') }
    if ($needFFmpeg) { $publishArgs += "-p:BlueBoxFFmpegDir=$FFmpegDir" }
    if ($PortableOnly) { $publishArgs += @("-p:Version=$Version", "-p:SourceRevisionId=$SourceRevisionId") }
    Push-Location -LiteralPath $repo
    try {
        & $dotnet publish 'src/BlueBox.Desktop/BlueBox.Desktop.csproj' @publishArgs -o $desktop
        if ($LASTEXITCODE -ne 0) { throw 'Desktop publish failed.' }
        & $dotnet publish 'src/BlueBox.Cli/BlueBox.Cli.csproj' @publishArgs -o $cli
        if ($LASTEXITCODE -ne 0) { throw 'CLI publish failed.' }
    } finally { Pop-Location }
    # The join checks Test-PortableIntegrity on the final staged pair before creating any ZIPs.
    if ($CoWorkerDir) { Copy-CoWorker $CoWorkerDir $desktop }
    if ($CoTraceDir) { Copy-CoTrace $CoTraceDir $desktop }
    if ($CoEmuDir) { Copy-CoEmu $CoEmuDir $desktop }
    & (Join-Path $PSScriptRoot 'JoinPortablePublish.ps1') -Desktop $desktop -Cli $cli | Out-Host

    Assert-RequiredFiles $desktop @(
        'BlueBox.exe', 'BlueBox.dll', 'BlueBox.Core.dll', 'bluebox-cli.exe', 'bluebox-cli.dll',
        'BlueBox.deps.json', 'bluebox-cli.deps.json', 'BlueBox.runtimeconfig.json', 'bluebox-cli.runtimeconfig.json',
        '使用说明.txt', '格式兼容清单.json', '格式兼容清单说明.txt', 'tools/webp/dwebp.exe',
        'skill/SKILL.md', 'licenses/nvorbis-0.10.5-LICENSE', '引擎库/引擎库.sqlite3', '工具库/官方工具库.sqlite3')

    if ($needLlama) {
        $llamaDestination = Join-Path $desktop 'tools/llama'
        foreach ($file in Get-PublishFiles $LlamaDir) {
            $target = Join-Path $llamaDestination $file.Name
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
            [IO.File]::Copy($file.Path, $target)
        }
        Assert-RequiredFiles $desktop @('tools/llama/llama-server.exe')
    }
    if ($needFFmpeg) { Assert-RequiredFiles $desktop @('tools/ffmpeg/ffmpeg.exe', 'tools/ffmpeg/ffprobe.exe') }
    if ($needE5) { Assert-RequiredFiles $desktop @('models/e5/model_int8.onnx', 'models/e5/tokenizer.json') }
    if (!$SkipFullPackage) {
        Assert-RequiredFiles $desktop @('hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'PresentationFramework.dll')
    }

    if ($PortableOnly) {
        foreach ($name in 'BlueBox.exe','BlueBox.dll','bluebox-cli.exe','bluebox-cli.dll','BlueBox.Core.dll') {
            $actual = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $desktop $name)).ProductVersion
            if ($actual -cne "$Version+$SourceRevisionId") { throw "Unexpected review version for $name ($actual)" }
        }
        foreach ($name in 'Data', 'BlueBox.blind-test') {
            if (Test-Path -LiteralPath (Join-Path $desktop $name)) { throw "Unexpected review content: $name" }
        }
        if ($StripBlindTestDocs) { Remove-BlindTestDocs $desktop }
        & (Join-Path $PSScriptRoot 'Test-PortableIntegrity.ps1') -PackageRoot $desktop | Out-Host
        Assert-SafeParents $parent
        [IO.Directory]::Move($desktop, $OutputDir)
        Write-Output "Verified portable review build $Version+$SourceRevisionId in $OutputDir"
        return
    }

    $allFiles = @(Get-PublishFiles $desktop | Where-Object { $_.Name -notmatch '^models(?:$|/(?!e5(?:/|$)))' })
    $inventory = Get-PatchAssetInventory $desktop $allFiles
    $patchFiles = @($allFiles | Where-Object { Test-PatchFile $_.Name $inventory })
    if ($RemovedFiles.Count) {
        $packedFiles = if ($SkipFullPackage) { $patchFiles } else { $allFiles }
        Assert-NoRemovalConflicts $packedFiles $RemovedFiles
    }
    New-ReleaseZip (Join-Path $assets $patchFile) $patchFiles
    $patch = Get-PackageMetadata $assets $patchFile $patchDownloadName
    $full = $null
    if (!$SkipFullPackage) {
        New-ReleaseZip (Join-Path $assets $fullFile) $allFiles
        $full = Get-PackageMetadata $assets $fullFile $fullDownloadName
    }

    $manifest = [ordered]@{
        schemaVersion = 1
        version = $version
        publishedAtUtc = [DateTime]::UtcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        notes = $Notes
        releasePageUrl = $releasePage
        minSupportedVersion = $MinSupportedVersion
        patchPackage = $patch
        fullPackage = $full
        signatureAlgorithm = 'ECDSA-P256-SHA256'
        signature = ''
    }
    if ($PSBoundParameters.ContainsKey('RemovedFiles')) { $manifest.removedFiles = [string[]]$RemovedFiles }
    if ($PSBoundParameters.ContainsKey('IncludeTools')) { $manifest.allowedToolUpdates = [string[]]$toolUpdates }
    $unsignedFile = Join-Path $scratch 'unsigned.json'
    [IO.File]::WriteAllText($unsignedFile, ($manifest | ConvertTo-Json -Depth 4), $utf8)
    & (Join-Path $desktop 'bluebox-cli.exe') --sign-update-manifest $unsignedFile $key (Join-Path $assets 'latest.json')
    if ($LASTEXITCODE -ne 0) { throw 'Release signing or verification failed.' }

    if ($CoEmuDir) {
        $coEmuSrcZip = Join-Path $assets "BlueBox-CoEmu-$version-src.zip"
        New-CoEmuCorrespondingSourceZip $coEmuSrcZip (Join-Path $desktop 'tools/co-emu') $UnicornSourceArchive $scratch $version
    }

    $emptyPluginCatalog = [ordered]@{
        schemaVersion = 1
        keyId = 'official-v1'
        publishedAtUtc = [DateTime]::UtcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        plugins = @()
        signatureAlgorithm = 'ECDSA-P256-SHA256'
        signature = ''
    }
    $unsignedPluginsFile = Join-Path $scratch 'unsigned-plugins.json'
    [IO.File]::WriteAllText($unsignedPluginsFile, ($emptyPluginCatalog | ConvertTo-Json -Depth 4), $utf8)
    & (Join-Path $desktop 'bluebox-cli.exe') --sign-plugin-catalog $unsignedPluginsFile $key (Join-Path $assets 'plugins.json')
    if ($LASTEXITCODE -ne 0) { throw 'Plugin catalog signing or verification failed.' }

    # Expose all files together after successful verification. Directory.Move never overwrites a release.
    Assert-SafeParents $parent
    [IO.Directory]::Move($assets, $OutputDir)
    Write-Output "Release $version assets for $releasePage"
    foreach ($item in @($patch, $full) | Where-Object { $_ }) {
        Write-Output ("{0}  ({1} bytes, SHA-256 {2})" -f (Join-Path $OutputDir $item.fileName), $item.size, $item.sha256)
        Write-Output ("  Expected GitHub download URL: {0}" -f $item.url)
    }
    $signedFile = Join-Path $OutputDir 'latest.json'
    Write-Output ("{0}  ({1} bytes, SHA-256 {2}, ECDSA signature verified)" -f $signedFile,
        (Get-Item -LiteralPath $signedFile).Length, (Get-FileHash -LiteralPath $signedFile -Algorithm SHA256).Hash.ToLowerInvariant())
    Write-Output 'Match the GitHub download URLs before uploading latest.json. If names differ, regenerate with -PatchAssetName or -FullAssetName.'
} finally {
    foreach ($name in $oldEnv.Keys) {
        [Environment]::SetEnvironmentVariable($name, $oldEnv[$name], 'Process')
    }
    $resolvedScratch = (Resolve-Path -LiteralPath $scratch).ProviderPath
    if ($resolvedScratch -ne $scratch -or [IO.Path]::GetDirectoryName($resolvedScratch) -ne $parent) {
        throw 'Unexpected temporary publish directory.'
    }
    Assert-SafeParents $resolvedScratch
    Remove-Item -LiteralPath $resolvedScratch -Recurse -Force
}
