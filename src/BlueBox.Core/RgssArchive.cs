using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class RgssArchive
{
    private const int MaxPayload=256*1024*1024;
    private static readonly Encoding Utf8=new UTF8Encoding(false,true);
    private sealed record Entry(string Name,long Position,uint Size,uint Key);
    private sealed record DirectoryData(List<Entry> Entries,int Skipped);

    internal static (int Count,string Warning) Probe(string path,CancellationToken token)
    {
        using var stream=File.OpenRead(path);
        var directory=Index(stream,path,token);
        return (directory.Entries.Count,directory.Skipped>0?$"有 {directory.Skipped} 项超过本版解码上限":"");
    }

    internal static IEnumerable<ResourceSlice> Read(string path,List<string> warnings,CancellationToken token)
    {
        using var stream=File.OpenRead(path);
        var directory=Index(stream,path,token);
        foreach(var item in directory.Entries){
            token.ThrowIfCancellationRequested();
            stream.Position=item.Position;
            byte[] output=new byte[(int)item.Size];
            uint key=item.Key;
            for(int offset=0;offset<output.Length;offset+=65536){
                token.ThrowIfCancellationRequested();
                int count=Math.Min(65536,output.Length-offset);
                var bytes=output.AsSpan(offset,count);
                stream.ReadExactly(bytes);
                for(int i=0;i<count;i++){
                    bytes[i]^=(byte)(key>>(8*(i%4)));
                    if(i%4==3)key=Next(key);
                }
            }
            yield return new(path,item.Name,item.Position,item.Size,output);
        }
        if(directory.Skipped>0)warnings.Add(Path.GetFileName(path)+$"：{directory.Skipped} 个文件超过单项 256 MiB 上限。");
    }

    private static uint Next(uint key)=>unchecked(key*7+3);
    private static uint Word(Stream stream){
        Span<byte> field=stackalloc byte[4];stream.ReadExactly(field);
        return BinaryPrimitives.ReadUInt32LittleEndian(field);
    }

    private static DirectoryData Index(Stream stream,string path,CancellationToken token)
    {
        Span<byte> header=stackalloc byte[8];stream.ReadExactly(header);
        if(!header[..7].SequenceEqual("RGSSAD\0"u8) || header[7] is not (1 or 3))
            throw new InvalidDataException("RGSSAD 表头版本不支持。");
        bool sequential=header[7]==1;
        uint key=sequential?0xDEADCAFE:unchecked(Word(stream)*9+3);
        var entries=new List<Entry>();
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long earliestData=stream.Length, nameBudget=16*1024*1024;int skipped=0;
        string root=Path.GetDirectoryName(Path.GetFullPath(path))!;
        while(true){
            token.ThrowIfCancellationRequested();
            if(sequential && stream.Position==stream.Length)break;
            long offset=0;uint size=0,payloadKey=0,length;
            if(sequential){
                length=Word(stream)^key;key=Next(key);
            }else{
                offset=Word(stream)^key;
                if(offset==0)break;
                size=Word(stream)^key;payloadKey=Word(stream)^key;length=Word(stream)^key;
                earliestData=Math.Min(earliestData,offset);
            }
            if(length==0 || length>4096 || length>nameBudget || names.Count>=200000)
                throw new InvalidDataException("RGSSAD 目录或文件名长度超出支持范围。");
            nameBudget-=length;
            byte[] bytes=new byte[(int)length];stream.ReadExactly(bytes);
            for(int i=0;i<bytes.Length;i++){
                if(sequential){bytes[i]^=(byte)key;key=Next(key);}
                else bytes[i]^=(byte)(key>>(8*(i%4)));
            }
            if(sequential){
                size=Word(stream)^key;key=Next(key);
                offset=stream.Position;payloadKey=key;
            }
            if(offset>stream.Length || size>stream.Length-offset || (!sequential && stream.Position>=earliestData))
                throw new InvalidDataException("RGSSAD 文件或目录边界异常。");
            string name;
            try{name=Utf8.GetString(bytes);}catch(DecoderFallbackException){name=DataJson.Japanese.GetString(bytes);}
            name=name.Replace('\\','/');SafeFiles.Child(root,name);
            if(!names.Add(name) || directories.Contains(name))throw new InvalidDataException("RGSSAD 条目路径重复。");
            for(int slash=name.IndexOf('/');slash>=0;slash=name.IndexOf('/',slash+1)){
                string parent=name[..slash];
                if(names.Contains(parent))throw new InvalidDataException("RGSSAD 文件名与目录重合。");
                directories.Add(parent);
            }
            if(size<=MaxPayload)entries.Add(new(name,offset,size,payloadKey));else skipped++;
            if(sequential)stream.Position=offset+size;
        }
        if(!sequential && stream.Position>earliestData)throw new InvalidDataException("RGSSAD 目录覆盖文件数据。");
        return new(entries,skipped);
    }
}
