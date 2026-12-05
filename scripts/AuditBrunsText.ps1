param(
 [string]$ProjectFolder='D:\gal解包\06_测试软件输出\集成测试_Bruns_独立提取',
 [string]$ArtifactFolder=(Join-Path $PSScriptRoot '..\artifacts\0.3.0_Bruns文案审计')
)
$ErrorActionPreference='Stop'
$null=New-Item -ItemType Directory -Path $ArtifactFolder -Force
[Text.Encoding]::RegisterProvider([Text.CodePagesEncodingProvider]::Instance)
$taskEncoding=[Text.Encoding]::GetEncoding(932,[Text.EncoderFallback]::ExceptionFallback,[Text.DecoderFallback]::ExceptionFallback)
$taskDoc=Get-Content -LiteralPath (Join-Path $ProjectFolder 'bluebox.project.json') -Raw -Encoding UTF8|ConvertFrom-Json
$taskAssets=@(Get-Content -LiteralPath (Join-Path $ProjectFolder 'assets.jsonl') -Encoding UTF8|ForEach-Object {$_|ConvertFrom-Json})
$taskScripts=@($taskAssets|Where-Object {$_.name.EndsWith('.bso',[StringComparison]::OrdinalIgnoreCase)})
$taskMap=@{}
foreach($taskAsset in $taskScripts){
 if((Get-FileHash -LiteralPath $taskAsset.rawPath -Algorithm SHA256).Hash.ToLowerInvariant() -ne $taskAsset.sha256.ToLowerInvariant()){throw '原始脚本哈希不符'}
 $taskMap[$taskAsset.id]=[IO.File]::ReadAllBytes($taskAsset.rawPath)
}
$taskLines=@(Get-Content -LiteralPath (Join-Path $ProjectFolder '文本\台词与原语音.jsonl') -Encoding UTF8|ForEach-Object {$_|ConvertFrom-Json})
$taskIds=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach($taskLine in $taskLines){
 if(-not $taskIds.Add($taskLine.id)){throw '文案ID重复'}
 $taskBytes=$taskMap[$taskLine.sourceScript]
 if($null -eq $taskBytes){throw '文案来源不存在'}
 $taskLiteral=$taskEncoding.GetBytes($taskLine.rawText)
 $taskOffset=[int]$taskLine.scriptOffset
 if($taskOffset -lt 0 -or $taskOffset+$taskLiteral.Length -gt $taskBytes.Length){throw '文案偏移越界'}
 if([Convert]::ToHexString($taskBytes,$taskOffset,$taskLiteral.Length) -ne [Convert]::ToHexString($taskLiteral)){throw '文案原始字面量不匹配'}
 $taskPrefix=$taskEncoding.GetString($taskBytes,0,$taskOffset)
 if($taskPrefix.Split([char]10).Count -ne $taskLine.sourceLine){throw '来源行号不符'}
 if(@($taskLine.voicePaths).Count -ne 0 -or $taskLine.speaker.Length -ne 0){throw '不应猜测语音或说话人'}
 if($taskLine.original.Contains([char]0xfffd)){throw '出现替换字符'}
}
$taskStrings=@(Get-Content -LiteralPath (Join-Path $ProjectFolder '文本\Bruns_全部字符串.jsonl') -Encoding UTF8|ForEach-Object {$_|ConvertFrom-Json})
$taskReport=Get-Content -LiteralPath (Join-Path $ProjectFolder '诊断\文案解析报告.json') -Raw -Encoding UTF8|ConvertFrom-Json
if($taskScripts.Count -ne 38 -or $taskLines.Count -ne 1867 -or $taskStrings.Count -ne 1913){throw '实测数量不匹配'}
if($taskReport.failedScripts -ne 0 -or @($taskReport.errors).Count -ne 0){throw '解析存在错误'}
$taskResult=[ordered]@{
 assets=$taskAssets.Count;scripts=$taskScripts.Count;rawHashesVerified=$taskMap.Count;strings=$taskStrings.Count;
 displayFragments=$taskLines.Count;uniqueIds=$taskIds.Count;sourceOffsetsVerified=$taskLines.Count;sourceLinesVerified=$taskLines.Count;
 voiceBindings=0;speakerInferred=$false;textState=$taskDoc.textSupport;voiceState=$taskDoc.voiceSupport;
 completeControlFlow=$false;originalGameModified=$false;
 canonicalSha256=(Get-FileHash -LiteralPath (Join-Path $ProjectFolder '文本\台词与原语音.jsonl') -Algorithm SHA256).Hash.ToLowerInvariant()
}
$taskResult|ConvertTo-Json -Depth 4|Set-Content -LiteralPath (Join-Path $ArtifactFolder '文案审计结果.json') -Encoding utf8
$taskResult|ConvertTo-Json -Depth 4
