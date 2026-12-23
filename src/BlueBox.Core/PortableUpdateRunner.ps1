param(
    [string] $PlanSha256,
    [switch] $RecoverOnly,
    [int] $RecoveryParentPid = 0,
    [long] $RecoveryParentStartUtcTicks = 0,
    [switch] $WaitForApproval,
    [switch] $NoRelaunch
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

$script:Updates = [IO.Path]::GetFullPath($PSScriptRoot)
$dataDirectory = [IO.Path]::GetDirectoryName($script:Updates)
if ([IO.Path]::GetFileName($script:Updates) -ine 'updates' -or [IO.Path]::GetFileName($dataDirectory) -ine 'Data') {
    throw '更新脚本必须位于蓝匣的 Data/updates 目录。'
}
$script:Root = [IO.Path]::GetDirectoryName($dataDirectory)
$script:PendingPath = [IO.Path]::Combine($script:Updates, 'pending-update.json')
$script:TransactionPath = [IO.Path]::Combine($script:Updates, 'transaction.json')
$script:ResultPath = [IO.Path]::Combine($script:Updates, 'last-update-result.json')
$script:Utf8 = [Text.UTF8Encoding]::new($false, $true)
$script:MaximumFiles = 32768
$script:MaximumDeletions = 4096
$script:MaximumBytes = 8L * 1024 * 1024 * 1024
$script:NextIntentId = 0
$script:AllowedToolUpdates = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$script:ManagedFolders = @('引擎库', '工具库', 'skill', 'licenses')
$script:RequiredFiles = @('BlueBox.exe', 'BlueBox.dll', 'BlueBox.Core.dll')
$script:ProtectedProgramFiles = $script:RequiredFiles + @('bluebox-cli.exe', 'bluebox-cli.dll', 'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll')
$script:WorkerFiles = @('tools/co-worker/BlueBox.CoWorker.x86.exe', 'tools/co-worker/source.json')
$script:TraceFiles = @('tools/co-trace/BlueBox.CoTrace.x86.exe', 'tools/co-trace/BlueBox.CoTrace.x64.exe', 'tools/co-trace/source.json')
$script:EmuFiles = @(
    'tools/co-emu/BlueBox.CoEmu.exe',
    'tools/co-emu/source.json',
    'tools/co-emu/licenses/AUTHORS.TXT',
    'tools/co-emu/licenses/COPYING',
    'tools/co-emu/licenses/COPYING.LGPL2',
    'tools/co-emu/licenses/COPYING.LIB',
    'tools/co-emu/licenses/COPYING_GLIB',
    'tools/co-emu/licenses/CREDITS.TXT',
    'tools/co-emu/licenses/LICENSE',
    'tools/co-emu/licenses/QEMU-LICENSE',
    'tools/co-emu/licenses/THIRD_PARTY_NOTICES.txt'
)

function Get-PlainKind([string] $Path) {
    if ($Path.StartsWith('\\?\') -or $Path.StartsWith('\\.\')) {
        throw "更新路径不能使用设备命名空间：$Path"
    }
    $full = [IO.Path]::GetFullPath($Path)
    $cursor = [IO.Path]::GetPathRoot($full)
    $parts = $full.Substring($cursor.Length).Split([char]'\', [StringSplitOptions]::RemoveEmptyEntries)
    $kind = 'directory'
    foreach ($part in $parts) {
        if ($kind -ne 'directory') { throw "文件阻挡了更新目录：$cursor" }
        $cursor = [IO.Path]::Combine($cursor, $part)
        try {
            $attributes = [IO.File]::GetAttributes($cursor)
        }
        catch [IO.FileNotFoundException] { return 'missing' }
        catch [IO.DirectoryNotFoundException] { return 'missing' }
        if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "更新路径包含重解析点：$cursor"
        }
        $kind = 'file'
        if (($attributes -band [IO.FileAttributes]::Directory) -ne 0) { $kind = 'directory' }
    }
    return $kind
}

function Assert-Kind([string] $Path, [string] $Expected, [bool] $MissingAllowed = $false) {
    $kind = Get-PlainKind $Path
    if ($kind -ne $Expected -and -not ($MissingAllowed -and $kind -eq 'missing')) {
        throw "更新路径的类型不正确或文件不存在：$Path"
    }
}

function Assert-Version([string] $Version) {
    if ($Version.Length -gt 200 -or
        $Version -cnotmatch '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z') {
        throw '更新记录包含无效的版本号。'
    }
}

function Test-PathScope([string] $Relative, [string] $Folder) {
    return $Relative.Equals($Folder, [StringComparison]::OrdinalIgnoreCase) -or
        $Relative.StartsWith("$Folder/", [StringComparison]::OrdinalIgnoreCase)
}

function Assert-InstallRelative([string] $Relative, [bool] $IsDirectory = $false) {
    $parts = $Relative.Split('/')
    if ($parts.Length -gt 32) { throw '更新路径嵌套过深。' }
    foreach ($part in $parts) {
        if ($part.Length -eq 0 -or $part.Length -gt 255 -or $part -match '[\\:<>"/|?*\x00-\x1f]' -or
            $part -match '[. ]\z' -or $part -match '~[0-9]+(?:[.]|\z)') {
            throw "更新包含无效的相对路径：$Relative"
        }
        $stem = ($part.Split('.')[0]).TrimEnd(' ')
        if ($stem -match '\A(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|CLOCK\$|(?:COM|LPT)[0-9¹²³])\z') {
            throw "更新路径含有系统设备名称：$Relative"
        }
    }
    if (Test-PathScope $Relative 'Data') { throw "更新不能覆盖受保护的本地数据：$Relative" }
    if (Test-PathScope $Relative 'tools/co-worker') {
        if (($IsDirectory -and $Relative -cne 'tools/co-worker') -or
            (-not $IsDirectory -and $Relative -cnotin $script:WorkerFiles)) {
            throw "共解辅助程序目录包含未知文件或路径：$Relative"
        }
    }
    if (Test-PathScope $Relative 'tools/co-trace') {
        if (($IsDirectory -and $Relative -cne 'tools/co-trace') -or
            (-not $IsDirectory -and $Relative -cnotin $script:TraceFiles)) {
            throw "共解探针目录包含未知文件或路径：$Relative"
        }
    }
    if (Test-PathScope $Relative 'tools/co-emu') {
        if (($IsDirectory -and $Relative -cnotin @('tools/co-emu', 'tools/co-emu/licenses')) -or
            (-not $IsDirectory -and $Relative -cnotin $script:EmuFiles)) {
            throw "局部模拟组件目录包含未知文件或路径：$Relative"
        }
    }
    if (Test-PathScope $Relative 'tools/plugins') {
        throw "更新不能覆盖或删除受永久保护的扩展插件目录：$Relative"
    }
    if (Test-PathScope $Relative 'models') {
        if (-not $script:AllowedToolUpdates.Contains('e5') -or
            (-not $IsDirectory -and $parts.Length -lt 3) -or
            ($parts.Length -gt 1 -and -not (Test-PathScope $Relative 'models/e5'))) {
            throw "更新不能覆盖受保护的本地数据：$Relative"
        }
    }
    foreach ($tool in @('llama', 'ffmpeg')) {
        if ((Test-PathScope $Relative "tools/$tool") -and
            (-not $script:AllowedToolUpdates.Contains($tool) -or (-not $IsDirectory -and $parts.Length -lt 3))) {
            throw "更新不能覆盖受保护的本地数据：$Relative"
        }
    }
    if (-not $IsDirectory -and $parts.Length -eq 1 -and ($Relative -iin ($script:ManagedFolders + @('tools')))) {
        throw "更新不能以文件覆盖安装目录：$Relative"
    }
}

function Assert-InstallRemoval([string] $Relative) {
    Assert-InstallRelative $Relative
    if ($Relative.Split('/')[0] -iin $script:ProtectedProgramFiles) { throw "更新不能删除必需的程序文件：$Relative" }
}

function Get-InstallPath([string] $Base, [string] $Relative, [bool] $IsDirectory = $false) {
    Assert-InstallRelative $Relative $IsDirectory
    return [IO.Path]::Combine($Base, $Relative.Replace('/', '\'))
}

function Get-Digest([IO.Stream] $Stream) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($Stream)).Replace('-', '') }
    finally { $sha.Dispose() }
}

function Read-Bytes([string] $Path, [int] $Limit) {
    Assert-Kind $Path 'file'
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($stream.Length -gt $Limit) { throw "更新记录超过大小上限：$Path" }
        $bytes = [byte[]]::new([int] $stream.Length)
        $offset = 0
        while ($offset -lt $bytes.Length) {
            $count = $stream.Read($bytes, $offset, $bytes.Length - $offset)
            if ($count -eq 0) { throw "更新记录读取不完整：$Path" }
            $offset += $count
        }
        return ,$bytes
    }
    finally { $stream.Dispose() }
}

