using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class CompanionArchives
{
    private static readonly Dictionary<string,string> Owners=new(){
        ["SNN"]="ArcFormats|GameRes.Formats.BlueGale.SnnOpener",
        ["DAT/GScripter"]="ArcFormats|GameRes.Formats.GScripter.DataOpener"
    };
    internal static IEnumerable<KeyValuePair<string,string>> Readers=>Owners;
    internal static string? Owner(string tag)=>Owners.GetValueOrDefault(tag);
    internal static string IndexName(string path,string tag)=>tag=="SNN"?Path.ChangeExtension(path,".inx"):path+".info";
    internal static string? Candidate(string path,string extension)
    {
        string? tag=extension==".snn"?"SNN":extension is "" or ".dat"?"DAT/GScripter":null;
        return tag!=null && File.Exists(IndexName(path,tag))?tag:null;
    }
    internal static IndexedCatalogArchive.Index Directory(FileStream payload,string tag,CancellationToken token)
    {
        string indexPath=IndexName(payload.Name,tag);
        if((File.GetAttributes(indexPath)&FileAttributes.ReparsePoint)!=0)
            throw new InvalidDataException("伴随索引是重解析点");
        using var index=File.OpenRead(indexPath);
        bool snn=tag=="SNN";
        int nameSize=snn?64:32, width=nameSize+8;
        Span<byte> header=stackalloc byte[4];
        long count=index.Length/width;
        if(snn){index.ReadExactly(header);count=BinaryPrimitives.ReadUInt32LittleEndian(header);}
        if(count is <=0 or >200000 || index.Length!=(snn?4L:0L)+count*width)
            throw new InvalidDataException("伴随索引记录长度无效");
        var encoding=Encoding.GetEncoding(932,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
        var rows=new List<IndexedCatalogArchive.Row>((int)count);
        var row=new byte[width];
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            index.ReadExactly(row);
            int end=Array.IndexOf(row,(byte)0,0,nameSize);
            string name=CatalogArchives.SafeName(encoding.GetString(row,0,end<0?nameSize:end));
            long offset=BinaryPrimitives.ReadUInt32LittleEndian(row.AsSpan(nameSize));
            long length=BinaryPrimitives.ReadUInt32LittleEndian(row.AsSpan(nameSize+4));
            if(offset+length>payload.Length)throw new InvalidDataException("伴随索引指向数据文件之外");
            rows.Add(new(name,offset,length));
        }
        return new(rows);
    }
}
