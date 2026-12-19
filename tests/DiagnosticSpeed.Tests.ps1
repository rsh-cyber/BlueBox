#requires -Version 7.2
# Exercise the real CLI against a fresh, self-contained project. Never edit a supplied project.
param([Parameter(Mandatory)][string]$Cli,
      [Parameter(Mandatory)][string]$OutputDirectory,
      [string]$Dotnet = 'dotnet')
$ErrorActionPreference = 'Stop'
$root = Join-Path $OutputDirectory ('diagnostic-speed-' + [Guid]::NewGuid().ToString('N'))
$staging = Join-Path $root 'staging'
$portable = Join-Path $root 'portable'
$target = Join-Path $root 'project'
foreach ($dir in $staging,$portable) { [void][IO.Directory]::CreateDirectory($dir) }
$checks = [Collections.Generic.List[string]]::new()
function Confirm-Diagnosis([bool]$Pass, [string]$Case) {
    if (!$Pass) { throw "FAIL $Case (fixture $root)" }
    $checks.Add($Case)
}
function Invoke-DiagnosticCli([string[]]$Arguments) {
    $response = if ($Cli.EndsWith('.dll')) { & $Dotnet $Cli @Arguments --quiet } else { & $Cli @Arguments --quiet }
    $code = $LASTEXITCODE
    $result = ($response -join [Environment]::NewLine) | ConvertFrom-Json -AsHashtable -Depth 100
    if (!$result.ok -or $result.exitCode -ne $code) { throw "Command failed $($Arguments[0]) $code $($result.error.message)" }
    return $result
}
function Read-Diagnostic([string[]]$Flags) {
    Invoke-DiagnosticCli (@('diagnose',$target,'--portable-root',$portable) + $Flags)
}
$voice = Join-Path $staging 'sample.wav'
# 8 kHz, mono PCM16 silence.
$samples = [byte[]]::new(1600)
$header = [Convert]::FromHexString("524946466406000057415645666D74201000000001000100401F0000803E0000020010006461746140060000")
[IO.File]::WriteAllBytes($voice, [byte[]]($header + $samples))
[IO.File]::WriteAllText("$staging\scene.txt", "Ann|sample.wav|Hello world")
@{
    schemaVersion=1
    dialogue=@(@{sourceScript='scene.txt';sourceLine=1;original='Hello world';kind='dialogue';speaker='Ann';voiceRelativePath='sample.wav'})
    scriptWitnesses=@(@{sourceScript='scene.txt'; rules=@(@{kind='message';linePattern='^(?<speaker>[^|]+)\|(?<voice>[^|]+)\|(?<text>.+)$'})})
} | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath "$staging\ingest-manifest.json" -Encoding utf8
$ingested = Invoke-DiagnosticCli @('ingest',$staging,'--output',$target,'--title','diagnostic fixture')
Confirm-Diagnosis ($ingested.data.lines -eq 1 -and $ingested.data.scriptAcceptance.verifiedVoiceBindings -eq 1) 'initial source and voice checked'
$baseline = Read-Diagnostic @('--summary')
$quick = Read-Diagnostic @('--quick','--timings')
Confirm-Diagnosis ($quick.exitCode -eq 2 -and $quick.data.verification.state -eq 'not-rechecked' -and
    $quick.data.verification.canCertify -eq $false -and !$quick.data.completion -and !$quick.data.scriptAcceptance) 'quick does not certify'
Confirm-Diagnosis ($quick.data.history.scriptAcceptance.messages -eq 1 -and $quick.data.history.scriptAcceptance.verifiedVoiceBindings -eq 1 -and
    $quick.data.history.patchCount -eq 0 -and $quick.data.timings.headerBytes -gt 0 -and $quick.data.timings.audioBytes -eq 0) 'quick reports snapshot scope only'
$strict = Read-Diagnostic @('--timings','--summary')
Confirm-Diagnosis ($strict.data.timings.audioBytes -eq 1644 -and $strict.data.timings.indexBytes -gt 0 -and
    $strict.data.timings.payloadBytes -gt 0 -and $strict.data.timings.Contains('scriptMs') -and !$baseline.data.timings) 'optional stage metrics'
Confirm-Diagnosis ($strict.data.scriptAcceptance.messages -eq 1 -and $strict.data.scriptAcceptance.verifiedVoiceBindings -eq 1 -and
    $strict.data.scriptAcceptance.missingEntries -eq 0 -and $strict.data.scriptAcceptance.Contains('kindMismatches')) 'strict summary retains script counters'