function Read-Json([string] $Path) {
    $bytes = Read-Bytes $Path (64 * 1024)
    return ConvertFrom-Json -InputObject $script:Utf8.GetString($bytes)
}

function Write-Json([string] $Path, $Value) {
    Assert-Kind $Path 'file' $true
    $bytes = $script:Utf8.GetBytes((ConvertTo-Json -InputObject $Value -Depth 8 -Compress))
    $temp = [IO.Path]::Combine([IO.Path]::GetDirectoryName($Path), ".atomic-$([Guid]::NewGuid().ToString('N')).tmp")
    $ownsTemp = $false
    try {
        $stream = [IO.FileStream]::new($temp, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None,
            4096, [IO.FileOptions]::WriteThrough)
        $ownsTemp = $true
        try {
            $stream.Write($bytes, 0, $bytes.Length)
            $stream.Flush($true)
        }
        finally { $stream.Dispose() }
        if ((Get-PlainKind $Path) -eq 'file') {
            [IO.File]::Replace($temp, $Path, [NullString]::Value)
        }
        else {
            [IO.File]::Move($temp, $Path)
        }
        $ownsTemp = $false
    }
    finally {
        if ($ownsTemp) { [IO.File]::Delete($temp) }
    }
}

function Remove-UpdateTree([string] $Path) {
    $kind = Get-PlainKind $Path
    if ($kind -eq 'missing') { return }
    if ($kind -ne 'directory') { throw "无法清理更新目录：$Path" }
    foreach ($entry in [IO.Directory]::GetFileSystemEntries($Path)) {
        $entryKind = Get-PlainKind $entry
        if ($entryKind -eq 'directory') { Remove-UpdateTree $entry }
        elseif ($entryKind -eq 'file') { [IO.File]::Delete($entry) }
    }
    [IO.Directory]::Delete($Path, $false)
}

