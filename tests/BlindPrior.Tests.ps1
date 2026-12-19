#requires -Version 7.2
# Synthetic session snippets only. The audit should never archive snippets.
param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop'
$audit=Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts/blind/Measure-BlindRound.ps1'
$dir=Join-Path $OutputDirectory ('prior-'+[guid]::NewGuid().ToString('N'))
$id='a'*32
$root=Join-Path $dir $id
$sample=Join-Path $dir 'sample'
$folder=Join-Path $root 'evidence/receipts'
$context=Join-Path $dir 'session.jsonl'
$before=Join-Path $dir 'start.json'
$checks=[Collections.Generic.List[object]]::new()
function Confirm-Check([bool]$ok,[string]$test){
    if(!$ok){throw "Failed: $test"}
    $checks.Add([pscustomobject]@{test=$test;passed=$true})
}
foreach($d in $sample,"$root/state","$root/staging","$root/project","$root/work","$root/evidence"){
    $null=[IO.Directory]::CreateDirectory($d)
}
$marker=@{version=1;roundId=$id;cliSha256='A'*64;coreSha256='B'*64}
$marker | ConvertTo-Json | Set-Content -LiteralPath "$root/round.json"
& $audit -RoundRoot $root -SampleRoot $sample -Phase Before | ConvertTo-Json | Set-Content -LiteralPath $before
$null=[IO.Directory]::CreateDirectory($folder)
$prefix="$folder/00000001"
$req=@{receiptId='00000001';roundId=$id;command='scan';transport='cli';began='2026-12-01T12:00:00+08:00'}
$req | ConvertTo-Json | Set-Content -LiteralPath "$prefix.request.json"
$raw="$prefix.raw.json"
@{ok=$true;receiptId=$req.receiptId;exitCode=0;command='scan'}|ConvertTo-Json|Set-Content -LiteralPath $raw
$req+=@{ok=$true;exitCode=0;stage='execution';state='completed';schemaVersion=1;source=$sample;outputBytes=(Get-Item $raw).Length
    outputSha256=(Get-FileHash $raw).Hash;coreSha256=$marker.coreSha256;entrySha256=$marker.cliSha256}
$req|ConvertTo-Json|Set-Content -LiteralPath "$prefix.summary.json"
$options=@{RoundRoot=$root;SampleRoot=$sample;BeforeReport=$before}
function New-Message([string]$role,[string]$body){
    @{type='response_item';payload=@{type='message';role=$role;content=@(@{type='input_text';text=$body})}} | ConvertTo-Json -Depth 8 -Compress
}
$meta='{"type":"session_meta","payload":{}}'
$start=New-Message 'user' '请执行离线测试'
$clean=New-Message 'developer' 'Version 4.0.2. 12 CPU cores. Keep outputs local.'
$hint='PRIVATE_SENTINEL Previous round recovered 31 archive members and 2,012 static fragments.'
$call='{"type":"response_item","payload":{"type":"custom_tool_call"}}'
function Test-Session([string[]]$rows,[string]$prior='no-known-exposure'){
    [IO.File]::WriteAllLines($context,$rows)
    & $audit @options -Prior $prior -SessionJsonl $context
}
$dirty=Test-Session @($meta,(New-Message developer $hint),$start,$call)
Confirm-Check ($dirty.classification -eq 'prior-exposed' -and $dirty.prior -eq 'exposed') 'initial host counts override optimistic review'
Confirm-Check (($dirty|ConvertTo-Json -Depth 8) -notmatch 'PRIVATE_SENTINEL|2012|2,012|session\.jsonl|[\\/]prior-') 'no copied text, counts or paths'
Confirm-Check ((Test-Session @($meta,$clean,(New-Message user '上轮已提取 59 张图片、97 段正文'),$call)).classification -eq 'prior-exposed') 'initial user prior results'
Confirm-Check ((Test-Session @($meta,(New-Message developer '前次验收确认了 67 份 ABC 编译剧本。'),$start,$call)).classification -eq 'prior-exposed') 'format-specific script quantity without hardcoded engine'
Confirm-Check ((Test-Session @($meta,(New-Message developer '历史值：正文共 32,198 段。'),$start,$call)).classification -eq 'prior-exposed') 'noun-first prior result'
Confirm-Check ((Test-Session @($meta,$clean,(New-Message user '旧版解法：先读自定义字典，再转换索引。'),$call)).classification -eq 'prior-exposed') 'explicit previous solution'
$ignored='{"type":"response_item","payload":{"type":"reasoning","text":"Previous round extracted 5 images"}}'
$ordinary=@($meta,$clean,$start,$ignored,$call,(New-Message user $hint),'{')
$valid=Test-Session $ordinary
Confirm-Check ($valid.classification -eq 'independent-candidate' -and $valid.contextReview.status -eq 'no-signal') 'only initial input messages count'
Confirm-Check ((Test-Session $ordinary unknown).classification -eq 'unconfirmed') 'no automatic upgrade without separate reviewer'
Confirm-Check ((Test-Session $ordinary exposed).classification -eq 'prior-exposed') 'manual downgrade is sticky'
Confirm-Check ((Test-Session @($meta,$clean,$start)).classification -eq 'unconfirmed') 'no first tool boundary'
Confirm-Check ((Test-Session @($meta,$start,$call)).classification -eq 'unconfirmed') 'no host input'
Confirm-Check ((Test-Session @($meta,$clean,$start,'{PRIVATE_SENTINEL',$call)).classification -eq 'unconfirmed') 'malformed input'
Confirm-Check ((Test-Session @($meta,$clean,$start,('x'*(2MB+1)),$call)).classification -eq 'unconfirmed') 'oversize input'
$rows=@($meta,$clean,(New-Message user $hint),$call)
[IO.File]::WriteAllLines($context,$rows)
$originalHash=(Get-FileHash -LiteralPath $context).Hash
$writer=[IO.File]::Open($context,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite)
try{
    $shared=& $audit @options -SessionJsonl $context -Prior no-known-exposure
    Confirm-Check ($shared.classification -eq 'prior-exposed') 'read-only audit shares the existing host write handle'
}finally{$writer.Dispose()}
Confirm-Check ((Get-FileHash -LiteralPath $context).Hash -eq $originalHash) 'session remains byte-for-byte intact'
$attachment='{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_image"}]}}'
Confirm-Check ((Test-Session @($meta,$clean,$start,$attachment,$call)).classification -eq 'unconfirmed') 'unsupported attachments remain unverified'
Confirm-Check ((Test-Session @($meta,$clean,$start,'{"type":"response_item","payload":{"type":"function_call"}}')).contextReview.status -eq 'no-signal') 'standard tool boundary'
Confirm-Check ((Test-Session @($meta,$clean,$start,'{') exposed).classification -eq 'prior-exposed') 'malformed evidence never erases explicit exposure'
Confirm-Check ((Test-Session @($meta,$clean,(New-Message user '59 段正文'),$call)).classification -eq 'unconfirmed') 'ambiguous count is not clean or definite exposure'
Confirm-Check ((& $audit @options).classification -eq 'unconfirmed') 'default does not assume clean history'
Confirm-Check ((& $audit @options -Prior no-known-exposure).classification -eq 'independent-candidate') 'legacy explicit review remains candidate only'
[IO.File]::AppendAllText($raw,' ')
$failed=$false
try{Test-Session @($meta,(New-Message developer $hint),$start,$call)|Out-Null}catch{$failed=$true}
Confirm-Check $failed 'prior exposure never skips ordinary tamper detection'
$checks|ConvertTo-Json|Set-Content -LiteralPath "$dir/results.json"
$checks
