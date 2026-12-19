#requires -Version 7.2
# Use a throwaway rehearsal produced by scripts/blind/Update-Yi3.ps1 without -Install.
param([Parameter(Mandatory)][string]$Stage,[Parameter(Mandatory)][string]$FullRoot)
$ErrorActionPreference = 'Stop'
$guard = Join-Path $PSScriptRoot '../scripts/Test-PortableIntegrity.ps1'
$root = (Get-Item -LiteralPath $Stage).FullName
$artifacts = (Get-Item -LiteralPath "$PSScriptRoot/../../artifacts").FullName
if (!$root.StartsWith("$artifacts\yi3-",[StringComparison]::OrdinalIgnoreCase) -or
    (Split-Path $root -Leaf) -ne 'package' -or $root -eq (Get-Item -LiteralPath $FullRoot).FullName) {
    throw 'Use a disposable rehearsal package only'
}
$links = @(Get-ChildItem -LiteralPath $root -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint })
if ($links.Count) { throw 'Unexpected links in rehearsal' }
function Confirm-Check([string]$Case,[string]$Expected) {
    $reason = ''
    try { & $guard -PackageRoot $root | Out-Null } catch { $reason = $_.Exception.Message }
    if (($Expected -and !$reason.Contains($Expected)) -or (!$Expected -and $reason)) { throw "$Case failed ($reason)" }
    [pscustomobject]@{test=$Case;passed=$true;reason=$reason}
}
function Test-Replacement([string]$Key,[string]$Expected,[string]$Content = '') {
    $path = Join-Path $root $Key
    $backup = "$path.saved"
    [IO.File]::Move($path,$backup)
    try {
        if ($Content) { [IO.File]::WriteAllText($path,$Content) }
        else { [IO.File]::Copy((Join-Path $FullRoot $Key),$path) }
        Confirm-Check $Key $Expected
    } finally { [IO.File]::Move($backup,$path,$true) }
}
Confirm-Check 'trimmed package' ''
Test-Replacement 'BlueBox.blind-test' 'Invalid yi3 marker' 'unexpected'
Test-Replacement 'BlueBox.Core.dll' 'excluded implementation'
Test-Replacement '引擎库/读取器验收明细.json' 'Unexpected yi3 catalog file'
Test-Replacement '引擎库/封包运行时签名.json' 'SHA-256 mismatch'
Test-Replacement '格式兼容清单.json' 'Unexpected yi3 catalog file'
Test-Replacement 'skill/SKILL.md' 'Blind example' 'LiveMaker'
Test-Replacement 'skill/SKILL.md' 'Blind example' 'TpWord'
Test-Replacement 'skill/examples/workflows.md' 'Blind example' 'legacy:GAL'
Test-Replacement 'skill/examples/workflows.md' 'Blind example' 'db query --ext gal'
Test-Replacement 'skill/SKILL.md' 'Blind example' '["--mcp"]'
Confirm-Check 'restored package' ''

# Verify the actual offline desktop update path. Only call when the dedicated guard is present.
$asm = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes("$root/BlueBox.Core.dll"))
$svc = $asm.GetType('BlueBox.Core.AppUpdateService',$true)
if (!$svc.GetField('DedicatedUpdaterOnly',[Reflection.BindingFlags]'Static,NonPublic').GetValue($null)) { throw 'Public updater' }
$instance = [Activator]::CreateInstance($svc)
try {
    $result = $instance.CheckForUpdatesAsync($false,$null,$false,[Threading.CancellationToken]::None).GetAwaiter().GetResult()
    if ($result.Message -notmatch '盲测版' -or $result.SelectedPackage -or $result.Manifest) { throw 'A public update was offered' }
    [pscustomobject]@{test='no public update offer';passed=$true;reason=$result.Message}
    $applier = $asm.GetType('BlueBox.Core.PortableUpdateApplier',$true)
    foreach ($method in 'DownloadPackageAsync','PrepareUpdateAsync','StageInstallAndCreateRunner') {
        $reason = ''
        try {
            if ($method -eq 'DownloadPackageAsync') {
                $instance.DownloadPackageAsync($null,$root,$false,$null,$null,[Threading.CancellationToken]::None).GetAwaiter().GetResult()
            } elseif ($method -eq 'PrepareUpdateAsync') {
                $applier::PrepareUpdateAsync($root,'',$null,$null,$null,[Threading.CancellationToken]::None).GetAwaiter().GetResult()
            } else { $applier::StageInstallAndCreateRunner($null,0,'',$false) }
        } catch { $reason = $_.Exception.GetBaseException().Message }
        if ($reason -ne $result.Message) { throw "$method guard failed ($reason)" }
        [pscustomobject]@{test=$method;passed=$true;reason=$reason}
    }
} finally { $instance.Dispose() }