function Invoke-Retry([scriptblock] $Operation) {
    for ($attempt = 1; ; $attempt++) {
        try { return (& $Operation) }
        catch {
            $cause = $_.Exception.GetBaseException()
            if ($attempt -ge 8 -or -not ($cause -is [IO.IOException] -or $cause -is [UnauthorizedAccessException])) {
                throw
            }
            Start-Sleep -Milliseconds 250
        }
    }
}

function Wait-ForApplication([int] $ProcessId, [long] $StartTicks) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $rootPrefix = $script:Root.TrimEnd('\') + '\'
    do {
        $active = $false
        if ($ProcessId -gt 0) {
            $parentProcess = $null
            try {
                $parentProcess = [Diagnostics.Process]::GetProcessById($ProcessId)
                $active = -not $parentProcess.HasExited -and $parentProcess.StartTime.ToUniversalTime().Ticks -eq $StartTicks
            }
            catch [ArgumentException] { }
            catch [InvalidOperationException] { }
            finally { if ($null -ne $parentProcess) { $parentProcess.Dispose() } }
        }
        foreach ($processName in @('BlueBox', 'bluebox-cli', 'llama-server', 'BlueBox.CoWorker.x86')) {
            foreach ($process in [Diagnostics.Process]::GetProcessesByName($processName)) {
                try {
                    # A short-lived CLI may exit between enumeration and opening its main module.
                    $module = $process.MainModule
                    if ($null -eq $module) {
                        if (-not $process.HasExited) { $active = $true }
                        continue
                    }
                    $programPath = $module.FileName
                    if ($programPath -and $programPath.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) { $active = $true }
                }
                catch [ComponentModel.Win32Exception] { }
                catch [InvalidOperationException] { }
                finally { $process.Dispose() }
            }
        }
        if (-not $active) { return }
        Start-Sleep -Milliseconds 150
    } while ($watch.Elapsed.TotalSeconds -lt 30)
    throw '等待当前安装目录中的蓝匣、bluebox-cli（CLI/MCP）、共解辅助程序或本地翻译引擎（llama-server）退出超时。'
}

function Assert-State($State) {
    if ($State.schemaVersion -ne 1 -or [string] $State.updateId -cnotmatch '\A[0-9a-f]{32}\z' -or
        $State.packageKind -cnotin @('patch', 'full')) {
        throw '更新事务记录格式不受支持。'
    }
    Assert-Version $State.fromVersion
    Assert-Version $State.toVersion
}

function Get-OptionalArray($State, [string] $Name) {
    $property = $State.PSObject.Properties[$Name]
    if ($null -eq $property -or $null -eq $property.Value) { return ,@() }
    if ($property.Value -isnot [array]) { throw "更新记录中的 $Name 必须是列表。" }
    return ,$property.Value
}

function Read-AllowedToolUpdates($State) {
    $allowed = Get-OptionalArray $State 'allowedToolUpdates'
    $script:AllowedToolUpdates.Clear()
    foreach ($tool in $allowed) {
        if ($tool -isnot [string] -or $tool -cnotin @('llama', 'ffmpeg', 'e5') -or
            -not $script:AllowedToolUpdates.Add($tool)) {
            throw '更新记录含有无效或重复的工具名称。'
        }
    }
}

function Add-PlanPath($Names, [string] $Relative, [bool] $AllowDirectoryCaseMismatch = $false) {
    $parts = $Relative.Split('/')
    $prefix = ''
    for ($i = 0; $i -lt $parts.Length; $i++) {
        if ($i -gt 0) { $prefix += '/' }
        $prefix += $parts[$i]
        $directory = $i -lt $parts.Length - 1
        $known = ''
        if ($Names.TryGetValue($prefix, [ref] $known)) {
            if (-not $directory -or -not $known.StartsWith('D', [StringComparison]::Ordinal) -or
                (-not $AllowDirectoryCaseMismatch -and $known -cne "D$prefix")) {
                throw "更新计划含有冲突路径：$prefix"
            }
        }
        else {
            if ($directory) { $Names.Add($prefix, "D$prefix") }
            else { $Names.Add($prefix, "F$prefix") }
        }
    }
}

