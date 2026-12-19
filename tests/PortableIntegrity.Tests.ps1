# Small, synthetic files exercise the actual assembly path without changing a release.
param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$src = Split-Path -Parent $PSScriptRoot
$testDir = Join-Path $OutputDirectory ('integrity-' + [guid]::NewGuid().ToString('N'))
$desktopDir=Join-Path $testDir 'desktop'
$cliDir=Join-Path $testDir 'cli'
$engine=Join-Path $desktopDir '引擎库'
foreach($p in @($desktopDir,$cliDir,$engine,"$desktopDir\skill","$desktopDir\tools\webp","$desktopDir\licenses","$desktopDir\models\e5")){[IO.Directory]::CreateDirectory($p)|Out-Null}
function Add-File([string]$where,[string]$name){
 $path=Join-Path $where $name
 [IO.File]::WriteAllText($path,'check-'+$name)
 return (Get-FileHash -LiteralPath $path).Hash
}
function Save-Json([string]$where,$value){$value|ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $where -Encoding utf8}
$m=@{}; $n=@{}
foreach($f in '引擎库.sqlite3','引擎库.html','封包主签名.json'){$m[$f]=Add-File $engine $f}
foreach($f in '核验账本.sqlite3','核验索引.html','封包运行时签名.json'){$n[$f]=Add-File $engine $f}
foreach($f in 'BlueBox.exe','bluebox-cli.exe','BlueBox.Core.dll','hostfxr.dll','hostpolicy.dll','coreclr.dll','skill/SKILL.md'){[void](Add-File $desktopDir $f)}
foreach($f in 'bluebox-cli.exe','BlueBox.Core.dll','hostfxr.dll','hostpolicy.dll','coreclr.dll'){[void](Add-File $cliDir $f)}
$v=@{};foreach($f in 'msvcp140.dll','msvcp140_1.dll','vcruntime140.dll','vcruntime140_1.dll'){$v[$f]=Add-File $desktopDir $f}
Save-Json "$desktopDir\licenses\vc-runtime-source.json" @{sha256=$v}
Save-Json "$desktopDir\tools\webp\source.json" @{binarySha256=(Add-File "$desktopDir\tools\webp" 'dwebp.exe')}
$e=@{};foreach($f in 'model_int8.onnx','tokenizer.json'){$e[$f]=@{sha256=(Add-File "$desktopDir\models\e5" $f);bytes=(Get-Item "$desktopDir\models\e5\$f").Length}}
Save-Json "$desktopDir\models\e5\source.json" @{files=$e}
function Write-Receipts{
 Save-Json "$engine\建库核验.json" @{sha256=$m}
 Save-Json "$engine\核验清单.json" @{sha256=$n;baseDatabaseSha256=$m['引擎库.sqlite3']}
}
Write-Receipts
$join=Join-Path $src 'scripts\JoinPortablePublish.ps1'
function Check-Assembly([string]$Case,[string]$ErrorExpected){
 $reason=''
 try{& $join -Desktop $desktopDir -Cli $cliDir |Out-Null}catch{$reason=$_.Exception.Message}
 if(($ErrorExpected -and !$reason.Contains($ErrorExpected)) -or (!$ErrorExpected -and $reason)){throw "unexpected result $Case ($reason)"}
 [pscustomobject]@{name=$Case;passed=$true;error=$reason}
}
$results=@(
 Check-Assembly 'clean fixture' ''
 foreach($key in @($m.Keys)+@($n.Keys)){
   [IO.File]::AppendAllText((Join-Path $engine $key),'!')
   Check-Assembly "tamper $key" 'SHA-256 mismatch'
   [void](Add-File $engine $key)
 }
 Save-Json "$engine\核验清单.json" @{sha256=$n;baseDatabaseSha256=('0'*64)}
 Check-Assembly 'stale base link' 'baseDatabaseSha256 mismatch'
 Write-Receipts
 Save-Json "$engine\建库核验.json" @{sha256=@{'封包主签名.json'=$m['封包主签名.json']}}
 Check-Assembly 'missing declaration' 'Incomplete or unexpected'
 Write-Receipts
 [IO.File]::AppendAllText("$desktopDir\models\e5\tokenizer.json",'x')
 Check-Assembly 'wrong tokenizer size' 'Size mismatch'
 [void](Add-File "$desktopDir\models\e5" 'tokenizer.json')
 Check-Assembly 'clean replay' ''
 [IO.File]::WriteAllText("$desktopDir\BlueBox.blind-test",'bluebox-blind-test-v1')
 Check-Assembly 'blind package rejected by regular assembly' 'Update-Yi3.ps1'
 Remove-Item -LiteralPath "$desktopDir\BlueBox.blind-test"
 Check-Assembly 'regular assembly still works' ''
 $named = Join-Path $testDir 'BlueBox-1.0.0-yi3-test-win-x64'
 Copy-Item -LiteralPath $desktopDir -Destination $named -Recurse
 Push-Location -LiteralPath $named
 try {
   $reason = ''
   try { & (Join-Path $src 'scripts/Test-PortableIntegrity.ps1') -PackageRoot '.' | Out-Null }
   catch { $reason = $_.Exception.Message }
   if (!$reason.Contains('BlueBox.blind-test')) { throw "Missing marker accepted at relative path: $reason" }
   [pscustomobject]@{name='relative path requires marker';passed=$true;error=$reason}
   $reason = ''
   try { & $join -Desktop $desktopDir -Cli $cliDir -PortableFrom '.' | Out-Null }
   catch { $reason = $_.Exception.Message }
   if (!$reason.Contains('Update-Yi3.ps1')) { throw "Assembly accepted yi3 source: $reason" }
   [pscustomobject]@{name='relative blind update refused';passed=$true;error=$reason}
 } finally { Pop-Location }
)
$results |ConvertTo-Json |Set-Content "$testDir\results.json" -Encoding utf8
$results | Select-Object name,passed | Format-Table -AutoSize
