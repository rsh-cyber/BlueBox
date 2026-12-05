param(
 [Parameter(Mandatory=$true)][string]$ProjectFolder,
 [Parameter(Mandatory=$true)][string]$Probe,
 [Parameter(Mandatory=$true)][string]$Report
)
$ErrorActionPreference='Stop'
function Read-Media([string]$MediaPath) {
 $json=& $Probe -v error -protocol_whitelist file -show_entries 'stream=codec_type,codec_name,width,height,duration:format=format_name,duration' -of json $MediaPath
 if($LASTEXITCODE -ne 0){throw "媒体复核失败 $MediaPath"}
 $json|ConvertFrom-Json
}
$project=Get-Content -Raw -LiteralPath (Join-Path $ProjectFolder 'bluebox.project.json')|ConvertFrom-Json
$records=@(Get-Content -LiteralPath (Join-Path $ProjectFolder 'assets.jsonl')|Where-Object {$_ -match '"kind":"video"'}|ForEach-Object {$_|ConvertFrom-Json})
$entries=@(Get-Content -LiteralPath (Join-Path $ProjectFolder '整理结果/资源清单.jsonl')|Where-Object {$_ -match '"category":"视频"'}|ForEach-Object {$_|ConvertFrom-Json})
if($records.Count -ne 4 -or $entries.Count -ne 4){throw '此实测预期 4 段游戏影片'}
$result=foreach($a in $records){
 $entry=$entries|Where-Object id -CEQ $a.id
 if(!$entry.output -or $a.videoIssue -or !$a.videoMp4){throw "转换状态异常 $($a.name)"}
 $mp4=Join-Path $ProjectFolder $a.videoMp4
 $export=Join-Path (Join-Path $ProjectFolder '整理结果') $entry.output
 if([IO.Path]::GetExtension($export) -ne '.mp4'){throw '分类输出后缀异常'}
 $sourceHash=(Get-FileHash -LiteralPath $a.rawPath).Hash
 if($sourceHash -ne (Get-FileHash -LiteralPath (Join-Path $project.sourceRoot $a.package)).Hash){throw '来源原件变化'}
 $mp4Hash=(Get-FileHash -LiteralPath $export).Hash
 if($mp4Hash -ne $a.videoSha256 -or $mp4Hash -ne (Get-FileHash -LiteralPath $mp4).Hash){throw '输出校验不符'}
 $before=Read-Media $a.rawPath
 $after=Read-Media $export
 $bv=$before.streams|Where-Object codec_type -EQ 'video'|Select-Object -First 1
 $av=$after.streams|Where-Object codec_type -EQ 'video'|Select-Object -First 1
 $aa=@($after.streams|Where-Object codec_type -EQ 'audio')
 $delta=[Math]::Abs([double]$after.format.duration-[double]$before.format.duration)
 if($av.codec_name -ne 'h264' -or $aa.Count -ne 1 -or $aa[0].codec_name -ne 'aac' -or $after.format.format_name -notmatch '\bmp4\b' -or
    $av.width -ne $bv.width -or $av.height -ne $bv.height -or $delta -gt 1){throw "编码、轨道、分辨率或时长复核异常 $($a.name) 差 $delta"}
 [pscustomobject][ordered]@{name=$a.name;output=$entry.output;sourceVideo=$bv.codec_name;video=$av.codec_name;audio=$aa[0].codec_name;width=$av.width;height=$av.height;
   sourceDuration=[double]$before.format.duration;duration=[double]$after.format.duration;originalSha256=$sourceHash;mp4Sha256=$mp4Hash}
}
[IO.File]::WriteAllText([IO.Path]::GetFullPath($Report),($result|ConvertTo-Json -Depth 4))
$result|Format-Table name,video,audio,width,height,duration