function Read-Plan {
    if ($PlanSha256 -notmatch '\A[0-9a-f]{64}\z') { throw '缺少由蓝匣生成的更新计划校验值。' }
    $bytes = Read-Bytes $script:PendingPath (24 * 1024 * 1024)
    $stream = [IO.MemoryStream]::new($bytes)
    try {
        if ((Get-Digest $stream) -ine $PlanSha256) { throw '暂存的更新计划已变化。' }
    }
    finally { $stream.Dispose() }
    $plan = ConvertFrom-Json -InputObject $script:Utf8.GetString($bytes)
    Assert-State $plan
    Read-AllowedToolUpdates $plan
    $deletions = Get-OptionalArray $plan 'deletions'
    if ($plan.parentPid -lt 0 -or $plan.parentStartUtcTicks -lt 0 -or
        ($plan.parentPid -gt 0 -and $plan.parentStartUtcTicks -eq 0) -or
        $plan.files -isnot [array] -or $plan.files.Count -lt 3 -or $plan.files.Count -gt $script:MaximumFiles -or
        $deletions.Count -gt $script:MaximumDeletions) {
        throw '更新计划中的进程或文件数量无效。'
    }
    $names = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    $required = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $total = 0L
    foreach ($file in $plan.files) {
        if ($file.path -isnot [string]) { throw '更新计划含有无效的文件路径。' }
        Assert-InstallRelative $file.path
        if ($file.size -lt 0 -or $file.size -gt ($script:MaximumBytes - $total) -or
            [string] $file.sha256 -notmatch '\A[0-9a-f]{64}\z') {
            throw '更新计划中的文件大小或 SHA-256 无效。'
        }
        $total += $file.size
        Add-PlanPath $names $file.path
        if ($file.size -gt 0) { [void] $required.Add($file.path) }
    }
    foreach ($file in $script:RequiredFiles) {
        if (-not $required.Contains($file)) { throw "更新计划缺少程序文件：$file" }
    }
    foreach ($relative in $deletions) {
        if ($relative -isnot [string]) { throw '更新计划含有无效的删除路径。' }
        Assert-InstallRemoval $relative
        Add-PlanPath $names $relative $true
    }
    if (($plan.files.path -contains $script:WorkerFiles[0]) -xor ($plan.files.path -contains $script:WorkerFiles[1])) {
        throw '共解辅助程序与来源清单必须成对更新。'
    }
    if (($deletions -contains $script:WorkerFiles[0]) -xor ($deletions -contains $script:WorkerFiles[1])) {
        throw '共解辅助程序与来源清单必须成对删除。'
    }
    $traceCount = @($script:TraceFiles | Where-Object { $plan.files.path -ccontains $_ }).Count
    $traceDeleteCount = @($script:TraceFiles | Where-Object { $deletions -ccontains $_ }).Count
    if ($traceCount -notin 0,3 -or $traceDeleteCount -notin 0,3) {
        throw '共解探针程序与来源清单必须成套更新或删除。'
    }
    $emuCount = @($script:EmuFiles | Where-Object { $plan.files.path -ccontains $_ }).Count
    $emuDeleteCount = @($script:EmuFiles | Where-Object { $deletions -ccontains $_ }).Count
    if (($emuCount -ne 0 -and $emuCount -ne $script:EmuFiles.Length) -or
        ($emuDeleteCount -ne 0 -and $emuDeleteCount -ne $script:EmuFiles.Length)) {
        throw '局部模拟组件、来源清单与全部许可文件必须成套更新或删除。'
    }
    return $plan
}

function Get-TransactionPaths($State) {
    $backup = [IO.Path]::Combine($script:Updates, 'backup', $State.toVersion)
    $deletionBackup = [IO.Path]::Combine($script:Updates, 'backup', $State.updateId)
    return @{
        Backup = $backup
        DeletionBackup = $deletionBackup
        Deleted = [IO.Path]::Combine($deletionBackup, 'deleted')
        Intents = [IO.Path]::Combine($backup, 'intents')
        Incoming = [IO.Path]::Combine($backup, 'incoming')
        Original = [IO.Path]::Combine($backup, 'original')
        Stage = [IO.Path]::Combine($script:Updates, 'staging', $State.toVersion)
        Package = [IO.Path]::Combine($script:Updates, 'staging', "$($State.toVersion)-$($State.packageKind).zip")
    }
}

function Assert-StagedPayload($Paths, $Files, $Deletions) {
    $payload = [IO.Path]::Combine($Paths.Stage, 'payload')
    Assert-Kind $payload 'directory'
    foreach ($file in $Files) {
        $source = Get-InstallPath $payload $file.path
        $target = Get-InstallPath $script:Root $file.path
        Assert-Kind $target 'file' $true
        if (-not (Test-FileData $source $file.size $file.sha256)) {
            throw "暂存文件 SHA-256 校验失败：$($file.path)"
        }
    }
    foreach ($relative in $Deletions) {
        Assert-Kind (Get-InstallPath $script:Root $relative) 'file' $true
    }
}

