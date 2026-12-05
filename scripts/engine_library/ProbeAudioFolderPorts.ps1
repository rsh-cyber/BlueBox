param([string]$Original,[string]$Root)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName PresentationCore
# Match the reference application's binding redirects in the test host.
Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.Reflection;
public static class ReferenceAudioResolver {
 public static void Configure(string folder) {
  AppDomain.CurrentDomain.AssemblyResolve += (sender, args) => {
   var name = new AssemblyName(args.Name).Name;
   string path = Path.Combine(folder, name + ".dll");
   return (name.StartsWith("System.",StringComparison.Ordinal) || name.StartsWith("Concentus",StringComparison.Ordinal)) && File.Exists(path) ? Assembly.LoadFrom(path) : null;
  };
 }
}
"@
[ReferenceAudioResolver]::Configure($Original)
foreach($dll in 'GameRes','ArcFormats','ArcLegacy','ArcExtra'){[void][Reflection.Assembly]::LoadFrom((Join-Path $Original ($dll+'.dll')))}
$readers=@{}
foreach($reader in [GameRes.FormatCatalog]::Instance.AudioFormats){
 $type=$reader.GetType()
 $readers[($type.Assembly.GetName().Name+'|'+$type.FullName)]=$reader
}
function Decode([string]$path,$reader,[string]$dumpPcm=""){
 $file=[IO.File]::OpenRead($path)
 $bin=[GameRes.BinaryStream]::new($file,$path,$true)
 try{
  # The upstream ADX implementation's signature accessor preserves position.
  # Give its format reader the payload-header origin after magic and size.
  if($reader.Tag -ceq 'ADX'){ $bin.Position=4 }
  $sound=$reader.TryOpen($bin)
  if($null -eq $sound){throw 'Reader declined input'}
  try{
   $hash=[Security.Cryptography.SHA256]::Create()
   $samples=$null
   try{
    if($dumpPcm){$samples=[IO.File]::Create($dumpPcm)}
    $buf=New-Object byte[] (8192*[int]$sound.Format.BlockAlign)
    [long]$bytes=0
    while(($n=$sound.Read($buf,0,$buf.Length)) -gt 0){
     [void]$hash.TransformBlock($buf,0,$n,$buf,0)
     if($samples){$samples.Write($buf,0,$n)}
     $bytes+=$n
     if($bytes -gt 67108864){throw 'Reference PCM budget exceeded'}
    }
    [void]$hash.TransformFinalBlock($buf,0,0)
    if($bytes -le 0){throw 'No decoded data'}
    return [ordered]@{bytes=$bytes;rate=$sound.Format.SamplesPerSecond;channels=$sound.Format.Channels;bits=$sound.Format.BitsPerSample;codec=$sound.Format.FormatTag;digest=[BitConverter]::ToString($hash.Hash).Replace('-','').ToLowerInvariant()}
   }finally{if($samples){$samples.Dispose()};$hash.Dispose()}
  }finally{$sound.Dispose()}
 }finally{$bin.Dispose();$file.Dispose()}
}
$cases=Get-Content -LiteralPath (Join-Path $Root '本轮样本.json') -Raw -Encoding utf8 | ConvertFrom-Json
if($cases.tag -contains 'OGG/TINK' -or $cases.tag -contains 'FCD'){
 $scheme=[IO.File]::OpenRead((Join-Path $Original 'GameData/Formats.dat'))
 try{[GameRes.FormatCatalog]::Instance.DeserializeScheme($scheme)}finally{$scheme.Dispose()}
}
$rows=foreach($c in $cases){
 try{
  $reader=$readers[$c.owner]
  if($null -eq $reader){throw ('Unregistered '+$c.owner)}
  if($c.tag -eq 'HCA'){
   $raw = Join-Path $Root ($c.id+'.reference-f32le')
   $decoded=Decode (Join-Path $Root $c.source) $reader $raw
   [pscustomobject]@{id=$c.id;owner=$c.owner;decoded=$decoded;referencePcm=[IO.Path]::GetFileName($raw)}
   continue
  }
  $decoded=Decode (Join-Path $Root $c.source) $reader
  if(!$c.expected){
   [pscustomobject]@{id=$c.id;owner=$c.owner;decoded=$decoded}
   continue
  }
  $ext=[IO.Path]::GetExtension($c.expected)
  $canonical=@{'.wav'='GameRes|GameRes.WaveAudio';'.mp3'='ArcFormats|GameRes.Formats.Mp3Audio';'.ogg'='ArcFormats|GameRes.Formats.OggAudio';'.opus'='ArcExtra|GameRes.Formats.Opus.OpusAudio';'.wma'='ArcFormats|GameRes.Formats.WmaAudio'}[$ext]
  $target=Decode (Join-Path $Root $c.expected) $readers[$canonical]
  [pscustomobject]@{id=$c.id;owner=$c.owner;decoded=$decoded;expected=$target}
 }catch{[pscustomobject]@{id=$c.id;error=$_.Exception.GetBaseException().Message;trace=$_.Exception.GetBaseException().StackTrace}}
}
[IO.File]::WriteAllText((Join-Path $Root '原版音频对照.json'),(ConvertTo-Json -InputObject @($rows) -Depth 6),[Text.UTF8Encoding]::new($false))
