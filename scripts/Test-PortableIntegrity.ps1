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

# Take a bounded, read-only snapshot once. Hashing and parsing must use the
# same bytes even if a package file is replaced after this handle closes.
function Read-CoTraceSnapshot([string]$File, [int]$Min, [int]$Max) {
    $item = Get-Item -LiteralPath $File -Force
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid co-trace file.' }
    $stream = [IO.File]::Open($item.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        if ($stream.Length -lt $Min -or $stream.Length -gt $Max) { throw 'Invalid co-trace snapshot size.' }
        $raw = [byte[]]::new([int]$stream.Length)
        $offset = 0
        while ($offset -lt $raw.Length) {
            $read = $stream.Read($raw,$offset,$raw.Length-$offset)
            if (!$read) { throw 'Truncated co-trace snapshot.' }
            $offset += $read
        }
        if ($stream.ReadByte() -ne -1) { throw 'Co-trace snapshot grew.' }
        return ,$raw
    } finally { $stream.Dispose() }
}

# Validate JSON syntax and decoded property names before ConvertFrom-Json can collapse duplicates.
function Read-StrictCoTraceReceipt([byte[]]$raw) {
    if ($raw.Length -lt 2 -or $raw.Length -gt 16384) { throw 'Invalid co-trace receipt size.' }
    $start = 0
    if ($raw.Length -ge 3 -and $raw[0] -eq 239 -and $raw[1] -eq 187 -and $raw[2] -eq 191) { $start = 3 }
    $json = [Text.UTF8Encoding]::new($false,$true).GetString($raw,$start,$raw.Length-$start)
    $lexer = [regex]'\G[ \t\r\n]*(?<token>"(?:[^"\\\x00-\x1f]|\\(?:["\\/bfnrt]|u[0-9A-Fa-f]{4}))*"|(?:-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?)|true|false|null|[{}\[\]:,])'
    $cursor = @{ offset = 0; token = '' }
    function Read-CoTraceJsonToken {
        $match = $lexer.Match($json,$cursor.offset)
        if (!$match.Success) {
            if ($json.Substring($cursor.offset) -cmatch '\A[ \t\r\n]*\z') { $cursor.token = ''; return }
            throw 'Invalid co-trace JSON token.'
        }
        $cursor.token = $match.Groups['token'].Value
        $cursor.offset = $match.Index + $match.Length
    }
    function Read-CoTraceJsonValue([int]$Depth) {
        switch -CaseSensitive ($cursor.token) {
            '{' {
                if ($Depth -ge 4) { throw 'Co-trace JSON exceeds maximum depth.' }
                $keys = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
                Read-CoTraceJsonToken
                if ($cursor.token -cne '}') {
                    while ($true) {
                        if (!$cursor.token.StartsWith('"')) { throw 'Invalid co-trace JSON key.' }
                        $key = ('{"k":' + $cursor.token + '}' | ConvertFrom-Json).k
                        if (!$keys.Add($key)) { throw 'Duplicate co-trace JSON key.' }
                        Read-CoTraceJsonToken
                        if ($cursor.token -cne ':') { throw 'Missing co-trace JSON colon.' }
                        Read-CoTraceJsonToken
                        Read-CoTraceJsonValue ($Depth + 1)
                        if ($cursor.token -cne ',') { break }
                        Read-CoTraceJsonToken
                    }
                }
                if ($cursor.token -cne '}') { throw 'Invalid co-trace JSON object.' }
            }
            '[' {
                if ($Depth -ge 4) { throw 'Co-trace JSON exceeds maximum depth.' }
                Read-CoTraceJsonToken
                if ($cursor.token -cne ']') {
                    while ($true) {
                        Read-CoTraceJsonValue ($Depth + 1)
                        if ($cursor.token -cne ',') { break }
                        Read-CoTraceJsonToken
                    }
                }
                if ($cursor.token -cne ']') { throw 'Invalid co-trace JSON array.' }
            }
            default {
                if (!$cursor.token -or $cursor.token -cmatch '\A[}\]:,]\z') { throw 'Invalid co-trace JSON value.' }
            }
        }
        Read-CoTraceJsonToken
    }
    Read-CoTraceJsonToken
    if ($cursor.token -cne '{') { throw 'Invalid co-trace JSON root.' }
    Read-CoTraceJsonValue 0
    if ($cursor.token) { throw 'Unexpected trailing co-trace JSON.' }
    ConvertFrom-Json -InputObject $json
}

