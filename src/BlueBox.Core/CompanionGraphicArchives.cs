using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static bool FavoriteAcpHeader(ReadOnlySpan<byte> head)=>
        head.StartsWith("ACPXPK01"u8) || head.StartsWith("ACP_PK.1"u8);

    private static void ReadFavoriteAcp(DirectoryReader reader)
    {
        Check(FavoriteAcpHeader(reader.Read(0,8)));
        int count=Count(reader.Dword(8));
        int start=12+40*count;
        var table=reader.Read(12,40*count);
        for(int i=0;i<count;i++)
        {
            var row=table.AsSpan(i*40,40);
            string name=CString(row[..32]);
            long at=U32(row[32..]),size=U32(row[36..]);
            Check(at>=start && at<=reader.Length && size<=reader.Length-at);
            if(size>8 && At(reader.Read(at,4),"acp\0"u8))
            {
                int expanded=BinaryPrimitives.ReadInt32BigEndian(reader.Read(at+4,4));
                reader.Add(name,at+8,size-8,Storage.FavoriteAcp,expanded);
            }
            else reader.Add(name,at,size);
        }
    }

    private static byte[] ExpandFavoriteAcp(byte[] input,int size,CancellationToken token)
    {
        Check(size is >0 and <=LegacyCompression.MaxOutput);
        byte[] result=new byte[size];
        int[] starts=new int[0x8900];
        var bits=new BurikoBits(input);
        int width=9,used=0,output=0;
        while(output<size)
        {
            token.ThrowIfCancellationRequested();
            int symbol=bits.Take(width);
            switch(symbol)
            {
                case 0x100: throw new InvalidDataException("ACP 位流在达到声明长度前结束。");
                case 0x101: Check(width<24);width++;continue;
                case 0x102: width=9;used=0;continue;
            }
            Check(used<starts.Length);
            starts[used++]=output;
            if(symbol<256)
            {
                result[output++]=(byte)symbol;
                continue;
            }
            int entry=symbol-0x103;
            Check(entry<used-1);
            int from=starts[entry],length=Math.Min(size-output,starts[entry+1]-from+1);
            Check(from<output && length>0);
            for(int j=0;j<length;j++)result[output++]=result[from+j];
        }
        return result;
    }

    private static string? GrooverIndexPath(string path)
    {
        string name=Path.GetFileNameWithoutExtension(path);
        if(name.Length<3 || name[^2]!='0' || !char.IsAsciiDigit(name[^1]))return null;
        string stem=Path.Combine(Path.GetDirectoryName(path)!,name[..^2]);
        return File.Exists(stem+".pcg")?stem+".pcg":File.Exists(stem+".spf")?stem+".spf":null;
    }

    private static void ReadGrooverPcg(DirectoryReader reader)
    {
        string? path=GrooverIndexPath(reader.PathName);
        Check(path!=null);
        byte[] index=Sidecar(reader,Path.GetFileName(path!));
        Check(index.Length>=0x198);
        int volumes=Count(U32(index)),count=Count(U32(index.AsSpan(4)));
        Check(volumes<=10 && (index.Length-0x198)%count==0);
        int width=(index.Length-0x198)/count,nameSize=width>=0x48?64:32;
        Check(width>=48);
        int part=-1;
        for(int i=0;i<volumes;i++)
        {
            string name=CString(index.AsSpan(8+i*32,32));
            if(!name.Equals(reader.Stem,StringComparison.OrdinalIgnoreCase))continue;
            Check(part==-1);
            part=i;
        }
        Check(part>=0);
        uint first=U32(index.AsSpan(0x148+4*part)),end=U32(index.AsSpan(0x170+4*part));
        Check(end<=count && first<end);
        for(int i=(int)first;i<(int)end;i++)
        {
            var row=index.AsSpan(0x198+i*width,width);
            reader.Add(CString(row[..nameSize]),U32(row[(nameSize+4)..]),U32(row[nameSize..]));
        }
    }

    private static void ReadWitchPcd(DirectoryReader reader)
    {
        Check(At(reader.Read(0,10),"IMAGEDATE "u8));
        int count=Count(reader.Dword(10));
        long at=14;
        var table=new (string Name,long Offset,FrameGeometry Frame)[count];
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var field=reader.Read(at,24);
            int x=Signed(field.AsSpan(8)),y=Signed(field.AsSpan(12));
            var frame=new FrameGeometry(x,y,checked(Signed(field.AsSpan(16))-x),checked(Signed(field.AsSpan(20))-y),4);
            at+=24;
            string name=Label();
            string part=Label();
            if(part!="NO NAME")name+="/"+part.Replace('/','／').Replace('\\','＼');
            table[i]=(name,reader.Dword(at),frame);
            at+=4;
        }
        for(int i=0;i<count;i++)
        {
            var row=table[i];
            long end=i+1<count?table[i+1].Offset:reader.Length;
            Check(row.Offset>=at && end>=row.Offset && end<=reader.Length);
            reader.Add(row.Name,row.Offset,end-row.Offset,Storage.WitchPcd,frame:row.Frame);
        }

        string Label()
        {
            int size=checked((int)reader.Dword(at));
            Check(size is >0 and <=1024);
            byte[] bytes=reader.Read(at+4,size,1024);
            at+=4+size;
            for(int i=0;i<size;i++)bytes[i]^=255;
            return CString(bytes);
        }
        static int Signed(ReadOnlySpan<byte> value)=>BinaryPrimitives.ReadInt32LittleEndian(value);
    }

    private static byte[] RestoreWitchPcd(byte[] input,FrameGeometry frame,CancellationToken token)
    {
        int expected=frame.ByteCount;
        Check(input.Length>=32);
        byte[] pixels=U32(input) switch
        {
            0=>input[32..],
            1=>LegacyCompression.Inflate(input.AsSpan(32).ToArray(),token,expected),
            2=>Bzip2Payload.Decode(input.AsSpan(32),token,expected),
            _=>throw new InvalidDataException("PCD 图像压缩模式待核。")
        };
        Check(pixels.Length==expected);
        return LegacyPictures.EncodeBgra(frame.Width,frame.Height,pixels,token);
    }

    private static void ReadSplushFlk(DirectoryReader reader)
    {
        Check(reader.Length>=32 && reader.Dword(20)==reader.Length);
        int count=Count(reader.Dword(24));
        long start=32+16L*count;
        var table=reader.Read(32,16*count);
        for(int i=0;i<count;i++)
        {
            var row=table.AsSpan(16*i,16);
            long at=U32(row),size=U32(row[4..]);
            byte flags=row[15];
            string name=reader.Stem+"#"+i.ToString("D4",CultureInfo.InvariantCulture);
            Check(at>=start && at<=reader.Length && size<=reader.Length-at);
            reader.Add(name,at,size,(flags&0x11)==0?Storage.Plain:Storage.SplushFlk,key:flags);
        }
    }

    private static byte[] RestoreSplushFlk(byte[] input,byte flags,CancellationToken token)
    {
        if((flags&1)!=0)
        {
            byte[] window=new byte[1024];
            using var result=new MemoryStream();
            int at=0,index=0x3be;
            while(at<input.Length)
            {
                token.ThrowIfCancellationRequested();
                int flagsByte=input[at++];
                Check(at<input.Length);
                for(int bit=0;bit<8 && at<input.Length;bit++,flagsByte>>=1)
                {
                    if((flagsByte&1)==0)Push(input[at++]);
                    else
                    {
                        Check(at<=input.Length-2);
                        int lo=input[at++],hi=input[at++];
                        int start=lo+((hi&0xc0)<<2),count=(hi&63)+3;
                        for(int k=0;k<count;k++)Push(window[(start+k)&1023]);
                    }
                }
            }
            input=result.ToArray();

            void Push(byte value)
            {
                Check(result.Length<LegacyCompression.MaxOutput);
                window[index++&1023]=value;
                result.WriteByte(value);
            }
        }
        return (flags&16)!=0 && At(input,"SWG\0"u8)?LegacyPictures.ReadSplushFlkSwg(input,token):input;
    }

    private static bool ElfHedName(string name)=>name.Equals("cg",StringComparison.OrdinalIgnoreCase) ||
        name.Equals("voice",StringComparison.OrdinalIgnoreCase);

    internal static string? ElfHedIndex(string path)
    {
        string pak = Path.ChangeExtension(path, ".pak");
        if (File.Exists(pak)) return pak;
        string hed = Path.ChangeExtension(path, ".hed");
        return File.Exists(hed) ? hed : null;
    }

    internal static string? ElfHedMap(string path,string root)
    {
        string boundary=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for(string? dir=Path.GetDirectoryName(path);dir!=null &&
            (dir.Equals(boundary,StringComparison.OrdinalIgnoreCase) || SafeFiles.Within(dir,boundary));dir=Path.GetDirectoryName(dir))
        {
            string map=Path.Combine(dir,"avking.map");
            if(File.Exists(map))return map;
        }
        return null;
    }

    private static void ReadElfHed(DirectoryReader reader)
    {
        Check(ElfHedName(reader.Stem));
        string indexPath = ElfHedIndex(reader.PathName) ?? throw new InvalidDataException("Elf HED index is missing.");
        using var indexStream = reader.OpenCompanion(indexPath);
        Check(indexStream.Length is >= 8 and <= 8 + 200000 * 24);
        byte[] index = new byte[(int)indexStream.Length];
        indexStream.ReadExactly(index);
        Check(index.Length>=8 && At(index,"hed\0"u8));
        bool image=reader.Stem.Equals("cg",StringComparison.OrdinalIgnoreCase);
        int count=Count(U32(index.AsSpan(4))),width=image?8:24;
        Check(8L+width*count<=index.Length);
        string? map=ElfHedMap(reader.PathName,reader.Root);
        Check(map!=null);
        using var mapStream = reader.OpenCompanion(map!);
        Check(mapStream.Length is >0 and <=8*1024*1024);
        using var input=new StreamReader(mapStream,Encoding.ASCII,true);
        var names=new List<(string Name,string Role)>(count);
        while(input.ReadLine() is {} line)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            string[] fields=line.Split(' ',StringSplitOptions.RemoveEmptyEntries);
            Check(fields.Length==4 && fields[0].StartsWith("//",StringComparison.Ordinal) &&
                fields[1]=="FILES" && fields[2]=="=");
            int amount=checked((int)Number(fields[3]));
            Check(amount<=65535);
            string role=fields[0] switch
            {
                "//BG" when image=>"背景",
                "//CHR" when image=>"立绘",
                "//VOICE" when !image=>"语音",
                _=>""
            };
            for(int i=0;i<amount;i++)
            {
                string? label=input.ReadLine();
                Check(label!=null);
                if(role.Length==0)continue;
                Check(names.Count<count);
                names.Add((label!.TrimEnd('\0'),role));
            }
        }
        Check(names.Count==count);
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(8+i*width,width);
            reader.Add(names[i].Name,U32(row),U32(row[4..]),role:names[i].Role);
        }
    }
}
