#requires -Version 7.6
# Run with a fresh PowerShell process. Only synthetic inputs in a new output directory are touched.
param([Parameter(Mandatory)][string]$CoreAssembly,[Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Get-Item -LiteralPath $CoreAssembly).FullName)
if (!$assembly.GetType('BlueBox.Core.PatchPreflight')) { throw 'Missing patch preflight API' }
$area = Join-Path $OutputDirectory ('patch-check-' + [guid]::NewGuid().ToString('N'))
$project = Join-Path $area 'project'
$stage = Join-Path $area 'patch'
$manifest = Join-Path $stage 'patch-manifest.json'
$null = [IO.Directory]::CreateDirectory("$project\文本")
$null = [IO.Directory]::CreateDirectory($stage)
$rows = [Collections.Generic.List[object]]::new()
function Check-PatchCase([string]$Name,[bool]$Passed) {
    if (!$Passed) {throw "Patch case failed $Name"}
    $rows.Add([pscustomobject]@{name=$Name;passed=$true})
}
function Read-PatchReport {
    [BlueBox.Core.PatchPreflight]::Inspect($project,$stage)
}
function Test-Patch([hashtable]$Body) {
    $Body.schemaVersion = 1
    [IO.File]::WriteAllText($manifest, ($Body | ConvertTo-Json -Compress -Depth 12))
    Read-PatchReport
}
function Get-FixtureDigest {
    foreach($item in Get-ChildItem -LiteralPath $project -Recurse -Force | Sort-Object FullName) {
        if($item.PSIsContainer) { $item.FullName }
        else { "$($item.FullName) $($item.LastWriteTimeUtc.Ticks) $((Get-FileHash -LiteralPath $item.FullName).Hash)" }
    }
}
[IO.File]::WriteAllText("$project\bluebox.project.json",'{"schemaVersion":1,"projectId":"preflight-fixture","title":"Patch check","assetCount":1,"dialogueCount":1}')
[IO.File]::WriteAllLines("$project\story.txt",@("The first line of this fictional story.","Another phrase appears here."))
$fixture = @{id='asset/one';name='story.txt';kind='script';rawPath="$project\story.txt";sha256=(Get-FileHash -LiteralPath "$project\story.txt").Hash}
[IO.File]::WriteAllText("$project\assets.jsonl",($fixture | ConvertTo-Json -Compress))
[IO.File]::WriteAllText("$project\文本\台词与原语音.jsonl",'{"id":"prior","sourceScript":"asset/one","sourceLine":1,"original":"The first line","kind":"narration"}')
[IO.File]::WriteAllText("$stage\next.txt","Text from a new scene with several words.")
$before = @(Get-FixtureDigest)
$line = @{id='line-two';sourceScript='story.txt';sourceLine=2;original='Another phrase';kind='narration'}
$good = Test-Patch @{addDialogue=@($line)}
Check-PatchCase 'existing source accepted' ($good.CanProceed -and $good.AddedDialogue -eq 1 -and $good.ManifestBytes -eq (Get-Item $manifest).Length)
Check-PatchCase 'repeated preflight accepted' ((Read-PatchReport).CanProceed)
$bad = $line.Clone();$bad.kind='message'
$x = Test-Patch @{addDialogue=@($bad)}
Check-PatchCase 'message rejected' (!$x.CanProceed -and $x.Issues[0].Field -eq 'addDialogue[0].kind')
$batch = @(1..200 | ForEach-Object { $row = $bad.Clone(); $row.id = "bad-$_"; $row })
$x = Test-Patch @{addDialogue=$batch}
Check-PatchCase 'repeated errors grouped' (!$x.CanProceed -and $x.Issues.Count -eq 1 -and $x.Issues[0].Count -eq 200)
$invalid = Test-Patch @{addDialogue=@($line+@{voiceAssetId='invalid'})}
Check-PatchCase 'add audio field hint' (!$invalid.CanProceed -and $invalid.Issues[0].Message.Contains('voiceRelativePath'))
$invalid = Test-Patch @{dialoguePatches=@(@{id='prior';voiceRelativePath='x.wav'})}
Check-PatchCase 'edit audio field hint' (!$invalid.CanProceed -and $invalid.Issues[0].Message.Contains('voiceAssetId'))
Check-PatchCase 'unknown operation rejected' (!(Test-Patch @{operation='other'}).CanProceed)
Check-PatchCase 'duplicate id in manifest rejected' (!(Test-Patch @{addDialogue=@($line,$line)}).CanProceed)
$prior = $line.Clone();$prior.id='PRIOR'
Check-PatchCase 'duplicate existing id rejected' (!(Test-Patch @{addDialogue=@($prior)}).CanProceed)
Check-PatchCase 'nested duplicate rejected' (!(Test-Patch @{addDialogue=@($line);dialoguePatches=@(@{addDialogue=$line})}).CanProceed)
Check-PatchCase 'mixed nested edit rejected' (!(Test-Patch @{dialoguePatches=@(@{addDialogue=$line;speaker='x'})}).CanProceed)
Check-PatchCase 'unknown line rejected' (!(Test-Patch @{dialoguePatches=@(@{id='absent';translation='translation'})}).CanProceed)
Check-PatchCase 'known line accepted' ((Test-Patch @{dialoguePatches=@(@{id='prior';translation='translation'})}).CanProceed)
$wrong = $line.Clone();$wrong.original='wrong phrase'
Check-PatchCase 'source mismatch rejected' (!(Test-Patch @{addDialogue=@($wrong)}).CanProceed)
Check-PatchCase 'bad voice rejected' (!(Test-Patch @{addDialogue=@($line+@{voiceRelativePath='../audio.wav'})}).CanProceed)
Check-PatchCase 'non-audio asset rejected' (!(Test-Patch @{dialoguePatches=@(@{id='prior';voiceAssetId='asset/one'})}).CanProceed)
Check-PatchCase 'unknown asset rejected' (!(Test-Patch @{assetOverrides=@(@{assetId='unknown';browseCategory='other'})}).CanProceed)
Check-PatchCase 'absent asset rejected' (!(Test-Patch @{addAssets=@(@{path='absent.txt'})}).CanProceed)
Check-PatchCase 'duplicate asset rejected' (!(Test-Patch @{addAssets=@(@{path='next.txt'},@{path='NEXT.txt'})}).CanProceed)
$next = @{sourceScript='next.txt';sourceLine=1;original='Text from';kind='dialogue';speaker='author'}
$pair = Test-Patch @{addAssets=@(@{path='next.txt'});addDialogue=@($next)}
Check-PatchCase 'added script accepted' ($pair.CanProceed -and $pair.AddedAssets -eq 1 -and $pair.DeferredChecks.Count -gt 0)
Check-PatchCase 'metadata not accepted as script' (!(Test-Patch @{addAssets=@(@{path='next.txt';textRole='reference-list'});addDialogue=@($next)}).CanProceed)
$rule=@{kind='message';linePattern='^(?<text>.+)$'}
Check-PatchCase 'witness requires registered script' (!(Test-Patch @{scriptWitnesses=@(@{sourceScript='unknown';rules=@($rule)})}).CanProceed)
$map=@{sourceScript='bad';witnessScript='also-missing';entries=@(@{kind='message';text='x';sourceLine=1})}
Check-PatchCase 'mapping must reference real assets' (!(Test-Patch @{scriptMaps=@($map)}).CanProceed)
$stream=[IO.File]::Create($manifest)
try { $stream.SetLength(16MB + 1) } finally { $stream.Dispose() }
$large=Read-PatchReport
Check-PatchCase 'size complaint includes bytes and limit' (!$large.CanProceed -and $large.ManifestBytes -eq (16MB+1) -and $large.MaxManifestBytes -eq 16MB)
[IO.File]::WriteAllText($manifest,'{"schemaVersion":1,"schemaVersion":1}')
Check-PatchCase 'duplicate keys rejected' (!(Read-PatchReport).CanProceed)
Check-PatchCase 'read-only project preserved' (!(Compare-Object $before @(Get-FixtureDigest)))
# Independently exercise the real transaction only after comparing the untouched preflight fixture.
$audio=[byte[]]::new(1644)
[Convert]::FromHexString('524946466406000057415645666D74201000000001000100401F0000803E0000020010006461746140060000').CopyTo($audio,0)
[IO.File]::WriteAllBytes("$stage\voice.wav",$audio)
$audioRow=$line+@{voiceRelativePath='voice.wav'}
$preview=Test-Patch @{addAssets=@(@{path='voice.wav'});addDialogue=@($audioRow)}
Check-PatchCase 'staged audio reference accepted' ($preview.CanProceed -and $preview.AddedDialogue -eq 1)
$portable=[IO.Directory]::CreateDirectory("$area\portable")
$agent=[BlueBox.Core.AgentCommands]::new($portable.FullName)
$applied=$agent.Patch($project,$stage)
Check-PatchCase 'formal patch and voice impact' ($applied.Data.SnapshotId -and $applied.Data.Impact.AddedVoiceLinks -eq 1 -and $applied.Data.Impact.AddedDialogue -eq 1)
Check-PatchCase 'replay explicit id rejected after commit' (!(Read-PatchReport).CanProceed)
$after=@(Get-FixtureDigest)
$replay=$audioRow.Clone();$replay.Remove('id')
Check-PatchCase 'replay anonymous row already present rejected' (!(Test-Patch @{addDialogue=@($replay)}).CanProceed)
$again=$agent.Patch($project,$stage)
Check-PatchCase 'direct anonymous replay creates no snapshot' (!$again.Data.SnapshotId -and $again.Data.lines -eq $applied.Data.lines -and $again.Issues.Code -contains 'possible-replay')
$existing=$audioRow.Clone();$existing.id='another'
Check-PatchCase 'existing audio referenced by relative name' ((Test-Patch @{addDialogue=@($existing)}).CanProceed)
Check-PatchCase 'read-only after commit' (!(Compare-Object $after @(Get-FixtureDigest)))
$restored=$agent.Rollback($project,$applied.Data.SnapshotId)
Check-PatchCase 'rollback restores counts' ($restored.Data.lines -eq 1 -and $restored.Data.assets -eq 1)
$retry=Test-Patch @{addAssets=@(@{path='voice.wav'});addDialogue=@($audioRow)}
Check-PatchCase 'retry allowed after rollback' ($retry.CanProceed)
$repeated=$replay.Clone();$repeated.Remove('voiceRelativePath')
Check-PatchCase 'identical anonymous rows in one new batch retain their multiplicity' ((Test-Patch @{addDialogue=@($repeated,$repeated)}).AddedDialogue -eq 2)
$rows | ConvertTo-Json | Set-Content -LiteralPath "$area\results.json"
$rows
