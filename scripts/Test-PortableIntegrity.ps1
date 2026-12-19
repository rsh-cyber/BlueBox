[CmdletBinding(DefaultParameterSetName='Package')]
param(
    [Parameter(Mandatory,ParameterSetName='Package')][string]$PackageRoot,
    [Parameter(Mandatory,ParameterSetName='Source')][string]$EngineDirectory
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest

# Use fixed names, never paths supplied by the receipt. A missing digest is a failed check.
function Test-RecordedFile([string]$File, [string]$Digest, [long]$Size = -1) {
    if ($Digest -notmatch '\A[0-9a-fA-F]{64}\z') { throw "Missing or invalid SHA-256 for $File" }
    $item = Get-Item -LiteralPath $File -Force
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Expected regular file: $File"
    }
    if ($Size -ge 0 -and $item.Length -ne $Size) { throw "Size mismatch: $File" }
    $actual = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash
    if ($actual -ine $Digest) { throw "SHA-256 mismatch: $File (expected $Digest, actual $actual)" }
    [pscustomobject]@{File=$item.Name;SHA256=$actual;Bytes=$item.Length}
}

function Read-Receipt([string]$File) {
    Get-Content -LiteralPath $File -Raw -Encoding UTF8 | ConvertFrom-Json
}

function Test-ReceiptSet([string]$Directory, $Hashes, [string[]]$Names) {
    $keys = @($Hashes.PSObject.Properties.Name)
    if ($keys.Count -ne $Names.Count -or @($Names | Where-Object { $_ -cnotin $keys }).Count) {
        throw "Incomplete or unexpected SHA-256 entries in $Directory. Expected $($Names -join ', ')."
    }
    foreach ($name in $Names) { Test-RecordedFile (Join-Path $Directory $name) $Hashes.$name }
}

function Test-CoWorker([string]$Root) {
    $tools = Get-Item -LiteralPath (Join-Path $Root 'tools') -Force
    if ($tools.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected tools link.' }
    $worker = Get-ChildItem -LiteralPath $tools.FullName -Force | Where-Object Name -eq 'co-worker'
    if (!$worker) { return }
    if (!$worker.PSIsContainer -or ($worker.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Expected a regular tools/co-worker directory.'
    }
    $files = @(Get-ChildItem -LiteralPath $worker.FullName -Force)
    if ($files.Count -ne 2) { throw 'Expected only the co-worker executable and source.json.' }
    foreach ($file in $files) {
        if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $file.Name -cnotin 'source.json','BlueBox.CoWorker.x86.exe') {
            throw "Invalid co-worker file: $($file.Name)"
        }
    }
    $receipt = Read-Receipt (Join-Path $worker.FullName 'source.json')
    if ($receipt.fixture -isnot [bool] -or $receipt.fixture -or $receipt.machine -cne 'x86' -or
        $receipt.bytes -le 0 -or $receipt.dependencies -isnot [array] -or
        $receipt.dependencies.Count -ne 1 -or $receipt.dependencies[0] -ine 'KERNEL32.dll') {
        throw 'Expected the production x86 co-worker receipt.'
    }
    $exe = Join-Path $worker.FullName 'BlueBox.CoWorker.x86.exe'
    $record = Test-RecordedFile $exe $receipt.binarySha256 $receipt.bytes
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($exe))
    try {
        if ($reader.ReadUInt16() -ne 0x5A4D) { throw 'Invalid co-worker DOS header.' }
        $reader.BaseStream.Position = 0x3c
        $reader.BaseStream.Position = $reader.ReadUInt32()
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x14c) {
            throw 'Expected an x86 co-worker executable.'
        }
    } finally { $reader.Dispose() }
    $record
}

if ($PSCmdlet.ParameterSetName -eq 'Package') {
    Test-CoWorker $PackageRoot
    $EngineDirectory = Join-Path $PackageRoot '引擎库'
    foreach($item in Get-ChildItem -LiteralPath $PackageRoot -Force) {
        if($item.Name -in 'Data','06_测试软件输出') { continue }
        $testPayload=if ($item.PSIsContainer -and !($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Get-ChildItem -LiteralPath $item.FullName -Filter 'BlueBox.Tests*' -Recurse -File -Force | Select-Object -First 1
        }
        if ($item.Name -like 'BlueBox.Tests*' -or $testPayload) { throw 'Test assemblies are not allowed in a product package.' }
    }
}
$library = Read-Receipt (Join-Path $EngineDirectory '建库核验.json')
$audit = Read-Receipt (Join-Path $EngineDirectory '核验清单.json')
Test-ReceiptSet $EngineDirectory $library.sha256 @('引擎库.sqlite3','引擎库.html','封包主签名.json')
Test-ReceiptSet $EngineDirectory $audit.sha256 @('核验账本.sqlite3','核验索引.html','封包运行时签名.json')
# The database has just been hashed. Check the second receipt's binding to those same bytes.
if ($audit.baseDatabaseSha256 -ine $library.sha256.'引擎库.sqlite3') {
    throw "baseDatabaseSha256 mismatch: $EngineDirectory"
}
[pscustomobject]@{File='核验清单.json/baseDatabaseSha256';SHA256=$audit.baseDatabaseSha256;Bytes=$null}

if ($PSCmdlet.ParameterSetName -eq 'Package') {
    $vc = Read-Receipt (Join-Path $PackageRoot 'licenses/vc-runtime-source.json')
    Test-ReceiptSet $PackageRoot $vc.sha256 @('msvcp140.dll','msvcp140_1.dll','vcruntime140.dll','vcruntime140_1.dll')
    $webp = Read-Receipt (Join-Path $PackageRoot 'tools/webp/source.json')
    Test-RecordedFile (Join-Path $PackageRoot 'tools/webp/dwebp.exe') $webp.binarySha256
    $e5 = Join-Path $PackageRoot 'models/e5'
    if (Test-Path -LiteralPath $e5) {
        $model = Read-Receipt (Join-Path $e5 'source.json')
        foreach ($name in 'model_int8.onnx','tokenizer.json') {
            $expected = $model.files.$name
            Test-RecordedFile (Join-Path $e5 $name) $expected.sha256 $expected.bytes
        }
    }
}

if ($PSCmdlet.ParameterSetName -eq 'Package' -and
    ((Test-Path -LiteralPath (Join-Path $PackageRoot 'BlueBox.blind-test')) -or
     (Get-Item -LiteralPath $PackageRoot -Force).Name -like '*-yi3-test-*')) {
    & (Join-Path $PSScriptRoot 'blind/Test-Yi3Package.ps1') -PackageRoot $PackageRoot
}
