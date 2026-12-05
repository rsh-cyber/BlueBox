param(
 [string]$ReleaseFolder=(Join-Path $PSScriptRoot '..\release\BlueBox-0.3.0-win-x64'),
 [string]$ArtifactFolder=(Join-Path $PSScriptRoot '..\artifacts\0.3.0_发行识别验证')
)
$ErrorActionPreference='Stop'
$taskExe=Join-Path ([IO.Path]::GetFullPath($ReleaseFolder)) 'BlueBox.exe'
$null=New-Item -ItemType Directory -Path $ArtifactFolder -Force
$taskCases=@(
 @{Name='CatSystem2'; Folder='D:\gal\[110903][NANACAN]_妹調教日記～こんなツンデレが俺の妹なわけない!～_(files)'; Engine='catsystem2'; Exe='imouto.exe'},
 @{Name='AVG32';Folder='D:\gal\KANON全年龄对象版\KANON全年龄对象版';Engine='avg32';Exe='kanon_cn.exe'},
 @{Name='LiveMaker';Folder='D:\gal\yi3';Engine='livemaker';Exe='異穴陵辱3 CorruptGarden.exe'}
)
function Invoke-BlueBox([string[]]$TaskArguments){
 $taskInfo=[Diagnostics.ProcessStartInfo]::new($taskExe)
 $taskInfo.UseShellExecute=$false
 $taskInfo.CreateNoWindow=$true
 foreach($taskArg in $TaskArguments){$taskInfo.ArgumentList.Add($taskArg)}
 $taskProc=[Diagnostics.Process]::Start($taskInfo)
 if(-not $taskProc.WaitForExit(45000)){$taskProc.Kill();throw '识别验证超时'}
 if($taskProc.ExitCode -ne 0){throw ('程序退出码：'+$taskProc.ExitCode)}
}
$taskResults=@()
foreach($taskCase in $taskCases){
 $taskPath=Join-Path $ArtifactFolder ($taskCase.Name+'.json')
 Invoke-BlueBox @('--scan',$taskCase.Folder,'--report',$taskPath)
 $taskScan=Get-Content -LiteralPath $taskPath -Raw -Encoding UTF8|ConvertFrom-Json
 $taskCandidates=@($taskScan.candidates)
 if($taskCandidates.Count -ne 1){throw ('候选数量异常：'+$taskCase.Name)}
 $taskCandidate=$taskCandidates[0]
 if($taskCandidate.engineId -ne $taskCase.Engine -or $taskCandidate.canExtract){throw ('识别或能力错误：'+$taskCase.Name)}
 if([IO.Path]::GetFileName($taskCandidate.recommendedExe) -ne $taskCase.Exe){throw ('主程序推荐错误：'+$taskCase.Name)}
 $taskResults+=@{sample=$taskCase.Name;engine=$taskCandidate.engine;confidence=$taskCandidate.confidence;
  mainExe=[IO.Path]::GetFileName($taskCandidate.recommendedExe);files=$taskScan.filesVisited;headers=$taskScan.headersChecked;
  evidenceCount=@($taskCandidate.evidence).Count;nativeExtraction=$taskCandidate.canExtract}
 if($taskCase.Name -ne 'LiveMaker'){
  $taskUiFolder=Join-Path $ArtifactFolder $taskCase.Name
  Invoke-BlueBox @('--render-demo',([IO.Path]::GetFullPath($taskUiFolder)),'--scan-folder',$taskCase.Folder)
 }
}
$taskResults|ConvertTo-Json -Depth 5|Set-Content -LiteralPath (Join-Path $ArtifactFolder '验证摘要.json') -Encoding utf8
$taskResults|ConvertTo-Json -Depth 5
