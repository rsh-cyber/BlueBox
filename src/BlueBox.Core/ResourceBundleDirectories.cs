using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly byte[] LeafPackDefault=[0x71,0x48,0x6a,0x55,0x9f,0x13,0x58,0xf7,0xd1,0x7c,0x3e];

    private static void ReadResourceBundle(DirectoryReader reader,string key)
    {
        switch(key)
        {
            case "NEKOPACK/4": NekoPack4Directory(reader);break;
            case "BMX/TRIANGLE": BmxDirectory(reader);break;
            case "CGF": CgfDirectory(reader);break;
            case "AM/Leaf": LeafAmDirectory(reader);break;
            case "A/Leaf": LeafADirectory(reader);break;
            case "PAK/LEAF": LeafPackDirectory(reader);break;
            case "DAT/CSWARE": BlitzDirectory(reader);break;
            case "VCT": UnisonVct(reader);break;
            case "FFA/DAT": FfaSideDirectory(reader);break;
            case "PAK/Debonosu": DebonosuDirectory(reader);break;
            default:ReadAnimationArchive(reader,key);break;
        }
    }

    private static void NekoPack4Directory(DirectoryReader r)
    {
        int version=r.Byte(9);
        Check(version is 'A' or 'S');
        long pos=version=='A'?14:10;
        long last=14L+r.Dword(10)+(version=='A'?0:8);
        Check(last>pos && last<=r.Length);
        while(pos<last)
        {
            Check(pos<=last-4);
            long length=r.Dword(pos);
            pos+=4;
            if(length==0)break;
            Check(length<=256 && pos<=last-length-8);
            var label=r.Read(pos,(int)length);
            int mask=0;
            foreach(byte item in label)mask+=unchecked((sbyte)item);
            pos+=length;
            long at=r.Dword(pos)^unchecked((uint)mask),size=r.Dword(pos+4)^unchecked((uint)mask);
            Check(at>=last && size>=9 && at<=r.Length-size);
            r.Add(CString(label),at,size,Storage.NekoPack4Payload,OutputLength(r.Dword(at+size-4)));
            pos+=8;
        }
    }

    private static void BmxDirectory(DirectoryReader r)
    {
        int count=Count(r.Dword(0));
        long start=8+4L*count,left=r.Dword(4);
        Check(start==left && start<r.Length && r.Dword(start-4)==r.Length);
        bool auto=Path.GetExtension(r.FileName).ToLowerInvariant() is not (".fx" or ".gx");
        for(int i=0;i<count;i++)
        {
            long right=r.Dword(8+4L*i);
            long size=right-left;
            Check(size>0 && right<=r.Length);
            string name=AssetOrdinal(r.Stem,i,4);
            if(auto)name=r.Auto(name,left,size);
            if(size>=9 && At(r.Read(left,4),"fACE"u8))
                r.Add(name,left,size,Storage.TriangleBmx,OutputLength(r.Dword(left+4)^0x65641538u));
            else r.Add(name,left,size);
            left=right;
        }
    }

    private static void CgfDirectory(DirectoryReader r)
    {
        const uint payloadMask=0x3fffffffu;
        int count=Count(r.Dword(0));
        Check(r.Length<0x40000000 && r.Length>=36);
        uint first=r.Dword(20);
        int width=20;
        if((first&payloadMask)!=4+20L*count){first=r.Dword(32);width=32;}
        long start=4+(long)width*count;
        Check((first&payloadMask)==start && start<r.Length);
        if(count>1)
            Check(r.Dword(width-4)!=unchecked(r.Dword(2*width)-first));
        uint item=first;
        for(int i=0;i<count;i++)
        {
            long index=4L+i*width,left=item&payloadMask;
            int mode=(int)(item>>30);
            string name=CString(r.Read(index,width-4));
            item=i+1==count?(uint)r.Length:r.Dword(index+2*width-4);
            long size=(item&payloadMask)-left;
            Check(left>=start && size>0 && left<=r.Length-size);
            if(mode==1 || name.EndsWith(".iaf",StringComparison.OrdinalIgnoreCase))
            {
                r.Add(name,left,size);
                continue;
            }
            int seek=mode==2?16:0;
            Check(size>=seek+8);
            long packed=r.Dword(left+seek);
            Check(packed<=size-seek-8);
            r.Add(name,left,seek+8+packed,Storage.CgfPrefix,key:(byte)seek);
        }
    }

    private static void LeafAmDirectory(DirectoryReader r)
    {
        long size=r.Dword(4);
        Check(size>=9 && size<=r.Length-9);
        byte key=(byte)r.Byte(8);
        byte[] names=r.Read(9,checked((int)size));
        for(int i=0;i<names.Length;i++)names[i]^=key;
        long start=9+size;
        for(int pos=0;pos<names.Length;)
        {
            var row=names.AsSpan(pos);
            int nameLength=row.IndexOf((byte)0);
            Check(nameLength>0 && nameLength+9<=row.Length);
            int fields=nameLength+1;
            r.Add(CString(row[..fields],true),start+U32(row[fields..]),U32(row[(fields+4)..]));
            pos+=fields+8;
        }
    }

    private static void LeafADirectory(DirectoryReader r)
    {
        int count=Count(r.Word(2));
        long start=4+32L*count;
        Check(start<=r.Length);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(4+32L*i,32);
            string name=CString(row.AsSpan(0,23));
            long size=U32(row.AsSpan(24)),at=start+U32(row.AsSpan(28));
            byte key=row[23];
            Check(at<=r.Length-size);
            if(key==0){r.Add(name,at,size);continue;}
            Check(size>=5);
            int unpacked=OutputLength(r.Dword(at));
            bool delta=key is >=0x7f and <=0x89 && unpacked>32;
            r.Add(name,at+4,size-4,delta?Storage.LeafADelta:Storage.Lzss,unpacked,key);
        }
    }

    private static void LeafPackDirectory(DirectoryReader r)
    {
        int count=Count(r.Word(8));
        Check(count<=32767);
        long index=r.Length-24L*count;
        Check(index>=10);
        byte[] directory=r.Read(index,count*24);
        SubtractRepeating(directory,LeafPackDefault,r.Cancellation);
        for(int i=0;i<count;i++)
        {
            var row=directory.AsSpan(i*24,24);
            string name=CString(row[..8]).TrimEnd();
            int end=row[8..11].IndexOf((byte)0);
            string ext=Japanese.GetString(row.Slice(8,end<0?3:end)).TrimEnd();
            if(ext.Length>0)name=Path.ChangeExtension(name,ext);
            long at=U32(row[12..]),size=U32(row[16..]);
            Check(at>=10 && size<=index-at);
            r.Add(name,at,size,Storage.LeafPackSubtract,mask:LeafPackDefault);
        }
    }

    private static void BlitzDirectory(DirectoryReader r)
    {
        int count=Count(r.Dword(0));
        long stored=r.Dword(4);
        Check(stored>2 && stored<=r.Length-8);
        int byteCount=checked(count*32);
        var index=LegacyCompression.Inflate(r.Read(8,checked((int)stored)),r.Cancellation,byteCount);
        long start=8+stored;
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(i*32,32);
            string name=CString(row[..24]);
            long at=start+U32(row[24..]),size=U32(row[28..]);
            Check(at<=r.Length-size);
            bool wrappedBitmap=false;
            if(name.EndsWith(".bmp",StringComparison.OrdinalIgnoreCase) && size>=56)
            {
                var head=r.Read(at,54);
                long pixels=U32(head.AsSpan(10));
                if(At(head,"BM"u8) && pixels>=54 && pixels<=size-2 && U16(head.AsSpan(28)) is 24 or 32)
                {
                    int z=r.Word(at+pixels);
                    wrappedBitmap=(z&15)==8 && (((z&255)*256)+(z>>8))%31==0 && U32(head.AsSpan(30))==0;
                }
            }
            r.Add(name,at,size,wrappedBitmap?Storage.BlitzBitmap:Storage.Plain);
        }
    }

    private static void UnisonVct(DirectoryReader r)
    {
        int slots=r.Byte(0);
        Check(slots>0);
        long field=1+slots*3L;
        int count=Count(r.Dword(field));
        long index=field+4,start=index+32L*count;
        Check(start<r.Length);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(index+32L*i,32);
            string name=CString(row.AsSpan(0,20)).TrimEnd();
            int nullAt=row.AsSpan(20,3).IndexOf((byte)0);
            string ext=Japanese.GetString(row,20,nullAt<0?3:nullAt).TrimEnd();
            if(ext.Length>0)name+="."+ext;
            long offset=U32(row.AsSpan(24)),size=U32(row.AsSpan(28));
            Check(offset>=start && offset<=r.Length-size);
            bool packed=size>=17 && At(r.Read(offset,4),"LZS\0"u8);
            r.Add(name,offset,size,packed?Storage.UnisonLzs:Storage.Plain);
        }
    }

    private static void FfaSideDirectory(DirectoryReader r)
    {
        string side=Path.ChangeExtension(r.PathName,".lst");
        Check(File.Exists(side) && (File.GetAttributes(side)&FileAttributes.ReparsePoint)==0);
        using var list=new FileStream(side,FileMode.Open,FileAccess.Read,FileShare.Read);
        const int width=22;
        Check(list.Length%width==0 && list.Length/width<=65535);
        int count=Count(list.Length/width);
        byte[] row=new byte[width];
        for(int i=0;i<count;i++)
        {
            list.ReadExactly(row);
            AddFfaMember(r,CString(row.AsSpan(0,14)),U32(row.AsSpan(14)),U32(row.AsSpan(18)),r.Length);
        }
    }

    private static void AddFfaMember(DirectoryReader r,string name,long at,long size,long limit)
    {
        Check(at<=limit-size);
        if(size>8 && Path.GetExtension(name).ToLowerInvariant() is ".so4" or ".so5" &&
            r.Dword(at)==size-8 && r.Dword(at+4)>0)
        {
            r.Add(name,at+8,size-8,Storage.Lzss,OutputLength(r.Dword(at+4)));
            return;
        }
        r.Add(name,at,size);
    }

    private static void DebonosuDirectory(DirectoryReader r)
    {
        long index=r.Word(4);
        Check(index>=12 && r.Word(10)==0 && index<=r.Length-20);
        long meta=r.Dword(index),packed=r.Dword(index+16);
        int root=Count(r.Dword(index+8)),expected=OutputLength(r.Dword(index+12));
        long start=index+meta+packed;
        Check(meta>=20 && packed>0 && start<=r.Length && expected<=32*1024*1024);
        byte[] data=SmallDeflate(r.Read(index+meta,checked((int)packed)),expected,r.Cancellation);
        Check(data.Length==expected);
        int cursor=0,numberOfRecords=0;
        AddLevel("",root,0);
        Check(cursor==data.Length);

        void AddLevel(string path,int count,int depth)
        {
            const int width=52;
            Check(depth<32 && count<=200000-numberOfRecords);
            numberOfRecords+=count;
            for(int i=0;i<count;i++)
            {
                r.Cancellation.ThrowIfCancellationRequested();
                Check(cursor<=data.Length-width-2);
                var row=data.AsSpan(cursor,width);
                long offset=BinaryPrimitives.ReadInt64LittleEndian(row);
                long unpacked=BinaryPrimitives.ReadInt64LittleEndian(row[8..]);
                long size=BinaryPrimitives.ReadInt64LittleEndian(row[16..]);
                uint flags=U32(row[24..]);
                cursor+=width;
                int end=data.AsSpan(cursor).IndexOf((byte)0);
                Check(end is >0 and <=240);
                string leaf=CatalogArchives.SafeName(CString(data.AsSpan(cursor,end)));
                cursor+=end+1;
                string name=path.Length>0?path+"/"+leaf:leaf;
                if((flags&16)!=0)
                {
                    Check(unpacked is >=0 and <=200000);
                    AddLevel(name,(int)unpacked,depth+1);
                }
                else
                {
                    Check(offset>=0 && size>0 && size<=r.Length-start && offset<=r.Length-start-size &&
                        unpacked is >=0 and <=LegacyCompression.MaxOutput);
                    r.Add(name,start+offset,size,Storage.DebonosuDeflate,(int)unpacked);
                }
            }
        }
    }
}
