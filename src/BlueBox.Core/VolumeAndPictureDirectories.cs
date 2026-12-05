namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void LoadLegacyResourceDirectory(DirectoryReader reader,string tag)
    {
        switch(tag)
        {
            case "DAT/electr": ElectriciteitDirectory(reader);break;
            case "DAT/SGS": SognaDirectory(reader);break;
            case "CG/PARSLEY/2": ParsleyPictures(reader);break;
            case "YK/RUNE": RuneDirectory(reader);break;
            case "RLZ": DiceDirectory(reader);break;
            case "PAC/EMIC": EmicDirectory(reader);break;
            case "MPK/HG": TakoDirectory(reader);break;
            case "BND/NMI": PonytailDirectory(reader);break;
            case "DAT/MPF2": ApricotVolumes(reader);break;
            case "SQZ": MusicaFrames(reader);break;
            case "IPQ": TechnoBrainFrames(reader);break;
            case "TAN/DO": DoPaletteFrames(reader);break;
            case "S25/RIO": RioArchiveFrames(reader);break;
            case "CGD/SPIEL/FRAMES": SpielDirectory(reader);break;
            case "MGR/FRAMES": PropellerBitmapBundle(reader);break;
            default: ReadSecondaryDirectory(reader,tag);break;
        }
    }

    private static void ElectriciteitDirectory(DirectoryReader reader)
    {
        int count=Count(reader.Dword(0));
        long end=4+44L*count;
        Check(end<reader.Length);
        bool pictures=reader.Stem.StartsWith("b",StringComparison.OrdinalIgnoreCase);
        for(long at=4;at<end;at+=44)
        {
            var row=reader.Read(at,44);
            string name=CString(row.AsSpan(0,16));
            Check(name.IndexOfAny(['/', '\\'])<0);
            long pos=U32(row.AsSpan(36)),length=U32(row.AsSpan(40));
            Check(pos>=end && pos<=reader.Length-length);
            bool marker=pictures && length>=54 && reader.Word(pos)==0xb2bd &&
                reader.Dword(pos+2)==length && reader.Dword(pos+14)==40;
            reader.Add(name,pos,length,marker?Storage.BmMarker:Storage.Plain);
        }
    }

    private static void SognaDirectory(DirectoryReader reader)
    {
        int count=Count(reader.Dword(12));
        long end=16+32L*count;
        Check(end<reader.Length);
        for(long at=16;at<end;at+=32)
        {
            byte[] row=reader.Read(at,32);
            long pos=U32(row.AsSpan(28)),size=U32(row.AsSpan(20));
            Check(pos>=end);
            bool packed=row[19]!=0;
            reader.Add(CString(row.AsSpan(0,16)),pos,size,packed?Storage.SgsDistance:Storage.Plain,
                packed?OutputLength(U32(row.AsSpan(24))):0);
        }
    }

    private static void ParsleyPictures(DirectoryReader reader)
    {
        const int begin=0x6000;
        Check(reader.Length>begin);
        for(long p=0;p<begin;p+=48)
        {
            var row=reader.Read(p,48);
            if(row[0]==0)break;
            string name=CString(row.AsSpan(0,32));
            var frame=new FrameGeometry(0,0,Signed(U32(row.AsSpan(36))),Signed(U32(row.AsSpan(40))),1);
            Check(frame.Width is >0 and <=8192 && frame.Height is >0 and <=8192 && (long)frame.Width*frame.Height<=0x1000000);
            long start=begin+(long)U32(row.AsSpan(32)),size=U32(row.AsSpan(44));
            Check(size>0);
            reader.Add(name,start,size,Storage.ParsleyBitmap,frame:frame);
        }
    }

    private static void RuneDirectory(DirectoryReader reader)
    {
        Check(reader.Length>24 && reader.Dword(0)==0 && reader.Dword(4)==0 && reader.Dword(8)==0);
        int count=Count(reader.Dword(20)),key=unchecked((int)reader.Dword(16));
        long end=24+12L*count;
        Check(end<reader.Length);
        var entries=new Dictionary<int,(long Offset,long Length)>();
        for(long at=24;at<end;at+=12)
        {
            var row=reader.Read(at,12);
            int id=unchecked((int)U32(row));
            long pos=U32(row.AsSpan(4)),length=U32(row.AsSpan(8));
            Check(pos>=end && pos<=reader.Length-length && entries.TryAdd(id,(pos,length)));
        }
        Check(entries.TryGetValue(0,out var nameEntry));
        Check(nameEntry.Length>4);
        byte[] names=reader.Read(nameEntry.Offset,checked((int)nameEntry.Length));
        if(key!=0)RotateRune(names,key,reader.Cancellation);
        var labels=new Dictionary<int,string>();
        for(int at=0;at<names.Length;)
        {
            Check(at<=names.Length-5);
            int id=unchecked((int)U32(names.AsSpan(at)));
            at+=4;
            int terminator=names.AsSpan(at).IndexOf((byte)0);
            Check(terminator>=0);
            if(terminator!=0)
            {
                Check(entries.ContainsKey(id) && !labels.ContainsKey(id));
                labels.Add(id,CString(names.AsSpan(at,terminator)));
            }
            at+=terminator+1;
        }
        foreach(var entry in entries)
            if(labels.TryGetValue(entry.Key,out var name))
                reader.Add(name,entry.Value.Offset,entry.Value.Length,key==0?Storage.Plain:Storage.YkRotate,key);
    }

    private static void DiceDirectory(DirectoryReader reader)
    {
        int count=Count(reader.Dword(4));
        long begin=16+52L*count;
        Check(begin<reader.Length);
        for(long at=16;at<begin;at+=52)
        {
            var row=reader.Read(at,52);
            long offset=begin+U32(row.AsSpan(44));
            bool packed=U32(row.AsSpan(40))!=0;
            reader.Add(CString(row.AsSpan(0,32)),offset,U32(row.AsSpan(32)),
                packed?Storage.DiceLz:Storage.Plain,packed?OutputLength(U32(row.AsSpan(36))):0);
        }
    }

    private static void EmicDirectory(DirectoryReader reader)
    {
        uint flags=reader.Dword(4),countValue=reader.Dword(40);
        bool first=flags<=1 && countValue is >0 and <=200000;
        if(!first)
        {
            countValue=flags;
            flags=reader.Dword(8);
        }
        int count=Count(countValue);
        Check(flags<=1 && 44L+13L*count<reader.Length);
        byte[]? mask=null;
        if(flags==1)
        {
            mask=reader.Read(first?8:12,32);
            byte bias=first?(byte)0xaa:(byte)0xab;
            for(int i=0;i<mask.Length;i++)mask[i]^=bias;
        }
        long position=44,firstPayload=reader.Length;
        for(int i=0;i<count;i++)
        {
            int length=checked((int)U32(Field(4)));
            Check(length is >0 and <=264);
            var record=Field(length+8);
            string name=CString(record.AsSpan(0,length));
            long size=U32(record.AsSpan(length)),offset=U32(record.AsSpan(length+4));
            Check(offset>=44);
            reader.Add(name,offset,size,mask==null?Storage.Plain:Storage.RepeatingMask,key:(byte)(offset%32),mask:mask);
            firstPayload=Math.Min(firstPayload,offset);
        }
        Check(position<=firstPayload);

        byte[] Field(int n)
        {
            Check(position<=firstPayload-n);
            var data=reader.Read(position,n);
            if(mask!=null)MaskArchiveBytes(data,mask,(int)(position%32),reader.Cancellation);
            position+=n;
            return data;
        }
    }

    private static void TakoDirectory(DirectoryReader reader)
    {
        Check(!reader.FileName.Equals("00.mpk",StringComparison.OrdinalIgnoreCase));
        int kind=reader.Byte(3);
        Check(kind is 'P' or 'W');
        bool sized=kind=='W';
        int count=Count(reader.Dword(4)),record=sized?8:4;
        long end=8+record*(long)count;
        Check(end<reader.Length);
        List<string>? names=null;
        string path=Path.Combine(Path.GetDirectoryName(reader.PathName)!,"00.mpk");
        if(File.Exists(path))
        {
            byte[] wires=Sidecar(reader,"00.mpk");
            for(int i=0;i<wires.Length;i++)wires[i]^=10;
            using var list=new StringReader(Japanese.GetString(wires));
            names=[];
            for(int i=0;i<count;i++)
            {
                var line=list.ReadLine();
                Check(!string.IsNullOrWhiteSpace(line));
                names.Add(line!);
            }
        }
        for(int i=0;i<count;i++)
        {
            long at=8+(long)record*i;
            long offset=reader.Dword(at);
            long length=sized?reader.Dword(at+4):(i==count-1?reader.Length:reader.Dword(at+4))-offset;
            Check(offset>=end && length>0 && offset<=reader.Length-length);
            string name=names?[i]??AssetOrdinal(reader.Stem,i,4);
            bool missing=length>=52 && reader.Dword(offset)==length+2 && reader.Dword(offset+12)==40;
            reader.Add(name,offset,length,missing?Storage.MissingBm:Storage.Plain);
        }
    }

    private static void PonytailDirectory(DirectoryReader reader)
    {
        int count=Count((short)reader.Word(13));
        long at=reader.Dword(15),end=at+24L*count;
        Check(at>=19 && end<=reader.Length);
        for(;at<end;at+=24)
        {
            var row=reader.Read(at,24);
            string name=CString(row.AsSpan(0,8)).Trim()+'.'+CString(row.AsSpan(8,3));
            long size=U32(row.AsSpan(12)),offset=U32(row.AsSpan(20));
            Check(offset>=19 && offset<=reader.Length-size && (offset+size<=end-24L*count || offset>=end));
            if(name.EndsWith('Z') && AssetKinds.Classify(name).Kind!="image" && size>=9 && At(reader.Read(offset,4),"lz1_"u8))
            {
                char suffix=(char)reader.Byte(offset+4);
                Check(char.IsAsciiLetterOrDigit(suffix));
                name=name[..^1]+char.ToUpperInvariant(suffix);
                reader.Add(name,offset+9,size-9,Storage.PonytailLz,OutputLength(reader.Dword(offset+5)));
            }
            else reader.Add(name,offset,size);
        }
    }

    private static void MusicaFrames(DirectoryReader reader)
    {
        var frame=new FrameGeometry(0,0,Signed(reader.Dword(8)),Signed(reader.Dword(12)),4);
        Check((long)frame.Width*frame.Height is >0 and <=0x1000000 && frame.Width>0 && frame.Height>0);
        long legacyCount=reader.Dword(4),pairedCount=2L*reader.Dword(16);
        var directories=new[] {legacyCount,pairedCount}.Distinct().Select(ReadIndex).OfType<(long Offset,long Length)[]>().ToArray();
        var chosen=directories.Length==1?directories[0]:
            directories.SingleOrDefault(rows=>rows.Min(r=>r.Offset)==20+8L*rows.Length);
        Check(chosen!=null);
        for(int i=0;i<chosen!.Length;i++)
        {
            var row=chosen[i];
            reader.Add(AssetOrdinal(reader.Stem,i,4),row.Offset,row.Length,Storage.MusicaFrame,frame:frame);
        }

        (long Offset,long Length)[]? ReadIndex(long count)
        {
            long end=20+8L*count;
            if(count is <=0 or >200000 || end>=reader.Length)return null;
            var rows=new (long Offset,long Length)[(int)count];
            for(int i=0;i<rows.Length;i++)
            {
                byte[] record=reader.Read(20+8L*i,8);
                long offset=U32(record),length=U32(record.AsSpan(4));
                if(offset<end || length<6 || offset>reader.Length-length)return null;
                byte[] header=reader.Read(offset,2);
                if((header[0]&15)!=8 || (header[0]*256+header[1])%31!=0 || (header[1]&0x20)!=0)return null;
                rows[i]=(offset,length);
            }
            return rows;
        }
    }
}
