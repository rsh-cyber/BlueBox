param([Parameter(Mandatory)][string]$AuditDirectory)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$plan = Get-Content -Encoding UTF8 -Raw -LiteralPath (Join-Path $AuditDirectory '对照输入.json') | ConvertFrom-Json
$lib = [Reflection.Assembly]::LoadFrom((Join-Path $plan.original 'GameRes.dll'))
$arcLib = [Reflection.Assembly]::LoadFrom((Join-Path $plan.original 'ArcFormats.dll'))
$c = [GameRes.FormatCatalog]::Instance
$registered = foreach ($key in 'ArcFormats','ImageFormats','AudioFormats','ScriptFormats') {
    foreach ($fmt in $c.$key) {
        $t=$fmt.GetType()
        [pscustomobject]@{ owner=$t.Assembly.GetName().Name+'|'+$t.FullName; category=$key; tag=$fmt.Tag; signatures=@($fmt.Signatures); extensions=@($fmt.Extensions) }
    }
}
$registered | ConvertTo-Json -Depth 5 | Out-File -LiteralPath (Join-Path $AuditDirectory 'GARbro运行时注册.json') -Encoding utf8
Add-Type -TypeDefinition @"
using System;
public static class PayloadCheck {
 public static uint Adler(byte[] bytes) {
  uint a=1,b=0;
  for(int i=0;i<bytes.Length;){int end=Math.Min(i+4096,bytes.Length);for(;i<end;i++){a+=bytes[i];b+=a;}a%=65521;b%=65521;}
  return b<<16|a;
 }
}
"@
$reader=$c.ArcFormats | Where-Object Tag -eq 'XP3' | Select-Object -First 1
$cryptType=$arcLib.GetType('GameRes.Formats.KiriKiri.NekoWorksCrypt')
$arguments=New-Object 'Object[]' 1
$arguments[0]=[Convert]::FromBase64String($plan.key)
$cipher=[Activator]::CreateInstance($cryptType,$arguments)
# Reproduce choosing the plaintext profile in GARbro's parameter dialog, using its normal reader.
$plainType=$arcLib.GetType('GameRes.Formats.KiriKiri.NoCrypt',$true)
$plain=[Activator]::CreateInstance($plainType,$true)
$options=[Activator]::CreateInstance($arcLib.GetType('GameRes.Formats.KiriKiri.Xp3Options'))
$options.Scheme=$plain
$c.add_ParametersRequest({param($sender,$eventArgs) $eventArgs.Options=$options; $eventArgs.InputResult=$true})
$packages = foreach($pack in Get-ChildItem -LiteralPath $plan.game -Filter '*.xp3' -File) {
    $view=[GameRes.ArcView]::new($pack.FullName)
    try{
        $handle=$reader.TryOpen($view)
        if($null -eq $handle){throw "无法读取封包 $($pack.Name)"}
        try{
            $entries=@($handle.Dir)
            $targetNames=@($plan.failures | Where-Object package -eq $pack.Name | ForEach-Object name)
            $control=$entries | Where-Object {$_.Name -notin $targetNames -and $_.UnpackedSize -gt 4096 -and $_.UnpackedSize -lt 8388608} | Select-Object -First 1
            $checks=foreach($entry in $entries){
                if($entry.Name -notin $targetNames -and $entry -ne $control){continue}
                $row=[ordered]@{name=$entry.Name; control=($entry -eq $control); protected=$entry.IsEncrypted; expected=[uint32]$entry.Hash; size=$entry.UnpackedSize; bytes=$null; actual=$null; forcedNekoAdler=$null; exception=$null}
                try{
                    $stream=$reader.OpenEntry($handle,$entry)
                    try{ $buf=New-Object IO.MemoryStream
                        try{$stream.CopyTo($buf);$bytes=$buf.ToArray()}finally{$buf.Dispose()}
                    }finally{$stream.Dispose()}
                    $row.bytes=$bytes.Length; $row.actual=[PayloadCheck]::Adler($bytes)
                    $cipher.Decrypt($entry,0,$bytes,0,$bytes.Length); $row.forcedNekoAdler=[PayloadCheck]::Adler($bytes)
                }catch{$row.exception=$_.Exception.GetBaseException().Message}
                [pscustomobject]$row
            }
            [pscustomobject]@{package=$pack.Name;entries=$entries.Count;results=@($checks)}
        }finally{$handle.Dispose()}
    }finally{$view.Dispose()}
}
$packages | ConvertTo-Json -Depth 6 | Out-File -Encoding utf8 -LiteralPath (Join-Path $AuditDirectory 'GARbro原读取器对照.json')
Write-Output ("读取器登记 {0} 项，XP3 包 {1} 个" -f @($registered).Count,@($packages).Count)
