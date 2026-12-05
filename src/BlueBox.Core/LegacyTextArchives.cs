using System.Globalization;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadTextArchive(DirectoryReader reader,string key)
    {
        switch(key)
        {
            case "DAT/DJSYSTEM": DjSystemArchive(reader);break;
            case "DAT/YaneSDK": YaneSdkArchive(reader);break;
            case "PAC/MyAdv": MyAdvArchive(reader);break;
            case "PMX": ScenePlayerArchive(reader);break;
            case "IKS": IksArchive(reader);break;
            default: ReadCompressionArchive(reader,key);break;
        }
    }

    private static void IksArchive(DirectoryReader reader)
    {
        int count=Count(reader.Dword(4));
        long end=16+40L*count;
        Check(end<reader.Length);
        for(long pos=16;pos<end;pos+=40)
        {
            byte[] row=reader.Read(pos,40);
            int nameLength=Math.Min((int)row[0],23);
            Check(nameLength>0);
            string name=Japanese.GetString(row,1,nameLength);
            long offset=U32(row.AsSpan(32)),length=U32(row.AsSpan(28));
            Check(offset>=end);
            reader.Add(name,offset,length,Storage.Xor,key:0x66);
        }
    }

    private static readonly Regex DjIndexLine=new(@"^(\S+)\t([0-9]+)\s*\t([0-9]+)",
        RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);

    private static void DjSystemArchive(DirectoryReader reader)
    {
        const int maxDirectory=2*1024*1024;
        byte[] bytes=reader.Read(0,(int)Math.Min(maxDirectory,reader.Length));
        int cursor="FILECMB-DATA-LIST-IN\n"u8.Length;
        bool finished=false;
        var rows=new List<(string Name,long From,long To)>();
        while(cursor<bytes.Length)
        {
            int lf=bytes.AsSpan(cursor).IndexOf((byte)10);
            if(lf<0)break;
            string line=Japanese.GetString(bytes,cursor,lf).TrimEnd('\r');
            cursor+=lf+1;
            if(line=="LIST-END")
            {
                finished=true;
                break;
            }
            var match=DjIndexLine.Match(line);
            Check(rows.Count<200000 && match.Success);
            Check(uint.TryParse(match.Groups[2].Value,NumberStyles.None,CultureInfo.InvariantCulture,out uint start));
            Check(uint.TryParse(match.Groups[3].Value,NumberStyles.None,CultureInfo.InvariantCulture,out uint end));
            rows.Add((match.Groups[1].Value,start,end));
        }
        Check(finished);
        foreach(var (name,from,to) in rows)
        {
            long length=to-from;
            Check(from>=cursor && length>=0 && to<=reader.Length);
            byte[] prefix=reader.Read(from,(int)Math.Min(23,length));
            if(At(prefix,"DJCODE NLINE-ENCODE\n"u8))
                reader.Add(name,from+20,length-20,Storage.Xor,key:255);
            else if(At(prefix,"DJCODE NLINE-NO-ENCODE\n"u8))
                reader.Add(name,from+23,length-23,Storage.DjLineMask);
            else reader.Add(name,from,length);
        }
    }

    private static void YaneSdkArchive(DirectoryReader reader)
    {
        int count=Count(reader.Word(0)^0x8080);
        long end=2+44L*count;
        Check(count<=short.MaxValue && end<reader.Length);
        for(long i=2;i<end;i+=44)
        {
            byte[] row=reader.Read(i,44);
            for(int j=0;j<row.Length;j++)row[j]^=128;
            int maskLength=U16(row.AsSpan(34));
            long size=U32(row.AsSpan(36)),offset=U32(row.AsSpan(40));
            Check(offset>end && maskLength<=size);
            string name=CString(row.AsSpan(0,34));
            reader.Add(name,offset,size,maskLength==0?Storage.Plain:Storage.YaneHeaderMask,maskLength);
        }
    }

    private static void MyAdvArchive(DirectoryReader reader)
    {
        int count=Count(reader.Dword(0));
        Check(4+25L*count<=reader.Length);
        string[] names=new string[count];
        long index=4;
        for(int i=0;i<count;i++)
        {
            var h=reader.Read(index,12);
            uint nameLength=U32(h),size=U32(h.AsSpan(4)),stored=U32(h.AsSpan(8));
            Check(nameLength>0 && nameLength<=size && size<=256 && stored is >0 and <=256);
            byte[] name=LegacyCompression.Inflate(reader.Read(index+12,(int)stored),reader.Cancellation,(int)size);
            names[i]=Japanese.GetString(name,0,(int)nameLength);
            index+=12+stored;
        }
        long end=index+12L*count;
        Check(end<reader.Length);
        for(int i=0;i<count;i++)
        {
            var row=reader.Read(index+12L*i,12);
            long offset=U32(row),size=U32(row.AsSpan(4));
            uint declared=U32(row.AsSpan(8));
            Check(offset>=end && size>0);
            reader.Add(names[i],offset,size,Storage.Zlib,declared==0?0:OutputLength(declared));
        }
    }

    private static void ScenePlayerArchive(DirectoryReader reader)
    {
        var stored=reader.Read(0,checked((int)reader.Length),LegacyCompression.MaxOutput);
        for(int i=0;i<stored.Length;i++)
        {
            if((i&0xffff)==0)reader.Cancellation.ThrowIfCancellationRequested();
            stored[i]^=0x21;
        }
        byte[] body=LegacyCompression.Inflate(stored,reader.Cancellation);
        Check(body.Length>=4);
        int count=Count(U32(body));
        long end=4+36L*count;
        Check(end<=body.Length);
        for(int i=0;i<count;i++)
        {
            var row=body.AsSpan(4+36*i,36);
            string name=CString(row[..32]);
            long size=U32(row[32..]);
            Check(size<=body.Length-end);
            if(size==0)reader.Add(name,0,0);
            else reader.Memory(name,body.AsSpan((int)end,(int)size).ToArray());
            end+=size;
        }
        Check(end==body.Length);
    }

    private static byte[] RestoreTextArchiveEntry(byte[] bytes,Entry entry,CancellationToken token)
    {
        int length=entry.Method==Storage.YaneHeaderMask?entry.Expanded:bytes.Length;
        for(int i=0;i<length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            if(entry.Method==Storage.YaneHeaderMask)bytes[i]^=128;
            else if(bytes[i]==13 && i+1<length && bytes[i+1]==10)i++;
            else bytes[i]^=255;
        }
        return bytes;
    }
}
