using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class SplitArchiveTables
{
    private static readonly Dictionary<string,string> Owners=new(){
        ["PAC/LUNA"]="ArcFormats|GameRes.Formats.LunaSoft.PacOpener",
        ["ISA"]="ArcFormats|GameRes.Formats.ISM.IsaOpener",
        ["PAK/SCEPLAY"]="ArcLegacy|GameRes.Formats.Sceplay.PakOpener"
    };
    internal static IEnumerable<KeyValuePair<string,string>> Readers=>Owners;
    internal static string? Owner(string tag)=>Owners.GetValueOrDefault(tag);
    internal static string? Candidate(ReadOnlySpan<byte> h){
        if(h.StartsWith("ISM ARCHIVED"u8))return "ISA";
        if(h.StartsWith("pak\0"u8))return "PAK/SCEPLAY";
        if(h.Length>=4 && BinaryPrimitives.ReadUInt32LittleEndian(h)==0xad82cf82)return "PAC/LUNA";
        return null;
    }
    private static readonly Encoding Japanese=Encoding.GetEncoding(932,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
    private static void Require(bool ok){if(!ok)throw new InvalidDataException("目录记录、载荷位置或文件名不成立");}
    internal static IndexedCatalogArchive.Index Directory(FileStream file,string tag,CancellationToken token){
        byte[] h=new byte[16];file.ReadExactly(h);Require(Candidate(h)==tag);
        int count=tag=="ISA"?BitConverter.ToUInt16(h,12):BitConverter.ToInt32(h,4);
        Require(count is >0 and <=200000);
        var variants=tag switch{
            "ISA"=>BitConverter.ToUInt16(h,14)==1?[64]:new[]{32,64},
            "PAC/LUNA"=>[268,272],
            _=>new[]{32}
        };
        var hits=new List<IndexedCatalogArchive.Index>();
        foreach(int width in variants){
            try{hits.Add(Parse(width));}
            catch(Exception ex) when(ex is IOException or OverflowException or InvalidDataException or DecoderFallbackException){}
        }
        Require(hits.Count==1 || hits.Count==2 && hits[0].Rows.SequenceEqual(hits[1].Rows));
        return hits[0];

        IndexedCatalogArchive.Index Parse(int width){
            int start=tag=="PAK/SCEPLAY"?8:16;
            long end=start+(long)width*count;
            Require(end<=file.Length && end-start<=32*1024*1024);
            file.Position=start;byte[] table=new byte[count*width];file.ReadExactly(table);
            var rows=new List<IndexedCatalogArchive.Row>();
            uint U(int at)=>BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(at));
            for(int i=0;i<count;i++){
                token.ThrowIfCancellationRequested();
                int at=i*width,field;
                long pos,size;
                if(tag=="ISA"){
                    field=width==32?12:48;
                    pos=U(at+field+4);size=U(at+field+8);
                }else if(tag=="PAC/LUNA"){
                    int sizeAt=width-8;
                    field=checked((int)U(at+width-4));Require(field is >0 and <=256);
                    long relative=width==268?U(at+256):BinaryPrimitives.ReadInt64LittleEndian(table.AsSpan(at+256));
                    long origin=BitConverter.ToUInt32(h,8);Require(origin>=end && relative>=0);
                    pos=checked(origin+relative);size=U(at+sizeAt);
                }else{
                    at=i*24;field=24;size=U(24*count+i*4);pos=U(28*count+i*4);
                    if(pos==uint.MaxValue)continue;
                }
                Require(pos>=end && pos<=file.Length && size<=file.Length-pos);
                var name=table.AsSpan(at,field);int zero=name.IndexOf((byte)0);if(zero>=0)name=name[..zero];
                rows.Add(new(CatalogArchives.SafeName(Japanese.GetString(name)),pos,size));
            }
            Require(rows.Count>0);
            return new(rows);
        }
    }
}
