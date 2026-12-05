using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record DacProfile(string Title,string? NativeTitle,uint KeyA,uint KeyB);
    private sealed record DacResource(string Name,long Offset,long Length);
    private sealed record MarbleResource(string Name,long Offset,long Length,bool Script);
    private sealed record PinkyChunk(long Start,int Stored,int Expanded,byte Type,byte Mode);
    private sealed record MnpResource(long Start,long Stored,int Expanded,int Header,int Flags);

    private static readonly Lazy<DacProfile[]> DacProfiles=new(()=>
        ReadLegacyProfile<DacProfile[]>("BlueBox.DacProfiles"));
    private static readonly Lazy<byte[][]> MarbleKeys=new(()=>
        ReadLegacyProfile<string[]>("BlueBox.MarbleKeys").Select(key=>Japanese.GetBytes(key)).ToArray());

    private static T ReadLegacyProfile<T>(string name)
    {
        using var input=typeof(LegacyArchives).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException("封包方案数据缺失");
        return JsonSerializer.Deserialize<T>(input)??throw new InvalidDataException("封包方案数据无效");
    }

    private static void ReadDacIndex(DirectoryReader reader)
    {
        var header=reader.Read(8,8);
        int previous=header[7];
        for(int i=0;i<header.Length;i++)header[i]^=unchecked((byte)(i-8));
        long start=U32(header);
        Check(start>20 && start<reader.Length && start-16<=32*1024*1024);
        var index=reader.Read(16,(int)start-16);
        for(int i=0;i<index.Length;i++)
        {
            if((i&65535)==0)reader.Cancellation.ThrowIfCancellationRequested();
            int wire=index[i];
            index[i]^=unchecked((byte)(16+i+previous));
            previous=wire;
        }

        int count=Count(U32(index)),records=4+4*count;
        Check(records<=index.Length-13);
        var entries=new List<DacResource>();
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            long at=records+(long)U32(index.AsSpan(4+4*i));
            Check(at<=index.Length-13);
            var row=index.AsSpan((int)at);
            if(row[12]==0)continue;
            string name=CString(row[12..],true);
            if(name.EndsWith('z'))name=name[..^1];
            long begin=start+U32(row),size=U32(row[4..]);
            Check(size>0 && begin<=reader.Length-size);
            entries.Add(new(CatalogArchives.SafeName(name),begin,size));
        }
        Check(entries.Count>0);

        var probes=entries.Where(e=>IsDacProbe(e.Name,e.Length)).Take(6).ToArray();
        var samples=probes.Select(e=>reader.Read(e.Offset,(int)Math.Min(e.Length,33))).ToArray();
        DacProfile? chosen=null;
        if(probes.Length!=0)
        {
            var passed=new List<DacProfile>();
            foreach(var profile in DacProfiles.Value)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                int verified=0;
                for(int i=0;i<probes.Length;i++)
                {
                    var sample=samples[i].ToArray();
                    var member=probes[i];
                    RestoreDac(sample,member.Name,(uint)member.Length,profile.KeyA,profile.KeyB,reader.Cancellation);
                    if(DacPayloadMatches(sample,member.Name,member.Length))verified++;
                }
                if(verified>=Math.Min(2,probes.Length))passed.Add(profile);
            }
            if(passed.Count==1)chosen=passed[0];
        }
        byte[]? codec=null;
        if(chosen!=null)
        {
            codec=new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(codec,chosen.KeyA);
            BinaryPrimitives.WriteUInt32LittleEndian(codec.AsSpan(4),chosen.KeyB);
        }
        foreach(var e in entries)
            reader.Add(e.Name,e.Offset,e.Length,codec==null?Storage.Unsupported:Storage.DacPayload,mask:codec);
    }

    private static bool IsDacProbe(string name,long size)
    {
        string ext=Path.GetExtension(name).ToLowerInvariant();
        return size>=12 && ext is ".dgc" or ".png" or ".wav" or ".ogg" or ".bmp";
    }

    private static bool DacPayloadMatches(ReadOnlySpan<byte> bytes,string name,long length)=>Path.GetExtension(name).ToLowerInvariant() switch {
        ".dgc"=>At(bytes,"DGC\0"u8) && U16(bytes[8..])>0 && U16(bytes[10..])>0,
        ".png"=>WrappedPictures.HasPngHeader(bytes,length),
        ".wav"=>At(bytes,"RIFF"u8) && At(bytes[8..],"WAVE"u8) && 8L+U32(bytes[4..])==length,
        ".ogg"=>At(bytes,"OggS\0"u8) && bytes.Length>=27 && bytes[26]>0,
        ".bmp"=>At(bytes,"BM"u8) && U32(bytes[2..])==length,
        _=>false,
    };

    private static void RestoreDac(Span<byte> data,string name,uint total,uint a,uint b,CancellationToken token)
    {
        uint hash=0;
        foreach(byte character in Japanese.GetBytes(Path.GetFileName(name)))
            hash=unchecked(hash+a+b*(total+character));
        for(int i=0;i<data.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            data[i]=unchecked((byte)((data[i]^(byte)(a+(a>>8)))-(byte)hash));
            a=unchecked(a+b);
        }
    }

    private static byte[] ExpandDac(byte[] data,Entry entry,CancellationToken token)
    {
        var key=entry.Buffer!;
        RestoreDac(data,entry.Name,(uint)entry.Length,U32(key),U32(key.AsSpan(4)),token);
        if(IsDacProbe(entry.Name,entry.Length))
            Check(DacPayloadMatches(data,entry.Name,entry.Length));
        return data;
    }

    private static void ReadMarbleIndex(DirectoryReader reader)
    {
        int count=Count(reader.Dword(0));
        uint variable=reader.Dword(4);
        var layouts=new List<(int Start,int Width)>{(4,16),(4,56)};
        if(variable is >0 and <=255)layouts.Insert(0,(8,(int)variable));
        bool scripts=reader.Stem.EndsWith("_data",StringComparison.OrdinalIgnoreCase);
        List<MarbleResource>? matched=null;
        foreach(var (start,width) in layouts)
        {
            var rows=TryMarbleTable(reader,count,start,width,scripts);
            if(rows==null)continue;
            if(matched!=null && !matched.SequenceEqual(rows))throw new InvalidDataException("MBL 的两种目录布局均有证据");
            matched=rows;
        }
        if(matched==null)throw new InvalidDataException("MBL 的文件名和条目边界未通过");
        var samples=matched.Where(e=>e.Script && e.Length is >=12 and <=256*1024).Take(4)
            .Select(e=>reader.Read(e.Offset,(int)e.Length)).ToArray();
        byte[]? key=null;
        if(samples.Length>0)
        {
            var candidates=new List<byte[]>{Array.Empty<byte>()};
            candidates.AddRange(MarbleKeys.Value);
            foreach(var choice in candidates)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                if(!samples.All(a=>MarbleText(ApplyMarble(a.ToArray(),choice,reader.Cancellation))))continue;
                if(key!=null && !key.AsSpan().SequenceEqual(choice))
                {
                    key=null;
                    break;
                }
                key=choice;
            }
        }
        foreach(var e in matched)
            reader.Add(e.Name,e.Offset,e.Length,!e.Script?Storage.Plain:key==null?Storage.Unsupported:Storage.MarbleText,
                mask:e.Script?key:null,role:e.Script?"script":"");
    }

    private static List<MarbleResource>? TryMarbleTable(DirectoryReader reader,int count,int start,int width,bool scripts)
    {
        long end=start+(long)(width+8)*count;
        if(end>=reader.Length || end-start>32*1024*1024)return null;
        var rows=new List<MarbleResource>();
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var table=reader.Read(start,(int)(end-start));
        try
        {
            for(int i=0;i<count;i++)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                var row=table.AsSpan(i*(width+8),width+8);
                var nameField=row[..width];
                int split=nameField.IndexOf((byte)0);
                if(split==0)break;
                string name=CString(nameField);
                if(split>=0 && split+1<width && nameField[split+1]!=0)
                    name=Path.ChangeExtension(name,CString(nameField[(split+1)..]));
                name=CatalogArchives.SafeName(name.ToLowerInvariant());
                long pos=U32(row[width..]),size=U32(row[(width+4)..]);
                if(!names.Add(name) || pos<end || size==0 || pos>reader.Length-size)return null;
                rows.Add(new(name,pos,size,scripts || name.EndsWith(".s",StringComparison.OrdinalIgnoreCase)));
            }
        }
        catch(Exception e) when(e is InvalidDataException or DecoderFallbackException or ArgumentException){return null;}
        return rows.Count>=Math.Min(2,count)?rows:null;
    }

    private static byte[] ApplyMarble(byte[] data,byte[] key,CancellationToken token)
    {
        for(int i=0;i<data.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            data[i]=key.Length==0?unchecked((byte)-data[i]):(byte)(data[i]^key[i%key.Length]);
        }
        return data;
    }

    private static bool MarbleText(byte[] data)
    {
        try
        {
            string text=Japanese.GetString(data);
            if(text.Any(c=>char.IsControl(c) && c is not ('\r' or '\n' or '\t')))return false;
            int references=0,lines=0;
            foreach(var line in text.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))
            {
                if(line.Length>2048)return false;
                if(line.StartsWith('*') || line.StartsWith('@') || line.StartsWith('#') ||
                    line.Length>3 && line.StartsWith('[') && line.EndsWith(']'))references++;
                if(line.Any(c=>c is >= '\u3040' and <= '\u30ff'))lines++;
            }
            return references>=2 && lines>=1;
        }
        catch(DecoderFallbackException){return false;}
    }

    private static byte[] ExpandMarble(byte[] data,Entry e,CancellationToken token)
    {
        var contents=ApplyMarble(data,e.Buffer!,token);
        Check(MarbleText(contents));
        return contents;
    }

    private static bool PinkyStamp(ReadOnlySpan<byte> bytes)=>bytes.Length>=8 &&
        (At(bytes,"PCRS"u8) || At(bytes,"PLIB"u8)) && U32(bytes[4..])==~U32(bytes);

    private static void ReadPinkyPackage(DirectoryReader r)
    {
        Check(PinkyStamp(r.Read(0,8)));
        int count=Count(r.Dword(48));
        long index=r.Dword(52);
        Check(index>=56);
        var rows=r.Read(index,10*count+4);
        var segments=new PinkyChunk[count];
        for(int i=0;i<count;i++)
        {
            r.Cancellation.ThrowIfCancellationRequested();
            var row=rows.AsSpan(10*i,14);
            long pos=U32(row),end=U32(row[10..]);
            Check(pos>=56 && end>=pos && end<=r.Length && (end<=index || pos>=index+rows.Length));
            int raw=checked((int)U32(row[4..]));
            Check(end-pos<=int.MaxValue);
            segments[i]=new(pos,(int)(end-pos),raw,row[8],row[9]);
        }
        for(int i=0;i<segments.Length;)
        {
            r.Cancellation.ThrowIfCancellationRequested();
            var item=segments[i];
            string name=$"{r.Stem}#{i:D5}";
            bool invalidWave=false;
            if(item.Type==60 && FirstPinkyBytes(r,item) is {} prefix && At(prefix,"RIFF"u8))
            {
                long end=U32(prefix.AsSpan(4))+8L,bytes=0,expanded=0;
                var group=new List<PinkyChunk>();
                for(int j=i;j<segments.Length && segments[j].Type==60 && expanded<end;j++)
                {
                    var next=segments[j];
                    group.Add(next);
                    bytes+=next.Stored;
                    expanded+=next.Expanded;
                }
                if(expanded==end && expanded<=LegacyCompression.MaxOutput && group.Count>0)
                {
                    var fields=new byte[9*group.Count];
                    for(int j=0;j<group.Count;j++)
                    {
                        var next=group[j];
                        BinaryPrimitives.WriteInt32LittleEndian(fields.AsSpan(9*j),next.Stored);
                        BinaryPrimitives.WriteInt32LittleEndian(fields.AsSpan(9*j+4),next.Expanded);
                        fields[9*j+8]=next.Mode;
                    }
                    r.Add(name+".wav",item.Start,bytes,Storage.PinkyWave,(int)expanded,mask:fields);
                    i+=group.Count;
                    continue;
                }
                invalidWave=true;
            }
            if(item.Type==62)name+=".bmp";
            var storage=item.Mode==3?Storage.Zlib:Storage.Plain;
            if(invalidWave || item.Stored==0 || item.Mode==3 && item.Expanded is <=0 or >LegacyCompression.MaxOutput)
                storage=Storage.Unsupported;
            r.Add(name,item.Start,item.Stored,storage,item.Expanded);
            i++;
        }
    }

    private static byte[]? FirstPinkyBytes(DirectoryReader r,PinkyChunk row)
    {
        try
        {
            var header=r.Read(row.Start,Math.Min(row.Stored,row.Mode==3?65536:8));
            if(row.Mode!=3)return header.Length==8?header:null;
            using var input=new MemoryStream(header,false);
            using var zip=new ZLibStream(input,CompressionMode.Decompress);
            byte[] result=new byte[8];
            zip.ReadExactly(result);
            return result;
        }
        catch(Exception e) when(e is IOException or InvalidDataException){return null;}
    }

    private static byte[] RestorePinkyWave(DirectoryReader r,Entry e,CancellationToken token)
    {
        var sections=e.Buffer!;
        int write=0;
        long read=e.Offset;
        byte[] pcm=new byte[e.Expanded];
        for(int i=0;i<sections.Length;i+=9)
        {
            token.ThrowIfCancellationRequested();
            int packed=checked((int)U32(sections.AsSpan(i))),count=checked((int)U32(sections.AsSpan(i+4)));
            var part=r.Read(read,packed,LegacyCompression.MaxOutput);
            if(sections[i+8]==3)part=LegacyCompression.Inflate(part,token,count);
            Check(part.Length==count);
            part.CopyTo(pcm,write);
            read+=packed;
            write+=count;
        }
        Check(write==pcm.Length && At(pcm.AsSpan(8),"WAVE"u8));
        return pcm;
    }

    private static readonly byte[] MnpKey=[0x77,0x2c,0x6f,0x7a,0x71,0x4f,0x25,0x74,0x6c,0x28,0x7a,0x81,0x4c,0x31,0x81,0x5b,
        0x77,0x81,0x4d,0x79,0x29,0x69,0x45,0x6b,0x79,0x7a,0x68,0x2d,0x69,0x66,0x29,0x39];

    private static void ReadMnpMma(DirectoryReader reader)
    {
        Check(reader.Dword(12)==1);
        int count=Count(reader.Dword(16));
        long index=reader.Dword(4);
        Check(index>=20);
        var layout=reader.Read(index,20*count);
        var rows=new MnpResource[count];
        var names=new string?[count];
        for(int i=0;i<count;i++)
        {
            var row=layout.AsSpan(i*20,20);
            long at=U32(row),packed=U32(row[8..]);
            Check(at>=20 && at<=reader.Length-packed && (at+packed<=index || at>=index+layout.Length));
            rows[i]=new(at,packed,checked((int)U32(row[4..])),checked((int)U32(row[12..])),checked((int)U32(row[16..])));
        }
        if(rows[0].Flags==47)
        {
            try
            {
                var list=rows[0];
                Check(list.Expanded is >0 and <=1024*1024);
                byte[] data=reader.Read(list.Start,checked((int)list.Stored));
                string text=Japanese.GetString(DecodeMnp(data,list.Expanded,list.Header,list.Flags,false,reader.Cancellation));
                using var lines=new StringReader(text);
                for(int i=0;i<count;i++)
                {
                    string? line=lines.ReadLine();
                    if(line==null)break;
                    string leaf=Path.GetFileName(line);
                    if(!string.IsNullOrWhiteSpace(leaf))names[i]=CatalogArchives.SafeName(leaf);
                }
            }
            catch(Exception e) when(e is IOException or InvalidDataException or OverflowException or DecoderFallbackException){}
        }
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row=rows[i];
            string name=names[i]??$"{reader.Stem}#{i:D5}";
            int family=row.Flags&56;
            bool image=family is 8 or 16 or 24;
            string role=family is 16 or 24?"蒙版":"";
            Storage method=(row.Flags&6)==4 || (row.Flags&6)==6 && row.Header==0?Storage.MnpPayload:Storage.Plain;
            int stride=0;
            FrameGeometry? geometry=null;
            if(image)
            {
                method=Storage.Unsupported;
                bool color=family==8;
                if(row.Header>=(color?16:8) && row.Header<=row.Stored && (row.Flags&6) is 2 or 4 or 6)
                {
                    var descriptor=reader.Read(row.Start,color?16:8);
                    int w=unchecked((int)U32(descriptor)),h=unchecked((int)U32(descriptor.AsSpan(4)));
                    int depth=color?unchecked((int)U32(descriptor.AsSpan(8)))/8:1;
                    stride=color?unchecked((int)U32(descriptor.AsSpan(12))):w;
                    if(w>0 && h>0 && depth is 1 or 3 or 4 && stride>=(long)w*depth &&
                        (long)w*h<=16*1024*1024 && (long)h*stride==row.Expanded && row.Expanded<=LegacyCompression.MaxOutput)
                    {
                        geometry=new(0,0,w,h,depth,row.Flags);
                        method=Storage.MnpFrame;
                    }
                }
            }
            if(method is Storage.MnpPayload or Storage.MnpFrame && row.Expanded is <=0 or >LegacyCompression.MaxOutput)
                method=Storage.Unsupported;
            reader.Add(name,row.Start,row.Stored,method,row.Expanded,channels:stride,bits:row.Header,mask:[
                (byte)(row.Flags&6)],frame:geometry,role:role);
        }
    }

    private static byte[] DecodeMnp(ReadOnlySpan<byte> source,int expanded,int offset,int flags,bool image,CancellationToken token)
    {
        int mode=flags&6;
        Check(expanded is >0 and <=LegacyCompression.MaxOutput && offset>=0 && offset<=source.Length);
        var packed=source[offset..];
        if(mode is 2 or 4)
        {
            Check(packed.Length>=expanded && (image || mode==4));
            byte[] raw=packed[..expanded].ToArray();
            if(mode==4)
                for(int i=0;i<raw.Length;i++)
                {
                    if((i&65535)==0)token.ThrowIfCancellationRequested();
                    int value=raw[i]^MnpKey[i&31];
                    raw[i]=(byte)((value>>3)|(value<<5));
                }
            return raw;
        }

        Check(mode==6 && packed.Length>0);
        if(packed[0]==0)
        {
            Check(packed.Length==expanded+1);
            return packed[1..].ToArray();
        }
        byte[] payload=packed.ToArray();
        if(payload[0]!=192)
            for(int i=0;i<payload.Length;i++)
            {
                if((i&65535)==0)token.ThrowIfCancellationRequested();
                payload[i]^=MnpKey[i&31];
            }
        Check(payload[0]==192);
        var unpacked=new byte[expanded];
        int read=1,dest=0;
        while(dest<unpacked.Length)
        {
            token.ThrowIfCancellationRequested();
            Check(read<payload.Length);
            int control=payload[read++];
            for(int bit=128;bit>0 && dest<unpacked.Length;bit>>=1)
            {
                Check(read<payload.Length);
                if((control&bit)==0)
                {
                    int v=payload[read++];
                    unpacked[dest++]=(byte)((v<<5)|(v>>3));
                }
                else
                {
                    Check(read<=payload.Length-2);
                    int pair=BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(read));
                    read+=2;
                    int distance=(pair>>5)+1,count=(pair&31)+3;
                    Check(distance<=dest && count<=unpacked.Length-dest);
                    for(int i=0;i<count;i++,dest++)unpacked[dest]=unpacked[dest-distance];
                }
            }
        }
        Check(read==payload.Length);
        return unpacked;
    }

    private static byte[] RestoreMnp(DirectoryReader reader,Entry row,CancellationToken token)
    {
        bool image=row.Method==Storage.MnpFrame;
        var pixels=DecodeMnp(reader.Read(row.Offset,checked((int)row.Length),LegacyCompression.MaxOutput),row.Expanded,
            row.Bits,row.Buffer![0],image,token);
        return image?LegacyPictures.EncodeMnp(row.Frame!.Width,row.Frame.Height,row.Frame.Depth,pixels,row.Channels,token):pixels;
    }
}

internal static partial class LegacyPictures
{
    internal static byte[] EncodeMnp(int w,int h,int depth,byte[] pixels,int stride,CancellationToken token) =>
        depth==1?Gray(w,h,pixels,false,token).Body:
        Raster(w,h,pixels,depth,false,false,token,stride).Body;
}
