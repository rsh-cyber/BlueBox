param(
    [switch]$SkipTests,
    [string]$DotnetExe = $env:BLUEBOX_DOTNET_EXE,
    [string]$FFmpegDir = $env:BLUEBOX_FFMPEG_DIR
)
$ErrorActionPreference='Stop'
$taskRoot=$PSScriptRoot
if($DotnetExe -and (Test-Path -LiteralPath $DotnetExe -PathType Leaf)){
 $taskSdk=$DotnetExe
} else {
 $taskCommand=Get-Command dotnet -ErrorAction SilentlyContinue
 if(-not $taskCommand){throw '请安装 global.json 指定的 .NET 10 SDK，或通过 -DotnetExe / BLUEBOX_DOTNET_EXE 指定 dotnet.exe 路径。'}
 $taskSdk=$taskCommand.Source
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_CLI_HOME=Join-Path $taskRoot '.build-home'
$localPackages=Join-Path $taskRoot '.packages'
$sharedPackages=$env:BLUEBOX_NUGET_FALLBACK
$env:NUGET_PACKAGES=$localPackages
if(-not $FFmpegDir){$FFmpegDir=Join-Path $taskRoot 'vendor\ffmpeg'}
$msbuildArgs=@("-c","Release","--nologo","-p:TreatWarningsAsErrors=true")
if(Test-Path -LiteralPath (Join-Path $FFmpegDir 'ffmpeg.exe')){$msbuildArgs+="-p:BlueBoxFFmpegDir=$FFmpegDir"}
if($sharedPackages -and (Test-Path -LiteralPath $sharedPackages)){$msbuildArgs+="-p:RestoreFallbackFolders=$sharedPackages"}
& $taskSdk build (Join-Path $taskRoot 'BlueBox.slnx') @msbuildArgs
if($LASTEXITCODE -ne 0){throw 'Build failed'}
if(-not $SkipTests){
 $taskTests=Join-Path $taskRoot ('artifacts\构建测试_'+(Get-Date -Format 'yyyyMMdd_HHmmss'))
 & $taskSdk (Join-Path $taskRoot 'tests\BlueBox.Tests\bin\Release\net10.0-windows\BlueBox.Tests.dll') $taskTests
 if($LASTEXITCODE -ne 0){throw 'Tests failed'}
}
$pubArgs=$msbuildArgs+@('-r','win-x64','--self-contained','true','-p:DebugType=None','-p:DebugSymbols=false')
$buildProps=[xml](Get-Content -LiteralPath (Join-Path $taskRoot 'Directory.Build.props') -Raw -Encoding UTF8)
$releaseVersion=$buildProps.SelectSingleNode('/Project/PropertyGroup/Version').InnerText.Trim()
$releaseFolder="release\BlueBox-$releaseVersion-win-x64"
$releaseDir=Join-Path $taskRoot $releaseFolder
$scratch=Join-Path $taskRoot ('artifacts\.portable-publish-'+[Guid]::NewGuid().ToString('N'))
$desktop=Join-Path $scratch 'desktop'
$cli=Join-Path $scratch 'cli'
$backup=Join-Path $scratch 'previous'
[IO.Directory]::CreateDirectory($scratch)|Out-Null

function Check-PublishTree([string]$path,[switch]$ParentsOnly){
    $resolved=(Resolve-Path -LiteralPath $path).ProviderPath
    $root=[IO.Path]::GetFullPath($taskRoot).TrimEnd('\')+'\'
    if(!$resolved.StartsWith($root,[StringComparison]::OrdinalIgnoreCase)){throw "Publish path escaped workspace: $resolved"}
    for($parent=$resolved; $parent; $parent=[IO.Path]::GetDirectoryName($parent)){
        if(([IO.File]::GetAttributes($parent) -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw "Publish path is a reparse point: $parent"}
    }
    if($ParentsOnly){return $resolved}
    $pending=[Collections.Generic.Stack[string]]::new()
    $pending.Push($resolved)
    while($pending.Count -gt 0){
        foreach($entry in Get-ChildItem -LiteralPath ($pending.Pop()) -Force){
            if(($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw "Publish tree has a reparse point: $($entry.FullName)"}
            if($entry.PSIsContainer){$pending.Push($entry.FullName)}
        }
    }
    return $resolved
}
$installed=$false
try{
    & $taskSdk publish (Join-Path $taskRoot 'src\BlueBox.Desktop\BlueBox.Desktop.csproj') @pubArgs -o $desktop
    if($LASTEXITCODE -ne 0){throw 'Desktop publish failed'}
    & $taskSdk publish (Join-Path $taskRoot 'src\BlueBox.Cli\BlueBox.Cli.csproj') @pubArgs -o $cli
    if($LASTEXITCODE -ne 0){throw 'CLI publish failed'}
    $desktop=Check-PublishTree $desktop
    $releaseParent=Split-Path -Parent $releaseDir
    [IO.Directory]::CreateDirectory($releaseParent)|Out-Null
    $null=Check-PublishTree $releaseParent -ParentsOnly
    $portable=@{}
    if(Test-Path -LiteralPath $releaseDir){
        $releaseDir=Check-PublishTree $releaseDir
        $portable.PortableFrom=$releaseDir
    }
    & (Join-Path $taskRoot 'scripts/JoinPortablePublish.ps1') -Desktop $desktop -Cli $cli @portable
    if($portable.ContainsKey('PortableFrom')){Move-Item -LiteralPath $releaseDir -Destination $backup}
    try{
        Move-Item -LiteralPath $desktop -Destination $releaseDir
        $installed=$true
    }
    catch{
        if(Test-Path -LiteralPath $backup){
            try{Move-Item -LiteralPath (Check-PublishTree $backup) -Destination $releaseDir}
            catch{throw "Publication and rollback failed. Previous release remains at $backup. $($_.Exception.Message)"}
        }
        throw
    }
}finally{
    if((Test-Path -LiteralPath $scratch) -and ($installed -or !(Test-Path -LiteralPath $backup))){
        Remove-Item -LiteralPath (Check-PublishTree $scratch) -Recurse -Force
    }
}
Write-Output "发布完成，运行 $releaseFolder\BlueBox.exe 或 bluebox-cli.exe"
