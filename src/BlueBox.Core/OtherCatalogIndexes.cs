using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class OtherCatalogIndexes
{
    private const int MaxRows=200000;
    private static readonly Encoding Encoding932=Encoding.GetEncoding(932,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
    private static readonly Dictionary<string,(string Owner,byte[] Signature)> Formats=new(){
        ["ALK"]=("ArcFormats|GameRes.Formats.AliceSoft.AlkOpener","ALK0"u8.ToArray()),
        ["MJA"]=("ArcFormats|GameRes.Formats.Artemis.MjaOpener","MJA0"u8.ToArray()),
        ["MGX"]=("ArcFormats|GameRes.Formats.UMeSoft.MgxOpener","MGX\x1a"u8.ToArray()),
        ["DAT/FPK"]=("ArcFormats|GameRes.Formats.Abel.FpkOpener","FPK\0"u8.ToArray()),
        ["GLNK/MIRIS"]=("ArcFormats|GameRes.Formats.Miris.GlnkOpener","GLNK"u8.ToArray()),
        ["MRG/mrg0"]=("ArcFormats|GameRes.Formats.FC01.Mrg0Opener","mrg0"u8.ToArray()),
        ["DAT/CHERRY"]=("ArcFormats|GameRes.Formats.Cherry.DatOpener","MYK00\x1a"u8.ToArray()),
        ["BSC"]=("ArcFormats|GameRes.Formats.Bishop.BscOpener","BSS-Composition\0"u8.ToArray()),
        ["VBD/SOUND"]=("ArcLegacy|GameRes.Formats.Witch.SoundDataOpener","SOUNDDATE "u8.ToArray()),
        ["WBP"]=("ArcFormats|GameRes.Formats.WildBug.WbpOpener","ARCFORM"u8.ToArray())
    };
    private static readonly Dictionary<uint,string> ByMagic=Formats.ToDictionary(kv=>BinaryPrimitives.ReadUInt32LittleEndian(kv.Value.Signature),kv=>kv.Key);
    internal static string? Find(ReadOnlySpan<byte> header)=>
        header.Length>=4 && ByMagic.TryGetValue(BinaryPrimitives.ReadUInt32LittleEndian(header),out var tag) && header.StartsWith(Formats[tag].Signature)?tag:null;
    internal static IEnumerable<KeyValuePair<string,string>> Readers=>Formats.Select(f=>KeyValuePair.Create(f.Key,f.Value.Owner));
    internal static string? Owner(string tag)=>Formats.TryGetValue(tag,out var f)?f.Owner:null;
    internal static string? FormatMagic(string tag) => Formats.TryGetValue(tag, out var value) ? Convert.ToHexString(value.Signature) : null;
    internal static IndexedCatalogArchive.Index Directory(FileStream file,string tag,CancellationToken token)
    {
        using var reader=new BinaryReader(file,Encoding932,true);
        void Check(bool b){if(!b)throw new InvalidDataException(tag+" 目录或载荷边界不符");}
        void Seek(long at){Check(at>=0 && at<=file.Length);file.Position=at;}
        uint Number(long at){Seek(at);return reader.ReadUInt32();}
        int Small(long at){Seek(at);return reader.ReadUInt16();}
        int Octet(long at){Seek(at);return reader.ReadByte();}
        string Name(long at,int size){
            Check(size is >0 and <=1024 && at>=0 && at+size<=file.Length);
            Seek(at);byte[] bytes=reader.ReadBytes(size);int end=Array.IndexOf(bytes,(byte)0);
            return CatalogArchives.SafeName(Encoding932.GetString(bytes,0,end<0?size:end));}
        var rows=new List<IndexedCatalogArchive.Row>();
        void Add(string name,long pos,long length){
            Check(rows.Count<MaxRows && pos>=0 && pos<=file.Length && length>=0 && length<=file.Length-pos);
            rows.Add(new(CatalogArchives.SafeName(name),pos,length));}
        Seek(0);Check(Find(reader.ReadBytes(24))==tag);
        string stem=Path.GetFileNameWithoutExtension(file.Name);long count;
        if(tag=="WBP"){
            int v=Octet(7)-'0';Seek(8);Check(v is 2 or 3 && reader.ReadBytes(6).AsSpan().SequenceEqual(" WBUG "u8));
            count=Number(16);long at=Number(20),end=at+Number(24),data=Number(28);
            Check(count is >0 and <=MaxRows && at>=32 && end<=data && data<=file.Length);
            for(int i=0;i<count;i++){
                token.ThrowIfCancellationRequested();Check(at+20<=end);
                int n=Octet(at+9);Check(n>0 && at+20+n<=end);uint pos=Number(at);Check(pos>=data);
                Add(Name(at+20,n),pos,Number(at+4));at+=20+n;
            }
        }else if(tag=="VBD/SOUND" || tag=="GLNK/MIRIS"){
            bool gl=tag=="GLNK/MIRIS";count=Number(gl?6:10);Check(count is >0 and <=MaxRows);
            long at=gl?Number(10):14;int fields=gl && Small(4)>=110?12:8;
            long start=at,limit=gl?at+Number(14):file.Length;Check(at>=(gl?18:14) && limit<=file.Length);
            for(int i=0;i<count;i++){
                token.ThrowIfCancellationRequested();long pos;string name;long len;
                if(gl){
                    int n=Octet(at);Check(n>0 && at+1+n+fields<=limit);
                    name=Name(at+1,n);at+=1+n;pos=Number(at);len=Number(at+4);at+=fields;
                    Check(pos>=18 && (pos+len<=start || pos>=limit));
                }else{
                    pos=Number(at);int n=checked((int)Number(at+4));name=Name(at+8,n);at+=8+n;
                    Check(pos>=at && (rows.Count==0 || pos>=rows[^1].Offset));
                    if(rows.Count>0)rows[^1]=rows[^1] with{Length=pos-rows[^1].Offset};
                    len=file.Length-pos;
                }
                Add(name,pos,len);
            }
            if(!gl)Check(rows[0].Offset>=at);
        }else if(tag=="BSC"){
            count=Octet(17);Check(count>0);long at=32;
            for(int i=0;i<count;i++){
                token.ThrowIfCancellationRequested();long size=64L+Number(at+54);
                Add($"{stem}#{i:D3}.bsg",at,size);at+=size;
            }
        }else{
            count=tag=="DAT/CHERRY"?Small(8):Number(4);Check(count is >0 and <=MaxRows);
            long payload=tag=="DAT/CHERRY"?16:tag=="MRG/mrg0"?Number(8):8;
            long dir=tag=="DAT/CHERRY"?Number(10):0;
            long names=12+8*count,nameEnd=tag=="DAT/FPK"?names+Number(8):0;
            if(tag=="DAT/FPK")Check(nameEnd<=file.Length);
            if(tag=="MRG/mrg0")Check(payload>=16+76*count);
            if(tag=="DAT/CHERRY")Check(dir>=16 && dir+count*16<=file.Length);
            long cursor=names;
            for(int i=0;i<count;i++){
                token.ThrowIfCancellationRequested();string name=$"{stem}#{i:D4}";long pos,size;
                switch(tag){
                case "ALK":
                    pos=Number(8+8L*i);size=Number(12+8L*i);
                    if(size==0)continue;
                    Check(pos>=8+8*count);break;
                case "MJA":
                    size=Number(payload);pos=payload+4;payload=pos+size;break;
                case "MGX":
                    pos=Number(8+4L*i);size=(i+1==count?file.Length:Number(12+4L*i))-pos;
                    Check(pos>=8+4*count);name+=".GRX";break;
                case "DAT/FPK":
                    int n=0;Seek(cursor);
                    while(cursor+n<nameEnd && n<1024 && reader.ReadByte()!=0)n++;
                    Check(n>0 && n<1024 && cursor+n<nameEnd);name=Name(cursor,n);cursor+=n+1;
                    pos=Number(12+8L*i);size=Number(16+8L*i);Check(pos>=nameEnd);break;
                case "MRG/mrg0":
                    name=Name(16+76L*i,64);size=Number(80+76L*i);pos=payload;payload+=size;break;
                case "DAT/CHERRY":
                    name=Name(dir+16L*i,12);size=Number(dir+16L*i+12);pos=payload;payload+=size;Check(payload<=dir);break;
                default:throw new InvalidDataException("未登记的目录布局");
                }
                if((tag=="ALK" || tag=="MJA") && size>=4)
                    name+=Number(pos) switch{0x474e5089=>".png",0x5367674f=>".ogg",0x46464952=>".wav",_=>""};
                Add(name,pos,size);
            }
            if(tag=="MJA")Check(payload==file.Length);
        }
        Check(rows.Count>0);
        return new(rows);
    }
}
