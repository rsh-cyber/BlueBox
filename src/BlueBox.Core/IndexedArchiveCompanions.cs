using System.Globalization;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly Regex ExhibitName=new(@"res([0-9]{1,5})\.grp$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly Regex SeraphVoiceName=new(@"^voice(?:[0-9]|pac)\.dat$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly string[] PaprikaNames=["PICPK","AVIPK","MUSPK","WAVPK"];

    private static bool HasPrefix(string path,ReadOnlySpan<byte> prefix)
    {
        if(!File.Exists(path))return false;
        try
        {
            using var input=File.OpenRead(path);
            Span<byte> bytes=stackalloc byte[prefix.Length];
            return input.ReadAtLeast(bytes,bytes.Length,false)==bytes.Length && bytes.SequenceEqual(prefix);
        }
        catch(IOException){return false;}
        catch(UnauthorizedAccessException){return false;}
    }

    private static IEnumerable<string> AlfIndexes(string archive)
    {
        string folder=Path.GetDirectoryName(archive)!;
        foreach(string file in new[]{Path.Combine(folder,"sys4ini.bin"),Path.Combine(folder,"sys3ini.bin"),Path.ChangeExtension(archive,".aai")})
        {
            if(file!=archive && (HasPrefix(file,"S3IN"u8) || HasPrefix(file,"S4IC"u8) || HasPrefix(file,"S3IC"u8) || HasPrefix(file,"S4AC"u8)))
                yield return file;
        }
    }

    private static (string Path,int Number)? ExhibitIndex(string archive)
    {
        string leaf=Path.GetFileName(archive),folder=Path.GetDirectoryName(archive)!;
        var m=ExhibitName.Match(leaf);
        if(!m.Success || !ushort.TryParse(m.Groups[1].Value,out ushort arc))return null;
        var digits=m.Groups[1];
        for(int number=arc-1;number>=0;number--)
        {
            string name=leaf[..digits.Index]+number.ToString("D4",CultureInfo.InvariantCulture)+leaf[(digits.Index+digits.Length)..];
            string path=Path.Combine(folder,name);
            if(!File.Exists(path))return null;
            if(HasPrefix(path,"AiFS"u8))return (path,arc-number);
        }
        return null;
    }

    private static void Eushully(DirectoryReader r)
    {
        foreach(string file in AlfIndexes(r.PathName))
        {
            try
            {
                ReadAlfIndex(r,file);
                if(r.Rows.Count>0)return;
            }
            catch(Exception ex) when(ex is InvalidDataException or IOException or OverflowException or System.Text.DecoderFallbackException)
            {
                r.Rows.Clear();
            }
        }
        Check(false);
    }

    private static void ReadAlfIndex(DirectoryReader r,string file)
    {
        using var stream=File.OpenRead(file);
        var idx=new DirectoryReader(stream,r.Cancellation);
        byte[] stamp=idx.Read(0,4);
        byte[] table;
        if(At(stamp,"S3IN"u8))
        {
            table=idx.Read(0x12c,checked((int)(idx.Length-0x12c)));
        }
        else
        {
            int offset=At(stamp,"S4AC"u8)?0x114:0x134;
            table=LegacyCompression.Lzss(idx.Read(offset+4,checked((int)idx.Dword(offset))),r.Cancellation);
        }
        Check(table.Length>=264);
        int groups=Count(U32(table));
        int at=4+256*groups;Check(at<=table.Length-4);
        int chosen=-1;
        for(int i=0;i<groups;i++)
        {
            string name=CString(table.AsSpan(4+256*i,256),true);
            if(!name.Equals(r.FileName,StringComparison.OrdinalIgnoreCase))continue;
            Check(chosen<0);chosen=i;
        }
        Check(chosen>=0);
        int count=Count(U32(table.AsSpan(at)));at+=4;
        Check(at+80L*count<=table.Length);
        for(int i=0;i<count;i++,at+=80)
        {
            var item=table.AsSpan(at,80);
            uint arc=U32(item[64..]);Check(arc<groups);
            if(arc!=chosen)continue;
            string name=CString(item[..64],true);
            if(name!="@")r.Add(name,U32(item[72..]),U32(item[76..]));
        }
    }

    private static void Exhibit(DirectoryReader r)
    {
        Check(!At(r.Read(0,4),"AiFS"u8));
        var index=ExhibitIndex(r.PathName);Check(index.HasValue);
        var (path,bank)=index!.Value;
        using var input=File.OpenRead(path);
        var table=new DirectoryReader(input,r.Cancellation);
        int groups=Count(table.Dword(12));Check(bank<=groups);
        long cursor=16;
        for(int i=0;i<groups;i++)
        {
            if(table.Dword(cursor)==0x01000000)cursor+=4;
            uint number=table.Dword(cursor), first=table.Dword(cursor+4);
            int count=Count(table.Dword(cursor+12));cursor+=16;
            Check(cursor+8L*count<=table.Length);
            if(number!=bank){cursor+=8L*count;continue;}
            for(int j=0;j<count;j++,cursor+=8)
            {
                uint size=table.Dword(cursor+4);
                if(size!=0)r.Add($"{first+j:D5}.ogg",table.Dword(cursor),size);
            }
            break;
        }
    }

    private static void Paprika(DirectoryReader r)
    {
        string name=r.Stem.ToUpperInvariant();
        int index=Array.FindIndex(PaprikaNames,key=>name.StartsWith(key,StringComparison.Ordinal));
        Check(index>=0 && char.IsAsciiDigit(name[^1]));
        string file=Path.Combine(Path.GetDirectoryName(r.PathName)!,"SCNPK.DAT");
        using var input=File.OpenRead(file);
        var table=new DirectoryReader(input,r.Cancellation);
        long offset=table.Dword(4*(index+3));Check(offset>0 && offset<table.Length);
        int bank=name[^1]-'0';long previous=-1;
        for(int i=0;offset+9<=table.Length;i++,offset+=9)
        {
            var row=table.Read(offset,9);
            if(row[0]!=bank)continue;
            long pos=U32(row.AsSpan(1));if(pos<previous)break;
            r.Add($"{i:D4}."+name[..3],pos,U32(row.AsSpan(5)));previous=pos;
        }
    }
}
