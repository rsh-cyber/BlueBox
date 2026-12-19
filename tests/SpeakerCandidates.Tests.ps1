#requires -Version 7.2
param([Parameter(Mandatory)][string]$Cli,
      [Parameter(Mandatory)][string]$OutputDirectory,
      [string]$Dotnet = 'dotnet')
$ErrorActionPreference='Stop'
$root=Join-Path $OutputDirectory ('speaker-'+[Guid]::NewGuid().ToString('N'))
$stage="$root\stage"; $target="$root\project"; $portable="$root\portable"
foreach($dir in $stage,$portable){[void][IO.Directory]::CreateDirectory($dir)}
$checks=[Collections.Generic.List[string]]::new()
function Confirm-SpeakerEvidence([bool]$Pass,[string]$Label){
    if(!$Pass){throw "FAIL $Label ($root)"}
    $checks.Add($Label)
}
function Invoke-SpeakerCheck([string[]]$Arguments){
    $response=if($Cli.EndsWith('.dll')){& $Dotnet $Cli @Arguments --quiet}else{& $Cli @Arguments --quiet}
    $code=$LASTEXITCODE
    $r=($response -join [Environment]::NewLine) | ConvertFrom-Json -Depth 100 -AsHashtable
    if(!$r.ok -or $code -ne $r.exitCode){throw "FAIL $($Arguments[0]) $($r.error.message)"}
    $r.data
}
function Read-SpeakerCheck([string[]]$Flags){
    Invoke-SpeakerCheck (@('diagnose',$target,'--portable-root',$portable)+$Flags)
}
function Get-SpeakerDigest([byte[]]$Bytes){[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes))}
function New-SpeakerMap([string]$Name,[string[]]$Rows,[string]$Encoding='utf-8'){
    $raw=[Collections.Generic.List[byte]]::new()
    $raw.AddRange([byte[]](0,0,1,2,0,0,0,0))
    $text=[Collections.Generic.List[string]]::new()
    $entries=foreach($row in $Rows){
        $kind,$line=$row.Split(':',2)
        $b=[Text.Encoding]::UTF8.GetBytes($line)
        $text.Add($line)
        $span=@{offset=$raw.Count;length=$b.Length;sha256=(Get-SpeakerDigest $b)}
        $raw.AddRange($b);$raw.Add(0)
        @{sourceLine=$text.Count;kind=$kind;text=$line;spans=@($span)}
    }
    $w=[Text.Encoding]::UTF8.GetBytes(($text -join [char]10)+[char]10)
    [IO.File]::WriteAllBytes("$stage\$Name.bin",$raw.ToArray())
    [IO.File]::WriteAllBytes("$stage\$Name.txt",$w)
    @{sourceScript="$Name.bin";sourceSha256=(Get-SpeakerDigest $raw.ToArray());witnessScript="$Name.txt";witnessSha256=(Get-SpeakerDigest $w)
      parserSha256=('A'*64);offsetBasis='expanded';encoding=$Encoding;entries=$entries}
}
$maps=@(
 New-SpeakerMap 'first' @('system:【Ann】','message:「Hello」','message:Second','system:【???】','message:Unknown',
    'system:【A】','system:【B】','message:Conflict','system:【C】','page:break','message:After break','system:【D】')
 New-SpeakerMap 'second' @('message:New source','menu:【Option】','message:After menu','system:【Ann】','message:No quotes',
    'system:【A/B】','message:Ambiguous','system:【Save】','message:Menu command')
 New-SpeakerMap 'third' @('system:【Self】','message:Self reported') 'external'
 New-SpeakerMap 'more' @(foreach($i in 1..6){"system:【Person$i】";"message:Line$i"})
)
@{schemaVersion=1;scriptMaps=$maps}|ConvertTo-Json -Depth 12|Set-Content "$stage\ingest-manifest.json" -Encoding utf8
$ingest=Invoke-SpeakerCheck @('ingest',$stage,'--output',$target,'--strict')
Confirm-SpeakerEvidence ($ingest.published -and $ingest.scriptAcceptance.binaryMappings.state -eq 'mapped') 'valid compiled fixture'
function Get-IndexHashes {
    (Get-FileHash -LiteralPath "$target\bluebox.project.json","$target\文本\台词与原语音.jsonl","$target\assets.jsonl").Hash -join ','
}
$before=Get-IndexHashes
$s=Read-SpeakerCheck @('--summary','--sample-limit','100')
$c=$s.speakerCandidates
Confirm-SpeakerEvidence ($c.state -eq 'candidates' -and $c.total -eq 8) 'adjacent verified records only'
Confirm-SpeakerEvidence ($c.items.Count -eq 5 -and $c.nextDetailSkip -eq 5 -and $c.truncated) 'summary capped'
Confirm-SpeakerEvidence ($c.items[0].name -eq 'Ann' -and $c.items[0].sourceScript -eq 'first.bin' -and $c.items[0].witnessScript -eq 'first.txt' -and $c.items[0].labelLine -eq 1 -and $c.items[0].messageLine -eq 2 -and $c.items[0].labelOffset -eq 8 -and $c.items[0].messageOffset -gt 8) 'witness rows and original byte offsets'
Confirm-SpeakerEvidence ($c.items[0].confidence -eq 'medium' -and $c.items[1].confidence -eq 'low' -and $c.items[1].messageLine -eq 5) 'quoted and unquoted stay provisional'
Confirm-SpeakerEvidence ($c.ambiguousLabels -ge 3 -and $c.externalMessages -eq 1 -and $c.withoutCandidate -gt 0) 'ambiguity, self-report, controls and unknowns'
Confirm-SpeakerEvidence ($s.dialogue.namedLines -eq 0 -and $s.dialogue.voiceLinks -eq 0 -and $s.recommendedActions.id -contains 'review-speaker-candidates') 'no changes to verified totals'
$page=(Read-SpeakerCheck @('--detail-skip','5','--sample-limit','100')).speakerCandidates
Confirm-SpeakerEvidence ($page.items.Count -eq 3 -and !$page.truncated -and $page.items[-1].name -eq 'Person6') 'next page'
$requests=@(
    @{jsonrpc='2.0';id=1;method='initialize';params=@{protocolVersion='2025-11-25';capabilities=@{};clientInfo=@{name='speaker-tests';version='1'}}}
    @{jsonrpc='2.0';method='notifications/initialized';params=@{}}
    @{jsonrpc='2.0';id=2;method='tools/call';params=@{name='bluebox_diagnose';arguments=@{project=$target;detailSkip=5;sampleLimit=100}}}
) | ForEach-Object { $_ | ConvertTo-Json -Depth 8 -Compress }
$info=[Diagnostics.ProcessStartInfo]::new()
$info.FileName=$Cli
if($Cli.EndsWith('.dll')){$info.FileName=$Dotnet;$info.ArgumentList.Add($Cli)}
$info.ArgumentList.Add('--mcp'); $info.ArgumentList.Add('--quiet')
$info.UseShellExecute=$false; $info.CreateNoWindow=$true
$info.RedirectStandardInput=$info.RedirectStandardOutput=$true
$info.StandardInputEncoding=$info.StandardOutputEncoding=[Text.UTF8Encoding]::new($false)
$child=[Diagnostics.Process]::Start($info)
try {
    foreach($request in $requests){
        $child.StandardInput.WriteLine($request)
        if($request -match 'notifications/initialized'){continue}
        $reply=$child.StandardOutput.ReadLineAsync()
        if(!$reply.Wait(15000)){throw 'Timed out waiting for MCP'}
        $rpc=($reply.Result|ConvertFrom-Json -AsHashtable -Depth 100).result.structuredContent
    }
}finally{
    $child.StandardInput.Close()
    if(!$child.WaitForExit(3000)){$child.Kill()}
    $child.Dispose()
}
Confirm-SpeakerEvidence ($rpc.ok -and ($rpc.data.speakerCandidates|ConvertTo-Json -Compress -Depth 10) -ceq ($page|ConvertTo-Json -Compress -Depth 10)) 'MCP returns same page as CLI'
$full=(Read-SpeakerCheck @('--sample-limit','100')).speakerCandidates
Confirm-SpeakerEvidence (($full.items.name -join ',') -ceq 'Ann,Ann,Person1,Person2,Person3,Person4,Person5,Person6') 'no adjacency across sources or controls'
$none=(Read-SpeakerCheck @('--sample-limit','0')).speakerCandidates
Confirm-SpeakerEvidence ($none.total -eq 8 -and $none.items.Count -eq 0 -and !$none.nextDetailSkip) 'count only'
Confirm-SpeakerEvidence (!(Read-SpeakerCheck @('--quick')).speakerCandidates) 'quick cannot certify'
Confirm-SpeakerEvidence (((Read-SpeakerCheck @('--media-only')).recommendedActions.id -notcontains 'review-speaker-candidates')) 'no assignment under media-only'
Confirm-SpeakerEvidence ((Get-IndexHashes) -ceq $before) 'no project mutation'
$file=Join-Path $target '资源\first.bin'
$changed=[IO.File]::ReadAllBytes($file);$changed[0]=5;[IO.File]::WriteAllBytes($file,$changed)
$bad=(Read-SpeakerCheck @('--summary')).speakerCandidates
Confirm-SpeakerEvidence ($bad.state -eq 'conflict' -and $bad.items.Count -eq 0) 'refuse tampered mappings'
@{checks=$checks.ToArray();passed=$checks.Count}|ConvertTo-Json -Depth 8
