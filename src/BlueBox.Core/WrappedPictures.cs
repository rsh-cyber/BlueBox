using System.Buffers.Binary;
using System.IO.Compression;

namespace BlueBox.Core;

internal static class WrappedPictures
{
    internal const string IsmPngTag="PNG/ISM";
    internal const string IsmPngOwner="ArcFormats|GameRes.Formats.Ism.PngIsmFormat";
    private const string GrooverPcgTag="GROOVER/PCG/IMAGE";
    private const string RainImageTag="CGD/RAIN";
    private const string NpfImageTag="IMGX/NPF";
    private const int Limit=64*1024*1024;
    private static readonly byte[] PngHead=[137,80,78,71,13,10,26,10];
    private static readonly Dictionary<string,string> Owners=new(){
        ["ERI"]="ArcFormats|GameRes.Formats.Entis.EriFormat",
        ["BMP"]="GameRes|GameRes.BmpFormat",
        [VnMakerFiles.PngTag]="ArcFormats|GameRes.Formats.VnMaker.PngFormat",
        ["PNG"]="GameRes|GameRes.PngFormat",
        [WebpImages.Tag]=WebpImages.Owner,
        [IsmPngTag]=IsmPngOwner,
        ["JPEG"]="GameRes|GameRes.JpegFormat",
        ["ALO"]="ArcFormats|GameRes.Formats.BeF.AloFormat",
        ["NGW"]="ArcLegacy|GameRes.Formats.Brownie.NgwFormat",
        ["GDF"]="ArcLegacy|GameRes.Formats.Mink.GdfFormat",
        ["GGF"]="ArcLegacy|GameRes.Formats.YellowCap.GgfFormat",
        ["PNX"]="ArcFormats|GameRes.Formats.Misc.PnxFormat",
        ["P/4AG"]="ArcFormats|GameRes.Formats.Xuse.P4AGFormat",
        ["PNX/ZENOS"]="ArcLegacy|GameRes.Formats.Zenos.PnxFormat",
        ["GEF"]="ArcLegacy|GameRes.Formats.YellowCap.GefFormat",
        ["MGF"]="ArcFormats|GameRes.Formats.Malie.MgfFormat",
        ["PRG"]="ArcLegacy|GameRes.Formats.Regrips.PrgFormat",
        ["BRG"]="ArcLegacy|GameRes.Formats.Regrips.BrgFormat",
        ["BMZ"]="ArcFormats|GameRes.Formats.BlackRainbow.BmzFormat",
        ["JPG/HIDDEN"]="ArcLegacy|GameRes.Formats.Gaia.HiddenJpegFormat",
        ["PSM"]="ArcFormats|GameRes.Formats.Misc.PsmFormat",
        ["PGA"]="ArcFormats|GameRes.Formats.Palette.PgaFormat",
        ["BMP/MB"]="ArcFormats|GameRes.Formats.MbImageFormat",
    };
    internal static IEnumerable<KeyValuePair<string,string>> Readers=>Owners.Concat(LegacyPictures.Readers);
    internal static string? Owner(string tag)=>tag==NpfImageTag?LegacyArchives.Owner("NPF"):
        tag==RainImageTag?LegacyArchives.Owner("BIN/RAIN"):
        tag==GrooverPcgTag?LegacyArchives.Owner("DAT/PCG"):
        Owners.GetValueOrDefault(tag) ?? LegacyPictures.Owner(tag);
    private static void Check(bool ok){if(!ok)throw new InvalidDataException("图像边界、像素参数或数据校验失败");}
    internal static int ProbeLength(string extension) => extension is ".pict" or ".pct" or ".pic" ? 526 : 96;
    internal static string? Candidate(ReadOnlySpan<byte> b,string ext,long size,string? archiveReader=null){
        if(b.Length<10 || size>Limit)return null;
        if(archiveReader=="DAT/PCG" && LegacyPictures.GrooverPcgHeader(b,size))return GrooverPcgTag;
        if(archiveReader=="BIN/RAIN" && ext==".cgd" && LegacyPictures.RainCgdHeader(b,size))return RainImageTag;
        if(archiveReader=="NPF" && b.StartsWith("IMGX"u8))return NpfImageTag;
        if((ext is ".eri" or ".emi") && LegacyArchives.HasEriImageHeader(b))return "ERI";
        if(LegacyPictures.Candidate(b,ext,size) is {} restored)return restored;
        if(b.StartsWith(PngHead))return archiveReader=="ISA"?IsmPngTag:"PNG";
        if(ext==".png" && VnMakerFiles.Matches(b,PngHead))return VnMakerFiles.PngTag;
        if(b[0]==255 && b[1]==216 && b[2]==255)return "JPEG";
        if(b.StartsWith("BM"u8))return "BMP";
        if(b.StartsWith("MalieGF"u8))return "MGF";
        if(b.StartsWith("PGAP"u8))return "PGA";
        if(b[0]==237 && b[1..].StartsWith("PNG\r\n"u8))return "PSM";
        if(b[0]==137 && b[1..].StartsWith("PNX"u8))return "PNX/ZENOS";
        if(b.StartsWith(PngHead.AsSpan(2)))return "P/4AG";
        uint stamp=BinaryPrimitives.ReadUInt32LittleEndian(b);
        if(stamp==0x2f2638e1)return "PNX";
        if(stamp==0xb8b1af76)return "PRG";
        if(b.Length>=20 && (stamp==0x10100 || stamp==0xff010100) && b[12..].StartsWith(PngHead))return "GEF";
        if(b[8..].StartsWith("BM"u8) && b.Length>=16 && BinaryPrimitives.ReadUInt32LittleEndian(b[10..])+8L==size)return "GGF";
        if(b.StartsWith("ZLC3"u8) && b[8]==0x78)return "BMZ";
        if(b[0]==0 && b[1]==255 && b[2]==253)return "JPG/HIDDEN";
        uint bmpLength=BinaryPrimitives.ReadUInt32LittleEndian(b[2..]);
        if((bmpLength^0xffffffffu)==size && b[0]==0xbd && b[1]==0xb2)return "BRG";
        if(bmpLength!=size)return null;
        if(b.StartsWith("NG"u8))return "NGW";
        if(b.StartsWith("GD"u8))return "GDF";
        if(ext==".alo" && b[0]==0 && b[1]==0)return "ALO";
        if(b.StartsWith("MB"u8)||b.StartsWith("MC"u8)||b.StartsWith("MK"u8)||b.StartsWith("XX"u8)||b.StartsWith("CL"u8))return "BMP/MB";
        return null;
    }
    private static byte[] Load(string path){
        using var f=File.OpenRead(path);Check(f.Length is >0 and <=Limit);byte[] b=new byte[(int)f.Length];f.ReadExactly(b);return b;
    }
    internal static (byte[] Body,string Ext) Restore(byte[] b,string tag,string extension,CancellationToken token){
        if(LegacyPictures.Owner(tag)!=null)return LegacyPictures.Restore(b,tag,extension,token);
        switch(tag){
        case "ERI":return LegacyArchives.RestoreEriImage(b,null,null,token,out _);
        case "JPEG":return (b,".jpg");
        case "JPG/HIDDEN":Check(b.Length>100);return(b[100..],".jpg");
        case "PNG":return(b,".png");
        case GrooverPcgTag:return LegacyPictures.ReadGrooverPcg(b,token);
        case RainImageTag:return LegacyPictures.ReadRainCgd(b,token);
        case NpfImageTag:return LegacyPictures.ReadNpfImage(b,token);
        case IsmPngTag:
            Check(b.Length>=33 && b.AsSpan().StartsWith(PngHead));
            if(b[24]!=8 || b[25]!=6)return (b,".png");
            var image=DecodePngPixels(b,token);
            for(int i=3;i<image.Bgra.Length;i+=4)image.Bgra[i]^=255;
            return (PgdPng.Encode(image,token),".png");
        case VnMakerFiles.PngTag: VnMakerFiles.Restore(b,token);return(b,".png");
        case "GEF":Check(b.Length>36);return(b[12..],".png");
        case "P/4AG":return([137,80,..b],".png");
        case "PGA":
            Check(b.Length>=11);var png=new byte[b.Length+5];PngHead.CopyTo(png,0);b.AsSpan(3).CopyTo(png.AsSpan(8));
            for(int i=0;i<8;i++)png[8+i]^="PGAECODE"u8[i];
            return(png,".png");
        case "PNX/ZENOS":case "MGF":case "PSM":PngHead.CopyTo(b,0);return(b,".png");
        case "PRG":case "PNX":case "BRG":
            int key=tag=="PNX"?b[0]^137:255;for(int i=0;i<b.Length;i++)b[i]^=(byte)key;
            return(b,tag=="BRG"?".bmp":".png");
        case "GGF":return(b[8..],".bmp");
        case "BMZ":
            int size=BitConverter.ToInt32(b,4);Check(size is >=54 and <=Limit);
            using(var input=new MemoryStream(b,8,b.Length-8,false))
            using(var zip=new ZLibStream(input,CompressionMode.Decompress)){
                byte[] output=new byte[size];zip.ReadExactly(output);Check(zip.ReadByte()==-1);
                return(output,".bmp");
            }
        default:b[0]=66;b[1]=77;return (b,".bmp");
        }
    }
    internal static bool HasPngHeader(ReadOnlySpan<byte> bytes,long length) =>
        length is >=33 and <=Limit && bytes.Length>=33 && bytes.StartsWith(PngHead) &&
        BinaryPrimitives.ReadUInt32BigEndian(bytes[8..])==13 && bytes[12..16].SequenceEqual("IHDR"u8) &&
        BinaryPrimitives.ReadInt32BigEndian(bytes[16..])>0 && BinaryPrimitives.ReadInt32BigEndian(bytes[20..])>0;

