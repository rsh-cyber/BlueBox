param([string]$Original,[string]$Root)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName PresentationCore
foreach($name in 'GameRes','ArcFormats','ArcLegacy'){[void][Reflection.Assembly]::LoadFrom((Join-Path $Original ($name+'.dll')))}
$catalog=[GameRes.FormatCatalog]::Instance
$arcReader=@($catalog.ArcFormats | Where-Object {$_.GetType().FullName -ceq 'GameRes.Formats.ISM.IsaOpener'})[0]
$frameReader=@($catalog.ImageFormats | Where-Object {$_.GetType().FullName -ceq 'GameRes.Formats.Ism.PngIsmFormat'})[0]
$standard=@($catalog.ImageFormats | Where-Object {$_.GetType().FullName -ceq 'GameRes.PngFormat'})[0]
$sha=[System.Security.Cryptography.SHA256]::Create()
function HashData([byte[]]$data){[BitConverter]::ToString($sha.ComputeHash($data)).Replace('-','')}
$cases=Get-Content -LiteralPath (Join-Path $Root 'ISA图像样本.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$rows=foreach($c in $cases){
  $view=[GameRes.ArcView]::new((Join-Path $Root $c.source))
  $arc=$null
  try{
    $arc=$arcReader.TryOpen($view)
    if(!$arc){throw 'ISA reference did not accept the index'}
    $files=foreach($e in $arc.Dir){
      $src=$arc.OpenEntry($e)
      $copy=[IO.MemoryStream]::new()
      try{$src.CopyTo($copy)}finally{$src.Dispose()}
      $data=$copy.ToArray()
      $copy.Position=0
      $bin=[GameRes.BinaryStream]::new($copy,$e.Name,$true)
      try{
        $metadata=$standard.ReadMetaData($bin)
        $bin.Position=0
        $image=$frameReader.Read($bin,$metadata).Bitmap
        if($image.Format -ne [Windows.Media.PixelFormats]::Bgra32){
          $image=[Windows.Media.Imaging.FormatConvertedBitmap]::new($image,[Windows.Media.PixelFormats]::Bgra32,$null,0)
        }
        $stride=$image.PixelWidth*4
        $pixels=New-Object byte[] ($stride*$image.PixelHeight)
        $image.CopyPixels($pixels,$stride,0)
        [pscustomobject]@{name=$e.Name;sha256=(HashData $data);bgra=(HashData $pixels)}
      }finally{$bin.Dispose();$copy.Dispose()}
    }
    [pscustomobject]@{id=$c.id;rows=@($files)}
  }catch{[pscustomobject]@{id=$c.id;error=$_.Exception.GetBaseException().Message}}
  finally{if($arc){$arc.Dispose()}else{$view.Dispose()}}
}
[IO.File]::WriteAllText((Join-Path $Root '原版ISA像素.json'),(ConvertTo-Json -InputObject @($rows) -Depth 5),[Text.UTF8Encoding]::new($false))