function Copy-Durable([string] $Source, [string] $Destination) {
    Assert-Kind $Source 'file'
    Assert-Kind $Destination 'file' $true
    $inputStream = [IO.File]::Open($Source, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $ownsDestination = $false
    $finished = $false
    try {
        $outputStream = [IO.FileStream]::new($Destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite,
            [IO.FileShare]::None, 131072, [IO.FileOptions]::WriteThrough)
        $ownsDestination = $true
        try {
            $inputStream.CopyTo($outputStream, 131072)
            $outputStream.Flush($true)
            $outputStream.Position = 0
            $data = @{ Size = $outputStream.Length; Sha256 = Get-Digest $outputStream }
        }
        finally { $outputStream.Dispose() }
        $finished = $true
        return $data
    }
    finally {
        $inputStream.Dispose()
        if ($ownsDestination -and -not $finished) { [IO.File]::Delete($Destination) }
    }
}

function Test-FileData([string] $Path, [long] $Size, [string] $Sha256) {
    Assert-Kind $Path 'file'
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try { return $stream.Length -eq $Size -and (Get-Digest $stream) -ieq $Sha256 }
    finally { $stream.Dispose() }
}

function New-IntentId {
    $script:NextIntentId++
    return $script:NextIntentId.ToString('D8', [Globalization.CultureInfo]::InvariantCulture)
}

function Save-Intent($Paths, [string] $Id, $Record) {
    Write-Json ([IO.Path]::Combine($Paths.Intents, "$Id.json")) $Record
}

function Ensure-InstallDirectories($Paths, [string] $Relative) {
    $parts = $Relative.Split('/')
    $prefix = ''
    for ($i = 0; $i -lt $parts.Length - 1; $i++) {
        if ($i -gt 0) { $prefix += '/' }
        $prefix += $parts[$i]
        $target = Get-InstallPath $script:Root $prefix $true
        $kind = Get-PlainKind $target
        if ($kind -eq 'directory') { continue }
        if ($kind -ne 'missing') { throw "文件阻挡了更新目录：$target" }
        $id = New-IntentId
        $incoming = [IO.Path]::Combine($Paths.Incoming, $id)
        Assert-Kind $incoming 'directory' $true
        [void] [IO.Directory]::CreateDirectory($incoming)
        Save-Intent $Paths $id ([ordered] @{ kind = 'directory'; path = $prefix })
        Assert-Kind $target 'directory' $true
        [IO.Directory]::Move($incoming, $target)
    }
}

function Install-File($Paths, $File) {
    $payload = [IO.Path]::Combine($Paths.Stage, 'payload')
    $source = Get-InstallPath $payload $File.path
    $target = Get-InstallPath $script:Root $File.path
    $id = New-IntentId
    $incoming = [IO.Path]::Combine($Paths.Incoming, $id)
    $displaced = [IO.Path]::Combine($Paths.Incoming, "$id.old")
    $backup = [IO.Path]::Combine($Paths.Original, $id)
    $newData = Invoke-Retry { Copy-Durable $source $incoming }
    if ($newData.Size -ne $File.size -or $newData.Sha256 -ine $File.sha256) {
        throw "暂存文件 SHA-256 校验失败：$($File.path)"
    }
    $kind = Get-PlainKind $target
    if ($kind -eq 'directory') { throw "目录阻挡了更新文件：$target" }
    $existed = $kind -eq 'file'
    $record = [ordered] @{ kind = 'file'; path = $File.path; existed = $existed; size = $File.size; sha256 = $File.sha256 }
    if ($existed) {
        $oldData = Invoke-Retry { Copy-Durable $target $backup }
        $record.oldSize = $oldData.Size
        $record.oldSha256 = $oldData.Sha256
    }
    Save-Intent $Paths $id $record
    if ($existed) {
        # ReplaceFile checkpoints the displaced name as well. If it fails after
        # moving the old file, this name signals that rollback must restore it.
        Invoke-Retry {
            Assert-Kind $incoming 'file'
            Assert-Kind $target 'file'
            Assert-Kind $displaced 'file' $true
            if ([IO.File]::Exists($displaced)) { throw "文件替换曾中断：$target" }
            [IO.File]::Replace($incoming, $target, $displaced)
        }
        [IO.File]::Delete($displaced)
    }
    else {
        Invoke-Retry {
            Assert-Kind $incoming 'file'
            Assert-Kind $target 'file' $true
            [IO.File]::Move($incoming, $target)
        }
    }
}

function Ensure-PlainParent([string] $Path) {
    $parent = [IO.Path]::GetDirectoryName($Path)
    Assert-Kind $parent 'directory' $true
    [void] [IO.Directory]::CreateDirectory($parent)
    Assert-Kind $parent 'directory'
}

function Remove-EmptyManagedParents([string] $Relative) {
    if ($Relative.Split('/')[0] -inotin $script:ManagedFolders) { return }
    $end = $Relative.LastIndexOf('/')
    while ($end -ge 0) {
        $Relative = $Relative.Substring(0, $end)
        $end = $Relative.LastIndexOf('/')
        if ($end -lt 0) { return }
        $directory = Get-InstallPath $script:Root $Relative $true
        $empty = Invoke-Retry {
            $kind = Get-PlainKind $directory
            if ($kind -eq 'missing') { return $true }
            if ($kind -ne 'directory' -or [IO.Directory]::GetFileSystemEntries($directory).Length -ne 0) { return $false }
            Assert-Kind $directory 'directory'
            [IO.Directory]::Delete($directory, $false)
            return $true
        }
        if (-not $empty) { return }
    }
}

function Remove-InstallFile($Paths, [string] $Relative) {
    Assert-InstallRemoval $Relative
    $target = Get-InstallPath $script:Root $Relative
    Assert-Kind $target 'file' $true
    if (-not [IO.File]::Exists($target)) { return }

    $id = New-IntentId
    $backup = Get-InstallPath $Paths.Deleted $Relative
    $displaced = [IO.Path]::Combine($Paths.Incoming, "$id.deleted")
    $record = [ordered] @{ kind = 'delete'; path = $Relative }
    Save-Intent $Paths $id $record

    Ensure-PlainParent $backup
    $oldData = Invoke-Retry { Copy-Durable $target $backup }
    $record.oldSize = $oldData.Size
    $record.oldSha256 = $oldData.Sha256
    Save-Intent $Paths $id $record

    # Detach the original on the same volume. Check the detached bytes as well
    # so a write to the target between the hash and the move cannot be lost.
    Invoke-Retry {
        if (-not (Test-FileData $target $record.oldSize $record.oldSha256)) {
            throw "待删除文件在备份后已更改：$target"
        }
        Assert-Kind $displaced 'file' $true
        [IO.File]::Move($target, $displaced)
    }
    $record.detached = $true
    Save-Intent $Paths $id $record
    Invoke-Retry {
        if (-not (Test-FileData $displaced $record.oldSize $record.oldSha256)) {
            throw "待删除文件在备份后已更改：$target"
        }
        [IO.File]::Delete($displaced)
    }
    Remove-EmptyManagedParents $Relative
}

function Restore-DeletedFile($Paths, [string] $Id, $Record) {
    Assert-InstallRemoval $Record.path
    $target = Get-InstallPath $script:Root $Record.path
    $displaced = [IO.Path]::Combine($Paths.Incoming, "$Id.deleted")
    $size = $Record.PSObject.Properties['oldSize']
    $digest = $Record.PSObject.Properties['oldSha256']
    $detached = $Record.PSObject.Properties['detached']
    if ($null -eq $size -and $null -eq $digest -and $null -eq $detached) {
        # Only intent was recorded. No file could have been detached yet.
        return
    }
    if ($null -eq $size -or $null -eq $digest -or
        ($size.Value -isnot [int] -and $size.Value -isnot [long]) -or $size.Value -lt 0 -or
        $digest.Value -isnot [string] -or $digest.Value -notmatch '\A[0-9a-f]{64}\z' -or
        ($null -ne $detached -and ($detached.Value -isnot [bool] -or -not $detached.Value))) {
        throw '删除回滚记录缺少有效的原文件校验值。'
    }
    Assert-Kind $target 'file' $true
    Assert-Kind $displaced 'file' $true
    $hasDisplaced = [IO.File]::Exists($displaced)
    if ([IO.File]::Exists($target)) {
        # A snapshot alone does not mean the installer changed the target.
        if (-not $hasDisplaced -and $null -eq $detached) { return }
        if (-not (Test-FileData $target $size.Value $digest.Value) -or
            ($hasDisplaced -and -not (Test-FileData $displaced $size.Value $digest.Value))) {
            throw "回滚保留了已被其他进程更改的文件：$target"
        }
        return
    }
    if ($hasDisplaced) {
        $matchesBackup = Test-FileData $displaced $size.Value $digest.Value
        Ensure-PlainParent $target
        Assert-Kind $target 'file' $true
        [IO.File]::Move($displaced, $target)
        if (-not $matchesBackup) { throw "回滚保留了已被其他进程更改的文件：$target" }
        return
    }
    if ($null -eq $detached) { throw "回滚无法确认文件由更新删除：$target" }

    $backup = Get-InstallPath $Paths.Deleted $Record.path
    $restore = [IO.Path]::Combine($Paths.Incoming, "$Id.restore")
    Assert-Kind $restore 'file' $true
    [IO.File]::Delete($restore)
    $restoreData = Copy-Durable $backup $restore
    if ($restoreData.Size -ne $size.Value -or $restoreData.Sha256 -ine $digest.Value) {
        throw "删除备份文件的 SHA-256 不匹配：$target"
    }
    Ensure-PlainParent $target
    Assert-Kind $target 'file' $true
    Assert-Kind $restore 'file'
    [IO.File]::Move($restore, $target)
}

function Restore-Intent($Paths, [string] $Id, $Record) {
    if ($Record.path -isnot [string]) { throw '回滚记录含有无效的文件路径。' }
    if ($Record.kind -ceq 'delete') {
        Restore-DeletedFile $Paths $Id $Record
        return
    }
    $isDirectory = $Record.kind -ceq 'directory'
    $target = Get-InstallPath $script:Root $Record.path $isDirectory
    $incoming = [IO.Path]::Combine($Paths.Incoming, $Id)
    $displaced = [IO.Path]::Combine($Paths.Incoming, "$Id.old")
    if ($isDirectory) {
        Assert-Kind $incoming 'directory' $true
        if ([IO.Directory]::Exists($incoming)) { return }
        if ((Get-PlainKind $target) -eq 'directory') { [IO.Directory]::Delete($target, $false) }
        return
    }
    if ($Record.kind -cne 'file' -or $Record.existed -isnot [bool] -or $Record.size -lt 0 -or
        [string] $Record.sha256 -notmatch '\A[0-9a-f]{64}\z') {
        throw '回滚记录格式不受支持。'
    }
    Assert-Kind $incoming 'file' $true
    Assert-Kind $displaced 'file' $true
    if ([IO.File]::Exists($incoming) -and -not [IO.File]::Exists($displaced)) { return }
    Assert-Kind $target 'file' $true
    if (-not $Record.existed) {
        if ([IO.File]::Exists($target)) {
            if (-not (Test-FileData $target $Record.size $Record.sha256)) {
                throw "回滚保留了已被其他进程更改的文件：$target"
            }
            [IO.File]::Delete($target)
        }
        return
    }
    if ($Record.oldSize -lt 0 -or [string] $Record.oldSha256 -notmatch '\A[0-9a-f]{64}\z') {
        throw '回滚记录缺少有效的原文件校验值。'
    }
    $backup = [IO.Path]::Combine($Paths.Original, $Id)
    Assert-Kind $backup 'file' $true
    if (-not [IO.File]::Exists($backup)) {
        if (Test-FileData $target $Record.oldSize $Record.oldSha256) { return }
        throw "找不到回滚所需的原文件：$target"
    }
    if (-not (Test-FileData $backup $Record.oldSize $Record.oldSha256)) {
        throw "备份文件的 SHA-256 不匹配：$target"
    }
    if ([IO.File]::Exists($target)) {
        [IO.File]::Replace($backup, $target, [NullString]::Value)
    }
    else {
        [IO.File]::Move($backup, $target)
    }
}

function Restore-Changes($Paths) {
    Assert-Kind $Paths.Intents 'directory'
    $errors = [Collections.Generic.List[string]]::new()
    $records = @([IO.Directory]::GetFileSystemEntries($Paths.Intents) | Sort-Object -Descending)
    foreach ($path in $records) {
        $name = [IO.Path]::GetFileName($path)
        if ($name -cmatch '\A\.atomic-[0-9a-f]{32}\.tmp\z') { continue }
        try {
            if ($name -cnotmatch '\A([0-9]{8})\.json\z') { throw "无法识别的回滚记录：$name" }
            $id = $Matches[1]
            $record = Read-Json $path
            Invoke-Retry { Restore-Intent $Paths $id $record }
        }
        catch { $errors.Add($_.Exception.GetBaseException().Message) }
    }
    if ($errors.Count -gt 0) { throw ($errors -join ' / ') }
}

function Write-Result($State, [bool] $Success, [bool] $RolledBack, [string] $Message, [bool] $RecoveryFailed = $false) {
    $result = [ordered] @{
        updateId = $null
        success = $Success
        rolledBack = $RolledBack
        fromVersion = ''
        toVersion = ''
        appliedFileCount = 0
        message = $Message.Substring(0, [Math]::Min($Message.Length, 4096))
        recoveryFailed = $RecoveryFailed
    }
    if ($null -ne $State) {
        $result.updateId = $State.updateId
        $result.fromVersion = $State.fromVersion
        $result.toVersion = $State.toVersion
        if ($Success) { $result.appliedFileCount = $State.appliedFileCount }
    }
    Write-Json $script:ResultPath $result
}

function Complete-Transaction($State, $Paths) {
    Write-Result $State $State.committed $State.rolledBack $State.message
    try {
        Remove-UpdateTree $Paths.Stage
        Remove-UpdateTree $Paths.Backup
        if ($null -ne $State.PSObject.Properties['hasDeletions'] -and $State.hasDeletions) {
            Remove-UpdateTree $Paths.DeletionBackup
        }
        if ($State.committed -and (Get-PlainKind $Paths.Package) -eq 'file') { [IO.File]::Delete($Paths.Package) }
        if ((Get-PlainKind $script:PendingPath) -eq 'file') { [IO.File]::Delete($script:PendingPath) }
        Assert-Kind $script:TransactionPath 'file'
        [IO.File]::Delete($script:TransactionPath)
    }
    catch {
        $reason = $_.Exception.GetBaseException().Message
        Write-Result $State $State.committed $State.rolledBack "$($State.message)更新暂存文件仍待清理。$reason" $true
        [Console]::Error.WriteLine($reason)
        return $false
    }
    return $true
}

function Undo-Transaction($State, $Paths, [string] $Reason) {
    Restore-Changes $Paths
    $State.rolledBack = $true
    $State.message = "安装失败，已恢复原文件。$Reason"
    Write-Json $script:TransactionPath $State
}

$lock = $null
$exitCode = 0
$relaunch = $false
try {
    Assert-Kind $script:Updates 'directory'
    $lockPath = [IO.Path]::Combine($script:Updates, 'update.lock')
    Assert-Kind $lockPath 'file' $true
    $lock = Invoke-Retry { [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
    if ((Get-PlainKind $script:TransactionPath) -eq 'file') {
        $state = $null
        try {
            $journal = Read-Json $script:TransactionPath
            Assert-State $journal
            if ($journal.committed -isnot [bool] -or $journal.rolledBack -isnot [bool] -or
                ($journal.committed -and $journal.rolledBack) -or
                ($null -ne $journal.PSObject.Properties['hasDeletions'] -and $journal.hasDeletions -isnot [bool]) -or
                $journal.appliedFileCount -lt 0 -or $journal.appliedFileCount -gt $script:MaximumFiles) {
                throw '更新事务的状态字段无效。'
            }
            Read-AllowedToolUpdates $journal
            $state = $journal
            Wait-ForApplication $RecoveryParentPid $RecoveryParentStartUtcTicks
            $paths = Get-TransactionPaths $state
            if (-not $state.committed -and -not $state.rolledBack) {
                Undo-Transaction $state $paths '上次安装中断。'
            }
        }
        catch {
            $reason = $_.Exception.GetBaseException().Message
            Write-Result $state $false $false "更新需要恢复，已保留事务记录。$reason" $true
            throw
        }
        if (-not (Complete-Transaction $state $paths)) { $exitCode = 1 }
        $relaunch = $true
    }
    elseif (-not $RecoverOnly) {
        $plan = Read-Plan
        $deletions = Get-OptionalArray $plan 'deletions'
        if ($WaitForApproval) {
            [Console]::Out.WriteLine('BLUEBOX_UPDATE_READY')
            [Console]::Out.Flush()
            if ([Console]::ReadLine() -cne 'BLUEBOX_UPDATE_APPLY') {
                throw '蓝匣未确认安装，更新已取消。'
            }
        }
        $state = [pscustomobject] @{
            schemaVersion = 1
            updateId = $plan.updateId
            fromVersion = $plan.fromVersion
            toVersion = $plan.toVersion
            packageKind = $plan.packageKind
            allowedToolUpdates = Get-OptionalArray $plan 'allowedToolUpdates'
            hasDeletions = $deletions.Count -gt 0
            committed = $false
            rolledBack = $false
            appliedFileCount = 0
            message = ''
        }
        $paths = Get-TransactionPaths $state
        $started = $false
        $applicationExited = $false
        try {
            Wait-ForApplication $plan.parentPid $plan.parentStartUtcTicks
            $applicationExited = $true
            Assert-StagedPayload $paths $plan.files $deletions
            if ($state.hasDeletions -and (Get-PlainKind $paths.DeletionBackup) -ne 'missing') {
                throw '本次更新的删除备份目录已存在。'
            }
            Remove-UpdateTree $paths.Backup
            foreach ($directory in @($paths.Intents, $paths.Incoming, $paths.Original)) {
                Assert-Kind $directory 'directory' $true
                [void] [IO.Directory]::CreateDirectory($directory)
            }
            Write-Json $script:TransactionPath $state
            $started = $true
            foreach ($file in $plan.files) {
                Ensure-InstallDirectories $paths $file.path
                Install-File $paths $file
                $state.appliedFileCount++
            }
            foreach ($relative in $deletions) {
                Remove-InstallFile $paths $relative
            }
            $state.message = '更新已成功安装。'
            $state.committed = $true
            try { Write-Json $script:TransactionPath $state }
            catch { $state.committed = $false; throw }
        }
        catch {
            $reason = $_.Exception.GetBaseException().Message
            $exitCode = 1
            [Console]::Error.WriteLine($reason)
            if ($started) {
                try {
                    Undo-Transaction $state $paths $reason
                }
                catch {
                    $rollbackReason = $_.Exception.GetBaseException().Message
                    Write-Result $state $false $false "更新需要恢复，已保留事务记录。$reason / $rollbackReason" $true
                    throw
                }
            }
            else {
                Write-Result $state $false $false "未能开始安装更新。$reason"
                Assert-Kind $script:PendingPath 'file'
                [IO.File]::Delete($script:PendingPath)
                $relaunch = $applicationExited
            }
        }
        if ($started) {
            if (-not (Complete-Transaction $state $paths)) { $exitCode = 1 }
            $relaunch = $true
        }
    }
}
catch {
    [Console]::Error.WriteLine($_.Exception.GetBaseException().Message)
    $exitCode = 1
}
finally { if ($null -ne $lock) { $lock.Dispose() } }

if ($relaunch -and -not $NoRelaunch) {
    try {
        $launchPath = [IO.Path]::Combine($script:Root, 'BlueBox.exe')
        Assert-Kind $launchPath 'file'
        $start = [Diagnostics.ProcessStartInfo]::new($launchPath)
        $start.WorkingDirectory = $script:Root
        $start.UseShellExecute = $false
        $launched = [Diagnostics.Process]::Start($start)
        if ($null -ne $launched) { $launched.Dispose() }
    }
    catch {
        [Console]::Error.WriteLine($_.Exception.GetBaseException().Message)
        $exitCode = 1
    }
}
exit $exitCode
