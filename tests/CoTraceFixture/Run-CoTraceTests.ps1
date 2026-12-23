[CmdletBinding()]
param([string]$OutputDir, [switch]$ShowEvents)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (!$OutputDir) { $OutputDir = Join-Path $repo 'artifacts/co-trace' }
$bin = (Resolve-Path -LiteralPath $OutputDir).ProviderPath
$work = Join-Path $repo 'artifacts/co-trace'
$nonce = [Guid]::NewGuid().ToString('N')
$profile = "BlueBox.CoTrace.Test.$nonce"
$step = Join-Path $work "test-$nonce"
$sample = Join-Path $step 'sample'
$oldTemp,$oldTmp = $env:TEMP,$env:TMP
$oldInputEncoding = [Console]::InputEncoding
$utf8 = [Text.UTF8Encoding]::new($false,$true)
[Console]::InputEncoding = $utf8
$arches = @('x86','x64')
$passed = 0
$failed = 0
$registered = $false
$created = $false
$normal = @{}
$allRuns = [Collections.Generic.List[object]]::new()

function Assert-Trace([bool]$Ok, [string]$Message) {
    if (!$Ok) { throw $Message }
}
function Test-Group([int]$Number, [string]$Name, [scriptblock]$Body) {
    try {
        & $Body
        $script:passed++
        Write-Host "PASS $Number $Name"
    } catch {
        $script:failed++
        Write-Host "FAIL $Number $Name -- $($_.Exception.Message) line $($_.InvocationInfo.ScriptLineNumber)"
    }
}
function Assert-Privacy([string]$Line) {
    Assert-Trace ($Line -notmatch '[A-Za-z]:[\\/]' -and $Line -notmatch [regex]::Escape($sample) -and
        $Line -notmatch [regex]::Escape([Environment]::UserName) -and $Line -notmatch '\\Device\\|\\Users\\') 'private output'
}
function Assert-NoFixture {
    $active = @(Get-Process -Name 'CoTraceFixture.x86','CoTraceFixture.x64' -ErrorAction SilentlyContinue)
    Assert-Trace ($active.Count -eq 0) 'unexpected living fixture'
}
function Invoke-Trace([string]$Arch, [string]$Mode='normal', [hashtable]$Overrides=@{}, [string]$Mutation='') {
    [IO.File]::WriteAllText("$sample\mode.txt",$Mode,$utf8)
    $request = [ordered]@{
        targetExe = "$sample\CoTraceFixture.$Arch.exe"
        sampleRoot = $sample
        appContainerSid = $sid.Value
        timeoutMs = 6000
        memoryLimitMb = 512
        maxEvents = 4096
    }
    if ($Overrides.Contains('scratchRoot')) {
        $request = [ordered]@{
            targetExe = $request.targetExe
            sampleRoot = $request.sampleRoot
            scratchRoot = $Overrides['scratchRoot']
            appContainerSid = $request.appContainerSid
            timeoutMs = $request.timeoutMs
            memoryLimitMb = $request.memoryLimitMb
            maxEvents = $request.maxEvents
        }
    }
    foreach ($item in $Overrides.GetEnumerator()) { $request[$item.Key] = $item.Value }
    $json = $request | ConvertTo-Json -Compress
    switch ($Mutation) {
        'duplicate' { $json = $json.TrimEnd('}') + ',"maxEvents":256}' }
        'unknown' { $json = $json.TrimEnd('}') + ',"extra":true}' }
        'oversize' { $json = (' ' * 8192) + $json }
        'controls' { $json = $json.Replace('.exe','\u0000.exe') }
        'nested' { $json = $json.Replace('4096','{}') }
    }
    $p = [Diagnostics.Process]::new()
    $p.StartInfo.FileName = Join-Path $bin "BlueBox.CoTrace.$Arch.exe"
    $p.StartInfo.UseShellExecute = $false
    $p.StartInfo.CreateNoWindow = $true
    $p.StartInfo.RedirectStandardInput = $true
    $p.StartInfo.RedirectStandardOutput = $true
    $p.StartInfo.RedirectStandardError = $true
    $p.StartInfo.StandardOutputEncoding = $utf8
    $p.StartInfo.EnvironmentVariables['BLUEBOX_TEST_SECRET'] = 'must-not-inherit'
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        Assert-Trace ($p.Start()) 'tracer did not start'
        $outTask = $p.StandardOutput.ReadToEndAsync()
        $errTask = $p.StandardError.ReadToEndAsync()
        $bytes = $utf8.GetBytes($json + [char]10)
        $p.StandardInput.BaseStream.Write($bytes,0,$bytes.Length)
        $p.StandardInput.BaseStream.Flush()
        $p.StandardInput.BaseStream.Close()
        if (!$p.WaitForExit([Math]::Max(10000, [int]$request.timeoutMs + 2000))) {
            $p.Kill()
            $p.WaitForExit()
            throw 'host deadline'
        }
        $clock.Stop()
        $raw = $outTask.GetAwaiter().GetResult()
        Assert-Trace ($errTask.GetAwaiter().GetResult().Length -eq 0) 'unexpected stderr'
        $rc = $p.ExitCode
    } finally { $p.Dispose() }
    Assert-Trace ($raw.EndsWith([string][char]10)) 'missing newline or empty stdout'
    $lines = $raw.TrimEnd([char]10).Split([char]10)
    $items = @(foreach ($line in $lines) {
        Assert-Privacy $line
        Assert-Trace (($utf8.GetByteCount($line)+1) -le 2048) 'event too long'
        if ($ShowEvents) { Write-Host $line }
        $record = ConvertFrom-Json -InputObject $line
        Assert-Trace ($record.type -in 'module','open','missing','read','exception','summary') 'unknown type'
        if ($record.type -in 'open','missing','read') {
            Assert-Trace ($record.relPath -notmatch '(^/|\\|:|\.\.|[\x00-\x1f])') 'unsafe relative path'
        }
        $record
    })
    $summary = $items[-1]
    Assert-Trace ($summary.type -eq 'summary' -and @($items | Where-Object type -eq summary).Count -eq 1 -and
        $summary.events -eq ($items.Count-1) -and $summary.events -le $request.maxEvents) 'invalid summary'
    Assert-Trace ($summary.stopReason -in 'exited','timeout','max-events','exception','error') 'invalid stop reason'
    $run = [pscustomobject]@{Arch=$Arch; Raw=$raw; Items=$items; Summary=$summary; ReturnCode=$rc; Ms=$clock.ElapsedMilliseconds}
    $allRuns.Add($run)
    Assert-NoFixture
    return $run
}
function Assert-Exited($Run) {
    $s = $Run.Summary
    Assert-Trace ($Run.ReturnCode -eq 0 -and $s.ok -and $s.code -eq 'ok' -and $s.stopReason -eq 'exited' -and
        $s.exitCode -eq 0 -and !$s.truncated) "$($Run.Arch) $($s.code) stop=$($s.stopReason) child=$($s.exitCode) events=$($s.events)"
}
function Assert-Denied($Run, [string]$Code='invalid-request') {
    $s = $Run.Summary
    Assert-Trace ($Run.ReturnCode -eq 3 -and !$s.ok -and $s.code -eq $Code -and $s.stopReason -eq 'error' -and
        $s.events -eq 0) "$($Run.Arch) expected $Code got $($s.code)"
}
function Assert-Normal([string]$Arch) {
    $run = Invoke-Trace $Arch
    $normal[$Arch] = $run
    Assert-Exited $run
    $exe = "CoTraceFixture.$Arch.exe"
    $items = $run.Items
    Assert-Trace (@($items | Where-Object { $_.type -eq 'module' -and $_.name -eq $exe -and !$_.isSystem -and $_.size -gt 0 }).Count -eq 1) 'EXE module'
    Assert-Trace (@($items | Where-Object { $_.type -eq 'module' -and $_.name -eq 'ntdll.dll' -and $_.isSystem }).Count -eq 1) 'NTDLL module'
    Assert-Trace (@($items | Where-Object { $_.type -eq 'module' -and $_.name -eq "fixture_module.$Arch.dll" -and
        !$_.isSystem -and $_.size -gt 0 }).Count -eq 1) 'sample-local DLL module'
    foreach ($file in 'sample.pak','mapped.pak') {
        Assert-Trace (@($items | Where-Object { $_.type -eq 'open' -and $_.relPath -eq $file -and $_.status -eq 0 -and
            $_.handle -match '^0x[0-9A-F]+$' }).Count -eq 1) "open $file"
    }
    $reads = @($items | Where-Object { $_.type -eq 'read' -and $_.relPath -eq 'sample.pak' -and $_.mode -eq 'file' })
    $actual = ($reads | ForEach-Object { "$($_.offset)/$($_.length)" }) -join ','
    Assert-Trace ($actual -ceq '0/64,7936/128,8064/128,512/128,1024/192') "read offsets [$actual]"
    Assert-Trace (@($items | Where-Object { $_.type -eq 'read' -and $_.relPath -eq 'mapped.pak' -and $_.mode -eq 'map' -and
        $_.offset -eq 0 -and $_.length -eq 4096 }).Count -eq 1) 'mapping'
    Assert-Trace (@($items | Where-Object { $_.type -eq 'missing' -and $_.relPath -eq 'missing_voice.pak' -and
        $_.status -in 3221225524,3221225530 }).Count -eq 1) 'missing'
    $pattern = '^' + [regex]::Escape($exe) + '\+0x[0-9A-F]{8}$'
    Assert-Trace (@($reads | Where-Object { $_.caller -match $pattern }).Count -gt 0) 'missing fixture caller'
    Write-Host "$Arch $actual events=$($run.Summary.events) elapsed=$($run.Ms)ms"
}

