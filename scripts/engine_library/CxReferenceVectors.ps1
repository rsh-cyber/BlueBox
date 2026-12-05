param([Parameter(Mandatory)][string]$Original,[Parameter(Mandatory)][string]$Profiles,[Parameter(Mandatory)][string]$Vectors)
$ErrorActionPreference='Stop'
[void][Reflection.Assembly]::LoadFrom((Join-Path $Original 'GameRes.dll'))
$lib=[Reflection.Assembly]::LoadFrom((Join-Path $Original 'ArcFormats.dll'))
$schemeType=$lib.GetType('GameRes.Formats.KiriKiri.CxScheme',$true)
$cipherType=$lib.GetType('GameRes.Formats.KiriKiri.CxEncryption',$true)
$entryType=$lib.GetType('GameRes.Formats.KiriKiri.Xp3Entry',$true)
$profilesList=Get-Content -Encoding UTF8 -Raw -LiteralPath $Profiles | ConvertFrom-Json
$files=@(Get-ChildItem -LiteralPath $Vectors -Filter 'plain*.bin' -File | Sort-Object Name)
$nekoType=$lib.GetType('GameRes.Formats.KiriKiri.NekoWorksCrypt',$true)
$nekoList=Get-Content -Encoding UTF8 -Raw -LiteralPath (Join-Path (Split-Path $Profiles) 'Xp3Neko.json') | ConvertFrom-Json
$index=0
foreach($item in @($profilesList)+@($nekoList)){
    if($item.seed){
        $arguments=New-Object 'Object[]' 1
        $arguments[0]=[Convert]::FromBase64String($item.seed)
        $cipher=[Activator]::CreateInstance($nekoType,$arguments)
    }else{
    $scheme=[Activator]::CreateInstance($schemeType)
    $scheme.Mask=$item.mask; $scheme.Offset=$item.offset
    $scheme.PrologOrder=[Convert]::FromBase64String($item.leaves)
    $scheme.OddBranchOrder=[Convert]::FromBase64String($item.pairs)
    $scheme.EvenBranchOrder=[Convert]::FromBase64String($item.singles)
    $raw=[Convert]::FromBase64String($item.table)
    $words=New-Object 'UInt32[]' 1024
    [Buffer]::BlockCopy($raw,0,$words,0,$raw.Length);$scheme.ControlBlock=$words
    $cipher=[Activator]::CreateInstance($cipherType,@($scheme))
    }
    foreach($file in $files){
        $bytes=[IO.File]::ReadAllBytes($file.FullName)
        [long]$a=1;[long]$b=0
        foreach($value in $bytes){$a=($a+$value)%65521;$b=($b+$a)%65521}
        $entry=[Activator]::CreateInstance($entryType)
        $entry.Name=$file.Name;$entry.Hash=[uint32]($b*65536+$a)
        $entry.UnpackedSize=$bytes.Length; $entry.IsEncrypted=$true
        $cipher.Encrypt($entry,0,$bytes,0,$bytes.Length)
        [IO.File]::WriteAllBytes((Join-Path $Vectors ("{0:D3}-{1}" -f $index,$file.Name)),$bytes)
    }
    $index++
}
Write-Output ("原读取器生成了 {0} 组独立对照" -f $index)
