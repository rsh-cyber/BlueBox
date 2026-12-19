param(
    [Parameter(Mandatory=$true)][string]$Desktop,
    [Parameter(Mandatory=$true)][string]$Cli,
    [string]$PortableFrom
)
$ErrorActionPreference='Stop'

function FilesIn([string]$root) {
    $pending=[Collections.Generic.Stack[string]]::new()
    $pending.Push($root)
    while($pending.Count -gt 0){
        foreach($entry in Get-ChildItem -LiteralPath ($pending.Pop()) -Force){
            if(($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){
                throw "Unexpected reparse point in publish output: $($entry.FullName)"
            }
            if($entry.PSIsContainer){$pending.Push($entry.FullName)}
            else{$entry}
        }
    }
}

$desktopRoot=(Resolve-Path -LiteralPath $Desktop).ProviderPath.TrimEnd('\')
$cliRoot=(Resolve-Path -LiteralPath $Cli).ProviderPath.TrimEnd('\')
# A blind build uses a dedicated core and catalog. Never merge it as a regular update.
foreach($candidate in $desktopRoot,$cliRoot,$PortableFrom){
    if($candidate -and ((Test-Path -LiteralPath (Join-Path $candidate 'BlueBox.blind-test')) -or
        (Get-Item -LiteralPath $candidate -Force).Name -like '*-yi3-test-*')){
        throw 'Blind package detected. Use scripts/blind/Update-Yi3.ps1.'
    }
}
function Check-Parents([string]$root){
    for($parent=$root; $parent; $parent=[IO.Path]::GetDirectoryName($parent)){
        if(([IO.File]::GetAttributes($parent) -band [IO.FileAttributes]::ReparsePoint) -ne 0){
            throw "Unexpected reparse point in publish path: $parent"
        }
    }
}
function PublishedRuntimeAsset([string]$root,[string]$manifest,[string]$package,[string]$asset){
    $deps=Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $root $manifest)|ConvertFrom-Json
    $target=$deps.targets.PSObject.Properties[$deps.runtimeTarget.name].Value
    foreach($entry in $target.PSObject.Properties){
        if(!$entry.Name.StartsWith("$package/",[StringComparison]::Ordinal) -or !$entry.Value.runtime){continue}
        $member=$entry.Value.runtime.PSObject.Properties[$asset]
        if($null -ne $member){return [pscustomobject]@{
            packageVersion=$entry.Name.Substring($entry.Name.IndexOf('/')+1)
            fileVersion=$member.Value.fileVersion
        }}
    }
    return $null
}
Check-Parents $desktopRoot
Check-Parents $cliRoot
if($desktopRoot -eq $cliRoot -or $desktopRoot.StartsWith($cliRoot+'\',[StringComparison]::OrdinalIgnoreCase) -or
   $cliRoot.StartsWith($desktopRoot+'\',[StringComparison]::OrdinalIgnoreCase)){
    throw 'Desktop and CLI publish directories must be disjoint.'
}
$desktopFiles=@{}
foreach($file in FilesIn $desktopRoot){$desktopFiles[$file.FullName.Substring($desktopRoot.Length+1)]=$file.FullName}
$identical=0
$additional=[Collections.Generic.List[object]]::new()
$desktopRuntimeFiles=[Collections.Generic.List[string]]::new()
foreach($file in FilesIn $cliRoot){
    $relative=$file.FullName.Substring($cliRoot.Length+1)
    if($desktopFiles.ContainsKey($relative)){
        if((Get-FileHash -LiteralPath $desktopFiles[$relative]).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash){
            # The .NET Core runtime ships a facade for WindowsBase. WPF uses the runtime pack implementation.
            if($relative -ceq 'WindowsBase.dll'){
                $desktopPack=PublishedRuntimeAsset $desktopRoot 'BlueBox.deps.json' 'runtimepack.Microsoft.WindowsDesktop.App.Runtime.win-x64' $relative
                $cliPack=PublishedRuntimeAsset $cliRoot 'bluebox-cli.deps.json' 'runtimepack.Microsoft.NETCore.App.Runtime.win-x64' $relative
                if($desktopPack -and $cliPack -and $desktopPack.packageVersion -ceq $cliPack.packageVersion){$desktopRuntimeFiles.Add($relative);continue}
            }
            if($relative -ceq 'System.Security.Cryptography.ProtectedData.dll'){
                # Desktop ships the runtime-pack build. CLI receives the same release as a direct package.
                $desktopPack=PublishedRuntimeAsset $desktopRoot 'BlueBox.deps.json' 'runtimepack.Microsoft.WindowsDesktop.App.Runtime.win-x64' $relative
                $cliPack=PublishedRuntimeAsset $cliRoot 'bluebox-cli.deps.json' 'System.Security.Cryptography.ProtectedData' "lib/net10.0/$relative"
                if($desktopPack -and $cliPack -and $desktopPack.packageVersion -ceq $cliPack.packageVersion -and $desktopPack.fileVersion -and
                   $desktopPack.fileVersion -ceq $cliPack.fileVersion -and
                   [Diagnostics.FileVersionInfo]::GetVersionInfo($desktopFiles[$relative]).FileVersion -ceq $desktopPack.fileVersion -and
                   [Diagnostics.FileVersionInfo]::GetVersionInfo($file.FullName).FileVersion -ceq $cliPack.fileVersion -and
                   [Reflection.AssemblyName]::GetAssemblyName($desktopFiles[$relative]).FullName -ceq [Reflection.AssemblyName]::GetAssemblyName($file.FullName).FullName){
                    $desktopRuntimeFiles.Add($relative);continue
                }
            }
            throw "The published builds disagree about $relative."
        }
        $identical++
        continue
    }
    $target=Join-Path $desktopRoot $relative
    $additional.Add(@{Source=$file.FullName;Target=$target})
}
foreach($file in $additional){
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file.Target))|Out-Null
    [IO.File]::Copy($file.Source,$file.Target)
}
foreach($name in 'BlueBox.exe','bluebox-cli.exe','BlueBox.Core.dll','hostfxr.dll','hostpolicy.dll','coreclr.dll','skill/SKILL.md'){
    if(!(Test-Path -LiteralPath (Join-Path $desktopRoot $name) -PathType Leaf)){throw "Missing publish file: $name"}
}
$preserved=0
if($PortableFrom){
    $previous=(Resolve-Path -LiteralPath $PortableFrom).ProviderPath.TrimEnd('\')
    Check-Parents $previous
    if($previous -eq $desktopRoot -or $previous -eq $cliRoot){throw 'Portable data must come from a separate release.'}
    foreach($directory in 'Data','models/e5','models/translation','tools/llama'){
        $from=Join-Path $previous $directory
        if(!(Test-Path -LiteralPath $from -PathType Container)){continue}
        if($directory -eq 'tools/llama' -and (Test-Path -LiteralPath (Join-Path $desktopRoot 'tools/llama/llama-server.exe') -PathType Leaf)){continue}
        Check-Parents $from
        foreach($file in FilesIn $from){
            $relative=$file.FullName.Substring($previous.Length+1)
            $target=Join-Path $desktopRoot $relative
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))|Out-Null
            [IO.File]::Copy($file.FullName,$target,$true)
            if((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $target).Hash){
                throw "Portable file changed while copying: $relative"
            }
            $preserved++
        }
    }
}
# Check the final files after preserving any portable models and before packaging or installation.
& (Join-Path $PSScriptRoot 'Test-PortableIntegrity.ps1') -PackageRoot $desktopRoot | Out-Null
[pscustomobject]@{sharedFiles=$identical;cliOnlyFiles=$additional.Count;desktopRuntimeFiles=@($desktopRuntimeFiles.ToArray());preservedFiles=$preserved;desktopStage=$desktopRoot}
