param([string]$Original,[string]$Root)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
Add-Type -AssemblyName PresentationCore
foreach($dll in 'GameRes','ArcFormats','ArcLegacy'){[void][Reflection.Assembly]::LoadFrom((Join-Path $Original ($dll+'.dll')))}
$catalog=[GameRes.FormatCatalog]::Instance
$stream=[IO.File]::OpenRead((Join-Path $Original 'GameData/Formats.dat'))
try{$catalog.DeserializeScheme($stream)}finally{$stream.Dispose()}
$reader=@($catalog.ArcFormats | Where-Object {$_.GetType().FullName -ceq 'GameRes.Formats.Emote.PsbOpener'})[0]
$sha=[Security.Cryptography.SHA256]::Create()
function HashBytes([byte[]]$data){[BitConverter]::ToString($sha.ComputeHash($data)).Replace('-','')}
$manifest=Get-Content -LiteralPath (Join-Path $Root '目录验收输入.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$cases=foreach($row in $manifest){
  $input=[GameRes.ArcView]::new((Join-Path $Root $(if($row.referenceSource){$row.referenceSource}else{$row.source})))
  $archive=$null
  try{
    $archive=$reader.TryOpen($input)
    if($null -eq $archive){throw 'PSB reference did not recognize input'}
    $files=foreach($entry in $archive.Dir){
       $source=$archive.OpenEntry($entry)
       $ms=[IO.MemoryStream]::new()
       try{$source.CopyTo($ms)}finally{$source.Dispose()}
       $body=$ms.ToArray()
       $ms.Dispose()
       $tex=$entry.GetType().GetField('TexType')
       $format=if($tex){$tex.GetValue($entry)}else{'stored'}
       $shape=@(0,0,0,0)
       if($tex){
          $shape[0]=$entry.GetType().GetField('OffsetX').GetValue($entry)
          $shape[1]=$entry.GetType().GetField('OffsetY').GetValue($entry)
          foreach($i in 2..3){
             $property=if($i -eq 2){'Width'}else{'Height'}
             $shape[$i]=$entry.GetType().GetField('Truncated'+$property).GetValue($entry)
             if($shape[$i] -eq 0){$shape[$i]=$entry.GetType().GetField($property).GetValue($entry)}
          }
       }
       $riff=$body.Length -ge 12 -and [Text.Encoding]::ASCII.GetString($body,0,4) -ceq 'RIFF' -and [Text.Encoding]::ASCII.GetString($body,8,4) -ceq 'WEBP'
       $image=@{name=$entry.Name;sha256=(HashBytes $body);format=$format;geometry=$shape}
       if(!$riff -and ($tex -or $entry.Name.EndsWith('.tlg'))){
          $decoder=$reader.OpenImage($archive,$entry)
          try{
             $bitmap=$decoder.Image.Bitmap
             if($bitmap.Format -ne [Windows.Media.PixelFormats]::Bgra32){
                $bitmap=[Windows.Media.Imaging.FormatConvertedBitmap]::new($bitmap,[Windows.Media.PixelFormats]::Bgra32,$null,0)
             }
             $stride=4*$bitmap.PixelWidth
             $pixels=New-Object byte[] ($stride*$bitmap.PixelHeight)
             $bitmap.CopyPixels($pixels,$stride,0)
             $image.pixels=HashBytes $pixels
          }finally{$decoder.Dispose()}
       }
       [pscustomobject]$image
    }
    [pscustomobject]@{id=$row.id;rows=@($files)}
  }catch{
    [pscustomobject]@{id=$row.id;error=$_.Exception.GetBaseException().Message}
  }finally{
    if($archive){$archive.Dispose()}else{$input.Dispose()}
  }
}
[IO.File]::WriteAllText((Join-Path $Root '原版逐项核准.json'),(ConvertTo-Json -Depth 6 -InputObject @($cases)),[Text.UTF8Encoding]::new($false))
[pscustomobject]@{Checked=@($cases).Count;Failed=@($cases | Where-Object {$_.error}).Count;Entries=@($cases.rows).Count}