try {
    Assert-NoFixture
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    Assert-Trace (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) 'run as a non-elevated user'
    Assert-Trace ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($step)).DriveFormat -eq 'NTFS') 'NTFS required'
    if (Test-Path -LiteralPath $step) { throw 'test path collision' }
    [void][IO.Directory]::CreateDirectory($step)
    $created = $true
    $env:TEMP = $env:TMP = $step
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($identity.User,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    Set-Acl -LiteralPath $step -AclObject $acl
    if (!('CoTraceProfile' -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Security.Principal;
public static class CoTraceProfile {
  [DllImport("userenv.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
  static extern int CreateAppContainerProfile(string name, string display, string description, IntPtr caps, uint count, out IntPtr sid);
  [DllImport("userenv.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
  public static extern int DeleteAppContainerProfile(string name);
  [DllImport("advapi32.dll")] static extern IntPtr FreeSid(IntPtr sid);
  public static SecurityIdentifier Create(string name) {
    IntPtr ptr;
    Marshal.ThrowExceptionForHR(CreateAppContainerProfile(name, name, name, IntPtr.Zero, 0, out ptr));
    try { return new SecurityIdentifier(ptr); } finally { FreeSid(ptr); }
  }
}
"@
    }
    $sid = [CoTraceProfile]::Create($profile)
    $registered = $true
    [void][IO.Directory]::CreateDirectory($sample)
    $acl = Get-Acl -LiteralPath $sample
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    Set-Acl -LiteralPath $sample -AclObject $acl
    $receipt = Get-Content -LiteralPath "$bin/source.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($arch in $arches) {
        $name = "BlueBox.CoTrace.$arch.exe"
        Assert-Trace ($receipt.$arch.fileName -eq $name -and $receipt.$arch.machine -eq $arch -and
            (Get-FileHash -LiteralPath "$bin/$name" -Algorithm SHA256).Hash -eq $receipt.$arch.binarySha256) 'receipt mismatch'
        Copy-Item -LiteralPath "$bin/fixtures/CoTraceFixture.$arch.exe" -Destination $sample
        $system = if ($arch -eq 'x86') { 'SysWOW64' } elseif ([Environment]::Is64BitProcess) { 'System32' } else { 'Sysnative' }
        Copy-Item -LiteralPath "$env:windir/$system/version.dll" -Destination "$sample/fixture_module.$arch.dll"
    }
    $pak = [byte[]]::new(8192)
    $pak[0] = 42
    foreach ($name in 'sample.pak','mapped.pak') { [IO.File]::WriteAllBytes("$sample\$name",$pak) }
    Test-Group 1 'x86 normal' { Assert-Normal 'x86' }
    Test-Group 2 'x64 normal' { Assert-Normal 'x64' }
    Test-Group 3 'NDJSON privacy' {
        Assert-Trace ($normal.Count -eq 2 -and $normal.x86.Summary.events -gt 0 -and
            $normal.x64.Summary.events -gt 0) 'both normal traces required'
        foreach ($arch in $arches) { Assert-Privacy $normal[$arch].Raw }
    }
    Test-Group 4 'machine mismatch' {
        Assert-Denied (Invoke-Trace x86 normal @{targetExe="$sample\CoTraceFixture.x64.exe"}) 'arch-mismatch'
        Assert-Denied (Invoke-Trace x64 normal @{targetExe="$sample\CoTraceFixture.x86.exe"}) 'arch-mismatch'
    }
    Test-Group 5 'reject invalid requests before launch' {
        foreach ($arch in $arches) {
            foreach ($bad in @(@{appContainerSid='S-1-5-18'},@{appContainerSid='S-1-15-2-bad'})) {
                Assert-Denied (Invoke-Trace $arch normal $bad) 'invalid-sid'
            }
            foreach ($bad in @(@{targetExe="$bin\fixtures\CoTraceFixture.$arch.exe"},
                @{targetExe="$sample\..\sample\CoTraceFixture.$arch.exe"},@{sampleRoot='\\server\share'},
                @{scratchRoot=$sample},@{scratchRoot='\\server\share'})) {
                Assert-Denied (Invoke-Trace $arch normal $bad) 'pin-failed'
            }
            foreach ($bad in @(@{timeoutMs=499},@{timeoutMs=15001},@{memoryLimitMb=63},
                @{memoryLimitMb=1025},@{maxEvents=15},@{maxEvents=8193})) {
                Assert-Denied (Invoke-Trace $arch normal $bad) 'invalid-request'
            }
            foreach ($mutation in 'duplicate','unknown','controls','nested','oversize') {
                Assert-Denied (Invoke-Trace $arch normal @{} $mutation) 'invalid-request'
            }
        }
    }
    Test-Group 6 'timeout and process cleanup' {
        foreach ($arch in $arches) {
            $run = Invoke-Trace $arch hang @{timeoutMs=1200}
            Write-Host "$arch timeout wall=$($run.Ms)ms"
            Assert-Trace ($run.ReturnCode -eq 0 -and $run.Summary.ok -and $run.Summary.stopReason -eq 'timeout' -and
                $run.Summary.elapsedMs -ge 1200 -and $run.Ms -lt 2500) "$arch timeout"
        }
    }
    Test-Group 7 'external write denied' {
        foreach ($arch in $arches) {
            Assert-Exited (Invoke-Trace $arch probe-write-outside)
            Assert-Trace (!(Test-Path -LiteralPath "$step/outside.test")) 'outside file exists'
        }
    }
    Test-Group 8 'child process denied' {
        foreach ($arch in $arches) { Assert-Exited (Invoke-Trace $arch probe-spawn-child) }
    }
    Test-Group 9 'loopback denied' {
        $server = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
        try {
            $server.Start()
            function Confirm-Listener {
                $control = [Net.Sockets.TcpClient]::new()
                try {
                    $control.Connect([Net.IPAddress]::Loopback,$server.LocalEndpoint.Port)
                    $accepted = $server.AcceptTcpClient()
                    $accepted.Dispose()
                } finally { $control.Dispose() }
            }
            Confirm-Listener
            foreach ($arch in $arches) {
                $run = Invoke-Trace $arch "probe-network:$($server.LocalEndpoint.Port)"
                $s = $run.Summary
                # Local WFP policy can silently drop the SYN instead of returning WSAEACCES.
                # Require the child's actual Winsock result, no accepted connection,
                # and a reachable control endpoint before and after each attempt.
                Assert-Trace ($run.ReturnCode -eq 0 -and $s.ok -and $s.stopReason -eq 'exited' -and
                    $s.exitCode -in 10013,10060) "$arch network check $($s.exitCode) $($s.code) $($s.stopReason)"
                Assert-Trace (!$server.Pending()) 'unexpected loopback client'
                Confirm-Listener
                Write-Host "$arch Winsock=$($s.exitCode); host loopback controls passed"
            }
        } finally { $server.Stop() }
    }
    Test-Group 10 'maximum event limit' {
        foreach ($arch in $arches) {
            $run = Invoke-Trace $arch normal @{maxEvents=16}
            Assert-Trace ($run.ReturnCode -eq 0 -and $run.Summary.ok -and $run.Summary.stopReason -eq 'max-events' -and
                $run.Summary.truncated -and $run.Summary.events -eq 16) "$arch max-events"
        }
    }
    Test-Group 11 'x86/x64 GUI window and read' {
        foreach ($arch in $arches) {
            $run = Invoke-Trace $arch gui
            Assert-Exited $run
            $items = $run.Items
            Assert-Trace (@($items | Where-Object { $_.type -eq 'module' -and $_.name -ieq 'user32.dll' -and $_.isSystem }).Count -ge 1) "$arch user32 module"
            Assert-Trace (@($items | Where-Object { $_.type -eq 'read' -and $_.relPath -eq 'sample.pak' -and $_.mode -eq 'file' }).Count -eq 5) "$arch gui reads"
        }
    }
    Test-Group 12 'multithread concurrency' {
        foreach ($arch in $arches) {
            for ($round = 1; $round -le 3; $round++) {
                $run = Invoke-Trace $arch multithread @{timeoutMs=10000; maxEvents=4096}
                Assert-Exited $run
                $reads = @($run.Items | Where-Object {
                    $_.type -eq 'read' -and $_.relPath -eq 'sample.pak' -and $_.mode -eq 'file' -and
                    $_.offset -eq 0 -and $_.length -eq 64
                })
                $maps = @($run.Items | Where-Object {
                    $_.type -eq 'read' -and $_.relPath -eq 'mapped.pak' -and $_.mode -eq 'map' -and
                    $_.offset -eq 0 -and $_.length -eq 4096
                })
                $unhandled = @($run.Items | Where-Object { $_.type -eq 'exception' -and !$_.firstChance })
                Assert-Trace ($reads.Count -ge 64 -and $maps.Count -ge 32 -and $unhandled.Count -eq 0) "$arch round=$round observed reads=$($reads.Count) maps=$($maps.Count) unhandled=$($unhandled.Count)"
                Write-Host "$arch round=$round reads=$($reads.Count) maps=$($maps.Count) events=$($run.Summary.events) elapsed=$($run.Ms)ms"
            }
        }
    }
} finally {
    [Console]::InputEncoding = $oldInputEncoding
    $env:TEMP,$env:TMP = $oldTemp,$oldTmp
    try {
        if ($registered) {
            for ($attempt=0; $attempt -lt 10; $attempt++) {
                $hr = [CoTraceProfile]::DeleteAppContainerProfile($profile)
                if ($hr -eq 0) { break }
                Start-Sleep -Milliseconds 100
            }
            if ($hr -ne 0) { throw "profile cleanup failed: $hr" }
        }
    } finally {
        if ($created -and (Test-Path -LiteralPath $step)) {
            $resolved = (Resolve-Path -LiteralPath $step).ProviderPath
            if ($resolved -ne $step -or [IO.Path]::GetDirectoryName($resolved) -ne $work -or
                [IO.Path]::GetFileName($resolved) -ne "test-$nonce" -or
                (Get-Item -LiteralPath $resolved -Force).Attributes -band [IO.FileAttributes]::ReparsePoint -or
                (Get-ChildItem -LiteralPath $resolved -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1)) {
                throw 'unexpected test path'
            }
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
Assert-NoFixture
Assert-Trace (!(Test-Path -LiteralPath $step) -and !(Test-Path -LiteralPath "$env:LOCALAPPDATA\Packages\$profile")) 'leftover profile or step'
Write-Host "$passed/12 passed; $failed failed; $($allRuns.Count) runs; profile, fixture and step removed"
if ($failed -or $passed -ne 12) { exit 1 }
exit 0
