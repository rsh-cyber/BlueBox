using System.Text;

namespace BlueBox.Core;

internal static class PlainCatalogIndexes
{
    private static readonly Dictionary<string,string> Owners=new(){
        ["GPK2"]="ArcFormats|GameRes.Formats.Gpk2.GpkOpener",
        ["PAC/SHA"]="ArcFormats|GameRes.Formats.Mg.PacOpener",
        ["PAK/ACE"]="ArcLegacy|GameRes.Formats.HyperWorks.PakOpener",
        ["PAK/HERB"]="ArcLegacy|GameRes.Formats.Herb.PakOpener",
        ["PACK/Irrlicht"]="ArcFormats|GameRes.Formats.Irrlicht.PackOpener",
        ["000/DESIRE"]="ArcLegacy|GameRes.Formats.Desire.D000Opener"
    };
    internal static IEnumerable<KeyValuePair<string,string>> Readers=>Owners;
    internal static string? Owner(string tag)=>Owners.GetValueOrDefault(tag);
    internal static string? Candidate(ReadOnlySpan<byte> head,string ext)
    {
        if(head.StartsWith("GPK2"u8))return "GPK2";
        if(head.StartsWith("SHA_"u8))return "PAC/SHA";
        if(head.StartsWith("PACK"u8))return "PAK/ACE";
        if(head.StartsWith(".\0\0\0"u8))return "PAK/HERB";
        if(ext==".pack")return "PACK/Irrlicht";
        if(ext is ".000" or ".001" or ".002" or ".003" && head.Length>0 && head[0] is >=0x21 and <=0x7e)return "000/DESIRE";
        return null;
    }
    internal static IndexedCatalogArchive.Index Directory(FileStream file,string tag,CancellationToken token)
    {
        var sjis=Encoding.GetEncoding(932,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
        using var input=new BinaryReader(file,sjis,true);
        void Check(bool b){if(!b)throw new InvalidDataException(tag+" 的目录与数据范围不符");}
        byte[] header=input.ReadBytes(16);
        Check(Candidate(header,Path.GetExtension(file.Name).ToLowerInvariant())==tag);
        byte[] At(long offset,int length){
            Check(offset>=0 && length>=0 && offset+length<=file.Length);
            file.Position=offset;var bytes=new byte[length];file.ReadExactly(bytes);return bytes;
        }
        uint U32(long at){Check(at>=0 && at+4<=file.Length);file.Position=at;return input.ReadUInt32();}
        int U8(long at){Check(at>=0 && at<file.Length);file.Position=at;return input.ReadByte();}
        string Name(long at,int size,Encoding? encoding=null){
            Check(size is >0 and <=1024);
            byte[] field=At(at,size);int end=Array.IndexOf(field,(byte)0);
            return CatalogArchives.SafeName((encoding??sjis).GetString(field,0,end<0?size:end));
        }
        var rows=new List<IndexedCatalogArchive.Row>();
        void Add(string name,long offset,long size){
            Check(rows.Count<200000 && offset>=0 && size>=0 && offset+size<=file.Length);
            rows.Add(new(name,offset,size));
        }
        if(tag=="GPK2" || tag=="PAC/SHA" || tag=="PAK/ACE"){
            long start=tag=="GPK2"?U32(4)+4L:tag=="PAC/SHA"?12L:8L;
            int width=tag=="GPK2"?136:tag=="PAC/SHA"?80:24;
            long count=tag=="GPK2"?U32(start-4):tag=="PAC/SHA"?U32(8):U32(4)/24;
            Check(count is >0 and <=200000 && start>=8 && start+count*width<=file.Length);
            if(tag=="PAK/ACE")Check(count*24==U32(4));
            long end=start+count*width;
            for(int i=0;i<count;i++){
                token.ThrowIfCancellationRequested();long at=start+i*width;
                string name;
                if(tag=="GPK2")name=Name(at+8,128);
                else if(tag=="PAC/SHA"){
                    int n=U8(at);Check(n<=63);name=Name(at+1,n,new UTF8Encoding(false,true));at+=64;
                }else{
                    int n=U8(at+8);Check(n<=15);name=Name(at+9,n);
                }
                long offset=U32(at),size=U32(at+4);
                Check(offset>=end || (tag=="GPK2" && offset>=8 && offset+size<=start-4));
                Add(name,offset,size);
            }
        }else if(tag=="PAK/HERB"){
            const long payload=0x20000;
            Check(file.Length>payload && At(64,3).AsSpan().SequenceEqual("..\0"u8));
            for(long at=128;at<payload && U8(at)!=0;at+=64){
                token.ThrowIfCancellationRequested();uint size=U32(at+56);
                if(size!=0)Add(Name(at,48),payload+U32(at+48),size);
            }
        }else if(tag=="PACK/Irrlicht"){
            long at=0;
            while(at<file.Length){
                token.ThrowIfCancellationRequested();string name=Name(at,260);long size=U32(at+261);
                Add(name,at+266,size);at+=266+size;
            }
        }else{
            long at=0,total=0;
            while(U8(at)!=0){
                token.ThrowIfCancellationRequested();Check(U8(at) is >=0x21 and <=0x7e);
                string name=Name(at,12);long size=U32(at+12);Check(size>0 && rows.Count<200000);
                rows.Add(new(name,total,size));total+=size;at+=16;
            }
            Check(U32(at+12)==0 && at+16+total==file.Length);
            for(int i=0;i<rows.Count;i++)rows[i]=rows[i] with{Offset=rows[i].Offset+at+16};
        }
        Check(rows.Count>0);
        return new(rows);
    }
}