# Name syntax and the separate import allowlist are checked independently.
function Read-CoTraceImportName([IO.BinaryReader]$Reader,[uint64]$Available) {
    $text = [Text.StringBuilder]::new()
    for ($j=0; ; $j++) {
        if ($j -ge $Available) { throw 'Unterminated co-trace import name.' }
        $byte = $Reader.ReadByte()
        if ($byte -eq 0) { break }
        if ($byte -gt 127 -or $text.Length -ge 16) { throw 'Invalid co-trace import name.' }
        [void]$text.Append([char]$byte)
    }
    if (!$text.Length) { throw 'Empty co-trace import name.' }
    $text.ToString().ToLowerInvariant()
}

# Resolve RVAs only into declared, file-backed section ranges.
function Test-CoTracePeImports([byte[]]$Image, [string]$Machine, [string[]]$AllowedImports = @('kernel32.dll','advapi32.dll','user32.dll'), [int]$MaxSize = 2097152) {
    $length = $Image.Length
    if ($length -lt 4096 -or $length -gt $MaxSize) { throw 'Invalid co-trace image size.' }
    $reader = [IO.BinaryReader]::new([IO.MemoryStream]::new($Image,$false))
    try {
        $length = $reader.BaseStream.Length
        function Seek-CoTrace([uint64]$Offset,[uint64]$Count) {
            if ($Offset -gt $length -or $Count -gt ([uint64]$length-$Offset)) { throw 'Truncated co-trace PE.' }
            $reader.BaseStream.Position = [long]$Offset
        }
        Seek-CoTrace 0 64
        if ($reader.ReadUInt16() -ne 0x5a4d) { throw 'Invalid co-trace DOS header.' }
        Seek-CoTrace 60 4
        [uint64]$pe = $reader.ReadUInt32()
        Seek-CoTrace $pe 24
        if ($pe -lt 64 -or $reader.ReadUInt32() -ne 0x4550) { throw 'Invalid co-trace PE header.' }
        $arch = $reader.ReadUInt16()
        $count = $reader.ReadUInt16()
        Seek-CoTrace ($pe+20) 4
        $optSize = $reader.ReadUInt16()
        $characteristics = $reader.ReadUInt16()
        if (!$count -or !($characteristics -band 2) -or ($characteristics -band 0x2000)) { throw 'Expected co-trace executable.' }
        [uint64]$opt = $pe + 24
        Seek-CoTrace $opt $optSize
        $magic = $reader.ReadUInt16()
        if ($Machine -ceq 'x86' -and $arch -eq 0x14c -and $magic -eq 0x10b) { $dirs = 96 }
        elseif ($Machine -ceq 'x64' -and $arch -eq 0x8664 -and $magic -eq 0x20b) { $dirs = 112 }
        else { throw 'Co-trace architecture mismatch.' }
        if ($optSize -lt $dirs + 15*8) { throw 'Truncated co-trace optional header.' }
        Seek-CoTrace ($opt+$dirs-4) 4
        $dirCount = $reader.ReadUInt32()
        if ($dirCount -lt 15 -or [uint64]$dirCount*8 -gt $optSize-$dirs) { throw 'Invalid co-trace data directory count.' }
        Seek-CoTrace ($opt+$dirs+8) 8
        [uint64]$importRva = $reader.ReadUInt32()
        [uint64]$importSize = $reader.ReadUInt32()
        if (!$importRva -or $importSize -lt 40) { throw 'Invalid co-trace import table.' }
        foreach ($index in 13,14) {
            Seek-CoTrace ($opt+$dirs+$index*8) 8
            if ($reader.ReadUInt32() -ne 0 -or $reader.ReadUInt32() -ne 0) { throw 'Unexpected delayed or managed co-trace imports.' }
        }
        [uint64]$sectionStart = $opt + $optSize
        Seek-CoTrace $sectionStart ([uint64]$count*40)
        $sections = @(for ($i=0; $i -lt $count; $i++) {
            Seek-CoTrace ($sectionStart+$i*40+8) 16
            [uint64]$vs = $reader.ReadUInt32()
            [uint64]$va = $reader.ReadUInt32()
            [uint64]$size = $reader.ReadUInt32()
            [uint64]$ptr = $reader.ReadUInt32()
            if ($size -gt 0 -and ($ptr -gt $length -or $size -gt $length-$ptr)) { throw 'Invalid co-trace section bounds.' }
            [pscustomobject]@{ VA=$va; VirtualSize=$vs; Size=$size; Pointer=$ptr }
        })
        function Map-CoTraceRva([uint64]$Rva,[uint64]$Bytes) {
            $hits = @($sections | Where-Object { $Rva -ge $_.VA -and $Rva-$_.VA -lt $_.Size -and
                $Rva-$_.VA -lt [Math]::Max($_.VirtualSize,$_.Size) })
            if ($hits.Count -ne 1) { throw 'Invalid co-trace RVA mapping.' }
            $section = $hits[0]
            [uint64]$delta = $Rva-$section.VA
            if ($Bytes -gt $section.Size-$delta) { throw 'Co-trace RVA outside section.' }
            [pscustomobject]@{ Offset=$section.Pointer+$delta; Available=$section.Size-$delta }
        }
        $table = Map-CoTraceRva $importRva $importSize
        $found = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        for ([uint64]$offset=0; $offset+20 -le $importSize; $offset+=20) {
            Seek-CoTrace ($table.Offset+$offset) 20
            $fields = $reader.ReadUInt32() -bor $reader.ReadUInt32() -bor $reader.ReadUInt32()
            $nameRva = $reader.ReadUInt32()
            $fields = $fields -bor $reader.ReadUInt32()
            if ($fields -eq 0 -and $nameRva -eq 0) {
                if (!$found.Contains('kernel32.dll')) { throw 'Missing kernel32.dll co-trace import.' }
                return @($found | Sort-Object)
            }
            if (!$nameRva -or $found.Count -ge 3) { throw 'Invalid co-trace import descriptor.' }
            $name = Map-CoTraceRva $nameRva 1
            Seek-CoTrace $name.Offset 1
            $dll = Read-CoTraceImportName $reader $name.Available
            if ($dll -cnotin $AllowedImports -or !$found.Add($dll)) { throw 'Disallowed or duplicate co-trace import.' }
        }
        throw 'Missing co-trace import terminator.'
    } catch [IO.EndOfStreamException] { throw 'Truncated co-trace PE.' }
    finally { $reader.Dispose() }
}

