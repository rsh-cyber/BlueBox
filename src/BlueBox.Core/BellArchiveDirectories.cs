using System.Globalization;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record BellIndex(string Path,int Volume,string? Metadata=null);
    private static readonly Regex NumberedBell=new(@"^(?<prefix>.+)(?<num>[4568])(?<slot>[a-z])?(?<suffix>\..+)?$",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(80));
    private static readonly Regex LetteredBell=new(@"^(?<stem>d[a-z]+?)(?<slot>[ah])?\.dat$",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(80));

    private static bool IsBellModern(string key)=>key is "ARC/Cyberworks" or "ARC/Cyberworks/2";

    private static bool IsBellBody(string key)=>IsBellModern(key) || key is "ARC/Csystem" or "ARC/Csystem/2";

    private static BellIndex? BellCompanion(string path,string tag)
    {
        string folder=Path.GetDirectoryName(path)!,name=Path.GetFileName(path);
        string? old=null;
        if(name.Length>5 && name[5]=='.' && name.StartsWith("Arc0",StringComparison.OrdinalIgnoreCase))
        {
            char digit=name[4] switch {'2'=>'0','3'=>'1','5'=>'4',_=>'\0'};
            if(digit!='\0')old=Path.Combine(folder,name[..4]+digit+name[5..]);
        }
        if(!IsBellModern(tag))return old!=null && File.Exists(old)?new(old,0):null;

        if(old!=null && File.Exists(old))
        {
            string meta=Path.Combine(folder,"Arc06.dat");
            if(IsBellMetadata(meta,folder,tag=="ARC/Cyberworks/2"))return new(old,0,meta);
        }

        string? index=null;
        int volume=0;
        var number=NumberedBell.Match(name);
        if(number.Success)
        {
            char digit=number.Groups["num"].Value[0];
            int target=digit=='8'?7:digit-'3';
            index=number.Groups["prefix"].Value+target.ToString(CultureInfo.InvariantCulture)+number.Groups["suffix"].Value;
            if(number.Groups["slot"].Success)volume=char.ToUpperInvariant(number.Groups["slot"].Value[0])-'A'+1;
        }
        else if(LetteredBell.Match(name) is {Success:true} letter)
        {
            string slot=letter.Groups["slot"].Value.ToLowerInvariant();
            index=letter.Groups["stem"].Value+(slot=="h"?"":"h")+".dat";
            if(slot=="a")volume=1;
        }
        else if(name.Equals("patch02.dat",StringComparison.OrdinalIgnoreCase))
            index="patch01.dat";
        else if(Path.GetExtension(name).Equals(".app",StringComparison.OrdinalIgnoreCase) &&
            (name.StartsWith("mugen",StringComparison.OrdinalIgnoreCase) || name.Equals("inyoukyou_kuon.app",StringComparison.OrdinalIgnoreCase)))
            index=Path.ChangeExtension(name,".dat");
        if(index==null)return null;
        index=Path.Combine(folder,index);
        return !index.Equals(path,StringComparison.OrdinalIgnoreCase) && File.Exists(index)?new(index,volume):null;
    }

    private static bool IsBellMetadata(string path,string folder,bool reversed)
    {
        try
        {
            if(!File.Exists(path) || new FileInfo(path).Length>4096)return false;
            ProjectOrganizer.CheckPath(folder,path);
            var data=ReadBellToc(path,8,CancellationToken.None,reversed);
            int length=checked((int)U32(data));
            return length>0 && length<=data.Length-4 && !string.IsNullOrWhiteSpace(Japanese.GetString(data,4,length));
        }
        catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException or
            OverflowException or System.Text.DecoderFallbackException){return false;}
    }

    private static void ReadBellArchive(DirectoryReader reader,string tag)
    {
        var index=BellCompanion(reader.PathName,tag)
            ??throw new InvalidDataException("同作目录文件未找到。");
        ProjectOrganizer.CheckPath(reader.Root,index.Path);
        byte[] data=ReadBellToc(index.Path,IsBellModern(tag)?8:4,reader.Cancellation,tag=="ARC/Cyberworks/2");
        if(tag!="ARC/Csystem")
        {
            ReadBellRows(reader,data,tag,0,index.Volume);
            return;
        }

        using var csv=new StringReader(Utf8.GetString(data).TrimStart('\ufeff'));
        while(csv.ReadLine() is string line)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(line.Length>0 && line.Length<=4096);
            var row=line.Split(',');
            Check(row.Length==5 && row[4].Length<=8);
            uint size=BellField(row[1]),stored=BellField(row[2]),offset=BellField(row[3]);
            AddBellResource(reader,Path.ChangeExtension(row[0],row[4]),offset,stored,checked((int)size));
        }
    }

    private static uint BellField(string value)
    {
        Check(uint.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out uint parsed));
        return parsed;
    }

    private static byte[] ReadBellToc(string path,int digits,CancellationToken token,bool reversed)
    {
        using var input=File.OpenRead(path);
        Span<byte> fields=stackalloc byte[digits*2];
        input.ReadExactly(fields);
        if(reversed)
        {
            fields[..digits].Reverse();
            fields[digits..].Reverse();
        }
        int unpacked=BellNumber(fields[..digits]),stored=BellNumber(fields[digits..]);
        Check(unpacked is >4 and <=16*1024*1024 && stored>0 && stored<=input.Length-fields.Length &&
            stored<=LegacyCompression.MaxOutput);
        byte[] payload=new byte[stored];
        input.ReadExactly(payload);
        return LegacyCompression.Lzss(payload,token,unpacked);
    }

    private static void ReadBellRows(DirectoryReader reader,byte[] data,string tag,long body,int volume)
    {
        bool modern=IsBellModern(tag),old=tag=="ARC/Csystem/2",reversed=tag=="ARC/Cyberworks/2";
        int min=old?17:18;
        uint alternate=100000;
        for(int at=0;at<data.Length;)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(data.Length-at>=4+min);
            int width=checked((int)U32(data.AsSpan(at)));
            Check(width>=min && width<=data.Length-at-4 && (!old || width==17));
            var row=data.AsSpan(at+4,width);
            at+=4+width;
            uint id=U32(row);
            if(id>alternate)id=alternate++;
            if(modern && (width>=23?row[22]:0)!=volume)continue;
            string name=id.ToString("D6",CultureInfo.InvariantCulture);
            if(row[16] is >=33 and <=126)
            {
                name+=".";
                name+=(char)row[16];
                if(!old && row[17] is >=33 and <=126)name+=(char)row[17];
            }
            int expanded=checked((int)U32(row[4..]));
            long offset=body+U32(row[(reversed?8:12)..]);
            uint size=U32(row[(reversed?12:8)..]);
            if(reversed && expanded==0)reader.Add(name,offset,size);
            else AddBellResource(reader,name,offset,size,expanded);
        }
    }

    private static void AddBellResource(DirectoryReader reader,string name,long offset,long stored,int expanded)
    {
        if(stored==expanded)reader.Add(name,offset,stored);
        else
        {
            Check(expanded>0 && expanded<=LegacyCompression.MaxOutput);
            reader.Add(name,offset,stored,Storage.Lzss,expanded);
        }
    }
}
