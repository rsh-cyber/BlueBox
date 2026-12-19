#requires -Version 7.2
# Run only against disposable synthetic records. No live round is created or modified.
param([Parameter(Mandatory)][string]$OutputDirectory,[string]$AppRoot)
$ErrorActionPreference='Stop'
$src=Split-Path -Parent $PSScriptRoot
$review="$src/scripts/blind/Measure-BlindRound.ps1"
$scratch=Join-Path $OutputDirectory ('guide-'+[guid]::NewGuid().ToString('N'))
$round='123456789abcdef0123456789abcdef0'
$root=Join-Path $scratch $round
$folder=Join-Path $root 'evidence/receipts'
$sample=Join-Path $scratch 'sample'
$checks=[Collections.Generic.List[object]]::new()
function Test-Condition([bool]$ok,[string]$name) {
  if (!$ok){throw "Failed: $name"}
  $checks.Add([pscustomobject]@{test=$name;passed=$true})
}
function Write-Record([string]$path,[hashtable]$value){
  [IO.File]::WriteAllText($path,($value|ConvertTo-Json -Depth 10 -Compress))
}
function Test-Deny([scriptblock]$probe,[string]$what){
  $failed=$false
  try{& $probe|Out-Null}catch{$failed=$true}
  Test-Condition $failed $what
}
$skill=Get-Content "$src/skill/SKILL.md" -Raw
$schema=Get-Content "$src/skill/references/project_schema.md" -Raw
$usage=Get-Content "$src/skill/examples/workflows.md" -Raw
foreach($part in 'dialogueReview','--strict','--preflight','--quick','--timings','issueSummary','narration','voiceRelativePath',
  'data.published','data.intake.schemaVersion','data.intake.strict','data.intake.patchPreflight','data.diagnostics.quick'){
  Test-Condition $skill.Contains($part) "Skill explains $part"
}
foreach($part in 'scriptMaps','scriptWitnesses','narration','voiceRelativePath','voiceAssetId','message','addDialogue'){
  Test-Condition $schema.Contains($part) "Schema distinguishes $part"
}
foreach($part in 'canProceed','--strict','--preflight','--review-id','--summary','narration','voiceRelativePath','voiceAssetId','executionGuide'){
  Test-Condition $usage.Contains($part) "Workflow exercises $part"
}
foreach($d in $root,$sample,"$root/state","$root/staging","$root/project","$root/work","$root/evidence"){[IO.Directory]::CreateDirectory($d)|Out-Null}
$marker=@{version=1;roundId=$round;cliSha256=('A'*64);coreSha256=('B'*64)}
Write-Record "$root/round.json" $marker
$before=& $review -RoundRoot $root -Phase Before -SampleRoot $sample
Test-Condition ($before.ready -and $before.prior -eq 'unknown') 'fresh round does not attest to host history'
$beforePath=Join-Path $scratch 'start.json'
$before|ConvertTo-Json|Set-Content -LiteralPath $beforePath
[IO.File]::WriteAllText("$root/staging/residual.txt",'not empty')
$dirty=& $review -RoundRoot $root -Phase Before -SampleRoot $sample
Test-Condition (!$dirty.ready -and $dirty.occupied -contains 'staging') 'dirty staging blocks a new blind start'
[IO.Directory]::CreateDirectory($folder)|Out-Null
function Add-Event([int]$idx,[string]$cmd,[string]$stage,[string]$transport='cli',[string]$mode=''){
  $id=$idx.ToString('D8')
  $request=@{receiptId=$id;roundId=$round;command=$cmd;transport=$transport;began='2026-12-01T11:21:00+08:00'}
  Write-Record "$folder/$id.request.json" $request
  $raw="$folder/$id.raw.json"
  Write-Record $raw @{schemaVersion=1;ok=$true;exitCode=0;command=$cmd;receiptId=$id;warnings=@();data=@{private='PRIVATE_SPEECH'}}
  $state=if ($stage -eq 'external-script'){'self-reported'}else{'completed'}
  $summary=$request.Clone()
  $summary+=@{schemaVersion=1;coreSha256=$marker.coreSha256;entrySha256=$marker.cliSha256;stage=$stage;state=$state;mode=$mode
    elapsedMs=32;exitCode=0;ok=$true;outputBytes=(Get-Item $raw).Length;outputSha256=(Get-FileHash $raw).Hash;source=$sample}
  if($stage -eq 'external-script'){$summary.externalRun=@{authority='self-reported';independentlyVerified=$false;statement=@{purpose='verify'}}}
  Write-Record "$folder/$id.summary.json" $summary
}
Add-Event 1 scan execution
Add-Event 2 'tool-library search' search
Add-Event 3 'tool-library get' details
Add-Event 4 probe execution mcp script
Add-Event 5 workspace external-script
$clean=& $review -RoundRoot $root -SampleRoot $sample -BeforeReport $beforePath -Prior no-known-exposure
Test-Condition ($clean.classification -eq 'independent-candidate' -and $clean.emptyStartRecorded) 'prior review, matching location and recorded start make a review candidate only'
Test-Deny {& $review -RoundRoot $root -SampleRoot $scratch -BeforeReport $beforePath} 'game changed since baseline'
$summary=& $review -RoundRoot $root -SampleRoot $sample -Prior exposed -BeforeReport $beforePath
Test-Condition ($summary.classification -eq 'prior-exposed' -and $summary.receipts -eq 5) 'known priors downgrade run even when all receipts match'
Test-Condition ($summary.cli -eq 4 -and $summary.mcp -eq 1 -and $summary.executions -eq 2) 'MCP / CLI counts exclude lookup from execution'
Test-Condition ($summary.external -eq 1 -and $summary.searches -eq 1 -and $summary.details -eq 1 -and $summary.scriptProbes -eq 1) 'external claims counted separately from tool selection'
Test-Condition (($summary|ConvertTo-Json -Depth 8) -notmatch 'PRIVATE_SPEECH|[\\/]guide-') 'report omits local paths and raw text'
$unknown=& $review -RoundRoot $root -SampleRoot $sample
Test-Condition ($unknown.classification -eq 'unconfirmed') 'absence of known priors cannot be assumed'
$sampleMismatch=& $review -RoundRoot $root -SampleRoot $scratch -Prior no-known-exposure
Test-Condition ($sampleMismatch.sampleStatus -eq 'mismatch' -and $sampleMismatch.classification -ne 'independent-candidate') 'wrong game not treated as clean'
$binding=Get-Content "$folder/00000002.summary.json" -Raw|ConvertFrom-Json -AsHashtable
$binding.coreSha256='C'*64
Write-Record "$folder/00000002.summary.json" $binding
Test-Deny {& $review -RoundRoot $root} 'wrong Core fingerprint'
Add-Event 2 'tool-library search' search
[IO.File]::AppendAllText("$folder/00000001.raw.json",' ')
Test-Deny {& $review -RoundRoot $root} 'raw content changed'
Add-Event 1 scan execution
Add-Event 7 probe execution cli signatures
Test-Deny {& $review -RoundRoot $root} 'receipt gap'
if($AppRoot){
  $exe=Join-Path $AppRoot 'bluebox-cli.exe'
  $cards=[ordered]@{}
  foreach($id in 'ingest','patch','verify-manifest','diagnose','probe-script','verify-script-map'){
    $envResult=& $exe tool-library get $id --quiet |ConvertFrom-Json
    Test-Condition ($LASTEXITCODE -eq 0 -and $envResult.data.executionGuide.Length -gt 12) "verified official card $id"
    $cards[$id]=$envResult.data.executionGuide
  }
  $start=[Diagnostics.ProcessStartInfo]::new($exe)
  $start.Arguments='--mcp --quiet'
  $start.CreateNoWindow=$true
  $start.UseShellExecute=$false
  $start.RedirectStandardInput=$true
  $start.RedirectStandardOutput=$true
  $start.StandardInputEncoding=$start.StandardOutputEncoding=[Text.UTF8Encoding]::new($false)
  $process=[Diagnostics.Process]::Start($start)
  try{
    function Invoke-GuideRequest([hashtable]$message){
      $process.StandardInput.WriteLine(($message|ConvertTo-Json -Depth 8 -Compress))
      $process.StandardInput.Flush()
      if(!$message.id){return}
      $task=$process.StandardOutput.ReadLineAsync()
      if(!$task.Wait(30000)){throw 'MCP card request timed out.'}
      $response=$task.Result|ConvertFrom-Json
      if($response.id -ne $message.id -or $response.error){throw 'MCP card protocol failed.'}
      $response.result
    }
    $null=Invoke-GuideRequest @{jsonrpc='2.0';id=1;method='initialize';params=@{
      protocolVersion='2025-11-25';capabilities=@{};clientInfo=@{name='guide-review';version='1'}}}
    Invoke-GuideRequest @{jsonrpc='2.0';method='notifications/initialized'}
    $requestId=1
    foreach($id in $cards.Keys){
      $requestId++
      $response=Invoke-GuideRequest @{jsonrpc='2.0';id=$requestId;method='tools/call';params=@{
        name='bluebox_tool_get';arguments=@{id=$id}}}
      Test-Condition ($response.structuredContent.data.executionGuide -ceq $cards[$id]) "MCP and CLI return identical $id guidance"
    }
  } finally {
    $process.StandardInput.Close()
    if(!$process.WaitForExit(3000)){$process.Kill()}
    $process.Dispose()
  }
}
$checks|ConvertTo-Json -Depth 5|Set-Content "$scratch/results.json"
$checks
