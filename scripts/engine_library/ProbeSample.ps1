param([Parameter(Mandatory)][string]$Plan,[Parameter(Mandatory)][string]$Result)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$job=Get-Content -Raw -Encoding UTF8 -LiteralPath $Plan | ConvertFrom-Json
[void][Reflection.Assembly]::LoadFrom((Join-Path $job.original 'GameRes.dll'))
$catalog=[GameRes.FormatCatalog]::Instance
$group=$job.category
$fmt=$catalog.$group | Where-Object {($_.GetType().Assembly.GetName().Name+'|'+$_.GetType().FullName) -eq $job.owner} | Select-Object -First 1
if($null -eq $fmt){throw 'reader unavailable'}
$checked=New-Object Collections.ArrayList
$sha=[Security.Cryptography.SHA256]::Create()
try {
 foreach($sample in $job.samples){
    $rec=[ordered]@{file=$sample.file;sample=$sample.sample;basis=$sample.basis;state='拒绝样本'}
    try{
        if($group -eq 'ArcFormats'){
            $view=[GameRes.ArcView]::new($sample.file)
            try{
                $arc=$fmt.TryOpen($view)
                if($null -eq $arc){throw '未接受目录'}
                try{
                    $entries=@($arc.Dir);$rec.entries=$entries.Length
                    $entry=$entries | Where-Object {$_.Size -gt 0 -and $_.Size -lt 2097152} | Select-Object -First 1
                    if($null -eq $entry){throw '无适合小样本核验的非空条目'}
                    $stream=$fmt.OpenEntry($arc,$entry)
                    try{
                        $buf=New-Object 'Byte[]' 65536
                        $length=$stream.Read($buf,0,$buf.Length)
                        if($length -lt 1){throw '空载荷'}
                        $rec.entry=$entry.Name;$rec.bytesTested=$length
                        $rec.digest=[BitConverter]::ToString($sha.ComputeHash($buf,0,$length)).Replace('-','')
                        $rec.state='目录及首项载荷抽验'
                    }finally{$stream.Dispose()}
                }finally{$arc.Dispose()}
            }finally{$view.Dispose()}
        }else{
            $file=[IO.File]::OpenRead($sample.file)
            try{
                $inputStream=[GameRes.BinaryStream]::new($file,$sample.file,$true)
                try{
                    if($group -eq 'ImageFormats'){
                        $info=$fmt.ReadMetaData($inputStream)
                        if($null -eq $info -or $info.Width -le 0 -or $info.Height -le 0 -or ([long]$info.Width)*$info.Height -gt 4194304){throw '未确认图像尺寸或超出像素抽验上限'}
                        $inputStream.Position=0;$image=$fmt.Read($inputStream,$info)
                        $bmp=$image.Bitmap
                        if($bmp.PixelWidth -ne $info.Width -or $bmp.PixelHeight -ne $info.Height){throw '解码尺寸不符'}
                        $stride=[int][Math]::Ceiling($bmp.PixelWidth*$bmp.Format.BitsPerPixel/8.0)
                        $pixels=New-Object 'Byte[]' ($stride*$bmp.PixelHeight);$bmp.CopyPixels($pixels,$stride,0)
                        $rec.width=$bmp.PixelWidth;$rec.height=$bmp.PixelHeight;$rec.digest=[BitConverter]::ToString($sha.ComputeHash($pixels)).Replace('-','')
                        $rec.state='像素输出抽验'
                    }elseif($group -eq 'AudioFormats'){
                        $sound=$fmt.TryOpen($inputStream)
                        if($null -eq $sound){throw '未接受音轨'}
                        try{
                            $buf=New-Object 'Byte[]' 65536
                            $length=$sound.Read($buf,0,$buf.Length)
                            if($length -lt 1 -or $sound.Format.SamplesPerSecond -lt 1){throw '未取得有效采样'}
                            $rec.bytesTested=$length;$rec.sampleRate=$sound.Format.SamplesPerSecond
                            $rec.digest=[BitConverter]::ToString($sha.ComputeHash($buf,0,$length)).Replace('-','')
                            $rec.state='音轨采样抽验'
                        }finally{$sound.Dispose()}
                    }else{
                        if(-not $fmt.IsScript($inputStream)){throw '脚本格式未确认'}
                        $file.Position=0;$data=$fmt.Read($sample.file,$file)
                        if($null -eq $data){throw '脚本对象为空'}
                        $rec.state='脚本对象抽验'
                    }
                }finally{$inputStream.Dispose()}
            }finally{$file.Dispose()}
        }
    }catch{$rec.reason=$_.Exception.GetBaseException().Message}
    [void]$checked.Add([pscustomobject]$rec)
    if($rec.state -ne '拒绝样本'){break}
 }
}finally{$sha.Dispose()}
[pscustomobject]@{owner=$job.owner;checks=@($checked)} | ConvertTo-Json -Depth 5 | Out-File -LiteralPath $Result -Encoding utf8
