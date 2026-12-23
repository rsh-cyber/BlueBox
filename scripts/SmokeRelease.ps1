#requires -Version 5.1
param(
 [Parameter(Mandatory=$true)][string]$GameFolder,
 [string]$ReleaseFolder,
 [string]$ArtifactFolder=(Join-Path $PSScriptRoot '..\artifacts\便携版验证')
)
$ErrorActionPreference='Stop'

$buildProps=[xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\Directory.Build.props') -Raw -Encoding UTF8)
$taskVersion=$buildProps.SelectSingleNode('/Project/PropertyGroup/Version').InnerText.Trim()
if(!$ReleaseFolder){$ReleaseFolder=Join-Path $PSScriptRoot "..\release\BlueBox-$taskVersion-win-x64"}
$ReleaseFolder=(Resolve-Path -LiteralPath $ReleaseFolder).ProviderPath
$GameFolder=(Resolve-Path -LiteralPath $GameFolder).ProviderPath
$ArtifactFolder=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ArtifactFolder)
$taskApp=Join-Path $ReleaseFolder 'BlueBox.exe'

function ConvertTo-WindowsArgument([string]$Value){
 $escaped=$Value -replace '(\\*)"', '$1$1\"'
 $escaped=$escaped -replace '(\\+)$', '$1$1'
 return '"' + $escaped + '"'
}

