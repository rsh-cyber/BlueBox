param([string]$Original,[string]$Root)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
[void][Reflection.Assembly]::LoadFrom((Join-Path $Original 'GameRes.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $Original 'ArcFormats.dll'))
$all=[GameRes.FormatCatalog]::Instance.ArcFormats
$plans=Get-Content -LiteralPath (Join-Path $Root '构造样本期望.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$hasArchiveImages=@($plans | Where-Object { @($_.rows | Where-Object {$_.expectedRefPixels}).Count -gt 0 }).Count -gt 0
if($plans.tag -contains 'HG2' -or $hasArchiveImages){Add-Type -AssemblyName PresentationCore}
if($plans.tag -contains 'TCD' -or $plans.tag -contains 'PBZ' -or $plans.tag -contains 'MGPK' -or $plans.tag -contains 'PCK/TAMAMO' -or $plans.tag -contains 'ARC/AI5WIN' -or $plans.tag -contains 'MED' -or $plans.tag -contains 'BIN/IDX' -or $plans.tag -contains 'PAK/AGSI' -or $plans.tag -contains 'ADS' -or $plans.tag -contains 'PKZ' -or $plans.tag -contains 'CMP' -or $plans.tag -contains 'PAK/MORNING' -or $plans.tag -contains 'AVC' -or $plans.tag -contains 'PKG/2' -or $plans.tag -contains 'CG/ACTGS' -or $plans.tag -contains 'CG/ACTGS/2' -or $plans.tag -contains 'DAT/ACTGS' -or $plans.tag -contains 'DAT/AGS' -or $plans.tag -contains 'ACV' -or $plans.tag -contains 'ARC/noncolor' -or $plans.tag -contains 'DAT/MINATO'){
 $scheme=[IO.File]::OpenRead((Join-Path $Original 'GameData/Formats.dat'))
 try{[GameRes.FormatCatalog]::Instance.DeserializeScheme($scheme)}finally{$scheme.Dispose()}
}
$hash=[Security.Cryptography.SHA256]::Create()
$results=foreach($p in $plans){
 $inputPath=Join-Path (Join-Path $Root '构造输入') $p.source
 $view=[GameRes.ArcView]::new($inputPath)
 $arc=$null
 $selection=$null
 $priorDirectory=[IO.Directory]::GetCurrentDirectory()
 try{
  if($p.referenceWorkingDirectory){[IO.Directory]::SetCurrentDirectory([IO.Path]::GetDirectoryName($inputPath))}
  if($p.owner){
   $pick=@($all | Where-Object { $t=$_.GetType(); ($t.Assembly.GetName().Name+'|'+$t.FullName) -ceq $p.owner })
  }else{$pick=@($all | Where-Object {$_.Tag -ceq $p.tag})}
  $mode='original'
  if($pick.Count -eq 0 -and $p.referenceMode -ceq 'original-reflection'){
   $parts=$p.owner.Split('|',2)
   $assembly=[Reflection.Assembly]::LoadFrom((Join-Path $Original ($parts[0]+'.dll')))
   $type=$assembly.GetType($parts[1],$true,$false)
   $pick=@([Activator]::CreateInstance($type))
   $mode='original-reflection'
  }
  if($pick.Count -ne 1){throw "读取器标签命中数 $($pick.Count)"}
  if($p.tag -ceq 'MCA' -and $null -ne $p.referenceByte){
   $script:mcaByte=[byte]$p.referenceByte
   $selection=[GameRes.ParametersRequestEventHandler]{
    param($sender,$request)
    $options=$sender.GetDefaultOptions()
    $options.Key=$script:mcaByte
    $request.Options=$options
    $request.InputResult=$true
   }
   [GameRes.FormatCatalog]::Instance.add_ParametersRequest($selection)
  }
  if($p.referenceScheme -and $p.tag -eq 'MED'){
   $script:medTitle=$p.referenceScheme
   $selection=[GameRes.ParametersRequestEventHandler]{
    param($sender,$request)
    $options=$sender.GetDefaultOptions()
    $options.Encryption=[GameRes.Formats.DxLib.MedOpener]::GetEncryption($script:medTitle)
    $request.Options=$options
    $request.InputResult=$true
   }
   [GameRes.FormatCatalog]::Instance.add_ParametersRequest($selection)
  }
  if($p.referenceScheme -and $p.tag -eq 'DAT/AGS'){
   $script:agsName=$p.referenceScheme
   $selection=[GameRes.ParametersRequestEventHandler]{
    param($sender,$request)
    $options=$sender.GetDefaultOptions()
    $options.Scheme=$sender.GetScheme($script:agsName)
    $request.Options=$options
    $request.InputResult=$true
   }
   [GameRes.FormatCatalog]::Instance.add_ParametersRequest($selection)
  }
  if($p.referenceScheme -ceq 'leaf-default' -and $p.tag -ceq 'PAK/LEAF'){
   $selection=[GameRes.ParametersRequestEventHandler]{
    param($sender,$request)
    $options=$sender.GetDefaultOptions()
    $options.Key=[GameRes.Formats.Leaf.LeafPackOpener]::DefaultKey
    $request.Options=$options
    $request.InputResult=$true
   }
   [GameRes.FormatCatalog]::Instance.add_ParametersRequest($selection)
  }
  if($p.referenceScheme -ceq 'bell-standard' -and $p.tag -cin @('APP/Csystem','ARC/Cyberworks','ARC/Csystem','ARC/Csystem/2')){
   $selection=[GameRes.ParametersRequestEventHandler]{
    param($sender,$request)
    $options=$sender.GetDefaultOptions()
    $options.Scheme=[GameRes.Formats.Cyberworks.AImageScheme]::new()
    $request.Options=$options
    $request.InputResult=$true
   }
   [GameRes.FormatCatalog]::Instance.add_ParametersRequest($selection)
  }
  if($p.referenceScheme -and $p.tag -cin @('ACV','ARC/noncolor','DAT/MINATO')){
   $script:ncScheme=$p.referenceScheme
   $selection=[GameRes.ParametersRequestEventHandler]{
    param($sender,$request)
    $options=$sender.GetDefaultOptions()
    $options.Scheme=$script:ncScheme
    $request.Options=$options
    $request.InputResult=$true
   }
   [GameRes.FormatCatalog]::Instance.add_ParametersRequest($selection)
  }
  if($p.referenceScheme -and $p.tag -ceq 'MGPK'){
   $script:mgTitle=$p.referenceScheme
   $selection=[GameRes.ParametersRequestEventHandler]{
    param($sender,$request)
    $options=$sender.GetDefaultOptions()
    $options.Key=[GameRes.Formats.Mg.MgpkOpener]::GetKey($script:mgTitle)
    $request.Options=$options
    $request.InputResult=$true
   }
   [GameRes.FormatCatalog]::Instance.add_ParametersRequest($selection)
  }
  if($p.referenceScheme -and $p.tag -ceq 'PCK/TAMAMO'){
   $script:tamamoTitle=$p.referenceScheme
   $selection=[GameRes.ParametersRequestEventHandler]{
    param($sender,$request)
    $options=$sender.GetDefaultOptions()
    $options.Key=$sender.KnownKeys[$script:tamamoTitle]
    $request.Options=$options
    $request.InputResult=$true
   }
   [GameRes.FormatCatalog]::Instance.add_ParametersRequest($selection)
  }
  if($p.referenceProgram -and $p.tag -ceq 'ARC/FOMA'){
   $options=$pick[0].Scheme
   $options.KnownSchemes.Clear()
   $archiveTable=[Collections.Generic.Dictionary[string,uint32]]::new()
   $archiveName=[IO.Path]::GetFileName($p.source).ToUpperInvariant()
   $archiveTable.Add($archiveName,[uint32]$p.referenceTable)
   $options.KnownSchemes.Add([string]$p.referenceProgram,$archiveTable)
   $pick[0].Scheme=$options
  }
  if($p.tag -ceq 'DPK' -and $null -ne $p.referenceKeyA){
   $script:dacKeyA=[uint32]$p.referenceKeyA
   $script:dacKeyB=[uint32]$p.referenceKeyB
   $selection=[GameRes.ParametersRequestEventHandler]{
    param($sender,$request)
    $options=$sender.GetDefaultOptions()
    $options.Key1=$script:dacKeyA
    $options.Key2=$script:dacKeyB
    $request.Options=$options
    $request.InputResult=$true
   }
   [GameRes.FormatCatalog]::Instance.add_ParametersRequest($selection)
  }
  if($p.tag -ceq 'MBL'){
   $script:marblePassword=[string]$p.referencePassword
   $selection=[GameRes.ParametersRequestEventHandler]{
    param($sender,$request)
    $options=$sender.GetDefaultOptions()
    $options.PassPhrase=$script:marblePassword
    $request.Options=$options
    $request.InputResult=$true
   }
   [GameRes.FormatCatalog]::Instance.add_ParametersRequest($selection)
  }
  if($p.tag -cin @('IAR','WAR/SAS5','WAR2/SAS5')){
   $idx=[GameRes.Formats.Sas5.Sec5Opener].GetField('CurrentIndex',[Reflection.BindingFlags]'Static,NonPublic')
   if($idx){$idx.SetValue($null,$null)}
  }
  if($p.tag -ceq 'ARC/Tactics/2'){
   $script:tacticsPassword=[string]$p.referencePassword
   $script:tacticsCustom=[bool]$p.referenceCustom
   $selection=[GameRes.ParametersRequestEventHandler]{
    param($sender,$request)
    $options=$sender.GetDefaultOptions()
    $options.Scheme=[GameRes.Formats.Tactics.ArcScheme]::new($script:tacticsPassword,$script:tacticsCustom)
    $request.Options=$options
    $request.InputResult=$true
   }
   [GameRes.FormatCatalog]::Instance.add_ParametersRequest($selection)
  }
  $arc=$pick[0].TryOpen($view)
  if($null -eq $arc){throw '原版没有接受该目录'}
  $t=$pick[0].GetType()
  $rows=foreach($e in $arc.Dir){
   $st=$arc.OpenEntry($e)
   try{
     $row=[ordered]@{name=$e.Name;sha256=[BitConverter]::ToString($hash.ComputeHash($st)).Replace('-','')}
     $image=@($p.rows | Where-Object { $_.expectedRefPixels -and $_.name.Replace('\','/') -ceq $e.Name.Replace('\','/') }).Count -eq 1
     if(($p.tag -ceq 'HG2' -and $p.owner -like '*Hg2Opener') -or $image){
       $decoder=$pick[0].OpenImage($arc,$e)
       try{
         $frame=$decoder.Image.Bitmap
         if($frame.Format -ne [Windows.Media.PixelFormats]::Bgra32){
           $frame=[Windows.Media.Imaging.FormatConvertedBitmap]::new($frame,[Windows.Media.PixelFormats]::Bgra32,$null,0)
         }
         $stride=$frame.PixelWidth*4
         $pixels=New-Object byte[] ($stride*$frame.PixelHeight)
         $frame.CopyPixels($pixels,$stride,0)
         $row.pixels=[BitConverter]::ToString($hash.ComputeHash($pixels)).Replace('-','').ToLowerInvariant()
       }finally{$decoder.Dispose()}
     }
     [pscustomobject]$row
   }finally{$st.Dispose()}
  }
  [pscustomobject]@{source=$p.source;tag=$p.tag;owner=$t.Assembly.GetName().Name+'|'+$t.FullName;referenceMode=$mode;rows=@($rows)}
 }catch{[pscustomobject]@{source=$p.source;tag=$p.tag;error=$_.Exception.GetBaseException().Message}}
 finally{
  if($p.referenceWorkingDirectory){[IO.Directory]::SetCurrentDirectory($priorDirectory)}
  if($selection){[GameRes.FormatCatalog]::Instance.remove_ParametersRequest($selection)}
  if($arc){$arc.Dispose()}else{$view.Dispose()}
 }
}
[IO.File]::WriteAllText((Join-Path $Root '原版构造样本.json'),(ConvertTo-Json -Depth 6 -InputObject @($results)),[Text.UTF8Encoding]::new($false))
