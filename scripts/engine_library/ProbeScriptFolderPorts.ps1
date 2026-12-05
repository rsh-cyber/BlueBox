param([string]$Original,[string]$Root)
$ErrorActionPreference='Stop'
foreach($dll in 'GameRes','ArcFormats','ArcLegacy'){[void][Reflection.Assembly]::LoadFrom((Join-Path $Original ($dll+'.dll')))}
$readers=@{}
foreach($reader in [GameRes.FormatCatalog]::Instance.ScriptFormats){$t=$reader.GetType();$readers[($t.Assembly.GetName().Name+'|'+$t.FullName)]=$reader}
$hash=[Security.Cryptography.SHA256]::Create()
$cases=Get-Content -LiteralPath (Join-Path $Root '脚本样本.json') -Raw -Encoding utf8 | ConvertFrom-Json
$rows=foreach($c in $cases){
 $path=Join-Path $Root $c.source
 $stream=[IO.File]::OpenRead($path)
 $bin=[GameRes.BinaryStream]::new($stream,$path,$true)
 try{
  $reader=$readers[$c.owner]
  if($c.tag -in 'SCR/AMI','GSC'){
   $mode='original'
   if($c.tag -eq 'GSC' -and !$reader){
    $formats=[AppDomain]::CurrentDomain.GetAssemblies() | Where-Object { $_.GetName().Name -eq 'ArcFormats' }
    $reader=[Activator]::CreateInstance($formats.GetType('GameRes.Formats.Liar.GscFormat',$true))
    $mode='original-reflection'
   }
   $scriptData=$reader.Read([IO.Path]::GetFileName($path),$stream)
   if($null -eq $scriptData){throw 'Reader declined script'}
   $items=@(foreach($item in $scriptData.TextLines){[pscustomobject]@{id=$item.Id;text=$item.Text}})
   [pscustomobject]@{id=$c.id;owner=$c.owner;rows=$items;referenceMode=$mode;reference='GARbro 原实现按索引逐条核对文本'}
  }else{
   if(!$reader.IsScript($bin)){throw 'Reader declined script header'}
   $bin.Position=0
   $converted=$reader.ConvertFrom($bin)
   try{[pscustomobject]@{id=$c.id;owner=$c.owner;sha256=[BitConverter]::ToString($hash.ComputeHash($converted)).Replace('-','').ToLowerInvariant()}}
   finally{$converted.Dispose()}
  }
 }catch{[pscustomobject]@{id=$c.id;error=$_.Exception.GetBaseException().Message}}
 finally{$bin.Dispose();$stream.Dispose()}
}
[IO.File]::WriteAllText((Join-Path $Root '原版脚本对照.json'),(ConvertTo-Json -InputObject @($rows) -Depth 6),[Text.UTF8Encoding]::new($false))
