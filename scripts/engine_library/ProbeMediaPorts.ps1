param([string]$Original,[string]$Root)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
Add-Type -AssemblyName PresentationCore
[void][Reflection.Assembly]::LoadFrom((Join-Path $Original 'GameRes.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $Original 'ArcFormats.dll'))
$catalog=[GameRes.FormatCatalog]::Instance
$hash=[Security.Cryptography.SHA256]::Create()
$cases=Get-Content -LiteralPath (Join-Path $Root '期望.json') -Raw -Encoding utf8 | ConvertFrom-Json
$results=foreach($case in $cases){
 $path=Join-Path (Join-Path $Root '输入') $case.source
 $stream=[IO.File]::OpenRead($path)
 $bin=[GameRes.BinaryStream]::new($stream,$path,$true)
 try{
  if($case.tag -eq 'TGA'){
   $reader=@($catalog.ImageFormats | Where-Object {$_.Tag -ceq 'TGA'})[0]
   $meta=$reader.ReadMetaData($bin)
   $bin.Position=0
   $bitmap=$reader.Read($bin,$meta).Bitmap
   if($bitmap.Format -ne [Windows.Media.PixelFormats]::Bgra32){
    $bitmap=[Windows.Media.Imaging.FormatConvertedBitmap]::new($bitmap,[Windows.Media.PixelFormats]::Bgra32,$null,0)
   }
   $bytes=New-Object byte[] ($bitmap.PixelWidth*$bitmap.PixelHeight*4)
   $bitmap.CopyPixels($bytes,$bitmap.PixelWidth*4,0)
   $row=[ordered]@{width=$bitmap.PixelWidth;height=$bitmap.PixelHeight;decoded=[BitConverter]::ToString($hash.ComputeHash($bytes)).Replace('-','')}
  }else{
   $reader=@($catalog.AudioFormats | Where-Object {$_.Tag -ceq 'AIFF'})[0]
   $sound=$reader.TryOpen($bin)
   try{
    $block=[int]$sound.Format.BlockAlign
    $pcm=New-Object byte[] (4096*$block)
    $copy=[IO.MemoryStream]::new()
    try{
     $remaining=[int]$case.frames*$block
     while($remaining -gt 0){
      $count=$sound.Read($pcm,0,[Math]::Min($pcm.Length,$remaining))
      if($count -le 0){throw 'GARbro PCM truncated'}
      $copy.Write($pcm,0,$count)
      $remaining-=$count
     }
     $copy.Position=0
     $digest=[BitConverter]::ToString($hash.ComputeHash($copy)).Replace('-','')
    }finally{$copy.Dispose()}
    $row=[ordered]@{rate=$sound.Format.SamplesPerSecond;bits=$sound.Format.BitsPerSample;channels=$sound.Format.Channels;decoded=$digest}
   }finally{$sound.Dispose()}
  }
  $row.source=$case.source
  $row.tag=$case.tag
  $t=$reader.GetType()
  $row.owner=$t.Assembly.GetName().Name+'|'+$t.FullName
  [pscustomobject]$row
 }catch{[pscustomobject]@{source=$case.source;error=$_.Exception.GetBaseException().Message}}
 finally{$bin.Dispose();$stream.Dispose()}
}
[IO.File]::WriteAllText((Join-Path $Root '原版媒体对照.json'),(ConvertTo-Json -Depth 4 -InputObject @($results)),[Text.UTF8Encoding]::new($false))
