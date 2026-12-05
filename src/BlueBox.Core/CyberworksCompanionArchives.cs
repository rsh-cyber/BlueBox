using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static string? CsystemDataCompanion(string path)
    {
        string stem=Path.GetFileNameWithoutExtension(path);
        if(stem.Length<=4 || !stem.StartsWith("Data",StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(stem.AsSpan(4),NumberStyles.None,CultureInfo.InvariantCulture,out _))return null;
        string index=Path.Combine(Path.GetDirectoryName(path)!,"Data00.dat");
        return File.Exists(index)?index:null;
    }

    private readonly record struct CsystemDataRow(int Ordinal,uint Offset,uint Stored,uint Expanded);

    private static void ReadCsystemData(DirectoryReader reader)
    {
        string index=CsystemDataCompanion(reader.PathName)??throw new InvalidDataException("缺少 Csystem 目录 Data00.dat");
        ProjectOrganizer.CheckPath(reader.Root,index);
        using var stream=File.OpenRead(index);
        var tableSource=new DirectoryReader(stream,reader.Cancellation,reader.Root);
        Check(tableSource.Length is >=8 and <=32*1024*1024);
        byte[] data=tableSource.Read(0,(int)tableSource.Length);
        int selected=int.Parse(reader.Stem.AsSpan(4),NumberStyles.None,CultureInfo.InvariantCulture);
        var standard=ReadCsystemDataTable(data,12,selected,reader.Length,reader.Cancellation);
        var extended=ReadCsystemDataTable(data,16,selected,reader.Length,reader.Cancellation);
        if(standard!=null && extended!=null)Check(standard.SequenceEqual(extended));
        var rows=standard??extended??throw new InvalidDataException("Csystem 分卷目录或表宽无效");
        foreach(var row in rows)
        {
            string name=row.Ordinal.ToString("D4",CultureInfo.InvariantCulture);
            if(row.Expanded==0)reader.Add(name,row.Offset,row.Stored,role:"image");
            else reader.Add(name,row.Offset,row.Stored,Storage.Lzss,OutputLength(row.Expanded),role:"image");
        }
    }

    private static List<CsystemDataRow>? ReadCsystemDataTable(ReadOnlySpan<byte> table,int width,int selected,long dataLength,CancellationToken token)
    {
        uint volumes=U32(table);
        if(volumes<=selected || volumes>200000 || volumes>(table.Length-4)/12)return null;
        var rows=new List<CsystemDataRow>();
        int cursor=4;
        for(int volume=0;volume<volumes;volume++)
        {
            token.ThrowIfCancellationRequested();
            if(cursor>table.Length-4)return null;
            uint count=U32(table[cursor..]);
            cursor+=4;
            if(count>200000 || count>(table.Length-cursor)/width)return null;
            if(volume==selected)
            {
                for(int ordinal=0;ordinal<count;ordinal++)
                {
                    if((ordinal&0x3ff)==0)token.ThrowIfCancellationRequested();
                    var row=table[(cursor+ordinal*width)..];
                    uint expanded=U32(row),stored=U32(row[4..]),offset=U32(row[8..]);
                    if(stored==0)continue;
                    if(offset>dataLength || stored>dataLength-offset || expanded>LegacyCompression.MaxOutput)return null;
                    rows.Add(new(ordinal,offset,stored,expanded));
                }
            }
            cursor+=(int)count*width;
            if(!SkipCsystemDataExtras(table,ref cursor))return null;
        }
        return rows.Count>0 && table[cursor..].IndexOfAnyExcept((byte)0)<0?rows:null;
    }

    private static bool SkipCsystemDataExtras(ReadOnlySpan<byte> table,ref int cursor)
    {
        if(cursor>table.Length-4)return false;
        uint first=U32(table[cursor..]);
        cursor+=4;
        if(first>(table.Length-cursor)/16)return false;
        for(int i=0;i<first;i++)
        {
            if(cursor>table.Length-16)return false;
            uint count=U32(table[(cursor+12)..]);
            long next=cursor+12+count*16L;
            if(count==0 || next>table.Length)return false;
            cursor=(int)next;
        }
        if(cursor>table.Length-4)return false;
        uint second=U32(table[cursor..]);
        cursor+=4;
        if(second==0)return true;
        if(cursor>table.Length-8)return false;
        long end=cursor+8+U32(table[(cursor+4)..])*8L;
        if(end>table.Length)return false;
        cursor=(int)end;
        return true;
    }
}
