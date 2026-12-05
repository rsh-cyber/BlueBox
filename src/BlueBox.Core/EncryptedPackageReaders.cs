using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly UTF8Encoding MgNameText=new(false,true);
    private sealed record PackageKey(string Title,byte[] Value);
    private sealed record NativePackageKeys(PackageKey[] Tamamo,PackageKey[] Mg);
    private static readonly Lazy<NativePackageKeys> EncryptedPackageKeys=new(() =>
    {
        using var data=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.TamamoMgKeys")
            ??throw new InvalidDataException("封包参数表缺失。");
        return JsonSerializer.Deserialize<NativePackageKeys>(data,DataJson.Options)
            ??throw new InvalidDataException("封包参数表损坏。");
    });
    private static readonly Lazy<(ArchiveBlowfish Cipher,byte[] Key)[]> TamamoKeys=new(() =>
        EncryptedPackageKeys.Value.Tamamo.Select(row=>(new ArchiveBlowfish(row.Value),row.Value)).ToArray());
    private static readonly Lazy<ArchiveBlowfish> TanukiIndexMask=new(()=>new ArchiveBlowfish("TLibArchiveData"u8));
    private static readonly Lazy<string[]> TanukiList=new(() =>
    {
        using var source=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.TanukiNames")
            ??throw new InvalidDataException("TAC 名称索引缺失。");
        using var zip=new GZipStream(source,CompressionMode.Decompress);
        using var text=new StreamReader(zip,Encoding.UTF8);
        var names=new List<string>();
        while(text.ReadLine() is {} line)
        {
            if(line.Length==0)continue;
            Check(names.Count<200000);
            names.Add(line);
        }
        return names.ToArray();
    });

    private sealed record TamamoPart(string Name,long Offset,int Size,int Expanded,byte Method);
    private static void ReadTamamoPack(DirectoryReader reader)
    {
        int count=Count(reader.Dword(12)),packed=checked((int)reader.Dword(16));
        Check(packed>=8 && (packed&7)==0);
        byte[] initial=reader.Read(20,packed);
        long data=20L+packed;
        byte[]? key=null;
        List<TamamoPart>? parts=null;
        foreach(var trial in TamamoKeys.Value)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            byte[] index=initial.ToArray();
            trial.Cipher.DecodeLittleEndianWords(index,reader.Cancellation);
            List<TamamoPart>? parsed=TryIndex(index);
            if(parsed==null)continue;
            if(parts!=null && !key!.SequenceEqual(trial.Key))
                throw new InvalidDataException("Tamamo 有多个可读索引，密钥待核。");
            parts=parsed;
            key=trial.Key;
        }
        if(parts==null)throw new InvalidDataException("内置 Tamamo 参数均未通过目录校验。");
        foreach(var row in parts)
        {
            reader.Add(row.Name,row.Offset,row.Size,row.Method==0?Storage.Plain:Storage.TamamoBlock,
                row.Expanded,row.Method,mask:key);
        }

        List<TamamoPart>? TryIndex(byte[] index)
        {
            int position=0;
            long offset=data;
            var success=new List<TamamoPart>();
            try
            {
                for(int i=0;i<count;i++)
                {
                    reader.Cancellation.ThrowIfCancellationRequested();
                    if(position>index.Length-10 || offset>=reader.Length)return null;
                    int decoded=checked((int)U32(index.AsSpan(position)));
                    int nul=Array.IndexOf(index,(byte)0,position+4);
                    if(nul<=position+4 || nul>index.Length-5)return null;
                    string name=CatalogArchives.SafeName(Japanese.GetString(index,position+4,nul-position-4));
                    int stored=checked((int)U32(index.AsSpan(nul+1)));
                    byte method=(byte)reader.Byte(offset);
                    long start=offset+1;
                    if(method>3 || stored>reader.Length-start ||
                        (method==0?stored!=decoded:(stored&7)!=0 || stored==0 || decoded==0))return null;
                    success.Add(new(name,start,stored,decoded,method));
                    position=nul+5;
                    offset=start+stored;
                }
            }
            catch(Exception e) when(e is InvalidDataException or DecoderFallbackException or OverflowException){return null;}
            return offset==reader.Length && index.AsSpan(position).IndexOfAnyExcept((byte)0)<0?success:null;
        }
    }

    private static byte[] RestoreTamamoBlock(byte[] data,int expanded,byte mode,byte[] key,CancellationToken token)
    {
        TamamoKeys.Value.First(item=>ReferenceEquals(item.Key,key)).Cipher.DecodeLittleEndianWords(data,token);
        if(mode==3)return Bzip2Payload.Decode(data,token,expanded);
        Check(expanded>0 && expanded<=data.Length);
        return data[..expanded];
    }

    private sealed record MgPart(string Name,long Offset,long Length);
    private static void ReadMgpk(DirectoryReader reader)
    {
        Check(reader.Dword(4) is >=1 and <=int.MaxValue);
        int count=Count(reader.Dword(8)),minimum=12+48*count;
        var table=reader.Read(12,48*count);
        var rows=new List<MgPart>(count);
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row=table.AsSpan(48*i,48);
            int width=row[0];
            Check(width is >0 and <=31);
            string name=CatalogArchives.SafeName(MgNameText.GetString(row.Slice(1,width)));
            long at=U32(row[32..]),size=U32(row[36..]);
            Check(at>=minimum && at<=reader.Length && size<=reader.Length-at);
            rows.Add(new(name,at,size));
        }
        var probes=rows.Select(row=>(row,Ext:Path.GetExtension(row.Name).ToLowerInvariant()))
            .Where(x=>x.row.Length>=12 && x.Ext is ".png" or ".wav" or ".ogg" or ".bmp" or ".jpg").Take(32)
            .Select(x=>(x.Ext,x.row.Length,Data:reader.Read(x.row.Offset,(int)Math.Min(x.row.Length,64))))
            .ToArray();
        byte[]? selected=null;
        if(rows.Any(row=>Path.GetExtension(row.Name).ToLowerInvariant() is ".png" or ".txt"))
        {
            int score=0;
            IEnumerable<byte[]> candidates=EncryptedPackageKeys.Value.Mg.Select(x=>x.Value).Prepend([]);
            foreach(byte[] key in candidates)
            {
                int found=0;
                foreach(var test in probes)
                {
                    byte[] prefix=test.Data.ToArray();
                    if(key.Length>0)ApplyMgKey(prefix,key,reader.Cancellation);
                    if(MgMediaPrefix(test.Ext,prefix,test.Length))found++;
                }
                if(found==0 || found<score)continue;
                if(found==score)
                {
                    if(selected!=null && !selected.SequenceEqual(key))selected=null;
                    continue;
                }
                score=found;
                selected=key;
            }
        }
        else selected=[];
        foreach(var row in rows)
        {
            string ext=Path.GetExtension(row.Name).ToLowerInvariant();
            if(selected is {Length:>0})
            {
                reader.Add(row.Name,row.Offset,row.Length,Storage.MgpkPayload,key:ext==".txt"?(byte)1:(byte)0,mask:selected);
                continue;
            }
            if(ext==".png" && !MgMediaPrefix(ext,reader.Read(row.Offset,(int)Math.Min(row.Length,64)),row.Length))
            {
                reader.Add(row.Name,row.Offset,row.Length,Storage.Unsupported);
                continue;
            }
            if(ext==".txt" && !LooksLikeMgText(reader.Read(row.Offset,(int)Math.Min(row.Length,4096))))
            {
                reader.Add(row.Name,row.Offset,row.Length,Storage.Unsupported);
                continue;
            }
            reader.Add(row.Name,row.Offset,row.Length);
        }
    }

    private static bool MgMediaPrefix(string ext,ReadOnlySpan<byte> bytes,long length)=>ext switch
    {
        ".png"=>WrappedPictures.HasPngHeader(bytes,length),
        ".wav"=>bytes.Length>=12 && At(bytes,"RIFF"u8) && At(bytes[8..],"WAVE"u8) && U32(bytes[4..])+8L==length,
        ".ogg"=>bytes.Length>=27 && At(bytes,"OggS\0"u8),
        ".bmp"=>bytes.Length>=54 && At(bytes,"BM"u8) && U32(bytes[2..])==length,
        ".jpg"=>bytes.Length>=4 && At(bytes,[255,216,255]),
        _=>false
    };

    private static bool LooksLikeMgText(ReadOnlySpan<byte> bytes)
    {
        if(bytes.Length==0)return true;
        if(bytes.Contains((byte)0) || bytes.ContainsAnyInRange((byte)1,(byte)8))return false;
        try{_=MgNameText.GetString(bytes);return true;}
        catch(DecoderFallbackException){ }
        try{_=Japanese.GetString(bytes);return true;}
        catch(DecoderFallbackException){return false;}
    }

    private static void ApplyMgKey(Span<byte> bytes,byte[] key,CancellationToken token)
    {
        for(int i=0;i<bytes.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            int iteration=i/key.Length;
            bytes[i]^=(byte)(key[i%key.Length]+27*iteration);
        }
    }

    private static byte[] RestoreMgpk(byte[] source,byte[] key,bool packedText,CancellationToken token)
    {
        ApplyMgKey(source,key,token);
        if(!packedText)return source;
        byte[] ring=new byte[8192];
        using var result=new MemoryStream();
        int at=0,output=0;
        while(at<source.Length)
        {
            token.ThrowIfCancellationRequested();
            int op=Take();
            if(op<32)
            {
                int amount=op+1;
                Check(amount<=source.Length-at);
                for(int i=0;i<amount;i++)Push(source[at++]);
                continue;
            }
            int count=op>>5;
            if(count==7)count+=Take();
            int distance=((op&31)<<8)+Take()+1;
            Check(distance<=output);
            for(int i=0;i<count+2;i++)Push(ring[(output-distance)&8191]);
        }
        return result.ToArray();

        int Take(){Check(at<source.Length);return source[at++];}
        void Push(byte b)
        {
            Check(output<LegacyCompression.MaxOutput);
            ring[output++&8191]=b;
            result.WriteByte(b);
        }
    }

    private static void ReadTanukiTac(DirectoryReader reader)
    {
        byte[] head=reader.Read(0,36);
        bool version110=At(head.AsSpan(4),"1.10"u8);
        Check(version110 || At(head.AsSpan(4),"1.00"u8));
        int entries=Count(U32(head.AsSpan(20))),buckets=Count(U32(head.AsSpan(24))),packed=checked((int)U32(head.AsSpan(28)));
        uint seed=U32(head.AsSpan(32));
        Check(packed>0 && buckets<=entries);
        int indexAt=version110?44:36;
        byte[] index=reader.Read(indexAt,packed);
        TanukiIndexMask.Value.DecodeLittleEndianWords(index.AsSpan(0,index.Length&~7),reader.Cancellation);
        byte[] decoded=LegacyCompression.Inflate(index,reader.Cancellation,8*buckets+24*entries);
        var lows=new ushort[entries];
        var used=new bool[entries];
        for(int i=0;i<buckets;i++)
        {
            var bucket=decoded.AsSpan(i*8,8);
            int count=U16(bucket[2..]),first=checked((int)U32(bucket[4..]));
            Check(first<=entries && count<=entries-first);
            for(int j=first;j<first+count;j++)
            {
                Check(!used[j]);
                used[j]=true;
                lows[j]=(ushort)U16(bucket);
            }
        }
        Check(used.All(x=>x));
        var names=new Dictionary<ulong,string>();
        foreach(string name in TanukiList.Value)
        {
            if((names.Count&8191)==0)reader.Cancellation.ThrowIfCancellationRequested();
            ulong key=0;
            foreach(char c in name)key=unchecked(0x19919UL*key+char.ToUpperInvariant(c)+seed);
            names[key]=name;
        }
        for(int i=0;i<entries;i++)
        {
            var row=decoded.AsSpan(8*buckets+24*i,24);
            ulong hash=(BinaryPrimitives.ReadUInt64LittleEndian(row)<<16)|lows[i];
            bool compressed=U32(row[8..])!=0;
            int expanded=checked((int)U32(row[12..]));
            long length=U32(row[20..]),offset=indexAt+(long)packed+U32(row[16..]);
            Check(offset<=reader.Length && length<=reader.Length-offset);
            bool known=names.TryGetValue(hash,out string? label);
            label??=hash.ToString("X16",CultureInfo.InvariantCulture);
            if(compressed)
            {
                reader.Add(label,offset,length,Storage.Zlib,expanded);
                continue;
            }
            byte[] key=Encoding.ASCII.GetBytes(hash.ToString(CultureInfo.InvariantCulture)+"_tlib_secure_");
            if(!known && length>=8)
            {
                byte[] header=reader.Read(offset,(int)Math.Min(length,16));
                new ArchiveBlowfish(key).DecodeLittleEndianWords(header.AsSpan(0,header.Length&~7),reader.Cancellation);
                label=GpcPreviewName(label,header);
            }
            string ext=Path.GetExtension(label).ToLowerInvariant();
            bool image=ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" or ".dds" or ".gif" or ".tlg" or ".webp";
            if(!image)image=AssetKinds.Classify(label).Kind=="image";
            int encrypted=checked((int)Math.Min(length,image?10240:int.MaxValue));
            reader.Add(label,offset,length,Storage.TanukiBlock,expanded:encrypted,mask:key);
        }
    }

    private static byte[] RestoreTanukiBlock(byte[] data,Entry entry,CancellationToken token)
    {
        new ArchiveBlowfish(entry.Buffer!).DecodeLittleEndianWords(data.AsSpan(0,entry.Expanded&~7),token);
        return data;
    }

    private static void ReadCircusVc(DirectoryReader reader)
    {
        byte[] head=reader.Read(0,32);
        string label=Japanese.GetString(head,0,10);
        bool trial=label=="ＶＣ体験版";
        Check(trial || label=="ＶＣ製品版");
        byte mask=trial?(byte)0x38:(byte)0x58,body=trial?(byte)0x25:(byte)0x24;
        uint word=0x01010101u*mask;
        int count=Count(U32(head.AsSpan(24))^word),stored=checked((int)(U32(head.AsSpan(28))^word));
        Check(stored>=16*count);
        byte[] table=reader.Read(32,stored);
        for(int i=0;i<table.Length;i++)table[i]^=mask;
        int names=count*16;
        for(int i=0;i<count;i++)
        {
            var row=table.AsSpan(16*i+4,12);
            int length=checked((int)U32(row));
            long pos=U32(row[4..]),size=U32(row[8..]);
            Check(length>0 && length<table.Length-names && table[names+length]==0 && pos>=32L+stored);
            string name=Japanese.GetString(table,names,length);
            string ext=Path.GetExtension(name).ToLowerInvariant();
            reader.Add(name,pos,size,ext is ".cs" or ".cps"?Storage.VcPayload:Storage.Xor,key:body);
            names+=length+1;
        }
    }

    private static byte[] RestoreCircusVc(byte[] source,Entry entry,CancellationToken token)
    {
        bool script=Path.GetExtension(entry.Name).Equals(".cs",StringComparison.OrdinalIgnoreCase);
        for(int i=0;i<source.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            source[i]=(byte)((source[i]^entry.Key)-(script?1:0));
        }
        if(script)return source;
        Check(source.Length>=4);
        int type=source[3]>>4;
        int size=(int)((U32(source)^0x0a415fcfu)&0x0fffffffu);
        Check(type<=3 && size>0 && size<=LegacyCompression.MaxOutput);
        if(source.Length>=0x308)
        {
            int n=source.Length-8;
            source[4]^=source[^1];
            int a=8+n-255,b=8+n/512+255;
            (source[a],source[b])=(source[b],source[a]);
            a=8+255+2*(n/512);b=8+n-510;
            Check(a<source.Length && b>=8);
            (source[a],source[b])=(source[b],source[a]);
        }
        if(type==0 || type==3 && size<=128)
        {
            Check(size<=source.Length-4);
            return source.AsSpan(4,size).ToArray();
        }
        byte[] data=new byte[size];
        int at=type switch{1=>4,2=>38,_=>132};
        Check(at<=source.Length);
        int cursor=0,cursorBits=0;
        if(type==3)
        {
            source.AsSpan(4,128).CopyTo(data);
            cursor=128;
        }
        if(type==2)
        {
            Check((size&1)==0);
            for(;cursor<size;cursor+=2)
            {
                token.ThrowIfCancellationRequested();
                if(Take(1)!=0){data[cursor+1]=(byte)Take(8);data[cursor]=(byte)Take(8);}
                else
                {
                    int field=0;
                    while(field<15 && Take(1)==0)field++;
                    data[cursor]=source[4+field*2];
                    data[cursor+1]=source[5+field*2];
                }
            }
        }
        else if(type==1)
        {
            while(cursor<size)
            {
                token.ThrowIfCancellationRequested();
                int count=Take(4);
                if(Take(1)!=0)
                {
                    count++;
                    Check(count<=size-cursor);
                    for(int n=0;n<count;n++)data[cursor++]=(byte)Take(8);
                }
                else
                {
                    byte value=(byte)Take(8);
                    Check(count<=size-cursor);
                    data.AsSpan(cursor,count).Fill(value);
                    cursor+=count;
                }
            }
        }
        else
        {
            while(cursor<size)
            {
                token.ThrowIfCancellationRequested();
                if(Take(1)==0){data[cursor++]=(byte)Take(8);continue;}
                int distance=Take(7)+1,length=Take(4)+2;
                Check(distance<=cursor && length<=size-cursor);
                for(int j=0;j<length;j++,cursor++)data[cursor]=data[cursor-distance];
            }
        }
        return data;

        int Take(int count)
        {
            Check((long)at*8+cursorBits+count<=(long)source.Length*8);
            int value=0;
            for(int i=0;i<count;i++,cursorBits++)value=(value<<1)|((source[at+(cursorBits>>3)]>>(cursorBits&7))&1);
            return value;
        }
    }
}
