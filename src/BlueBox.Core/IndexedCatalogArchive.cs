using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal static class IndexedCatalogArchive
{
    internal sealed record Row(string Name,long Offset,long Length);
    internal sealed record Index(List<Row> Rows,byte[]? Key=null);
    private static uint U(byte[] data,int offset)=>BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
    private static readonly Encoding Sjis=Encoding.GetEncoding(932,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
    private static readonly Encoding Utf8=new UTF8Encoding(false,true);
    private static void Require(bool test)
    {
        if(!test)throw new InvalidDataException("封包目录、名称或载荷范围不符");
    }
    private static byte[] Bytes(FileStream file,long offset,long length,int maximum=16*1024*1024)
    {
        Require(offset>=0 && offset<=file.Length && length>=0 && length<=maximum && length<=file.Length-offset);
        file.Position=offset;byte[] bytes=new byte[(int)length];file.ReadExactly(bytes);return bytes;
    }
    private static string Name(ReadOnlySpan<byte> field,Encoding encoding)
    {
        int end=field.IndexOf((byte)0);
        return CatalogArchives.SafeName(encoding.GetString(end<0?field:field[..end]));
    }
    internal static Index Directory(FileStream file,string format,CancellationToken token)
    {
        if(SplitArchiveTables.Owner(format)!=null)return SplitArchiveTables.Directory(file,format,token);
        if(CompanionArchives.Owner(format)!=null)return CompanionArchives.Directory(file,format,token);
        if(PlainCatalogIndexes.Owner(format)!=null)return PlainCatalogIndexes.Directory(file,format,token);
        if(OtherCatalogIndexes.Owner(format)!=null)return OtherCatalogIndexes.Directory(file,format,token);
        if(FixedDirectoryFormats.Find(format) is {} layout)return FixedDirectoryFormats.Directory(file,layout,token);
        byte[] head=Bytes(file,0,Math.Min(file.Length,32));
        Require(head.Length>=8);
        List<Row> rows=[];
        byte[]? key=null;
        if(format=="AFS")
        {
            Require(head.AsSpan().StartsWith("AFS\0"u8));
            uint count=U(head,4);Require(count is >0 and <=200000);
            byte[] offsets=Bytes(file,8,count*8);
            long dataEnd=(long)U(offsets,offsets.Length-8)+U(offsets,offsets.Length-4);
            long namesAt=(dataEnd+2047)&~2047L;
            byte[] names=Bytes(file,namesAt,count*48);
            for(int i=0;i<count;i++)
            {
                token.ThrowIfCancellationRequested();
                long pos=U(offsets,8*i),size=U(offsets,8*i+4);
                Require(pos>=8+offsets.Length && pos+size<=namesAt);
                rows.Add(new(Name(names.AsSpan(i*48,32),Sjis),pos,size));
            }
        }
        else if(format=="YKC")
        {
            Require(head.Length>=24 && head.AsSpan().StartsWith("YKC0"u8) && U(head,4) is 0x3130 or 0x3230);
            long dir=U(head,16);uint size=U(head,20);
            Require(dir>=24 && size>0 && size%20==0 && size/20<=200000);
            byte[] table=Bytes(file,dir,size);
            for(int i=0;i<table.Length;i+=20)
            {
                token.ThrowIfCancellationRequested();
                uint nameAt=U(table,i),nameSize=U(table,i+4),pos=U(table,i+8),len=U(table,i+12);
                Require(pos>=24 && nameAt>=24 && pos+(long)len<=dir && nameAt+(long)nameSize<=dir);
                rows.Add(new(Name(Bytes(file,nameAt,nameSize,1024),head[5]=='1'?Sjis:Utf8),pos,len));
            }
        }
        else if(format=="PFS")
        {
            Require(head.Length>=11 && head[0]=='p' && head[1]=='f' && head[2] is 50 or 54 or 56);
            byte[] table=Bytes(file,7,U(head,3));bool old=head[2]=='2';
            int at=old?4:0;Require(table.Length>=at+4);uint count=U(table,at);at+=4;
            Require(count is >0 and <=200000);
            if(head[2]=='8')key=SHA1.HashData(table);
            for(int i=0;i<count;i++)
            {
                token.ThrowIfCancellationRequested();
                Require(at+4<=table.Length);uint n=U(table,at);at+=4;
                Require(n is >0 and <=1024 && at+(long)n+(old?20:12)<=table.Length);
                string name;
                try{name=Name(table.AsSpan(at,(int)n),Sjis);}
                catch(DecoderFallbackException) when(!old){name=Name(table.AsSpan(at,(int)n),Utf8);}
                at+=(int)n+(old?12:4);uint pos=U(table,at),len=U(table,at+4);at+=8;
                Require(pos>=7+table.Length);rows.Add(new(name,pos,len));
            }
        }
        else if(format=="MPK")
        {
            uint dir=U(head,0),count=U(head,4);
            Require(dir>=8 && count is >0 and <=200000);
            byte[] table=Bytes(file,dir,count*40);byte mask=table[31];
            for(int i=0;i<table.Length;i++)table[i]^=mask;
            for(int i=0;i<table.Length;i+=40)
            {
                token.ThrowIfCancellationRequested();
                int skip=table[i]=='\\'?1:0;
                uint pos=U(table,i+32),len=U(table,i+36);Require(pos>=8 && pos+(long)len<=dir);
                rows.Add(new(Name(table.AsSpan(i+skip,32-skip),Sjis),pos,len));
            }
        }
        else throw new InvalidDataException("读取器未登记");
        Require(rows.Count>0 && rows.All(r=>r.Offset<=file.Length && r.Length<=file.Length-r.Offset));
        return new(rows,key);
    }
    internal static IEnumerable<ResourceSlice> Read(string path,string format,CancellationToken token,Action<string,string,string>? reject)
    {
        using var file=File.OpenRead(path);var index=Directory(file,format,token);
        for(int i=0;i<index.Rows.Count;i++)
        {
            token.ThrowIfCancellationRequested();Row row=index.Rows[i];byte[]? data=null;byte xor=0;
            try
            {
                if(index.Key is {} key)
                {
                    data=Bytes(file,row.Offset,row.Length,128*1024*1024);
                    for(int j=0;j<data.Length;j++)data[j]^=key[j%key.Length];
                }
                else if(format=="YKC" && row.Length>=36 && row.Name.EndsWith(".yks",StringComparison.OrdinalIgnoreCase))
                {
                    var header=Bytes(file,row.Offset,36);
                    if(header.AsSpan(0,8).SequenceEqual("YKS001\x01\0"u8))
                    {
                        uint start=U(header,32);Require(start>=36 && start<=row.Length);
                        data=Bytes(file,row.Offset,row.Length,128*1024*1024);
                        data[6]=0;
                        for(int j=(int)start;j<data.Length;j++)data[j]^=0xaa;
                    }
                }
                else if(format=="MPK" && row.Length>0 && row.Name.EndsWith(".msc",StringComparison.OrdinalIgnoreCase))
                {file.Position=row.Offset;if(file.ReadByte()==0x88)xor=0x88;}
            }
            catch(InvalidDataException e){reject?.Invoke(path,row.Name,e.Message);continue;}
            yield return new(path,row.Name,row.Offset,row.Length,data,format){ArchiveIndex=i,OriginalName=row.Name,XorKey=xor};
        }
    }
}
