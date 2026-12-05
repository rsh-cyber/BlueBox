using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class FixedDirectoryFormats
{
    internal sealed record Layout(string Tag,string Owner,string Magic,int CountAt,int TableStart,int Width,int NameAt,int NameBytes,int OffsetAt,int SizeAt,
        int CountBytes=4,int TablePointer=-1,int PayloadBasePointer=-1,bool RelativeToTableEnd=false,int MinPayloadPointer=-1,bool SkipVacant=false,
        int ExtensionAt=-1,int DirectoryChars=0,int FileSizeAt=-1,bool EndRecord=false,
        string Extension="",bool Contiguous=false,bool WideOffset=false,int PlainLengthAt=-1,int ExtensionBytes=4,bool RollingOffset=false,byte NameMask=0,bool SlashMarker=false,string GeneratedName="");
    private static readonly Layout[] Formats=[
        new("DLB","ArcLegacy|GameRes.Formats.AyPio.DlbOpener","3C3C20646C622066696C6520566572312E30303E3E00",22,24,21,0,13,13,17,CountBytes:2),
        new("DLB/V0","ArcLegacy|GameRes.Formats.AyPio.Dlb0Opener","",0,2,21,0,13,13,17,CountBytes:2,Extension:".dlb",Contiguous:true),
        new("K3","ArcLegacy|GameRes.Formats.Gsx.K3Opener","4B33",2,6,64,32,32,0,4,RelativeToTableEnd:true),
        new("PACK/CDPA","ArcFormats|GameRes.Formats.Cdpa.PackOpener","5041434B",4,8,40,0,32,36,32),
        new("PAK/FilePack","ArcFormats|GameRes.Formats.Palette.FilePackOpener","46696C655061636B",8,12,40,0,32,36,32,NameMask:255),
        new("FPK/2.00","ArcFormats|GameRes.Formats.CandySoft.Fpk2Opener","46504B20322E3030",28,32,32,8,24,0,4,SlashMarker:true),
        new("PAK/P8","ArcFormats|GameRes.Formats.TinkerBell.P8Opener","",0,4,28,0,16,24,16,SkipVacant:true,Extension:".pak",Contiguous:true),
        new("PAC/TIGERMAN","ArcLegacy|GameRes.Formats.Tigerman.PacOpener","00000000",4,20,24,0,16,16,20,RelativeToTableEnd:true,Extension:".pac",Contiguous:true),
        new("PK/B-ROOM","ArcLegacy|GameRes.Formats.BRoom.PkOpener","",0,4,24,8,16,-1,4,Extension:".pk|.cpc",RollingOffset:true,Contiguous:true),
        new("DPK/SYSD","ArcFormats|GameRes.Formats.SysD.DpkOpener","5041",2,8,20,0,16,-1,16,CountBytes:2,FileSizeAt:4,RollingOffset:true),
        new("GSD","ArcFormats|GameRes.Formats.MicroVision.GsdOpener","47534400",28,52,32,0,0,0,4,PayloadBasePointer:8,GeneratedName:"D5"),
        new("DAT/UNA","ArcLegacy|GameRes.Formats.MyHarvest.DatOpener","554E410030303100",8,32,48,0,32,32,36),
        new("PAC/PARSLEY","ArcFormats|GameRes.Formats.Parsley.PacOpener","50414330",4,8,40,0,32,32,36),
        new("CAB/PackDat3","ArcFormats|GameRes.Formats.EntExec.CabOpener","5061636B44617433",8,12,268,0,256,256,260,PlainLengthAt:264),
        new("MPK/MAGES","ArcFormats|GameRes.Formats.MAGES.MpkOpener","4D504B00",8,72,256,24,224,0,8,WideOffset:true,PlainLengthAt:16),
        new("UK","ArcFormats|GameRes.Formats.Ucom.UkOpener","554B",2,4,24,0,16,16,20,CountBytes:2),
        new("PKD/ZONE","ArcLegacy|GameRes.Formats.Zone.PkdOpener","01000000",4,16,44,0,32,32,36,PayloadBasePointer:12,Extension:".pkd"),
        new("GSP","ArcFormats|GameRes.Formats.BlackRainbow.GspOpener","",0,4,64,8,56,0,4,Extension:".gsp",Contiguous:true),
        new("PFD","ArcLegacy|GameRes.Formats.Artel.PfdOpener","",0,4,32,0,21,24,28,ExtensionAt:21,ExtensionBytes:3,Extension:".pfd",Contiguous:true),
        new("BMX","ArcFormats|GameRes.Formats.Will.BmxOpener","",4,16,32,0,28,28,-1,FileSizeAt:0,Extension:".bmx",Contiguous:true),
        new("PAC/CLIO","ArcLegacy|GameRes.Formats.Clio.PacOpener","",0,4,40,0,32,36,32,Extension:".pac",Contiguous:true),
        new("PAK/ALPHA","ArcLegacy|GameRes.Formats.AlphaSystem.PakOpener","",0,4,48,0,32,44,36,Extension:".pak",Contiguous:true),
        new("PAK/REDZONE","ArcLegacy|GameRes.Formats.RedZone.PakOpener","",0,4,84,0,68,68,72,Extension:".pak",Contiguous:true),
        new("DAT/CLS","ArcFormats|GameRes.Formats.Lambda.ClsOpener","434C535F46494C454C494E4B",16,28,64,0,40,44,48,TablePointer:24),
        new("PK/BISHOP","ArcFormats|GameRes.Formats.Bishop.PkOpener","8C8E504B",4,12,560,0,512,516,520),
        new("TEX/LEAF","ArcFormats|GameRes.Formats.Leaf.TexOpener","544558205041434B302E3032",12,32,40,0,32,32,36,RelativeToTableEnd:true),
        new("ARC0/WILL","ArcFormats|GameRes.Formats.Will.Arc0Opener","41524330",8,16,32,12,20,0,4,FileSizeAt:4),
        new("DAT/FPACK","ArcLegacy|GameRes.Formats.Iris.DatOpener","465041434B00",6,16,24,0,16,16,20,CountBytes:2,FileSizeAt:8),
        new("MFG","ArcFormats|GameRes.Formats.Silky.MfgOpener","414C5046",4,8,20,0,16,16,-1),
        new("WVX","ArcFormats|GameRes.Formats.Will.WrcOpener","57565830",8,16,32,0,28,28,-1,FileSizeAt:4),
        new("UCG","ArcFormats|GameRes.Formats.Parsley.UcgOpener","64000000",4,8,24,0,20,20,-1),
        new("ADPACK32","ArcFormats|GameRes.Formats.AdPack.Pak32Opener","41445041434B3332",12,16,32,0,24,28,-1,EndRecord:true),
        new("FPK/MFWY","ArcFormats|GameRes.Formats.AdvSys.FpkOpener","4D465759",4,16,32,0,24,28,24,MinPayloadPointer:8),
        new("MIF","ArcFormats|GameRes.Formats.Basil.PakOpener","4D494600",4,8,24,0,16,16,20),
        new("ARC/ARC1","ArcFormats|GameRes.Formats.Succubus.ArcOpener","41524331",4,16,24,0,16,20,16,TablePointer:8),
        new("ARC/ApplePie","ArcLegacy|GameRes.Formats.ApplePie.ArcOpener","41524310",4,16,24,0,16,20,16,TablePointer:12),
        new("CPA","ArcLegacy|GameRes.Formats.Aquarium.PakOpener","43504100",12,32,32,0,16,16,20,PayloadBasePointer:8,SkipVacant:true),
        new("PHS","ArcLegacy|GameRes.Formats.Uran.PhsOpener","4B504853",12,80,20,0,12,12,16,RelativeToTableEnd:true),
        new("DPF","ArcLegacy|GameRes.Formats.Mutation.DpfOpener","4450464C",4,6,24,0,16,16,20,CountBytes:2),
        new("DAT/MUSE","ArcLegacy|GameRes.Formats.Muse.DatOpener","4D555345",16,22,267,11,256,7,2,CountBytes:2),
        new("NAF","ArcLegacy|GameRes.Formats.Brownie.NafOpener","312E42524F574E4945",48,56,32,0,16,20,24,TablePointer:52,ExtensionAt:16),
        new("K5","ArcLegacy|GameRes.Formats.Gsx.K5Opener","4B350100",4,12,256,128,64,200,204,TablePointer:8,DirectoryChars:64)
    ];
    private static readonly Dictionary<uint,Layout> ByHead=Formats.Where(f=>f.Magic.Length>=8)
        .ToDictionary(f=>BinaryPrimitives.ReadUInt32LittleEndian(Convert.FromHexString(f.Magic)));
    private static readonly Dictionary<string,Layout> ByTag=Formats.ToDictionary(f=>f.Tag);
    private static readonly ILookup<string,Layout> ByExtension=Formats.Where(f=>f.Magic.Length==0).SelectMany(f=>f.Extension.Split('|').Select(ext=>(ext,f))).ToLookup(x=>x.ext,x=>x.f);
    private static readonly Encoding Sjis=Encoding.GetEncoding(932,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
    private static readonly Encoding Wide=new UnicodeEncoding(false,false,true);
    internal static Layout? Lookup(ReadOnlySpan<byte> head,string extension)
    {
        if(head.StartsWith("UK"u8))return ByTag["UK"];
        if(head.StartsWith("K3"u8))return ByTag["K3"];
        if(head.Length<4 || !ByHead.TryGetValue(BinaryPrimitives.ReadUInt32LittleEndian(head),out var f))return null;
        return (f.Extension.Length==0 || f.Extension==extension) && head.StartsWith(Convert.FromHexString(f.Magic))?f:null;
    }
    internal static bool LooksLikeDpk(ReadOnlySpan<byte> head,long size)=>head.Length>=8 && head.StartsWith("PA"u8) && BinaryPrimitives.ReadUInt32LittleEndian(head[4..])==size;
    internal static IEnumerable<Layout> Unsigned(string extension)=>ByExtension[extension];
    internal static IEnumerable<KeyValuePair<string,string>> Readers=>Formats.Select(f=>KeyValuePair.Create(f.Tag,f.Owner));
    internal static Layout? Find(string tag)=>ByTag.GetValueOrDefault(tag);
    private static string Text(ReadOnlySpan<byte> b,bool wide)
    {
        if(wide){int i=0;while(i+1<b.Length && (b[i]!=0 || b[i+1]!=0))i+=2;return Wide.GetString(b[..i]);}
        int end=b.IndexOf((byte)0);return Sjis.GetString(end<0?b:b[..end]);
    }
    internal static IndexedCatalogArchive.Index Directory(FileStream file,Layout f,CancellationToken token)
    {
        byte[] h=new byte[(int)Math.Min(file.Length,96)];file.ReadExactly(h);
        void Check(bool ok){if(!ok)throw new InvalidDataException(f.Tag+" 的目录或载荷边界不符");}
        uint Field(int off){Check(off>=0 && off+4<=h.Length);return BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(off));}
        string ext=Path.GetExtension(file.Name).ToLowerInvariant();
        Check((f.Magic.Length==0 ? f.Extension.Split('|').Contains(ext) : (f.Tag=="DPK/SYSD"?LooksLikeDpk(h,file.Length):Lookup(h,ext)==f)) && f.CountAt+f.CountBytes<=h.Length);
        uint count=f.CountBytes==2?BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(f.CountAt)):Field(f.CountAt);
        if(f.FileSizeAt>=0)Check(Field(f.FileSizeAt)==file.Length);
        long table=f.TablePointer<0?f.TableStart:Field(f.TablePointer);
        long end=table+(long)count*f.Width;
        Check(count is >0 and <=200000 && table>=f.TableStart && end<=file.Length && end-table<=32*1024*1024);
        long origin=f.RelativeToTableEnd?end:f.PayloadBasePointer<0?0:Field(f.PayloadBasePointer);
        long minimum=f.MinPayloadPointer<0?0:Field(f.MinPayloadPointer);
        Check((minimum==0 || minimum>=end) && (origin==0 || origin>=end));
        file.Position=table;
        var rows=new List<IndexedCatalogArchive.Row>();byte[] record=new byte[f.Width];
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();file.ReadExactly(record);
            if(f.SkipVacant && record[f.NameAt]==0 || f.SlashMarker && record[f.NameAt]==47)continue;
            if(f.EndRecord && i==count-1)
            {
                long stop=BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(f.OffsetAt));
                Check(rows.Count>0 && stop>=rows[^1].Offset && stop<=file.Length);
                rows[^1]=rows[^1] with {Length=stop-rows[^1].Offset};
                break;
            }
            var field=record.AsSpan(f.NameAt,f.NameBytes);
            if(f.NameMask!=0)for(int n=0;n<field.Length;n++)field[n]^=f.NameMask;
            string name=f.GeneratedName.Length>0?i.ToString(f.GeneratedName)+".wav":Text(field,f.DirectoryChars>0);
            if(f.ExtensionAt>=0){
                string extName=Text(record.AsSpan(f.ExtensionAt,f.ExtensionBytes),false);
                if(extName.Length>0)name=Path.ChangeExtension(name,extName);
            }
            if(f.DirectoryChars>0){
                string directory=Text(record.AsSpan(0,f.DirectoryChars*2),true);
                if(directory.Length>0)name=directory+"/"+name;
            }
            long storedOffset=f.RollingOffset?(rows.Count==0?end:rows[^1].Offset+rows[^1].Length):f.WideOffset?BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(f.OffsetAt)):BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(f.OffsetAt));
            Check(storedOffset>=0 && storedOffset<=file.Length);
            long offset=origin+storedOffset;
            long size=f.SizeAt<0?file.Length-offset:BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(f.SizeAt));
            if(f.Contiguous && (rows.Count==0 || f.SizeAt>=0))Check(offset==(rows.Count==0?end:rows[^1].Offset+rows[^1].Length));
            if(f.PlainLengthAt>=0)Check(BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(f.PlainLengthAt))==size);
            if(f.SizeAt<0 && rows.Count>0)
            {
                Check(offset>=rows[^1].Offset);
                rows[^1]=rows[^1] with {Length=offset-rows[^1].Offset};
            }
            Check(offset>=Math.Max(minimum,f.TableStart) && offset<=file.Length && size<=file.Length-offset &&
                (offset>=end || offset+size<=table));
            rows.Add(new(CatalogArchives.SafeName(name),offset,size));
        }
        Check(rows.Count>0 && (!f.Contiguous || rows[^1].Offset+rows[^1].Length==file.Length));
        return new(rows);
    }
}