Confirm-Diagnosis ($strict.data.dialogue.byKind.dialogue -eq 1 -and $strict.data.timings.Contains('scriptSampledBytes')) 'received dialogue kinds and separate script scanning bytes'
$null = $strict.data.Remove('timings')
Confirm-Diagnosis (($strict.data | ConvertTo-Json -Compress -Depth 100) -ceq ($baseline.data | ConvertTo-Json -Compress -Depth 100)) 'metrics preserve evidence'
$audioPath = (Get-Content -LiteralPath "$target\assets.jsonl" | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object kind -eq 'audio').rawPath
if (!$audioPath -or !$audioPath.StartsWith("$target\", [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe generated audio path' }
$clean = [IO.File]::ReadAllBytes($audioPath)
$mutated = [byte[]]$clean.Clone()
$mutated[-1] = 1
[IO.File]::WriteAllBytes($audioPath,$mutated)
$stale = Read-Diagnostic @('--quick','--summary')
Confirm-Diagnosis ($stale.exitCode -eq 2 -and !$stale.data.verification.canCertify) 'stale header never certifies changed bytes'
$bad = Read-Diagnostic @('--summary')
Confirm-Diagnosis ($bad.data.dialogue.voiceLinks -eq 0 -and $bad.data.scriptAcceptance.verifiedVoiceBindings -eq 0) 'equal-length audio change detected'
[IO.File]::WriteAllBytes($audioPath,$clean)
$patched = Join-Path $root 'patch'
[void][IO.Directory]::CreateDirectory($patched)
[IO.File]::WriteAllText("$patched\extra.txt", "Diagnosis changes after patch.")
@{schemaVersion=1;addAssets=@(@{path='extra.txt'})} | ConvertTo-Json -Depth 5 | Set-Content "$patched\patch-manifest.json"
$receipt = Invoke-DiagnosticCli @('patch',$target,'--patch',"$patched\patch-manifest.json",'--portable-root',$portable)
$after = Read-Diagnostic @('--quick')
Confirm-Diagnosis ($after.data.history.patchCount -eq 1 -and $after.data.history.latestPatch.addedAssets -eq 1) 'latest patch is visible'
$null = Invoke-DiagnosticCli @('rollback',$target,'--snapshot',$receipt.data.snapshotId,'--portable-root',$portable)
$back = Read-Diagnostic @('--quick')
Confirm-Diagnosis ($back.data.history.patchCount -eq 0 -and !$back.data.history.latestPatch) 'rollback removes patch from quick view'
# Crossing the concurrency threshold must not give credit for missing or mismatched audio.
$target = Join-Path $root 'many'
$many = Join-Path $root 'voices'
[void][IO.Directory]::CreateDirectory($many)
$dialogue = @(foreach ($i in 0..65) {
    $path = 'voice{0:d2}.wav' -f ($i % 65)
    if ($i -lt 65) { [IO.File]::WriteAllBytes("$many\$path", $clean) }
    @{sourceScript='scene.txt';sourceLine=$i + 1;original="Line $i";kind='dialogue';speaker='Ann';voiceRelativePath=$path}
})
$dialogue | ForEach-Object { 'Ann|{0}|{1}' -f $_.voiceRelativePath,$_.original } | Set-Content "$many\scene.txt" -Encoding utf8
@{schemaVersion=1;dialogue=$dialogue;scriptWitnesses=@(@{sourceScript='scene.txt';rules=@(
    @{kind='message';linePattern='^(?<speaker>[^|]+)\|(?<voice>[^|]+)\|(?<text>.+)$'})})} |
    ConvertTo-Json -Depth 10 | Set-Content "$many\ingest-manifest.json" -Encoding utf8
$null = Invoke-DiagnosticCli @('ingest',$many,'--output',$target,'--title','many voices')
$manyResult = Read-Diagnostic @('--summary','--timings')
Confirm-Diagnosis ($manyResult.data.scriptAcceptance.verifiedVoiceBindings -eq 66 -and $manyResult.data.timings.audioBytes -eq 65*1644) 'verify each different audio asset once'
$paths = Get-Content -LiteralPath "$target\assets.jsonl" | ForEach-Object { $_ | ConvertFrom-Json } |
    Where-Object kind -eq 'audio' | Sort-Object name | Select-Object -ExpandProperty rawPath
foreach ($path in $paths) {
    if (!$path.StartsWith("$target\",[StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe generated audio path' }
}
[IO.File]::WriteAllBytes($paths[0],$mutated)
[IO.File]::Move($paths[1], "$root\missing-track.wav")
$changed = Read-Diagnostic @('--summary')
Confirm-Diagnosis ($changed.data.scriptAcceptance.verifiedVoiceBindings -eq 63 -and $changed.data.dialogue.voiceLinks -eq 63) 'one changed file has two claims and one track is missing'
$quickChanged = Read-Diagnostic @('--quick','--timings')
Confirm-Diagnosis ($quickChanged.data.history.scriptAcceptance.verifiedVoiceBindings -eq 66 -and
    $quickChanged.data.history.scriptAcceptanceRecordedUtc -and $quickChanged.data.verification.state -eq 'not-rechecked' -and
    $quickChanged.data.timings.audioBytes -eq 0 -and $quickChanged.data.timings.indexBytes -eq 0) 'history timestamp stays separate from current verification'
$checks | ConvertTo-Json | Set-Content -LiteralPath "$root\results.json"
[pscustomobject]@{passed=$checks.Count; report="$root\results.json"}
