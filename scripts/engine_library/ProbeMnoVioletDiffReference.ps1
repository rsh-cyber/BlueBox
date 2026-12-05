param(
    [Parameter(Mandatory=$true)][string]$Original,
    [Parameter(Mandatory=$true)][string]$Manifest,
    [Parameter(Mandatory=$true)][string]$Report
)

$ErrorActionPreference='Stop'
Add-Type -AssemblyName PresentationCore
foreach($dll in 'GameRes','ArcFormats','ArcLegacy','ArcExtra'){
    [void][Reflection.Assembly]::LoadFrom((Join-Path $Original ($dll+'.dll')))
}
$readers=@{}
foreach($reader in [GameRes.FormatCatalog]::Instance.ImageFormats){
    $type=$reader.GetType()
    $readers[($type.Assembly.GetName().Name+'|'+$type.FullName)]=$reader
}

function Pixels([string]$path,$reader){
    $stream=[IO.File]::OpenRead($path)
    $bin=[GameRes.BinaryStream]::new($stream,$path,$true)
    try{
        $meta=$reader.ReadMetaData($bin)
        if(!$meta){throw 'Reader declined input'}
        $meta.FileName=$path
        $bin.Position=0
        $bitmap=$reader.Read($bin,$meta).Bitmap
        if($bitmap.Format -ne [Windows.Media.PixelFormats]::Bgra32){
            $bitmap=[Windows.Media.Imaging.FormatConvertedBitmap]::new($bitmap,[Windows.Media.PixelFormats]::Bgra32,$null,0)
        }
        $data=New-Object byte[] ($bitmap.PixelWidth*$bitmap.PixelHeight*4)
        $bitmap.CopyPixels($data,4*$bitmap.PixelWidth,0)
        return [ordered]@{w=$bitmap.PixelWidth;h=$bitmap.PixelHeight;bgra=[BitConverter]::ToString($hash.ComputeHash($data)).Replace('-','').ToLowerInvariant()}
    }finally{
        $bin.Dispose()
        $stream.Dispose()
    }
}

$root=Split-Path -Parent $Manifest
$cases=Get-Content -LiteralPath $Manifest -Raw -Encoding utf8 | ConvertFrom-Json
$hash=[Security.Cryptography.SHA256]::Create()
try {
    $rows=foreach($c in $cases){
        $source=Join-Path $root $c.source
        $canonical=Join-Path $root $c.canonical
        try {
            [GameRes.VFS]::ChDir((Split-Path -Parent $source))
            $d=Pixels $source $readers[$c.owner]
            $e=Pixels $canonical $readers[$c.canonicalOwner]
            [pscustomobject]@{id=$c.id;owner=$c.owner;decoded=$d;expected=$e;referenceMode='original'}
        }catch{
            [pscustomobject]@{id=$c.id;error=$_.Exception.GetBaseException().Message}
        }
    }
    [IO.File]::WriteAllText($Report,(ConvertTo-Json -InputObject @($rows) -Depth 4),[Text.UTF8Encoding]::new($false))
}finally{
    $hash.Dispose()
}