    internal static PgdRaster DecodePngPixels(byte[] source,CancellationToken token,bool allowAlignedZeroPadding=false)
    {
        Check(source.Length>=33);
        int w=BinaryPrimitives.ReadInt32BigEndian(source.AsSpan(16)),h=BinaryPrimitives.ReadInt32BigEndian(source.AsSpan(20));
        Check(w>0 && h>0 && (long)w*h<=PgdDecoder.MaxPixels);
        int length=MappedPngRepair.ValidatedLength(source,token,allowArchivePadding:allowAlignedZeroPadding);
        Check(length>0);
        token.ThrowIfCancellationRequested();
        var pixels=HgJpeg.Decode(source.AsSpan(0,length),w,h);
        token.ThrowIfCancellationRequested();
        return new(){Width=w,Height=h,Bgra=pixels};
    }
    internal sealed record Picture(byte[] Encoded,string Ext,int Width,int Height,byte[] Pixels,int OffsetX,int OffsetY,string? Dependency);
    internal static Picture Decode(string path,string tag,CancellationToken token,string? sourceFolder=null,string? sourceName=null,string? selectedRoot=null,string? zipPath=null){
        var source=Load(path);string extension=Path.GetExtension(path).ToLowerInvariant();
        Check(Candidate(source,extension,source.Length,tag==IsmPngTag?"ISA":tag==NpfImageTag?"NPF":tag==RainImageTag?"BIN/RAIN":tag==GrooverPcgTag?"DAT/PCG":null)==tag);
        string? sourceDirectory=sourceFolder??Path.GetDirectoryName(path);
        int x=0,y=0;string? baseline=null;
        var (b,ext)=tag switch {
            "AKB"=>LegacyPictures.ReadSilkyAkb(source,token,out x,out y),
            "PT1"=>LegacyPictures.ReadFfaPt1(source,token,out x,out y),
            "MAI/IZUMI"=>LegacyPictures.ReadIzumiMai2(source,token,out x,out y),
            "NCG"=>LegacyPictures.ReadNekotaroNcg(source,token,out x,out y),
            "TCZ"=>LegacyPictures.ReadPonytailNmi(source,tag,token,out x,out y),
            "LFG"=>LegacyPictures.ReadLeafLfg(source,token,out x,out y),
            "GRD/TMR-HIRO"=>LegacyPictures.ReadTmrGrd(source,token,out x,out y),
            "ELG"=>LegacyPictures.ReadLucifenElg(source,token,out x,out y),
            "EPA"=>LegacyPictures.ReadPajamasEpa(source,token,out x,out y),
            "CLS"=>LegacyPictures.ReadLambdaCls(source,token,out x,out y),
            "IAR/IMAGE"=>LegacyPictures.ReadIarPictureWithOffset(source,token,out x,out y),
            "GSA"=>LegacyPictures.ReadBishopGsa(source,token,out x,out y),
            "MCG"=>LegacyPictures.ReadFncMcg(source,token,out x,out y),
            "PMS"=>LegacyPictures.ReadAlicePms(source,token,out x,out y),
            "BIZ"=>LegacyPictures.ReadAdvizBiz(source,sourceDirectory,sourceName??Path.GetFileName(path),selectedRoot,token),
            "GIZ/2"=>LegacyPictures.ReadAdvizGiz(source,false,sourceDirectory,sourceName??Path.GetFileName(path),selectedRoot,token,out x,out y),
            "GIZ"=>LegacyPictures.ReadAdvizGiz(source,true,null,null,null,token,out x,out y),
            "PDT/UK2"=>LegacyPictures.ReadAyPioPdt(source,false,token,out x,out y),
            "PDT/5"=>LegacyPictures.ReadAyPioPdt(source,true,token,out x,out y),
            "MAG/MAKI02"=>LegacyPictures.ReadMakiMag(source,token,out x,out y),
            "CRX"=>LegacyPictures.ReadCircusCrx(source,token,out x,out y),
            "DREF"=>LegacyPictures.ReadEmoteDref(source,sourceDirectory!,sourceName??Path.GetFileName(path),zipPath,token,out x,out y),
            "RIP"=>LegacyPictures.ReadRugpRip(source,token,out x,out y),
            "G"=>LegacyPictures.ReadHyperWorksG(source,token,out x,out y),
            "PICT/MAC"=>LegacyPictures.ReadQuickDraw(source,token,out x,out y),
            "GEC"=>LegacyPictures.ReadYellowPigGec(source,token,out x,out y),
            "EPF"=>LegacyPictures.ReadCandyEpf(source,token,out x,out y),
            "GPH"=>LegacyPictures.ReadElfGph(source,token,out x,out y),
            "CZ"=>LegacyPictures.ReadKeyCz(source,token,out x,out y),
            "GCC"=>LegacyPictures.ReadElfGcc(source,token,out x,out y),
            "CG"=>LegacyPictures.ReadAgsCg(source,token,out x,out y),
            "DCF"=>LegacyPictures.ReadAliceDcf(source,sourceDirectory!,token),
            "CRXD"=>LegacyPictures.ReadCircusCrxd(source,sourceDirectory!,token,out x,out y),
            "IPT"=>LegacyPictures.ReadArtemisIpt(source,sourceDirectory!,token,out x,out y),
            "BSG"=>LegacyPictures.ReadBishopBsg(source,token,out x,out y),
            "GPC/PC98"=>LegacyPictures.ReadAdv98Gpc(source,token,out x,out y),
            "DZI"=>LegacyPictures.ReadMalieDzi(source,sourceDirectory!,token),
            "DIF/MnV"=>LegacyPictures.ReadMnoVioletDif(source,sourceDirectory!,sourceName??Path.GetFileName(path),zipPath,token),
            "DPO"=>LegacyPictures.ReadJamDividedPicture(source,sourceDirectory!,token),
            "MAG"=>LegacyPictures.ReadBananaMag(source,token,out x,out y),
            "MCG/MEBIUS"=>LegacyPictures.ReadMebiusMcg(source,token,out x,out y),
            "TXT/uGOS"=>LegacyPictures.ReadUgosTiles(source,sourceDirectory,selectedRoot,token),
            "ERI"=>LegacyArchives.RestoreEriImage(source,sourceDirectory,selectedRoot,token,out baseline),
            LegacyPictures.CsWareGdtKey=>LegacyPictures.ReadCsWareGdt(source,token,out x,out y),
            "GDT"=>LegacyPictures.ReadGdt(source,out x,out y,out baseline),
            "FG/FWEI"=>LegacyPictures.ReadFwei(source,sourceDirectory!,sourceName??Path.GetFileName(path),token,out x,out y),
            "LMG"=>LegacyPictures.ReadLmg(source,sourceName??Path.GetFileName(path),token),
            "WBM/HYPATIA"=>LegacyPictures.HypatiaBitmap(source,sourceDirectory,token),
            "LSG"=>LegacyPictures.ReadKogadoLsg(source,sourceDirectory,sourceName??Path.GetFileName(path),token),
            "CBM"=>LegacyPictures.ReadKeroCbm(source,sourceDirectory,sourceName??Path.GetFileName(path),token),
            "BJR"=>LegacyPictures.ReadLeafBjr(source,sourceName??Path.GetFileName(path),token),
            _=>Restore(source,tag,extension,token),
        };
        int w,h;
        if(ext==".png"){
            Check(b.Length>=33 && TrialExtractor.WholeMedia(b)==".png");
            w=BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(16));h=BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(20));
        }else if(ext==".jpg"){(w,h)=HgJpeg.Dimensions(b);}
        else (w,h)=BitmapDimensions(b);
        Check(w>0 && h>0 && (long)w*h<=16*1024*1024);
        if(tag is "GGF" or "GEF"){int at=tag=="GEF"?4:0;Check(BitConverter.ToInt32(source,at)==w && BitConverter.ToInt32(source,at+4)==h);}
        token.ThrowIfCancellationRequested();
        return new(b,ext,w,h,HgJpeg.Decode(b,w,h),x,y,baseline);
    }

    internal static (int Width, int Height) BitmapDimensions(ReadOnlySpan<byte> bytes)
    {
        Check(bytes.Length >= 54 && bytes.StartsWith("BM"u8) && BinaryPrimitives.ReadUInt32LittleEndian(bytes[2..]) == bytes.Length);
        int dib = BinaryPrimitives.ReadInt32LittleEndian(bytes[14..]);
        int pixelsAt = BinaryPrimitives.ReadInt32LittleEndian(bytes[10..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(bytes[28..]);
        int width = BinaryPrimitives.ReadInt32LittleEndian(bytes[18..]);
        long height = Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(bytes[22..]));
        Check(width > 0 && height > 0 && width * height <= LegacyPictures.MaxPixels &&
            dib >= 40 && dib <= bytes.Length - 14 && pixelsAt >= 14 + dib && pixelsAt <= bytes.Length &&
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[26..]) == 1 && bits is 1 or 4 or 8 or 24 or 32 &&
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[30..]) == 0 && ((long)width * bits + 31) / 32 * 4 * height <= bytes.Length - pixelsAt);
        return (width, (int)height);
    }
    internal static void Validate(string path,string tag,CancellationToken token,string? selectedRoot=null){
        if(tag==WebpImages.Tag)WebpImages.Validate(path,token);
        else Decode(path,tag,token,selectedRoot:selectedRoot);
    }
    internal static IEnumerable<ResourceSlice> Read(string path,string tag,CancellationToken token,string? selectedRoot=null){
        if(tag==WebpImages.Tag)WebpImages.ReadInfo(path,token);
        else Decode(path,tag,token,selectedRoot:selectedRoot);
        string name=Path.GetFileName(path);yield return new(path,name,0,new FileInfo(path).Length,null,tag){OriginalName=name,ArchiveIndex=0};
    }
    internal static void Publish(AssetRecord asset,string root,string tag,bool dedicated,CancellationToken token,string? gameRoot=null,string? archiveReader=null){
        if(tag==WebpImages.Tag){WebpImages.Publish(asset,root,token);return;}
        string? source=tag is "TXT/uGOS" or "ERI" or "DCF" or "CRXD" or "IPT" or "WBM/HYPATIA" or "LSG" or "CBM" or "FG/FWEI" or "DZI" or "DIF/MnV" or "DREF" or "DPO" or "BIZ" or "GIZ/2" && dedicated && gameRoot!=null?
            SafeFiles.Child(gameRoot,asset.Package):null;
        string? zipPath=null;
        if(tag is "DIF/MnV" or "DREF" && archiveReader=="ZIP" && gameRoot!=null)
        {
            zipPath=SafeFiles.Child(gameRoot,asset.Package);
            ProjectOrganizer.CheckPath(gameRoot,zipPath);
        }
        string? name=tag is "BJR" or "LMG" or "FG/FWEI" or "DIF/MnV" or "DREF"?asset.OriginalName??asset.Name:Path.GetFileName(source);
        var p=Decode(asset.RawPath,tag,token,Path.GetDirectoryName(source),name,gameRoot,zipPath);
        string ext=Path.GetExtension(asset.Name).ToLowerInvariant();
        bool keep=tag=="PNG" && ext==".png" || tag=="JPEG" && ext is ".jpg" or ".jpeg" || tag=="BMP" && ext==".bmp";
        string target=asset.RawPath;
        if(!keep){
            bool png=p.Ext==".bmp";
            byte[] data=png?PgdPng.Encode(new(){Width=p.Width,Height=p.Height,Bgra=p.Pixels},token):p.Encoded;
            target=SafeFiles.Child(Path.Combine(root,"图像转换"),asset.Id+(png?".png":p.Ext));
            asset.PreviewSha256=SafeFiles.WriteNew(target,data);asset.PreviewByteLength=data.Length;
        }
        if(asset.Kind!="image")asset.Category=AssetKinds.Classify(Path.ChangeExtension(asset.Name,p.Ext),asset.Package).Category;
        if(tag is "MSK/ANKH" or "MSK/AI5" or "MSK/MAI" or "ALP/GAMESYSTEM" or "RMSK/SILKY'S" or "AP-0" or "ACD" or "ALP/BeF" or "TBL/PAN" or "MSK0" or "WMK" or "KSL" or "MSK/G16" or "MAL" or "WM2" or "ALP/MEGU" or "HMP" or "CHD" || tag=="MOE" && ext==".shw" || (tag=="WIP" || tag=="PKT/DM") && ext==".msk")asset.Category="蒙版";
        if(tag=="MCG/MEBIUS" && ext==".msk")asset.Category="蒙版";
        if(tag=="GRP/BROCCOLI" && Path.GetFileNameWithoutExtension(asset.Name).EndsWith("_m",StringComparison.OrdinalIgnoreCase))asset.Category="蒙版";
        if(tag=="CHR")asset.Category="立绘";
        if(tag=="BGD")asset.Category="背景";
        if(tag=="BTN/SUR")asset.Category="界面";
        asset.PreviewPath=target;asset.PayloadReader=Owner(tag);asset.Kind="image";asset.Width=p.Width;asset.Height=p.Height;
        if(tag is LegacyPictures.CsWareGdtKey or "MAI/IZUMI" or "NCG" or "LFG" or "GRD/TMR-HIRO" or "TCZ" or "PT1" or "ELG" or "GDT" or "FG/FWEI" or "MAG" or "MCG/MEBIUS" or "GPC/PC98" or "DREF" or "RIP" or "G" or "PICT/MAC" or "GEC" or "EPF" or "GPH" or "CZ" or "GCC" or "CG" or "CRX" or "CRXD" or "IPT" or "BSG" or "PDT/UK2" or "PDT/5" or "MAG/MAKI02" or "GIZ" or "GIZ/2" or "MCG" or "PMS" or "GSA" or "IAR/IMAGE" or "AKB" or "EPA" or "CLS"){asset.OffsetX=p.OffsetX;asset.OffsetY=p.OffsetY;}
        if(p.Dependency!=null)asset.Dependency=p.Dependency;
        if(dedicated || !keep)asset.State=LegacyPictures.Tag(tag)+" 像素已核验";
    }
}