function Request-BlueBoxWindowClose([Diagnostics.Process]$Process){
 if(-not ('BlueBoxSmoke.NativeWindow' -as [type])){
  Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace BlueBoxSmoke
{
    public static class NativeWindow
    {
        private delegate bool WindowCallback(IntPtr window, IntPtr state);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(WindowCallback callback, IntPtr state);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr window, uint command);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        public static IntPtr FindMainWindow(int processId)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((window, state) =>
            {
                if (!IsMainWindow(window, processId)) return true;
                found = window;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        public static bool RequestClose(IntPtr window, int processId)
        {
            const uint WmClose = 0x0010;
            return IsMainWindow(window, processId) && PostMessage(window, WmClose, IntPtr.Zero, IntPtr.Zero);
        }

        private static bool IsMainWindow(IntPtr window, int processId)
        {
            const uint GwOwner = 4;
            uint ownerProcessId;
            if (GetWindowThreadProcessId(window, out ownerProcessId) == 0 || ownerProcessId != (uint)processId ||
                !IsWindowVisible(window) || GetWindow(window, GwOwner) != IntPtr.Zero) return false;
            var name = new StringBuilder(256);
            return GetClassName(window, name, name.Capacity) > 0 &&
                name.ToString().StartsWith("HwndWrapper[BlueBox", StringComparison.Ordinal);
        }
    }
}
'@
 }

 $watch=[Diagnostics.Stopwatch]::StartNew()
 do {
  if($Process.HasExited){throw ("零参数主窗口显示前已退出，退出码 $($Process.ExitCode)。")}
  $window=[BlueBoxSmoke.NativeWindow]::FindMainWindow($Process.Id)
  if($window -ne [IntPtr]::Zero){
   if(-not [BlueBoxSmoke.NativeWindow]::RequestClose($window,$Process.Id)){throw '无法向零参数主窗口发送关闭消息。'}
   return
  }
  Start-Sleep -Milliseconds 100
 } while($watch.ElapsedMilliseconds -lt 30000)
 throw '等待零参数主窗口超时。请关闭其他蓝匣实例后重试。'
}

function Invoke-BlueBox([string[]]$TaskArguments=@(),[switch]$CloseWindow){
 $taskInfo=[Diagnostics.ProcessStartInfo]::new($taskApp)
 $taskInfo.UseShellExecute=$false
 $taskInfo.CreateNoWindow=!$CloseWindow
 $taskInfo.WorkingDirectory=[IO.Path]::GetDirectoryName($taskApp)
 $taskInfo.Arguments=($TaskArguments | ForEach-Object { ConvertTo-WindowsArgument $_ }) -join ' '
 $taskProc=[Diagnostics.Process]::Start($taskInfo)
 try {
  if($CloseWindow){Request-BlueBoxWindowClose $taskProc}
  if(-not $taskProc.WaitForExit(30000)){throw '便携版验证超时'}
  if($taskProc.ExitCode -ne 0){throw ('便携版退出码：'+$taskProc.ExitCode)}
  return $taskProc.ExitCode
 } finally {
  try {
   if(-not $taskProc.HasExited){
    try {$taskProc.Kill()} catch {if(-not $taskProc.HasExited){throw}}
    [void]$taskProc.WaitForExit(5000)
   }
  } finally {$taskProc.Dispose()}
 }
}

$taskAssemblies=@('BlueBox.exe','BlueBox.dll','BlueBox.Core.dll','bluebox-cli.exe','bluebox-cli.dll')
$taskRequired=$taskAssemblies+@('BlueBox.runtimeconfig.json','NVorbis.dll','hostfxr.dll','hostpolicy.dll','coreclr.dll','PresentationFramework.dll',
 '使用说明.txt','格式兼容清单.json','格式兼容清单说明.txt',
 'licenses/Cx格式参数来源.txt','licenses/Cx-上游许可.txt','licenses/nvorbis-0.10.5-LICENSE','licenses/Microsoft-dotnet-LICENSE.txt','licenses/Microsoft-dotnet-ThirdPartyNotices.txt',
 'tools/ffmpeg/ffmpeg.exe','tools/ffmpeg/ffprobe.exe','tools/ffmpeg/LICENSE','tools/ffmpeg/README.txt','tools/ffmpeg/build-info.txt')
foreach($item in $taskRequired){
 $taskFile=Get-Item -LiteralPath (Join-Path $ReleaseFolder $item) -ErrorAction Stop
 if($taskFile.PSIsContainer -or $taskFile.Length -eq 0){throw ('发行依赖为空 '+$item)}
}
$taskProductVersion=(Get-Item -LiteralPath $taskApp).VersionInfo.ProductVersion
if([string]::IsNullOrWhiteSpace($taskProductVersion) -or ($taskProductVersion -split '\+',2)[0] -cne $taskVersion){
 throw "BlueBox.exe 的 ProductVersion 为「$taskProductVersion」，预期版本为 $taskVersion。"
}
foreach($assembly in $taskAssemblies){
 $version=(Get-Item -LiteralPath (Join-Path $ReleaseFolder $assembly)).VersionInfo.ProductVersion
 if($version -cne $taskProductVersion){throw "$assembly 的 ProductVersion 为「$version」，预期为 $taskProductVersion。"}
}
$taskManual=Get-Content -LiteralPath (Join-Path $ReleaseFolder '使用说明.txt') -Raw -Encoding UTF8
if([string]::IsNullOrWhiteSpace($taskManual) -or ($taskManual -split '\r?\n',2)[0].Trim() -cne '蓝匣使用说明' -or
   !$taskManual.Contains('设置') -or !$taskManual.Contains('软件更新')){
 throw '使用说明缺少标题或「设置 → 软件更新」入口。'
}

$taskCoEmuPresent = Test-Path -LiteralPath (Join-Path $ReleaseFolder 'tools/co-emu')
if ($taskCoEmuPresent) {
 foreach ($emuItem in @(
   'tools/co-emu/BlueBox.CoEmu.exe','tools/co-emu/source.json',
   'tools/co-emu/licenses/AUTHORS.TXT','tools/co-emu/licenses/COPYING',
   'tools/co-emu/licenses/COPYING.LGPL2','tools/co-emu/licenses/COPYING.LIB',
   'tools/co-emu/licenses/COPYING_GLIB','tools/co-emu/licenses/CREDITS.TXT',
   'tools/co-emu/licenses/LICENSE','tools/co-emu/licenses/QEMU-LICENSE',
   'tools/co-emu/licenses/THIRD_PARTY_NOTICES.txt')) {
  $emuFile = Get-Item -LiteralPath (Join-Path $ReleaseFolder $emuItem) -ErrorAction Stop
  if ($emuFile.PSIsContainer -or $emuFile.Length -eq 0) { throw ('CoEmu 依赖为空 ' + $emuItem) }
 }
 Write-Host 'CoEmu sidecar verified (GPL-2.0-only).'
} else {
 Write-Host 'CoEmu sidecar absent (pure MIT lightweight build).'
}

$null=New-Item -ItemType Directory -Path $ArtifactFolder -Force
$taskReport=Join-Path $ArtifactFolder '自动检索.json'
$null=Invoke-BlueBox @('--scan',$GameFolder,'--report',$taskReport)
$taskScan=Get-Content -LiteralPath $taskReport -Raw -Encoding UTF8|ConvertFrom-Json
if(@($taskScan.candidates|Where-Object canExtract).Count -lt 1){throw '没有自动找到可提取入口'}
$null=Invoke-BlueBox @('--render-demo',$ArtifactFolder,'--scan-folder',$GameFolder)
$taskUI=Get-Content -LiteralPath (Join-Path $ArtifactFolder '界面验证.json') -Raw -Encoding UTF8|ConvertFrom-Json
if(-not $taskUI.imagePreviewLoaded -or -not $taskUI.originalDisplayed -or -not $taskUI.outputFolderChoiceVisible -or -not $taskUI.projectCompositionBound -or -not $taskUI.libraryRecordsPageVerified -or -not $taskUI.navigationSeparated -or $taskUI.detectedCandidates -lt 1){throw '界面验证未通过'}
$taskConfig=Get-Content -LiteralPath (Join-Path $ReleaseFolder 'BlueBox.runtimeconfig.json') -Raw -Encoding UTF8|ConvertFrom-Json
$taskFfmpeg=@{}
foreach($tool in @('ffmpeg','ffprobe')){
 $taskMediaTool=Join-Path $ReleaseFolder ('tools/ffmpeg/'+$tool+'.exe')
 $taskToolOutput=@(& $taskMediaTool -version)
 if($LASTEXITCODE -ne 0 -or $taskToolOutput.Count -eq 0 -or !$taskToolOutput[0].StartsWith($tool+' version ')){throw ('发行版内视频工具无法运行 '+$tool)}
 $taskFfmpeg[$tool]=$taskToolOutput[0]
}
$taskFrameworks=@($taskConfig.runtimeOptions.includedFrameworks | ForEach-Object name)
$taskForbidden=@(Get-ChildItem -LiteralPath $ReleaseFolder -File -Recurse | Where-Object {$_.Name -match '^(GARbro|GameRes|ArcFormats|krkrFgi|ResourceWorker).*\.(dll|exe)$'})
$taskGuiExitCode=Invoke-BlueBox -CloseWindow
$taskResult=[pscustomobject]@{
 application=$taskApp
 nativeExeLaunched=$true
 selfContained=(('Microsoft.NETCore.App' -in $taskFrameworks) -and ('Microsoft.WindowsDesktop.App' -in $taskFrameworks))
 requiredGlobalDotnet=($null -ne $taskConfig.runtimeOptions.framework -or $null -ne $taskConfig.runtimeOptions.frameworks)
 version=$taskVersion
 productVersion=$taskProductVersion
 normalGuiExitCode=$taskGuiExitCode
 checkedFiles=$taskRequired.Count
 bundledVideoTools=$taskFfmpeg
 automaticEntryCandidates=@($taskScan.candidates).Count
 uiVerified=$true
 forbiddenBackendFiles=@($taskForbidden|ForEach-Object Name)
}
$taskResult|ConvertTo-Json -Depth 4|Set-Content -LiteralPath (Join-Path $ArtifactFolder '便携版验证.json') -Encoding utf8
if(-not $taskResult.selfContained -or $taskResult.requiredGlobalDotnet -or $taskForbidden.Count -gt 0){throw '发行依赖检查未通过'}
$taskResult|ConvertTo-Json -Depth 4
