#requires -Version 7.2
param([Parameter(Mandatory)][string]$Cli,[Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop'
$homeDir=Join-Path $OutputDirectory ('mixed-'+[guid]::NewGuid().ToString('N'))
$stage="$homeDir\stage"; $target="$homeDir\book"
$null=New-Item -ItemType Directory -Path $stage,"$homeDir\source","$homeDir\patch"
function Invoke-BookCli {
 $s=& $Cli @args --quiet
 $r=($s -join [Environment]::NewLine)|ConvertFrom-Json -AsHashtable -Depth 90
 if ($null -eq $r.exitCode -or $LASTEXITCODE -ne $r.exitCode) { throw "CLI envelope $LASTEXITCODE" }
 $r
}
function Assert-Mixed($condition,$reason) {if(!$condition){throw $reason}; "PASS $reason"}
function Get-ContentDigest([byte[]]$bytes){[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))}
$raw=[byte[]]@(0,1,72,101,108,108,111,0,69,110,100,0)
[IO.File]::WriteAllBytes("$stage\scene.bin",$raw)
[IO.File]::WriteAllText("$stage\lines.txt","Hello"+[char]10+"End"+[char]10)
[IO.File]::WriteAllText("$stage\story.txt",'Ann:River')
$rule=@{sourceScript='story.txt';rules=@(@{kind='message';linePattern='^(?<speaker>[^:]+):(?<text>.+)$'})}
$row=@{sourceScript='story.txt';sourceLine=1;kind='dialogue';speaker='Ann';original='River'}
$map=@{sourceScript='scene.bin';sourceSha256=(Get-ContentDigest $raw);witnessScript='lines.txt'
 witnessSha256=(Get-FileHash "$stage\lines.txt").Hash;parserSha256=('a'*64);offsetBasis='expanded';encoding='utf-8'
 entries=@(@{sourceLine=1;kind='message';text='Hello';spans=@(@{offset=2;length=5;sha256=(Get-ContentDigest $raw[2..6])})},
           @{sourceLine=2;kind='choice';text='End';spans=@(@{offset=8;length=3;sha256=(Get-ContentDigest $raw[8..10])})})}
$m=@{schemaVersion=1;sourceRoot="$homeDir\source";dialogue=@($row);scriptWitnesses=@($rule);scriptMaps=@($map)}
function Read-BookPlan {
 $m | ConvertTo-Json -Depth 20 | Set-Content "$stage\ingest-manifest.json" -Encoding utf8
 Invoke-BookCli probe $stage --mode manifest
}
$p=Read-BookPlan
$r=Invoke-BookCli ingest $stage --output $target --strict --summary --review-id $p.data.dialogueReview.reviewId
$a=$r.data.scriptAcceptance
Assert-Mixed ($r.data.published -and $r.data.lines -eq 3 -and $r.data.rejected -eq 0) 'mixed manifest can publish without removing ordinary evidence'
Assert-Mixed ($a.ordinaryState -eq 'matched-declared-rules' -and $a.uncheckedDialogueScripts -eq 0 -and $a.mappedWitnessScripts -eq 1 -and $a.messages -eq 1) 'ordinary counters exclude exact mapped witnesses'
Assert-Mixed ($a.state -eq 'needs-review' -and $a.binaryMappings.byteDecoded -eq 2 -and !$a.binaryMappings.independentlyReproduced) 'provisional coverage remains visible'
Assert-Mixed ($p.data.binaryMappings.byteDecoded -eq 2 -and $p.data.dialogueReview.canProceed) 'preflight checks both streams'
$d=Invoke-BookCli diagnose $target --summary
Assert-Mixed ($d.data.scriptAcceptance.ordinaryState -eq 'matched-declared-rules' -and $d.data.scriptAcceptance.mappedWitnessScripts -eq 1) 'diagnose preserves separate counters'
$m.Remove('scriptWitnesses')
$p=Read-BookPlan
Assert-Mixed (!$p.data.dialogueReview.canProceed -and $p.data.dialogueReview.issues.code -contains 'missing-ordinary-witness') 'mixed input cannot silently drop ordinary witnesses'
$r=Invoke-BookCli ingest $stage --output "$homeDir\missing" --strict
Assert-Mixed (!$r.data.published -and !(Test-Path "$homeDir\missing")) 'strict rejects dropped witness without registering'
$m.dialogue=@()
$p=Read-BookPlan
$r=Invoke-BookCli ingest $stage --output "$homeDir\only" --strict --summary
Assert-Mixed ($r.data.published -and $r.data.lines -eq 2 -and $r.data.scriptAcceptance.uncheckedDialogueScripts -eq 0) 'binary-only still supported'
$m.dialogue=@($row);$m.scriptWitnesses=@($rule);$m.scriptMaps=@()
$p=Read-BookPlan
Assert-Mixed ($p.error.message -match 'scriptMaps') 'empty mapping array rejected before copying'
$m.scriptMaps=@($map);$map.entries[0].spans[0].sha256='b'*64
$p=Read-BookPlan
Assert-Mixed ($p.error.message -match 'scriptMaps') 'forged span rejected at preflight'
$map.entries[0].spans[0].sha256=Get-ContentDigest $raw[2..6]
$collision=@{sourceScript='LINES.txt';rules=$rule.rules}
$m.scriptWitnesses=@($rule,$collision)
$p=Read-BookPlan
Assert-Mixed ($p.error.message -match 'scriptMaps') 'same file cannot declare two kinds of witness'
@{schemaVersion=1;scriptWitnesses=@($collision)}|ConvertTo-Json -Depth 10|Set-Content "$homeDir\patch\patch-manifest.json"
$p=Invoke-BookCli patch $target --patch "$homeDir\patch" --preflight
Assert-Mixed ($p.error -or $p.exitCode -ne 0) 'patch preflight blocks witness collision'
$r=Invoke-BookCli patch $target --patch "$homeDir\patch"
Assert-Mixed ($r.error -or $r.exitCode -ne 0) 'patch application does not overwrite mapped witness'
$m.scriptWitnesses=@($rule)
[IO.File]::WriteAllText("$stage\other.txt",'Rain')
$m.dialogue=@($row,@{sourceScript='other.txt';sourceLine=1;kind='narration';original='Rain'})
$p=Read-BookPlan
Assert-Mixed (!$p.data.dialogueReview.canProceed) 'undeclared ordinary source cannot hide among maps'
$m.dialogue=@($row); $row.speaker='Bob'
$p=Read-BookPlan
$r=Invoke-BookCli ingest $stage --output "$homeDir\mismatch" --strict --summary
Assert-Mixed (!$r.data.published -and $r.data.scriptAcceptance.speakerMismatches -eq 1 -and !(Test-Path "$homeDir\mismatch")) 'valid mappings cannot mask wrong ordinary speaker'
$book=Get-Content "$target\assets.jsonl" |ForEach-Object {$_|ConvertFrom-Json}|Where-Object id -eq 'lines.txt'
[IO.File]::WriteAllText($book.rawPath,'Edited')
$d=Invoke-BookCli diagnose $target --summary
Assert-Mixed ($d.data.scriptAcceptance.binaryMappings.state -eq 'conflict' -and $d.data.scriptAcceptance.mappedWitnessScripts -eq 0 -and $d.data.scriptAcceptance.uncheckedDialogueScripts -gt 0) 'tampered witness not exempted from coverage'
