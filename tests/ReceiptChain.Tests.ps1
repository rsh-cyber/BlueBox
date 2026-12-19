#requires -Version 7.2
param([Parameter(Mandatory)][string]$Cli,[Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop'
$dir=Join-Path $OutputDirectory ('receipt-'+[guid]::NewGuid().ToString('N'))
$stage="$dir\stage"
$ledger="$dir\ledger"
$scriptFile="$dir\private-name.cjs"
$manifest="$stage\ingest-manifest.json"
$json="$dir\statement.json"
$null=New-Item -ItemType Directory -Path $stage,"$dir\game"
function Test-Chain([bool]$ok,[string]$name){if(!$ok){throw "FAIL $name"}; "PASS $name"}
function Invoke-Recorded {
 $out=& $Cli --receipts $ledger @args --quiet
 $result=($out -join [Environment]::NewLine)|ConvertFrom-Json -Depth 64
 if($result.exitCode -ne $LASTEXITCODE){throw 'bad exit code'}
 $result
}
function Write-Statement { $statement|ConvertTo-Json -Depth 6 -Compress|Set-Content -LiteralPath $json -Encoding utf8 }
function Add-Statement { Invoke-Recorded workspace --record-external $json --script-file $scriptFile --manifest-file $manifest }
function Read-Stage { Invoke-Recorded probe $stage --mode manifest }
[IO.File]::WriteAllText($scriptFile,'// secret-token-here')
[IO.File]::WriteAllText("$stage\story.txt",'Rain')
@{schemaVersion=1;sourceRoot="$dir\game";dialogue=@(@{kind='narration';original='Rain';sourceLine=1;sourceScript='story.txt'})}|ConvertTo-Json -Depth 8|Set-Content -LiteralPath $manifest
$first=(Get-FileHash -LiteralPath $manifest).Hash
$statement=@{scriptSha256=(Get-FileHash $scriptFile).Hash;outputsSha256=@($first);elapsedMs=10;hostExitCode=0;status='completed';purpose='ingest'}
Write-Statement
$legacy=Invoke-Recorded workspace --record-external $json
Test-Chain ($legacy.ok -and !$legacy.data.independentlyVerified) 'legacy single JSON is supported'
$p=Read-Stage
Test-Chain ($p.ok -and $p.receiptChain.state -eq 'unrecorded') 'legacy self-report cannot match by assertion'
$a=Add-Statement
Test-Chain ($a.ok -and $a.data.fileEvidence.manifestSha256 -eq $first -and $a.data.fileEvidence.scriptSha256 -eq $statement.scriptSha256 -and !$a.data.independentlyVerified) 'observed both files, no execution claim'
$raw="$ledger\$($a.receiptId).raw.json"
$payload=(Get-Content $raw -Raw)+(Get-Content "$ledger\$($a.receiptId).summary.json" -Raw)
Test-Chain ($payload -notmatch 'private-name|secret-token|ingest-manifest.json') 'no filenames or content in file observations'
$p=Read-Stage
Test-Chain ($p.receiptChain.state -eq 'matched' -and $p.receiptChain.receiptId -eq $a.receiptId -and !$p.receiptChain.independentlyVerified -and $p.data.dialogueReview.manifestSha256 -eq $first) 'matched observed receipt'
Add-Content -LiteralPath $manifest ' '
$second=(Get-FileHash $manifest).Hash
$p=Read-Stage
Test-Chain ($p.receiptChain.state -eq 'changed' -and $p.receiptChain.manifestSha256 -eq $second) 'changed manifest detected before ingest'
$fail=Add-Statement
Test-Chain (!$fail.ok) 'reject stale manifest digest'
$statement.inputSha256=@($first)
$statement.outputsSha256=@($second)
$statement.scriptSha256='0'*64
Write-Statement
$fail=Add-Statement
Test-Chain (!$fail.ok) 'reject stale script digest'
$statement.scriptSha256=(Get-FileHash $scriptFile).Hash
Write-Statement
$b=Add-Statement
Test-Chain ($b.ok -and $b.data.fileEvidence.manifestSha256 -eq $second) 'register revised pair'
$statement.hostExitCode=1
Write-Statement
Test-Chain (!(Add-Statement).ok) 'nonzero exit cannot attest a completed edit'
$statement.hostExitCode=0
Write-Statement
$ing=Invoke-Recorded ingest $stage --output "$dir\out" --strict --summary
Test-Chain ($ing.ok -and $ing.data.published -and $ing.receiptChain.state -eq 'matched' -and $ing.receiptChain.receiptId -eq $b.receiptId) 'strict ingest links final receipt'
Test-Chain ((Get-Content "$ledger\$($ing.receiptId).summary.json" -Raw|ConvertFrom-Json).receiptChain.manifestSha256 -eq $second) 'summary preserves final linkage'
$start=[Diagnostics.ProcessStartInfo]::new($Cli)
foreach($arg in @('--receipts',$ledger,'--mcp','--quiet')){$start.ArgumentList.Add($arg)}
$start.UseShellExecute=$false
$start.RedirectStandardInput=$true
$start.RedirectStandardOutput=$true
$start.StandardInputEncoding=[Text.UTF8Encoding]::new($false)
$start.StandardOutputEncoding=[Text.UTF8Encoding]::new($false)
$server=[Diagnostics.Process]::Start($start)
function Invoke-ReceiptRpc($method,$body,$serial){
 $request=@{jsonrpc='2.0';method=$method;params=$body}
 if($serial){$request.id=$serial}
 $server.StandardInput.WriteLine(($request|ConvertTo-Json -Depth 8 -Compress))
 $server.StandardInput.Flush()
 if($serial){
  $task=$server.StandardOutput.ReadLineAsync()
  if(!$task.Wait(20000)){throw 'MCP response timeout'}
  $reply=$task.Result|ConvertFrom-Json -Depth 64
  if($reply.error -or $reply.id -ne $serial){throw "MCP error $serial"}
  $reply.result
 }
}
try{
 $null=Invoke-ReceiptRpc 'initialize' @{protocolVersion='2025-11-25';capabilities=@{};clientInfo=@{name='receipt-test';version='1'}} 1
 Invoke-ReceiptRpc 'notifications/initialized' @{} $null
 $p=Invoke-ReceiptRpc 'tools/call' @{name='bluebox_probe';arguments=@{path=$stage;mode='manifest'}} 2
 Test-Chain ($p.structuredContent.receiptChain.state -eq 'matched' -and $p.structuredContent.receiptChain.receiptId -eq $b.receiptId) 'MCP probe and CLI share observed digest'
 $i=Invoke-ReceiptRpc 'tools/call' @{name='bluebox_ingest';arguments=@{stagedDir=$stage;output="$dir\via-mcp";strict=$true}} 3
 Test-Chain ($i.structuredContent.data.published -and $i.structuredContent.receiptChain.receiptId -eq $b.receiptId) 'MCP detailed ingest links actual manifest'
}finally{
 $server.StandardInput.Close()
 if(!$server.WaitForExit(15000)){$server.Kill()}
 $server.Dispose()
}
$other="$dir\other"
Copy-Item -LiteralPath $stage -Destination $other -Recurse
$p=Invoke-Recorded probe $other --mode manifest
Test-Chain ($p.receiptChain.state -eq 'unrecorded') 'identical manifest in another stage is not linked'
Add-Content -LiteralPath "$ledger\$($b.receiptId).raw.json" ' '
$p=Read-Stage
Test-Chain ($p.ok -and $p.receiptChain.state -eq 'incomplete') 'damaged receipt cannot attest to content'
$fail=Invoke-Recorded workspace --record-external $json --script-file $scriptFile
Test-Chain (!$fail.ok) 'both paths required'
