using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record AgsiFileKey(string Leaf,byte[] Base64);
    private sealed record AgsiProfile(string[] Names,AgsiFileKey[] Keys);
    private sealed record FairytaleCatalog(AgsiProfile[] Agsi,byte[][] Bdt,byte[] Pkk);
    private static readonly Lazy<FairytaleCatalog> Fairytale=new(() =>
    {
        using var data=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.FairytaleCatalog")
            ??throw new InvalidDataException("缺少 AGSI、BDT 与 PKK 的已验收参数表。");
        return JsonSerializer.Deserialize<FairytaleCatalog>(data,DataJson.Options)
            ??throw new InvalidDataException("读取参数表失败。");
    });

    private static string BdtMaster(string path)=>Path.Combine(Path.GetDirectoryName(path)!,"dt004.bdt");

    private static bool PackedAgsiHeader(ReadOnlySpan<byte> h,long length)
    {
        if(h.Length<12 || !At(h,"PACK"u8))return false;
        long count=U32(h[4..]),width=U32(h[8..]);
        return count is >0 and <=200000 && width is >16 and <=256 && 12+count*width<length;
    }

    private static bool AgsiProtectedHeader(string path,ReadOnlySpan<byte> header,long length)
    {
        if(header.Length<12 || length<44)return false;
        try
        {
            using var file=File.OpenRead(path);
            Span<byte> ending=stackalloc byte[9],plain=stackalloc byte[12];
            file.Position=length-9;
            file.ReadExactly(ending);
            header[..12].CopyTo(plain);
            AgsiTransformHeader(plain,ending[0],ending[3]);
            return PackedAgsiHeader(plain,length);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){return false;}
    }

    private static void AgsiTransformHeader(Span<byte> header,byte seed,byte amount)
    {
        int bits=Math.Max(1,amount&7);
        for(int i=0;i<header.Length;i++)header[i]=(byte)(RotateArchiveByte(header[i],bits)^(byte)(seed+i));
    }

    private static int RotateArchiveByte(int value,int count)=>(value<<count | value>>(8-count))&255;

    private static void ReadAgsiDirectory(DirectoryReader reader,bool bdt)
    {
        var head=reader.Read(0,12);
        if(bdt && !At(head,"PACK"u8))
        {
            if(At(head,"OggS"u8))
                reader.Add(reader.Stem+".ogg",0,reader.Length);
            else if(At(head,"RIFF"u8) && At(head.AsSpan(8),"AVI "u8) && U32(head.AsSpan(4))+8L==reader.Length)
                reader.Add(reader.Stem+".avi",0,reader.Length);
            else
                throw new InvalidDataException("BDT 不是有效的 PACK、Ogg 或 AVI 布局。");
            return;
        }

        bool wrapped=!At(head,"PACK"u8);
        if(wrapped)
        {
            Check(!bdt && reader.Length>=44);
            var ending=reader.Read(reader.Length-9,9);
            AgsiTransformHeader(head,ending[0],ending[3]);
        }
        Check(PackedAgsiHeader(head,reader.Length));
        int count=Count(U32(head.AsSpan(4))),width=checked((int)U32(head.AsSpan(8)));
        int tableLength=count*width;
        long baseAt=12L+tableLength;
        byte[] table,keys;
        bool titleConfirmed;
        if(bdt)
        {
            int number=BdtArchiveNumber(reader.Stem);
            keys=Fairytale.Value.Bdt[number];
            titleConfirmed=true;
            if(number==4)table=reader.Read(12,tableLength);
            else table=ReadBdtIndex(reader,number,tableLength);
        }
        else
        {
            table=reader.Read(12,tableLength);
            if(wrapped)RestoreAgsiIndex(table,reader.Cancellation);
            keys=AgsiKeys(reader,out titleConfirmed);
        }
        foreach(var row in AgsiRows(table,count,width,baseAt,reader.Length))
        {
            var method=row.Method switch
            {
                0=>Storage.Plain,
                1 or 4=>Storage.Unsupported,
                2 or 3 or 5 or 6 or 7=>Storage.AgsiPayload,
                _=>Storage.Unsupported
            };
            if(!titleConfirmed && row.Method==3 && row.Name.Equals("Copyright.Dat",StringComparison.OrdinalIgnoreCase))
                method=Storage.Unsupported;
            reader.Add(row.Name,row.At,row.Size,method,row.Expanded,row.Method,mask:keys);
        }
    }

    private static int BdtArchiveNumber(string stem)
    {
        if(!stem.StartsWith("dt0",StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(stem.AsSpan(3),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out int number) ||
            number<0 || number>=Fairytale.Value.Bdt.Length)
            throw new InvalidDataException("BDT 分卷编号或参数索引无效。");
        return number;
    }

    private static byte[] AgsiKeys(DirectoryReader reader,out bool titleConfirmed)
    {
        string folder=Path.GetDirectoryName(reader.PathName)!;
        string? parent=Path.GetDirectoryName(folder);
        var profiles=Fairytale.Value.Agsi.Where(p=>p.Keys.Any(k=>k.Leaf.Equals(reader.FileName,StringComparison.OrdinalIgnoreCase))).ToArray();
        var byProgram=profiles.Where(p=>p.Names.Any(n=>File.Exists(Path.Combine(folder,n)) ||
            parent!=null && SafeFiles.Within(Path.Combine(parent,n),reader.Root) && File.Exists(Path.Combine(parent,n)))).ToArray();
        titleConfirmed=byProgram.Length>0;
        if(titleConfirmed)profiles=byProgram;
        return profiles.SelectMany(p=>p.Keys).Where(k=>k.Leaf.Equals(reader.FileName,StringComparison.OrdinalIgnoreCase))
            .DistinctBy(k=>Convert.ToHexString(k.Base64)).SelectMany(k=>k.Base64).ToArray();
    }

    private sealed record AgsiRow(string Name,long At,long Size,int Expanded,byte Method);

    private static IReadOnlyList<AgsiRow> AgsiRows(byte[] table,int count,int width,long baseAt,long fileLength)
    {
        Check(table.Length==count*width);
        var rows=new List<AgsiRow>(count);
        for(int i=0;i<count;i++)
        {
            var record=table.AsSpan(i*width,width);
            int expanded=checked((int)U32(record)),method=checked((int)U32(record[8..]));
            long size=U32(record[4..]),at=baseAt+U32(record[12..]);
            Check(at<=fileLength && size<=fileLength-at && expanded<=LegacyCompression.MaxOutput && method<=7);
            rows.Add(new(CatalogArchives.SafeName(CString(record[16..])),at,size,expanded,(byte)method));
        }
        return rows;
    }

    private static byte[] ReadBdtIndex(DirectoryReader owner,int number,int length)
    {
        string path=BdtMaster(owner.PathName);
        ProjectOrganizer.CheckPath(owner.Root,path);
        if(!File.Exists(path))throw new InvalidDataException("缺少同作 dt004.bdt 主索引。");
        using var stream=File.OpenRead(path);
        var master=new DirectoryReader(stream,owner.Cancellation,owner.Root);
        var head=master.Read(0,12);
        Check(PackedAgsiHeader(head,master.Length));
        int count=Count(U32(head.AsSpan(4))),width=checked((int)U32(head.AsSpan(8)));
        var table=master.Read(12,count*width);
        int target=number>4?number-1:number;
        string name="vom"+target.ToString("D3",CultureInfo.InvariantCulture)+".dat";
        var index=AgsiRows(table,count,width,12L+table.Length,master.Length)
            .Where(r=>r.Name.Equals(name,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(index.Length!=1)throw new InvalidDataException("dt004.bdt 中未找到唯一的 "+name+"。");
        var row=index[0];
        byte[] value=master.Read(row.At,checked((int)row.Size),LegacyCompression.MaxOutput);
        var entry=new Entry(row.Name,row.At,row.Size,Storage.AgsiPayload,row.Expanded,row.Method,Buffer:Fairytale.Value.Bdt[4]);
        byte[] decoded=row.Method==0?value:RestoreAgsi(value,entry,owner.Cancellation);
        Check(decoded.Length>=length);
        return decoded.AsSpan(0,length).ToArray();
    }

    private static void RestoreAgsiIndex(byte[] table,CancellationToken token)
    {
        var twister=new ArchiveTwister(7524);
        for(int at=0;at<table.Length;at++)
        {
            if((at&65535)==0)token.ThrowIfCancellationRequested();
            uint value=twister.Next();
            table[at]=(byte)(RotateArchiveByte(table[at],Math.Max(1,(int)(value&7)))^(byte)value);
        }
    }

    private static byte[] RestoreAgsi(byte[] stored,Entry entry,CancellationToken token)
    {
        byte method=entry.Key;
        if(method==2)return RestoreKaguya(stored,entry.Expanded,true,token);
        if(method==6)return LegacyCompression.Lzss(stored,token,entry.Expanded);
        if(method is not (3 or 5 or 7))
            throw new InvalidDataException("AGSI 条目的压缩标记缺少已验证的解码方式。");
        byte[] masks=entry.Buffer??[];
        byte[]? accepted=null;
        for(int at=0;at<masks.Length;at+=8)
        {
            token.ThrowIfCancellationRequested();
            byte[] decoded;
            try
            {
                byte[] content=RestoreAgsiPrefix(stored,entry,masks.AsSpan(at,8));
                decoded=method==3?content:method==5?RestoreKaguya(content,entry.Expanded,true,token):
                    LegacyCompression.Lzss(content,token,entry.Expanded);
                Check(decoded.Length==entry.Expanded);
            }
            catch(Exception e) when(e is InvalidDataException or CryptographicException or EndOfStreamException or OverflowException){continue;}
            if(accepted!=null && !decoded.AsSpan().SequenceEqual(accepted))
                throw new InvalidDataException("AGSI 条目仍有多个可行参数，内容待核。");
            accepted=decoded;
        }
        return accepted??throw new InvalidDataException("AGSI 条目未通过原版参数与展开长度校验。");
    }

    private static byte[] RestoreAgsiPrefix(byte[] body,Entry entry,ReadOnlySpan<byte> key)
    {
        bool special=entry.Name.Equals("Copyright.Dat",StringComparison.OrdinalIgnoreCase);
        int part=body.Length>1024?1032:body.Length;
        Check(part>=8 && part%8==0 && part<=body.Length);
        using var des=DES.Create();
        des.Key=key.ToArray();
        var data=des.DecryptEcb(body.AsSpan(0,part),PaddingMode.None);
        int length=special?entry.Expanded:checked((int)U32(data.AsSpan(part-4)));
        int maximum=special?part:part-4;
        Check(length>=0 && length<=maximum && length<=entry.Expanded);
        if(special || part==body.Length)return data.AsSpan(0,length).ToArray();
        return [..data.AsSpan(0,length),..body.AsSpan(part)];
    }

    private static void ReadPkkDirectory(DirectoryReader reader)
    {
        var key=Fairytale.Value.Pkk;
        var head=MaskArchiveBytes(reader.Read(0,20),key,0,reader.Cancellation);
        Check(U32(head)<=1);
        int count=Count(U32(head.AsSpan(16)));
        long tableAt=U32(head.AsSpan(12));
        Check(tableAt>=20);
        var table=MaskArchiveBytes(reader.Read(tableAt,40*count),key,0,reader.Cancellation);
        long start=tableAt+table.Length;
        for(int i=0;i<count;i++)
        {
            var row=table.AsSpan(40*i,40);
            reader.Add(CString(row[8..]),start+U32(row[4..]),U32(row),Storage.RepeatingMask,mask:key);
        }
    }

    private static void ReadCatfDirectory(DirectoryReader reader)
    {
        int count=Count(reader.Dword(16));
        long at=reader.Dword(8),tableEnd=at+8L*count;
        Check(at>=20 && tableEnd<=reader.Length);
        var table=reader.Read(at,8*count);
        for(int i=0;i<count;i++)
        {
            var field=table.AsSpan(8*i,8);
            long pos=U32(field[4..]),size=U32(field);
            Check(pos>=20 && size>0 && (pos>=tableEnd || pos+size<=at) && pos<=reader.Length-size);
            string name=AssetOrdinal(reader.Stem,i,4);
            var head=reader.Read(pos,(int)Math.Min(16,size));
            if(size>64 && At(head,"LZe4"u8))
            {
                int expand=checked((int)U32(head.AsSpan(8)));
                var kind=CatfType(head.AsSpan(12,3));
                name=kind switch { "BMP"=>name+".bmp","WAV"=>name+".wav","MID"=>name+".mid",_=>name };
                reader.Add(name,pos,size,Storage.CatfLz,expand);
            }
            else
                reader.Add(reader.Auto(name,pos,size),pos,size);
        }
    }

    private static string CatfType(ReadOnlySpan<byte> code)
    {
        Span<char> name=stackalloc char[3];
        for(int i=0;i<3;i++)name[i]=(char)RotateArchiveByte(code[i]^255,4);
        return new(name);
    }

    private static byte[] RestoreCatf(byte[] body,int expanded,CancellationToken token)
    {
        Check(body.Length>64 && expanded>0 && expanded<=LegacyCompression.MaxOutput);
        const int start=64;
        if(CatfType(body.AsSpan(12,3))!="BMP")
            return RestoreKaguya(body.AsSpan(start),expanded,true,token,ufOffsetBits:14,ufRunBias:3);

        const int header=54;
        Check(body.Length>start+16 && expanded>header);
        uint h1=~U32(body.AsSpan(start+4)),h2=~U32(body.AsSpan(start+8)),h3=~U32(body.AsSpan(start+12));
        uint w=BinaryPrimitives.ReverseEndianness((ushort)h1),h=BinaryPrimitives.ReverseEndianness((ushort)(h1>>16));
        int bits=RotateArchiveByte((byte)h2,4);
        Check(w>0 && h>0 && w*(long)h<=16*1024*1024 && bits is 1 or 4 or 8 or 24 or 32);
        byte[] bmp=new byte[expanded];
        "BM"u8.CopyTo(bmp);
        bmp[10]=54;bmp[14]=40;bmp[26]=1;bmp[28]=(byte)bits;
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2),expanded);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(18),w);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(22),h);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(34),System.Numerics.BitOperations.RotateLeft(h3,16));
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(38),0xb12);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(42),0xb12);
        bmp[46]=(byte)RotateArchiveByte((byte)(h2>>16),4);
        bmp[50]=(byte)RotateArchiveByte((byte)(h2>>24),4);
        RestoreKaguya(body.AsSpan(start+16),expanded-header,true,token,ufOffsetBits:14,ufRunBias:3).CopyTo(bmp,header);
        return bmp;
    }
}
