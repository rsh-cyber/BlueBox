param([Parameter(Mandatory)][string]$Original,[Parameter(Mandatory)][string]$ExpectedHash,[Parameter(Mandatory)][string]$Vectors,[Parameter(Mandatory)][string]$Result)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$source=Join-Path $Original 'GameData/Formats.dat'
$hasher=[Security.Cryptography.SHA256]::Create()
try{$fingerprint=[BitConverter]::ToString($hasher.ComputeHash([IO.File]::ReadAllBytes($source))).Replace('-','')}finally{$hasher.Dispose()}
if($fingerprint -ne $ExpectedHash){throw '原版配置指纹不匹配'}
[void][Reflection.Assembly]::LoadFrom((Join-Path $Original 'GameRes.dll'))
$lib=[Reflection.Assembly]::LoadFrom((Join-Path $Original 'ArcFormats.dll'))
$catalog=[GameRes.FormatCatalog]::Instance
$file=[IO.File]::OpenRead($source)
try{$catalog.DeserializeScheme($file)}finally{$file.Dispose()}
$reader=$catalog.ArcFormats|Where-Object Tag -eq 'XP3'|Select-Object -First 1
$entryType=$lib.GetType('GameRes.Formats.KiriKiri.Xp3Entry',$true)
$sha=[Security.Cryptography.SHA256]::Create()
$testVectors=foreach($testFile in Get-ChildItem -LiteralPath $Vectors -Filter 'plain*.bin' -File|Sort-Object Name){
    $plain=[IO.File]::ReadAllBytes($testFile.FullName);[long]$a=1;[long]$b=0
    foreach($v in $plain){$a=($a+$v)%65521;$b=($b+$a)%65521}
    [pscustomobject]@{name=$testFile.Name;plain=$plain;hash=[uint32]($b*65536+$a);digest=[BitConverter]::ToString($sha.ComputeHash($plain))}
}
$schemes=$reader.Scheme.KnownSchemes
if($schemes.Count -lt 1){throw '未装载 XP3 配置'}
$rows=foreach($key in $schemes.Keys){
    $cipher=$schemes[$key]
    $row=[ordered]@{title=$key;class=$cipher.GetType().FullName;tested=0;changed=0;restored=0;state='待样本';reason=''}
    try{
        foreach($v in $testVectors){
            $entry=[Activator]::CreateInstance($entryType);$entry.Name='data/'+$v.name;$entry.Hash=$v.hash;$entry.UnpackedSize=$v.plain.Length;$entry.Cipher=$cipher;$entry.IsEncrypted=$true
            [byte[]]$bytes=$v.plain.Clone();$row.tested++
            $cipher.Encrypt($entry,0,$bytes,0,$bytes.Length)
            if([BitConverter]::ToString($sha.ComputeHash($bytes)) -ne $v.digest){$row.changed++}
            $cipher.Decrypt($entry,0,$bytes,0,$bytes.Length)
            if([BitConverter]::ToString($sha.ComputeHash($bytes)) -eq $v.digest){$row.restored++}
        }
        if($row.restored -eq $row.tested -and $row.changed -eq $row.tested){$row.state='原版三组非恒等向量往返通过'}
        elseif($row.restored -eq $row.tested){$row.state='含恒等样本，未证实一般载荷'}
        else{$row.state='当前向量未还原'}
    }catch{$row.state='未完成原版往返';$row.reason=$_.Exception.GetBaseException().GetType().Name+': '+$_.Exception.GetBaseException().Message}
    [pscustomobject]$row
}
$sha.Dispose()
$rows | ConvertTo-Json -Depth 4|Out-File -LiteralPath $Result -Encoding utf8
Write-Output ("XP3 已检查 "+@($rows).Length+" 项")
