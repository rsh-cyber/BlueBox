#requires -Version 7.2
param([Parameter(Mandatory)][string]$Cli,[Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop'
$homeDir=Join-Path $OutputDirectory ('dialogue-'+[guid]::NewGuid().ToString('N'))
$stage=Join-Path $homeDir 'staging'
$null=[IO.Directory]::CreateDirectory($stage)
$null=[IO.Directory]::CreateDirectory("$homeDir\source")
function Invoke-IntakeCli {
 $s=& $Cli @args --quiet
 $status=$LASTEXITCODE
 $r=($s -join [Environment]::NewLine)|ConvertFrom-Json -Depth 80
 if ($null -eq $r.exitCode -or $status -ne $r.exitCode) { throw "Envelope $status" }
 if ($r.error) {throw "$($r.error.message)"}
 $r
}
function Confirm-Intake($ok,$why) { if (!$ok){throw $why};"PASS $why" }
$story='scene.txt'
@('Alice:Hello',':Rain','?Go')|Set-Content "$stage\$story" -Encoding utf8
$rows=@(
 @{sourceScript=$story;sourceLine=1;kind='message';original='Hello';speaker='Alice'},
 @{sourceScript=$story;sourceLine=2;kind='message';original='Rain'},
 @{sourceScript=$story;sourceLine=3;kind='choice';original='Go'}
)
$m=@{schemaVersion=1;dialogue=$rows;sourceRoot="$homeDir\source";scriptWitnesses=@(@{sourceScript=$story;rules=@(
 @{kind='message';linePattern='^(?<speaker>[^:]*):(?<text>.+)$'},
 @{kind='choice';linePattern='^\?(?<text>.+)$'}
)})}
function Save-IntakeInput { $m|ConvertTo-Json -Depth 10|Set-Content "$stage\ingest-manifest.json" -Encoding utf8 }
function Read-IntakeReview { (Invoke-IntakeCli probe $stage --mode manifest).data.dialogueReview }
Save-IntakeInput
$p=Read-IntakeReview
Confirm-Intake ($p.rejected -eq 2 -and $p.accepted -eq 1 -and !$p.canProceed -and $p.issues[0].code -eq 'invalid-dialogue-kind') 'reject message, keep choice'
$r=Invoke-IntakeCli ingest $stage --output "$homeDir\blocked" --strict
Confirm-Intake ($r.exitCode -eq 2 -and !$r.data.published -and !(Test-Path "$homeDir\blocked")) 'strict has no output'
$r=Invoke-IntakeCli ingest $stage --output "$homeDir\partial" --summary
Confirm-Intake ($r.exitCode -eq 2 -and $r.data.published -and $r.data.lines -eq 1 -and $r.data.scriptAcceptance.missingEntries -eq 2 -and $r.warningCount -ge 2 -and $r.issueSummary[0].count -eq 2) 'compatibility and grouped partial result'
$rows[0].kind='dialogue';$rows[1].kind='narration'
Save-IntakeInput
$p=Read-IntakeReview
Confirm-Intake ($p.canProceed -and $p.accepted -eq 3 -and $p.reviewId.Length -eq 64) 'dialogue, narration, choice'
$r=Invoke-IntakeCli ingest $stage --output "$homeDir\complete" --strict --review-id $p.reviewId
Confirm-Intake ($r.data.lines -eq 3 -and $r.data.published -and $r.data.scriptAcceptance.missingEntries -eq 0 -and $r.data.scriptAcceptance.state -eq 'matched-declared-rules') 'strict witness matched'
$m.dialogue='lines.jsonl';Save-IntakeInput
function Save-IntakeLines { @('')+@($rows|ForEach-Object {$_|ConvertTo-Json -Compress})|Set-Content "$stage\lines.jsonl" -Encoding utf8 }
Save-IntakeLines
$id=(Read-IntakeReview).reviewId
$rows[1].original='Something else'
Save-IntakeLines
$r=Invoke-IntakeCli ingest $stage --output "$homeDir\stale" --review-id $id
Confirm-Intake ($r.exitCode -eq 2 -and !$r.data.published -and $r.data.state -eq 'review-changed' -and !(Test-Path "$homeDir\stale")) 'changed JSONL invalidates review'
$r=Invoke-IntakeCli ingest $stage --output "$homeDir\late" --strict
Confirm-Intake (!$r.data.published -and $r.exitCode -eq 2 -and !(Test-Path "$homeDir\late") -and !(Get-ChildItem $homeDir -Filter '.bluebox-ingest-*')) 'witness mismatch rejected before publish'
$rows[1].original='Rain';$rows[2].kind='message'
Save-IntakeLines
$p=Read-IntakeReview
Confirm-Intake ($p.rejected -eq 1 -and $p.issues[0].record -eq 3 -and $p.issues[0].inputLine -eq 4) 'last row and physical JSONL line'
$rows[2].kind='choice';$rows[0].sourceLine=0;$rows[1].original=' ';$rows[2].sourceScript='../outside.txt'
Save-IntakeLines
$p=Read-IntakeReview
Confirm-Intake ($p.rejected -eq 3 -and $p.issues.Count -eq 3) 'invalid position, empty original, unsafe path'
$rows[0].sourceLine=1;$rows[1].original='Rain';$rows[2].sourceScript=$story
$rows[0].voiceRelativePath='missing.ogg';$rows+=@($rows[0],$rows[2])
Save-IntakeLines
$p=Read-IntakeReview
Confirm-Intake ($p.rejected -eq 1 -and $p.accepted -eq 4 -and $p.issues.code -contains 'unresolved-voice') 'missing voice is independent, repeated choices are legal'
