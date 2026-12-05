param([string]$Original,[string]$Root)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName PresentationCore
foreach($dll in 'GameRes','ArcFormats','ArcLegacy','ArcExtra'){[void][Reflection.Assembly]::LoadFrom((Join-Path $Original ($dll+'.dll')))}
$readers=@{}
foreach($reader in [GameRes.FormatCatalog]::Instance.ImageFormats){$t=$reader.GetType();$readers[($t.Assembly.GetName().Name+'|'+$t.FullName)]=$reader}
$hash=[Security.Cryptography.SHA256]::Create()
function Pixels([string]$path,$reader){
 $stream=[IO.File]::OpenRead($path)
 $bin=[GameRes.BinaryStream]::new($stream,$path,$true)
 try{
  $meta=$reader.ReadMetaData($bin)
  if($null -eq $meta){throw 'Reader declined input'}
  $meta.FileName=$path
  $bin.Position=0
  $bitmap=$reader.Read($bin,$meta).Bitmap
  if($bitmap.Format -ne [Windows.Media.PixelFormats]::Bgra32){
    $bitmap=[Windows.Media.Imaging.FormatConvertedBitmap]::new($bitmap,[Windows.Media.PixelFormats]::Bgra32,$null,0)
  }
  $b=New-Object byte[] ($bitmap.PixelHeight*$bitmap.PixelWidth*4)
  $bitmap.CopyPixels($b,$bitmap.PixelWidth*4,0)
  return [ordered]@{w=$bitmap.PixelWidth;h=$bitmap.PixelHeight;bgra=[BitConverter]::ToString($hash.ComputeHash($b)).Replace('-','').ToLowerInvariant()}
 }finally{$bin.Dispose();$stream.Dispose()}
}
$cases=Get-Content -LiteralPath (Join-Path $Root '图片样本.json') -Raw -Encoding utf8 | ConvertFrom-Json
if($cases.tag -contains 'CRZ'){
 $scheme=[IO.File]::OpenRead((Join-Path $Original 'GameData/Formats.dat'))
 try{[GameRes.FormatCatalog]::Instance.DeserializeScheme($scheme)}finally{$scheme.Dispose()}
}
$rows=foreach($c in $cases){
 $selection=$null
 try{
 $reader=$readers[$c.owner]
 $mode='original'
 if($null -eq $reader -and $c.referenceMode -eq 'original-reflection'){
   $assemblyName,$typeName=$c.owner -split '\|',2
   if($assemblyName -notin @('ArcLegacy','ArcFormats','ArcExtra','GameRes')){throw 'Unknown reference assembly'}
   $assembly=[Reflection.Assembly]::LoadFrom((Join-Path $Original ($assemblyName+'.dll')))
   $type=$assembly.GetType($typeName,$true)
   if(!$type.IsSubclassOf([GameRes.ImageFormat])){throw 'Reference type is not an image reader'}
   $reader=[Activator]::CreateInstance($type)
   $mode='original-reflection'
 }
 if($null -ne $c.referenceKey -and $c.tag -in @('GRC','DAT/SPEED')){
   $reader=[Activator]::CreateInstance($reader.GetType())
   $script:sjKey=[byte[]]$c.referenceKey
   $selection=[GameRes.ParametersRequestEventHandler]{
     param($sender,$request)
     $options=$sender.GetDefaultOptions()
     $options.Key=$script:sjKey
     $request.Options=$options
     $request.InputResult=$true
   }
   [GameRes.FormatCatalog]::Instance.add_ParametersRequest($selection)
 }
 if($c.tag -eq 'MCG' -and $null -ne $c.referenceByte){
   $reader=[Activator]::CreateInstance($reader.GetType())
   $keyField=$reader.GetType().GetField('LastKey',[Reflection.BindingFlags]'Instance,NonPublic')
   $keyField.SetValue($reader,[byte]$c.referenceByte)
 }
 $d=Pixels (Join-Path $Root $c.source) $reader
 $e=Pixels (Join-Path $Root $c.canonical) $readers[$c.canonicalOwner]
 [pscustomobject]@{id=$c.id;owner=$c.owner;decoded=$d;expected=$e;referenceMode=$mode}
 }catch{[pscustomobject]@{id=$c.id;error=$_.Exception.GetBaseException().Message}}
 finally{if($selection){[GameRes.FormatCatalog]::Instance.remove_ParametersRequest($selection)}}
}
[IO.File]::WriteAllText((Join-Path $Root '原版像素对照.json'),(ConvertTo-Json -InputObject @($rows) -Depth 4),[Text.UTF8Encoding]::new($false))
