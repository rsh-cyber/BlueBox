using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly Encoding LeafName16=new UnicodeEncoding(false,false,true);
    private static readonly Lazy<byte[][]> LeafAr21Masks=new(() =>
    {
        byte[] bytes=new byte[511];
        using var stream=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.LeafAr21Mask")
            ??throw new InvalidDataException("缺少 Leaf ar21 的固定读表。");
        stream.ReadExactly(bytes);
        return Enumerable.Range(0,256).Select(i=>bytes.AsSpan(i,256).ToArray()).ToArray();
    });

    private static void ReadLeafAr21(DirectoryReader reader)
    {
        int count=Count(reader.Dword(4));
        long at=8;
        var rows=new (string Name,long Offset,long Size,byte Mask)[count];
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int chars=reader.Byte(at++);
            Check(chars>0);
            byte[] name=reader.Read(at,2*chars);
            for(int j=0;j<name.Length;j+=2)name[j]^=(byte)chars;
            at+=name.Length;
            var entry=reader.Read(at,12);
            rows[i]=(LeafName16.GetString(name),U32(entry),U32(entry.AsSpan(4)),entry[8]);
            at+=12;
        }
        foreach(var row in rows)
            reader.Add(row.Name,at+row.Offset,row.Size,Storage.RepeatingMask,mask:LeafAr21Masks.Value[row.Mask]);
    }

    private static void ReadLeafKcap(DirectoryReader reader)
    {
        int start=-1,count=0,size=0;
        foreach(var (countAt,table,record,offset) in new[]{(4,8,32,24),(4,8,36,28),(8,12,36,28),(12,16,44,36)})
        {
            if(reader.Length<table+record)continue;
            uint items=reader.Dword(countAt);
            if(items is 0 or >200000 || table+items*record!=(long)reader.Dword(table+offset))continue;
            start=table;count=(int)items;size=record;
            break;
        }
        Check(start>=8);
        int lower=start+count*size,nameAt=size==32?0:4,offsetAt=size-8;
        byte[] directory=reader.Read(start,count*size);
        for(int i=0;i<count;i++)
        {
            var row=directory.AsSpan(i*size,size);
            long offset=U32(row[offsetAt..]),length=U32(row[(offsetAt+4)..]);
            if(length==0)continue;
            Check(offset>=lower && offset<=reader.Length && length<=reader.Length-offset);
            string name=CString(row.Slice(nameAt,24));
            bool packed=size==32 || U32(row)!=0;
            int expanded=0;
            if(packed)
            {
                if(length<=8)
                {
                    reader.Add(name,offset,length,Storage.Unsupported);
                    continue;
                }
                expanded=checked((int)reader.Dword(offset+4));
                offset+=8;
                length-=8;
            }
            if(Path.GetExtension(name).Equals(".tga",StringComparison.OrdinalIgnoreCase))
                reader.Add(name,offset,length,Storage.LeafKcapTarga,expanded,key:packed?(byte)1:(byte)0);
            else reader.Add(name,offset,length,packed?Storage.Lzss:Storage.Plain,expanded);
        }
    }

    private static byte[] RestoreLeafKcapTarga(byte[] data,Entry row,CancellationToken token)
    {
        if(row.Key!=0)data=LegacyCompression.Lzss(data,token,row.Expanded==0?null:row.Expanded);
        Check(data.Length>=18);
        if(data[16]==0)data[16]=32;
        if(data[17]==0 && data[16]==32)data[17]=8;
        return PgdPng.Encode(TargaImage.Decode(data,token),token);
    }
}
