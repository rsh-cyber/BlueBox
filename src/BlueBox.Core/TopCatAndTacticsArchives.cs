using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly Lazy<int[]> TcdKeys=new(()=>ReadLegacyProfile<int[]>("BlueBox.TopCatKeys"));
    private static readonly Lazy<TacticsProfile[]> TacticsProfiles=new(()=>ReadLegacyProfile<TacticsProfile[]>("BlueBox.TacticsProfiles"));
    private sealed record TacticsProfile(string Password,bool Custom);
    private sealed record TacticsMember(string Name,long Offset,long Size,int Expanded);

    private static bool TopCatStamp(ReadOnlySpan<byte> data)=>At(data,"TCD2"u8) || At(data,"TCD3"u8);

    private static void ReadTopCat(DirectoryReader r)
    {
        bool fixedNames=r.Byte(3)==51;
        int sections=fixedNames?5:4,total=Count(r.Dword(4)),minimum=8+sections*32;
        var groups=r.Read(8,32*sections);
        string[] suffix=[".TCT",".TSF",".SPD",".OGG",".WAV"];
        for(int i=0;i<sections;i++)
        {
            var section=groups.AsSpan(32*i,32);
            if(fixedNames?U32(section[4..])==0:U32(section)==0)continue;
            int dirs=Count(U32(section[8..])),files=Count(U32(section[(fixedNames?16:4)..]));
            int dirWidth=checked((int)U32(section[(fixedNames?12:16)..]));
            int fileWidth=checked((int)U32(section[20..]));
            long at=U32(section[(fixedNames?4:12)..]);
            Check(at>=minimum && dirWidth>0 && fileWidth>0 && files<=total-r.Rows.Count && dirs<=files);
            long dirNames=fixedNames?(long)dirWidth*dirs:dirWidth;
            long fileNames=fixedNames?(long)fileWidth*files:fileWidth;
            long length=dirNames+16L*dirs+fileNames+4L*(files+1);
            Check(length<=32*1024*1024);
            var index=r.Read(at,(int)length);
            var paths=index.AsSpan(0,(int)dirNames);
            var descriptors=index.AsSpan((int)dirNames,16*dirs);
            var names=index.AsSpan((int)dirNames+16*dirs,(int)fileNames);
            var offsets=index.AsSpan((int)(length-4L*(files+1)));
            byte key=paths[dirWidth-1];
            if(key!=0)
            {
                for(int j=0;j<paths.Length;j++)paths[j]-=key;
                for(int j=0;j<names.Length;j++)names[j]-=key;
            }

            bool[] used=new bool[files];
            int textAt=0;
            for(int j=0;j<dirs;j++)
            {
                r.Cancellation.ThrowIfCancellationRequested();
                string folder=TcdName(paths,ref textAt,fixedNames?dirWidth:0);
                var d=descriptors[(j*16)..];
                int n=Count(U32(d)),nameAt=checked((int)U32(d[4..])),first=checked((int)U32(d[8..]));
                Check(first<=files-n);
                for(int k=0;k<n;k++)
                {
                    string name=TcdName(names,ref nameAt,fixedNames?fileWidth:0);
                    name=Path.ChangeExtension(Path.Combine(folder,name),suffix[i]);
                    int slot=first+k;
                    long start=U32(offsets[(slot*4)..]),end=U32(offsets[(slot*4+4)..]);
                    Check(!used[slot] && start>=minimum && end>start && end<=r.Length && (end<=at || start>=at+length));
                    used[slot]=true;
                    Storage mode=i switch {0 or 1=>Storage.TopCatScript,2=>Storage.TopCatImage,3=>Storage.TopCatOgg,_=>Storage.Plain};
                    r.Add(name,start,end-start,mode,bits:slot);
                }
            }
            Check(used.All(x=>x));
        }
        Check(r.Rows.Count==total);
    }

    private static string TcdName(ReadOnlySpan<byte> names,ref int index,int pitch)
    {
        Check(index>=0 && index<names.Length && pitch<=names.Length-index);
        string value;
        if(pitch==0)
        {
            int size=names[index..].IndexOf((byte)0);
            Check(size>0);
            value=CString(names.Slice(index,size));
            index+=size+1;
        }
        else
        {
            value=CString(names.Slice(index,pitch),true);
            index+=pitch;
        }
        return value;
    }

    internal static byte[] ExpandTopCatLz(ReadOnlySpan<byte> packed,int expanded,CancellationToken token)
    {
        var input=new SasCursor(packed);
        var output=new byte[expanded];
        int at=0;
        while(at<expanded)
        {
            token.ThrowIfCancellationRequested();
            int flags=input.Byte();
            for(int bit=1;bit<256 && at<expanded;bit<<=1)
            {
                if((flags&bit)!=0)output[at++]=(byte)input.Byte();
                else
                {
                    int pair=input.Word(),distance=pair>>4,count=Math.Min(3+(pair&15),expanded-at);
                    Check(distance>0 && distance<=at);
                    for(int n=0;n<count;n++,at++)output[at]=output[at-distance];
                }
            }
        }
        return output;
    }

    private static byte[] RestoreTopCat(byte[] data,Entry e,CancellationToken token)
    {
        switch(e.Method)
        {
        case Storage.TopCatScript:
            Check(data.Length>4);
            int expanded=OutputLength(U32(data));
            var text=ExpandTopCatLz(data.AsSpan(4),expanded,token);
            for(int i=0;i<text.Length;i++)
            {
                if((i&65535)==0)token.ThrowIfCancellationRequested();
                int v=text[i];
                text[i]=(byte)((v>>1)|(v<<7));
            }
            return text;
        case Storage.TopCatOgg:
            var pages=data.AsSpan();
            while(!pages.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                Check(pages.Length>=27 && At(pages,"OggS\0"u8) && pages[5]<=7 && 27+pages[26]<=pages.Length);
                int count=27+pages[26];
                foreach(int n in pages.Slice(27,pages[26]))count+=n;
                Check(count<=pages.Length);
                MappedOggRepair.RefreshChecksum(pages[..count]);
                pages=pages[count..];
            }
            return data;
        default:
            return RestoreTopCatImage(data,e.Bits);
        }
    }

    private static byte[] RestoreTopCatImage(byte[] data,int slot)
    {
        if(LegacyPictures.SpdHeader(data,out _,out _,out _,out _))return data;
        Check(data.Length>=20);
        byte[] head=data.AsSpan(0,20).ToArray();
        int key=(data[16]+data[18])&255;
        for(int i=0;i<4;i++)head[i]-=(byte)key;
        if(LegacyPictures.SpdHeader(head,out _,out _,out _,out _))
        {
            head.CopyTo(data,0);
            return data;
        }

        foreach(int value in TcdKeys.Value)
        {
            if(unchecked(U32(data)+(uint)(value*(slot+3)))!=0x43445053)continue;
            for(int i=0;i<5;i++)
            {
                uint current=U32(data.AsSpan(4*i));
                BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(4*i),unchecked(current+(uint)(value*(slot+3+i))));
            }
            if(LegacyPictures.SpdHeader(head,out _,out _,out _,out _))
            {
                head.CopyTo(data,0);
                return data;
            }
        }
        throw new InvalidDataException("SPD 的图像字段和还原方案未能核对");
    }

    private static void ReadTactics(DirectoryReader r,bool sequential)
    {
        if(sequential)
        {
            ReadTacticsSequence(r);
            return;
        }
        var h=r.Read(16,16);
        int packed=OutputLength(U32(h)),expanded=OutputLength(U32(h.AsSpan(4))),count=Count(U32(h.AsSpan(8)));
        Check(packed<=32*1024*1024 && expanded<=32*1024*1024 && 32L+packed<r.Length);
        var wire=r.Read(32,packed);
        long data=32L+packed;
        var candidates=new List<(TacticsMember[] Entries,byte[]? Key)>();
        foreach(bool negate in new[]{false,true})
        {
            try
            {
                if(negate)
                    for(int k=0;k<wire.Length;k++)wire[k]^=255;
                var directory=LegacyCompression.Lzss(wire,r.Cancellation,expanded);
                if(!negate)
                {
                    for(int i=0;i<directory.Length;i++)directory[i]=unchecked((byte)(~directory[i]-5));
                    var entries=ReadTacticsTable(r,directory,count,data,0);
                    if(entries!=null)candidates.Add((entries,null));
                }
                else
                {
                    int keyLength=directory.AsSpan().IndexOf((byte)0);
                    Check(keyLength is >0 and <=4096);
                    byte[] key=directory[..keyLength];
                    foreach(int width in new[]{24,16})
                    {
                        var entries=ReadTacticsTable(r,directory,count,data,width);
                        if(entries!=null)candidates.Add((entries,key));
                    }
                }
            }
            catch(Exception e) when(e is InvalidDataException or OverflowException or System.Text.DecoderFallbackException){}
        }
        Check(candidates.Count==1);
        foreach(var item in candidates[0].Entries)
        {
            byte[]? key=candidates[0].Key;
            var codec=key==null && item.Expanded==0?Storage.Plain:Storage.TacticsPayload;
            r.Add(item.Name,item.Offset,item.Size,codec,item.Expanded,mask:key);
        }
    }

    private static TacticsMember[]? ReadTacticsTable(DirectoryReader r,byte[] table,int count,long data,int width)
    {
        int first=table.AsSpan().IndexOf((byte)0);
        if(first<=0 || first>=table.Length-1 || width==0 && data+16L*count>=r.Length)return null;
        var entries=new TacticsMember[count];
        var unique=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int at=first+1;
        byte[]? fixedRows=width==0?r.Read(data,16*count):null;
        try
        {
            for(int i=0;i<count;i++)
            {
                r.Cancellation.ThrowIfCancellationRequested();
                int length=0;
                ReadOnlySpan<byte> row;
                if(width==0)
                {
                    row=fixedRows!.AsSpan(i*16,16);
                    length=table.AsSpan(at).IndexOf((byte)0);
                    if(length<0)length=table.Length-at;
                }
                else
                {
                    if(at>table.Length-width)return null;
                    row=table.AsSpan(at);
                    length=checked((int)U32(row[12..]));
                    at+=width;
                }
                if(length is <=0 or >256 || length>table.Length-at)return null;
                string name=CatalogArchives.SafeName(CString(table.AsSpan(at,length)));
                long begin=U32(row)+(width==0?0L:data);
                long stored=U32(row[4..]);
                int expanded=checked((int)U32(row[8..]));
                if(!unique.Add(name) || stored<=0 || begin<(width==0?data+16L*count:data) ||
                    begin>r.Length-stored || expanded>LegacyCompression.MaxOutput)return null;
                entries[i]=new(name,begin,stored,expanded);
                at+=length;
                if(width==0 && at<table.Length)at++;
            }
        }
        catch(Exception e) when(e is InvalidDataException or OverflowException or System.Text.DecoderFallbackException){return null;}
        return table.AsSpan(at).IndexOfAnyExcept((byte)0)<0?entries:null;
    }

    private static void ReadTacticsSequence(DirectoryReader r)
    {
        long pos=16;
        var list=new List<TacticsMember>();
        while(pos<r.Length)
        {
            var h=r.Read(pos,20);
            long size=U32(h);
            uint raw=U32(h.AsSpan(4)),length=U32(h.AsSpan(8));
            if(length==0)
            {
                Check(h.All(v=>v==0) && pos+20==r.Length);
                break;
            }
            Check(length<=256 && size>0 && raw<=LegacyCompression.MaxOutput && list.Count<200000);
            string name=CatalogArchives.SafeName(CString(r.Read(pos+20,(int)length)));
            pos+=20+length;
            Check(pos<=r.Length-size);
            list.Add(new(name,pos,size,(int)raw));
            pos+=size;
        }
        Check(list.Count>0);

        var probes=list.Where(e=>e.Size<=512*1024 && e.Expanded<=512*1024 &&
            IsDacProbe(e.Name,e.Expanded==0?e.Size:e.Expanded)).Take(5).ToArray();
        var stored=probes.Select(e=>r.Read(e.Offset,(int)e.Size)).ToArray();
        var matches=new List<(byte[] Key,bool Custom)>();
        if(probes.Length>0)
            foreach(var scheme in TacticsProfiles.Value)
            {
                r.Cancellation.ThrowIfCancellationRequested();
                byte[] key=Japanese.GetBytes(scheme.Password);
                if(key.Length==0)continue;
                int hits=0;
                for(int i=0;i<probes.Length;i++)
                {
                    try
                    {
                        var p=probes[i];
                        byte[] view=RestoreTactics(stored[i].ToArray(),p.Expanded,key,scheme.Custom,r.Cancellation);
                        if(DacPayloadMatches(view,p.Name,view.Length))hits++;
                    }
                    catch(Exception ex) when(ex is InvalidDataException or OverflowException){}
                }
                if(hits>=Math.Min(2,probes.Length) &&
                    !matches.Any(m=>m.Custom==scheme.Custom && m.Key.AsSpan().SequenceEqual(key)))
                    matches.Add((key,scheme.Custom));
            }
        bool single=matches.Count==1;
        foreach(var item in list)
        {
            byte[]? key=single?matches[0].Key:null;
            r.Add(item.Name,item.Offset,item.Size,single?Storage.TacticsPayload:Storage.Unsupported,
                item.Expanded,bits:single && matches[0].Custom?1:0,mask:key);
        }
    }

    private static byte[] RestoreTactics(byte[] wire,int expanded,byte[]? key,bool custom,CancellationToken token)
    {
        if(key!=null)
            for(int i=0;i<wire.Length;i++)
            {
                if((i&65535)==0)token.ThrowIfCancellationRequested();
                wire[i]^=key[i%key.Length];
            }
        if(expanded==0)return wire;
        return custom?ExpandTacticsBlocks(wire,expanded,token):LegacyCompression.Lzss(wire,token,expanded);
    }

    private static byte[] ExpandTacticsBlocks(byte[] wire,int size,CancellationToken token)
    {
        var input=new SasCursor(wire);
        uint length=0;
        for(int bit=0;;bit+=7)
        {
            Check(bit<=28);
            uint value=(uint)input.Byte();
            length|=(value&127)<<bit;
            if(value<=127)break;
        }
        Check(length==size);
        var output=new byte[size];
        for(int at=0;at<size;)
        {
            token.ThrowIfCancellationRequested();
            int command=input.Byte(),operation=command&3;
            if(operation==0)
            {
                int n=1+(command>>2);
                if(n>60)
                {
                    uint wide=0;
                    for(int i=0;i<n-60;i++)wide|=(uint)input.Byte()<<(8*i);
                    Check(wide<int.MaxValue);
                    n=(int)wide+1;
                }
                Check(n<=size-at);
                input.Bytes(n).CopyTo(output.AsSpan(at));
                at+=n;
            }
            else
            {
                int n=operation==1?4+((command>>2)&7):1+(command>>2);
                uint distance=operation switch {
                    1=>(uint)(((command&224)<<3)|input.Byte()),2=>(uint)input.Word(),_=>input.Dword()
                };
                Check(distance>0 && distance<=at && n<=size-at);
                for(int i=0;i<n;i++,at++)output[at]=output[at-(int)distance];
            }
        }
        Check(input.Remaining==0);
        return output;
    }
}
