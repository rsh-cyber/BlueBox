[CmdletBinding()]
param(
    [string[]]$SearchRoot = @(),
    [string[]]$PayloadPath = @(),
    [Parameter(Mandatory)][string]$ReportPath,
    [switch]$Apply
)

$ErrorActionPreference = 'Stop'
$workspace = (Resolve-Path -LiteralPath 'D:\gal解包').ProviderPath.TrimEnd('\')
$comparison = [StringComparison]::OrdinalIgnoreCase
$approvedRoots = @(
    '02_分析记录', '03_解包结果', '06_测试软件输出',
    '05_独立产品\蓝匣\artifacts'
) | ForEach-Object { Join-Path $workspace $_ }

$payloadFolders = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
@('资源', '原始资源', '文本', '散装剧本', '散装视频', '合成立绘', '图像转换', '音频转换',
  '视频转换', '脚本解码', '汉化层_未解码', 'PNG', 'MP4', 'WAV', '保留小样本') | ForEach-Object { [void]$payloadFolders.Add($_) }
$excluded = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
@('构造输入', '输入', '留出输入', '开发输入', '小型核验输入', '原件', '源游戏', '源文件',
  '凭据', '文件夹', '混合封包', 'weights', 'runtime', 'setup-cache', '.git', 'site-packages') |
    ForEach-Object { [void]$excluded.Add($_) }

function Test-SameOrDescendant([string]$candidate, [string]$base) {
    $candidate.Equals($base, $comparison) -or $candidate.StartsWith($base.TrimEnd('\') + '\', $comparison)
}

function Get-ApprovedPath([string]$path) {
    $full = (Resolve-Path -LiteralPath $path -ErrorAction Stop).ProviderPath.TrimEnd('\')
    $approved = $false
    foreach ($base in $approvedRoots) {
        if (Test-SameOrDescendant $full $base) { $approved = $true; break }
    }
    if (!$approved) { throw "路径不属于蓝匣验收、分析或导出目录 $full" }
    $current = Get-Item -LiteralPath $full -Force
    while (!$current.FullName.Equals($workspace, $comparison)) {
        if ($current.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "路径包含重解析点 $($current.FullName)"
        }
        if ($current -is [IO.DirectoryInfo]) { $current = $current.Parent }
        else { $current = $current.Directory }
        if (!$current) { throw "路径不属于工作区 $full" }
    }
    return $full
}

function Find-ProjectFolders([string]$start) {
    $stack = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $stack.Push([IO.DirectoryInfo]::new($start))
    while ($stack.Count) {
        $folder = $stack.Pop()
        $marker = [IO.Path]::Combine($folder.FullName, 'bluebox.project.json')
        if ([IO.File]::Exists($marker) -and !([IO.File]::GetAttributes($marker) -band [IO.FileAttributes]::ReparsePoint)) {
            $folder
            continue
        }
        foreach ($child in $folder.EnumerateDirectories()) {
            if (!($child.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
                !$excluded.Contains($child.Name) -and $child.Name -notmatch '验收输入$|复验输入$|素材原件$' -and
                !$payloadFolders.Contains($child.Name) -and $child.Name -notin @('整理结果','诊断')) {
                $stack.Push($child)
            }
        }
    }
}

function Get-ProjectPayloads([IO.DirectoryInfo]$project) {
    foreach ($item in $project.EnumerateDirectories()) {
        if ($item.Name -eq '合成立绘' -and !($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            foreach ($child in $item.EnumerateFileSystemInfos()) {
                if ($child.Name -notin @('合成报告.json','合成报告.恢复.json')) { $child }
            }
        }
        elseif ($payloadFolders.Contains($item.Name)) { $item }
        elseif ($item.Name -eq '整理结果' -and !($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            foreach ($child in $item.EnumerateFileSystemInfos()) {
                if (($child -is [IO.DirectoryInfo] -and $child.Name -notin @('诊断','报告','验收报告')) -or
                    ($child -is [IO.FileInfo] -and
                       ($child.Extension -in @('.srt','.ass','.vtt','.wav','.ogg','.mp4','.png','.jpg','.bmp') -or
                       ($child.Extension -in @('.tsv','.txt','.csv','.html') -and
                        $child.BaseName -match '^(?:剧情|台词|文案|原文|译文|汉化文本|语音字幕)')))) { $child }
            }
        }
        elseif ($item.Name -eq '诊断' -and !($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            $hist = [IO.DirectoryInfo]::new([IO.Path]::Combine($item.FullName,'整理视图历史'))
            if ($hist.Exists) { $hist }
        }
    }
}

function Clear-VerifiedPayload(
    [IO.FileSystemInfo]$item,
    [string]$scope,
    [System.Collections.IDictionary]$stats
) {
    $full = [IO.Path]::GetFullPath($item.FullName)
    try {
        if ($full.Equals($scope,$comparison) -or !$full.StartsWith($scope+'\',$comparison)) {
            throw '导出目录超出已确认的范围'
        }
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '导出路径包含重解析点' }
        [long]$count = 0
        [long]$bytes = 0
        if ($item -is [IO.DirectoryInfo]) {
            $stack = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
            $stack.Push($item)
            while ($stack.Count) {
                foreach ($entry in ($stack.Pop()).EnumerateFileSystemInfos()) {
                    if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                        throw "导出目录里有重解析点 $($entry.FullName)"
                    }
                    if ($entry -is [IO.DirectoryInfo]) { $stack.Push($entry) }
                    else {
                        if ($entry.Name -in @('合成报告.json','合成报告.恢复.json','整理报告.json','运行结果.json','窗口验收.json')) {
                            throw "导出范围内出现报告，须改为逐项清理 $($entry.FullName)"
                        }
                        $count++; $bytes += $entry.Length
                    }
                }
            }
            if ($Apply) { [IO.Directory]::Delete($full, $true) }
        } else {
            $count = 1
            $bytes = $item.Length
            if ($Apply) { [IO.File]::Delete($full) }
        }
        if ($Apply -and ([IO.Directory]::Exists($full) -or [IO.File]::Exists($full))) {
            throw '导出路径仍存在'
        }
        $stats.Targets++
        $stats.Files += $count
        $stats.LogicalBytes += $bytes
    } catch {
        $stats.ErrorCount++
        if ($issues.Count -lt 1000) { $issues.Add([ordered]@{ Path=$full; Reason=$_.Exception.Message }) }
    }
}

$reportFolder = Get-ApprovedPath (Split-Path -LiteralPath $ReportPath)
if (Test-Path -LiteralPath $ReportPath) { [void](Get-ApprovedPath $ReportPath) }
$reportFile = Join-Path $reportFolder ([IO.Path]::GetFileName($ReportPath))
$reports = [Collections.Generic.List[object]]::new()
$issues = [Collections.Generic.List[object]]::new()
$visited = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$before = [long](Get-PSDrive -Name D).Free

foreach ($root in $SearchRoot) {
    if (!(Test-Path -LiteralPath $root -PathType Container)) { continue }
    $safeRoot = Get-ApprovedPath $root
    $stats = [ordered]@{ Scope=$safeRoot; Projects=0; Targets=0; Files=0L; LogicalBytes=0L; ErrorCount=0 }
    try {
        foreach ($project in (Find-ProjectFolders $safeRoot)) {
            if (!$visited.Add($project.FullName)) { continue }
            $stats.Projects++
            foreach ($payload in (Get-ProjectPayloads $project)) {
                Clear-VerifiedPayload $payload $project.FullName $stats
            }
        }
    } catch {
        $stats.ErrorCount++
        $issues.Add([ordered]@{ Path=$safeRoot; Reason=$_.Exception.Message })
    }
    $reports.Add($stats)
    $stats | ConvertTo-Json -Compress
}
foreach ($path in $PayloadPath) {
    if (!(Test-Path -LiteralPath $path)) { continue }
    $candidate = Get-ApprovedPath $path
    if ($approvedRoots -contains $candidate) { throw "不能清理整个分区 $candidate" }
    if (Test-SameOrDescendant $reportFile $candidate) { throw '显式清理范围包含报告' }
    $stats = [ordered]@{ Scope=$candidate; Projects=0; Targets=0; Files=0L; LogicalBytes=0L; ErrorCount=0 }
    $item = Get-Item -LiteralPath $candidate -Force
    $parent = if ($item -is [IO.DirectoryInfo]) { $item.Parent.FullName } else { $item.DirectoryName }
    Clear-VerifiedPayload $item $parent $stats
    $reports.Add($stats)
    $stats | ConvertTo-Json -Compress
}

$report = [ordered]@{
    CheckedAt=(Get-Date).ToString('o')
    Applied=[bool]$Apply
    ProjectCount=[long](($reports | ForEach-Object { $_.Projects } | Measure-Object -Sum).Sum)
    TargetCount=[long](($reports | ForEach-Object { $_.Targets } | Measure-Object -Sum).Sum)
    Files=[long](($reports | ForEach-Object { $_.Files } | Measure-Object -Sum).Sum)
    LogicalBytes=[long](($reports | ForEach-Object { $_.LogicalBytes } | Measure-Object -Sum).Sum)
    ErrorCount=[long](($reports | ForEach-Object { $_.ErrorCount } | Measure-Object -Sum).Sum)
    FreeBeforeBytes=$before
    FreeAfterBytes=[long](Get-PSDrive -Name D).Free
    Scopes=@($reports.ToArray())
    Issues=@($issues.ToArray())
}
$report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $reportFile -Encoding utf8
[pscustomobject]$report | Select-Object Applied,ProjectCount,TargetCount,Files,LogicalBytes,FreeBeforeBytes,FreeAfterBytes,ErrorCount |
    ConvertTo-Json -Compress
