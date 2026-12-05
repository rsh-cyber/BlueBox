using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadCompoundContainer(DirectoryReader r,string tag)
    {
        switch(tag)
        {
            case "ARC/AR":PalmTree(r);break;
            case "ARC/ARI":KaguyaAri(r);break;
            case "ARC/LINK":KaguyaLink(r);break;
            case "GAF/ORIGIN":OriginGaf(r);break;
            case "C24/FRAMES":case "C25/FRAMES":FosterDirectory(r,tag=="C25/FRAMES");break;
            case "PACK/FACTOR":FactorArchive(r);break;
            case "PAK/NEKOPUNCH":Nekopunch(r);break;
            case "EPK":TamaVolumes(r);break;
            default:ReadSizedGameArchive(r,tag);break;
        }
    }

    private static void PalmTree(DirectoryReader r)
    {
        int length=(int)Math.Min(r.Length,65557);
        long tail=r.Length-length;
        byte[] footer=r.Read(tail,length);
        int eocd=length-22;
        while(eocd>=0 && (!At(footer.AsSpan(eocd),"AR\x05\x06"u8) ||
            U16(footer.AsSpan(eocd+20))!=length-eocd-22))eocd--;
        Check(eocd>=0);
        var end=footer.AsSpan(eocd);
        int count=Count(U16(end[10..]));
        long pos=U32(end[16..]),bound=tail+eocd;
        Check(U16(end[4..])==0 && U16(end[6..])==0 && U16(end[8..])==count && count<65535 &&
            pos>=30 && pos+U32(end[12..])==bound);
        long localBound=pos;
        Encoding utf8=new UTF8Encoding(false,true);
        for(int i=0;i<count;i++)
        {
            byte[] row=r.Read(pos,46);
            Check(At(row,"AR\x01\x02"u8) && U16(row.AsSpan(34))==0);
            int flags=U16(row.AsSpan(8)),method=U16(row.AsSpan(10));
            long stored=U32(row.AsSpan(20)),decoded=U32(row.AsSpan(24));
            int nameSize=U16(row.AsSpan(28)),extra=U16(row.AsSpan(30)),comment=U16(row.AsSpan(32));
            long location=U32(row.AsSpan(42));
            Check(nameSize>0 && pos+46+nameSize+extra+comment<=bound && location+30<=localBound);
            var rawName=r.Read(pos+46,nameSize);
            string name=((flags&0x800)!=0?utf8:Japanese).GetString(rawName);
            pos+=46+nameSize+extra+comment;
            if(name.EndsWith('/') || name.EndsWith('\\'))continue;
            byte[] h=r.Read(location,30);
            Check(At(h,"AR\x03\x04"u8) && U16(h.AsSpan(6))==flags && U16(h.AsSpan(8))==method &&
                U16(h.AsSpan(26))==nameSize && r.Read(location+30,nameSize).AsSpan().SequenceEqual(rawName));
            long data=location+30+nameSize+U16(h.AsSpan(28));
            Check(data<=localBound-stored);
            byte[] crc=row.AsSpan(16,4).ToArray();
            bool supported=(flags&0x2041)==0 && method is 0 or 8 && decoded<=LegacyCompression.MaxOutput;
            r.Add(name,data,stored,supported?(method==0?Storage.ArStored:Storage.ArDeflate):Storage.Unsupported,
                supported?(int)decoded:0,mask:crc);
        }
        Check(pos==bound);
    }

    private static byte[] ReadPalmEntry(byte[] data,Entry e,CancellationToken token)
    {
        if(e.Method==Storage.ArDeflate)
        {
            using var input=new MemoryStream(data,false);
            using var unpacked=new DeflateStream(input,CompressionMode.Decompress);
            var plain=new byte[e.Expanded];
            for(int at=0;at<plain.Length;)
            {
                token.ThrowIfCancellationRequested();
                int n=Math.Min(65536,plain.Length-at);
                unpacked.ReadExactly(plain.AsSpan(at,n));
                at+=n;
            }
            Check(unpacked.ReadByte()==-1);
            data=plain;
        }
        Check(data.Length==e.Expanded && CatalogArchives.Crc32(data)==U32(e.Buffer!));
        return data;
    }

    private static void KaguyaAri(DirectoryReader r)
    {
        var path=CompanionPath(r.PathName,"ARC/ARI");
        if(path!=null && File.Exists(path))
        {
            try
            {
                using var side=r.OpenCompanion(path);
                Read(new DirectoryReader(side,r.Cancellation),true);
                return;
            }
            catch(Exception e) when(e is IOException or OverflowException or InvalidDataException or DecoderFallbackException)
            {
                r.Rows.Clear();
            }
        }
        Read(r,false);

        void Read(DirectoryReader directory,bool side)
        {
            long index=side?0:4,offset=4;
            while(index<directory.Length)
            {
                int length=checked((int)directory.Dword(index));
                Check(length is >0 and <=256 && index+length+10<=directory.Length);
                var header=directory.Read(index+4,length+6);
                for(int i=0;i<length;i++)header[i]^=255;
                string name=CString(header.AsSpan(0,length)).TrimStart('\\','/');
                int mode=U16(header.AsSpan(length));
                long size=U32(header.AsSpan(length+2));
                Check(mode<=2);
                offset+=length+10;
                bool packed=mode==1;
                int expanded=packed?checked((int)r.Dword(offset)):0;
                if(packed)offset+=4;
                Check(offset<=r.Length-size);
                r.Add(name,offset,size,packed?Storage.AriLzss:Storage.Plain,expanded);
                offset+=size;
                index=side?index+length+10:offset;
            }
            Check(offset==r.Length && r.Rows.Count>0);
        }
    }

    private static void KaguyaLink(DirectoryReader r)
    {
        int version=r.Byte(4)-'0';
        if(version is <3 or >6)
        {
            int count=Count(r.Dword(4));
            long end=12L+r.Dword(8),data=end+8L*count,at=12;
            Check(data<r.Length);
            for(int i=0;i<count;i++)
            {
                string n=r.CString(at,end,4096);
                at+=Japanese.GetByteCount(n)+1;
                long off=r.Dword(end+i*8L),size=r.Dword(end+4+i*8L);
                Check(off>=data && off<=r.Length-size);
                AddLink(n,off,size,0);
            }
            return;
        }
        long pos=version==3?8:version<6?10:8+r.Byte(7);
        Encoding unicode=new UnicodeEncoding(false,false,true);
        while(pos<=r.Length-4)
        {
            long size=r.Dword(pos);
            if(size==0)return;
            Check(size>=16 && pos<=r.Length-size);
            int flags=r.Word(pos+4),length=version==6?r.Word(pos+13):r.Byte(pos+13);
            int head=version==6?15:16;
            Check(length>0 && length<=1024 && head+length<=size && (version!=6 || length%2==0));
            byte[] nameField=r.Read(pos+head,length);
            string name=version==6?unicode.GetString(nameField):CString(nameField);
            long data=pos+head+length;
            AddLink(name,data,size-head-length,flags);
            pos+=size;
        }
        Check(pos==r.Length);

        void AddLink(string name,long off,long len,int flags)
        {
            if((flags&4)!=0)r.Add(name,off,len,Storage.Unsupported);
            else if((flags&3)!=0 && len>=20 && At(r.Read(off,3),"BMR"u8))
                r.Add(name,off,len,Storage.KaguyaBmr);
            else if(len>8 && r.Word(off+5)==0x4d42)
                r.Add(name,off+4,len-4,Storage.LinLzss,checked((int)r.Dword(off)));
            else
                r.Add(name,off,len);
        }
    }

    private static byte[] LinkBmr(byte[] data,CancellationToken token)
    {
        int step=data[3],final=checked((int)U32(data.AsSpan(4))),first=checked((int)U32(data.AsSpan(8)));
        int length=checked((int)U32(data.AsSpan(12)));
        Check(length>0 && length<=16*1024*1024 && first<length && final<=LegacyCompression.MaxOutput);
        byte[] indices=LegacyCompression.Huffman(data.AsSpan(20),length,token);
        Span<byte> alphabet=stackalloc byte[256];
        Span<int> table=stackalloc int[256];table.Clear();
        for(int i=0;i<256;i++)alphabet[i]=(byte)i;
        for(int i=0;i<indices.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int n=indices[i];byte symbol=alphabet[n];
            alphabet[..n].CopyTo(alphabet[1..]);
            alphabet[0]=symbol;indices[i]=symbol;table[symbol]++;
        }
        int total=0;
        for(int i=0;i<table.Length;i++)
        {
            int count=table[i];table[i]=total;total+=count;
        }
        int[] map=new int[length];
        for(int i=0;i<indices.Length;i++)map[table[indices[i]]++]=i;
        byte[] plain=new byte[length];
        int at=first;
        for(int i=0;i<plain.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            at=map[at];plain[i]=indices[at];
        }
        if(step==0){Check(final==0 || final==length);return plain;}
        Check(step<=final);
        byte[] output=new byte[final];
        int src=0;
        for(int layer=0;layer<step;layer++)
        {
            token.ThrowIfCancellationRequested();
            int dst=layer;
            int a=Next();Put(a);
            while(dst<final)
            {
                if((src&0xfff)==0)token.ThrowIfCancellationRequested();
                int b=Next();Put(b);
                if(a==b)
                {
                    int count=Next();
                    if((count&128)!=0)count=((count&127)<<8)+Next()+128;
                    for(int i=0;i<count && dst<final;i++)Put(b);
                    if(dst<final){b=Next();Put(b);}
                }
                a=b;
            }
            void Put(int b){output[dst]=(byte)b;dst+=step;}
        }
        return output;
        byte Next(){Check(src<plain.Length);return plain[src++];}
    }

    private static void OriginGaf(DirectoryReader r)
    {
        int w=checked((int)r.Dword(0)),h=checked((int)r.Dword(4)),count=Count(r.Dword(8));
        Check(w>0 && h>0 && (long)w*h<=16*1024*1024 && r.Length>12);
        byte[] runs=r.Read(12,checked((int)(r.Length-12)));
        int at=0;
        for(int i=0;i<count;i++)
        {
            int start=at,n=0;
            while(n<w*h)
            {
                if((at&0xffff)==0)r.Cancellation.ThrowIfCancellationRequested();
                Check(at<=runs.Length-2);
                n+=runs[at+1];at+=2;
            }
            Check(n==w*h);
            r.Add(FormattableString.Invariant($"{r.Stem}#{i:D4}"),12L+start,at-start,Storage.GafRaster,channels:w,bits:h);
        }
        Check(at==runs.Length);
    }

    private static byte[] RestoreGaf(byte[] data,int w,int h,CancellationToken token)
    {
        byte[] pixels=new byte[4*w*h];
        int dst=0;
        for(int i=0;i<data.Length;i+=2)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int count=data[i+1];byte gray=data[i];
            for(int j=0;j<count;j++)
            {
                pixels[dst++]=gray;pixels[dst++]=gray;pixels[dst++]=gray;pixels[dst++]=255;
            }
        }
        return PgdPng.Encode(new(){Width=w,Height=h,Bgra=pixels},token);
    }

    private static void FosterDirectory(DirectoryReader r,bool alpha)
    {
        int count=Count(r.Dword(4));
        long start=8+4L*count;
        Check(count>1 && start+16<=r.Length);
        var offsets=new List<(long Offset,int Number)>();
        for(int i=0;i<count;i++)
        {
            long pos=r.Dword(8+4L*i);
            if(pos==0)continue;
            Check(pos>=start && pos<=r.Length-16);
            offsets.Add((pos,i));
        }
        offsets.Sort((a,b)=>a.Offset.CompareTo(b.Offset));
        for(int i=0;i<offsets.Count;i++)
        {
            var (off,num)=offsets[i];
            long end=i+1<offsets.Count?offsets[i+1].Offset:r.Length;
            var dims=r.Read(off,16);
            long w=U32(dims),h=U32(dims.AsSpan(4));
            Check(end>off && w is >0 and <=0x8000 && h is >0 and <=0x8000 && w*h<=16*1024*1024 && off+16+4*h<=r.Length);
            r.Add(FormattableString.Invariant($"{r.Stem}@{num:D4}"),off,end-off,Storage.FosterFrame,key:alpha?(byte)1:(byte)0);
        }
    }

    private static void FactorArchive(DirectoryReader r)
    {
        string ext=Path.GetExtension(r.FileName);
        byte mask=ext.Equals(".res",StringComparison.OrdinalIgnoreCase)?(byte)128:(byte)0;
        for(long pos=0;pos<r.Length;)
        {
            long size=r.Dword(pos);pos+=4;
            Check(size>0 && pos<=r.Length-size);
            string name=FormattableString.Invariant($"{r.Stem}#{r.Rows.Count:D4}{ext}");
            r.Add(name,pos,size,mask==0?Storage.Plain:Storage.Xor,key:mask);
            pos+=size;
        }
    }

    private static void Nekopunch(DirectoryReader r)
    {
        int count=Count(r.Dword(4));
        uint packed=r.Dword(8);
        long end=16+76L*count;
        Check(packed<=1 && end<r.Length);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(16+i*76L,76);
            string name=CString(row.AsSpan(0,64));
            int expanded=checked((int)U32(row.AsSpan(64)));
            long size=U32(row.AsSpan(68)),pos=U32(row.AsSpan(72));
            Check(pos>=end);
            r.Add(name,pos,size,packed==0?Storage.Plain:Storage.Lzss,expanded);
        }
    }

    private static IEnumerable<string> EpkVolumes(string path,bool contiguous=true)
    {
        for(int i=1;i<=9;i++)
        {
            var part=Path.ChangeExtension(path,FormattableString.Invariant($".e{i:D2}"));
            if(File.Exists(part))yield return part;
            else if(contiguous)yield break;
        }
    }

    internal static void RegisterVolumeParts(ScanInventory scan)
    {
        var parts=scan.Findings.SelectMany(f=>f.ReaderKey switch {
            "EPK"=>EpkVolumes(f.File.Path,false),
            "DAT/MPF2"=>ApricotParts(f.File.Path,false),
            _=>[]
        }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(parts.Count==0)return;
        scan.Findings.RemoveAll(f=>parts.Contains(f.File.Path));
        var sources=parts.Select(p=>Path.GetRelativePath(scan.Selected,p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for(int i=0;i<scan.Report.ReaderTrials.Count;i++)
        {
            var trial=scan.Report.ReaderTrials[i];
            if(trial.Reason=="accepted" && sources.Contains(trial.Source))
                scan.Report.ReaderTrials[i]=trial with {Result="candidate",Reason="covered-by-volume",
                    Detail="此文件属于已确认的封包分卷",NextCheck="按照主包索引从连续分卷读取"};
        }
    }

    private static void TamaVolumes(DirectoryReader r)
    {
        int count=Count(r.Dword(24));
        long table=32+40L*count,end=r.Dword(4);
        Check(end>table && end<=r.Length);
        var volumes=new List<(string Path,long From,long End)>{(r.PathName,0,r.Length)};
        foreach(string p in EpkVolumes(r.PathName))
        {
            long from=volumes[^1].End;
            long size=new FileInfo(p).Length;
            if(size<=0)break;
            volumes.Add((p,from,checked(from+size)));
        }
        bool canRead=false;
        for(int i=0;i<count;i++)
        {
            byte[] row=r.Read(32+i*40L,40);
            long namePos=U32(row.AsSpan(8));
            long start=BinaryPrimitives.ReadInt64LittleEndian(row.AsSpan(16));
            long size=U32(row.AsSpan(24));
            Check(namePos>=table && namePos<=end-4 && start>=end);
            int n=checked((int)r.Dword(namePos));Check(n is >0 and <=4096 && namePos+4+n<=end);
            var field=r.Read(namePos+4,n);
            for(int j=0;j<n;j++)field[j]^=255;
            string name=CString(field);
            if(start>volumes[^1].End-size)
            {
                r.Add(name,0,0,Storage.EpkMissing);
                continue;
            }
            var spans=new List<SourceRegion>();
            long finish=start+size;
            foreach(var part in volumes)
            {
                long from=Math.Max(start,part.From),to=Math.Min(finish,part.End);
                if(from<to)spans.Add(new(part.Path,from-part.From,to-from));
            }
            r.Add(name,start,size,regions:spans);
            canRead=true;
        }
        Check(canRead);
    }
}