function Test-CoTrace([string]$Root) {
    $tools = Get-Item -LiteralPath (Join-Path $Root 'tools') -Force
    if (!$tools.PSIsContainer -or $tools.Name -cne 'tools' -or ($tools.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Invalid tools directory.'
    }
    $matches = @(Get-ChildItem -LiteralPath $tools.FullName -Force | Where-Object Name -eq 'co-trace')
    if (!$matches.Count) { return }
    if ($matches.Count -ne 1 -or !$matches[0].PSIsContainer -or $matches[0].Name -cne 'co-trace' -or
        ($matches[0].Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid co-trace directory.' }
    $trace = $matches[0].FullName
    $files = @(Get-ChildItem -LiteralPath $trace -Force)
    if ($files.Count -ne 3) { throw 'Expected exactly three co-trace files.' }
    foreach ($file in $files) {
        if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $file.Name -cnotin 'BlueBox.CoTrace.x86.exe','BlueBox.CoTrace.x64.exe','source.json') { throw 'Invalid co-trace file.' }
    }
    $receiptBytes = Read-CoTraceSnapshot (Join-Path $trace 'source.json') 2 16384
    $receipt = Read-StrictCoTraceReceipt $receiptBytes
    $keys = @($receipt.PSObject.Properties.Name)
    if ($keys.Count -ne 2 -or 'x86' -cnotin $keys -or 'x64' -cnotin $keys) { throw 'Invalid co-trace receipt architectures.' }
    foreach ($arch in 'x86','x64') {
        $entry = $receipt.$arch
        $keys = @($entry.PSObject.Properties.Name)
        if ($keys.Count -ne 5 -or @('fileName','binarySha256','bytes','machine','dependencies' | Where-Object { $_ -cnotin $keys }).Count) {
            throw 'Invalid co-trace receipt properties.'
        }
        $name = "BlueBox.CoTrace.$arch.exe"
        if ($entry.machine -isnot [string] -or $entry.machine -cne $arch -or $entry.fileName -isnot [string] -or $entry.fileName -cne $name -or
            $entry.binarySha256 -isnot [string] -or ($entry.bytes -isnot [int] -and $entry.bytes -isnot [long]) -or
            $entry.bytes -lt 4096 -or $entry.bytes -gt 2097152 -or $entry.dependencies -isnot [array] -or
            $entry.dependencies.Count -notin 1,2,3) { throw 'Invalid co-trace receipt entry.' }
        $declared = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($dll in $entry.dependencies) {
            if ($dll -isnot [string] -or $dll -notin 'kernel32.dll','advapi32.dll','user32.dll' -or !$declared.Add($dll)) { throw 'Invalid co-trace dependency.' }
        }
        $binary = Join-Path $trace $name
        $imageBytes = Read-CoTraceSnapshot $binary 4096 2097152
        if ($imageBytes.Length -ne $entry.bytes -or $entry.binarySha256 -notmatch '\A[0-9a-fA-F]{64}\z') {
            throw 'Invalid co-trace image length or digest.'
        }
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $digest = [BitConverter]::ToString($sha.ComputeHash($imageBytes)).Replace('-','') }
        finally { $sha.Dispose() }
        if ($digest -ine $entry.binarySha256) { throw 'Co-trace image digest mismatch.' }
        $record = [pscustomobject]@{File=$name;SHA256=$digest;Bytes=$imageBytes.Length}
        $actual = @(Test-CoTracePeImports $imageBytes $arch)
        if (!$declared.Contains('kernel32.dll') -or $declared.Count -ne $actual.Count -or !$declared.SetEquals([string[]]$actual)) {
            throw 'Co-trace import receipt mismatch.'
        }
        $record
    }
}

function Test-CoEmu([string]$Root) {
    $tools = Get-Item -LiteralPath (Join-Path $Root 'tools') -Force
    if (!$tools.PSIsContainer -or $tools.Name -cne 'tools' -or ($tools.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Invalid tools directory.'
    }
    $matches = @(Get-ChildItem -LiteralPath $tools.FullName -Force | Where-Object Name -eq 'co-emu')
    if (!$matches.Count) { return }
    if ($matches.Count -ne 1 -or !$matches[0].PSIsContainer -or $matches[0].Name -cne 'co-emu' -or
        ($matches[0].Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid co-emu directory.' }
    $emu = $matches[0].FullName
    $entries = @(Get-ChildItem -LiteralPath $emu -Force)
    if ($entries.Count -ne 3) { throw 'Expected exactly BlueBox.CoEmu.exe, source.json, and licenses directory in tools/co-emu.' }
    foreach ($entry in $entries) {
        if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Unexpected reparse point in tools/co-emu.' }
        if ($entry.PSIsContainer) {
            if ($entry.Name -cne 'licenses') { throw "Unexpected directory in tools/co-emu: $($entry.Name)" }
        } elseif ($entry.Name -cnotin 'BlueBox.CoEmu.exe','source.json') {
            throw "Unexpected file in tools/co-emu: $($entry.Name)"
        }
    }
    $licDir = Join-Path $emu 'licenses'
    $licFiles = @(Get-ChildItem -LiteralPath $licDir -Force)
    $expectedLicenses = @('AUTHORS.TXT','COPYING','COPYING.LGPL2','COPYING.LIB','COPYING_GLIB','CREDITS.TXT','LICENSE','QEMU-LICENSE','THIRD_PARTY_NOTICES.txt')
    if ($licFiles.Count -ne $expectedLicenses.Count) { throw 'Incomplete or extra co-emu license files.' }
    foreach ($lf in $licFiles) {
        if ($lf.PSIsContainer -or ($lf.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $lf.Length -le 0 -or $lf.Name -cnotin $expectedLicenses) {
            throw "Invalid co-emu license entry: $($lf.Name)"
        }
    }
    if ((Get-FileHash -LiteralPath (Join-Path $licDir 'LICENSE') -Algorithm SHA256).Hash -ine
        (Get-FileHash -LiteralPath (Join-Path $licDir 'COPYING') -Algorithm SHA256).Hash) {
        throw 'CoEmu LICENSE and COPYING mismatch.'
    }
    $receiptBytes = Read-CoTraceSnapshot (Join-Path $emu 'source.json') 2 16384
    $receipt = Read-StrictCoTraceReceipt $receiptBytes
    foreach ($req in 'fileName','binarySha256','bytes','machine','dependencies','license','unicornVersion','unicornSourceSha256') {
        if ($req -cnotin @($receipt.PSObject.Properties.Name)) { throw "Missing co-emu receipt property: $req" }
    }
    if ($receipt.fileName -isnot [string] -or $receipt.fileName -cne 'BlueBox.CoEmu.exe' -or
        $receipt.machine -isnot [string] -or $receipt.machine -cne 'x64' -or
        $receipt.license -isnot [string] -or $receipt.license -cne 'GPL-2.0-only' -or
        $receipt.unicornVersion -isnot [string] -or $receipt.unicornVersion -cne '2.1.4' -or
        $receipt.unicornSourceSha256 -isnot [string] -or $receipt.unicornSourceSha256 -ine 'EA8863F095A0136388694E5A6063AFD9BB7650E30243DD6251AF59C5CE5601F4' -or
        $receipt.binarySha256 -isnot [string] -or $receipt.binarySha256 -notmatch '\A[0-9a-fA-F]{64}\z' -or
        ($receipt.bytes -isnot [int] -and $receipt.bytes -isnot [long]) -or $receipt.bytes -lt 4096 -or $receipt.bytes -gt 33554432 -or
        $receipt.dependencies -isnot [array] -or $receipt.dependencies.Count -ne 1 -or $receipt.dependencies[0] -ine 'kernel32.dll') {
        throw 'Invalid co-emu receipt fields.'
    }
    $imageBytes = Read-CoTraceSnapshot (Join-Path $emu 'BlueBox.CoEmu.exe') 4096 33554432
    if ($imageBytes.Length -ne $receipt.bytes) { throw 'CoEmu binary size mismatch.' }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $digest = [BitConverter]::ToString($sha.ComputeHash($imageBytes)).Replace('-','') }
    finally { $sha.Dispose() }
    if ($digest -ine $receipt.binarySha256) { throw 'CoEmu binary SHA-256 mismatch.' }
    $actual = @(Test-CoTracePeImports $imageBytes 'x64' @('kernel32.dll') 33554432)
    if ($actual.Count -ne 1 -or $actual[0] -cne 'kernel32.dll') { throw 'CoEmu PE import check failed.' }
    [pscustomobject]@{File='BlueBox.CoEmu.exe';SHA256=$digest;Bytes=$imageBytes.Length}
}

if ($PSCmdlet.ParameterSetName -eq 'Package') {
    Test-CoWorker $PackageRoot
    Test-CoTrace $PackageRoot
    Test-CoEmu $PackageRoot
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
