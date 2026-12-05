using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadArchiveDirectoryExtensions(DirectoryReader r,string tag)
    {
        switch(tag)
        {
            case "AST": Ast(r); break;
            case "ARC/ADVENGINE": AdvEngine(r); break;
            case "PAK/ABOGADO": Abogado(r); break;
            case "ARC/CARRIERE": Carriere(r); break;
            case "BIN/Dogenzaka": DogenzakaV1(r); break;
            case "GAMEDAT": Pajamas(r); break;
            case "ARC/AI6WIN": Ai6Win(r); break;
            case "SZS": SlgSzs(r); break;
            case "PAK0/EGO": StudioEgo(r); break;
            case "FL4/AARU": AaruFl4(r); break;
            case "LIB/SYSTEM98": System98(r); break;
            case "GsPack": GsPack(r); break;
            case "GsData": GsSymbol(r); break;
            case "ARC/LIN2": KaguyaLin2(r); break;
            case "ARC/UF01": KaguyaUf(r); break;
            case "PAK/LAC": LeafLac(r); break;
            default:ReadCompoundContainer(r,tag);break;
        }
    }

    private static void Ast(DirectoryReader r)
    {
        int version=r.Byte(3)-'0',count=Count(r.Dword(4));
        Check(version is 1 or 2);
        long index=8,first=r.Length;
        var entries=new (string Name,long Offset,int Size)[count];
        for(int i=0;i<count;i++)
        {
            var row=r.Read(index,9);
            long offset=U32(row);
            int size=checked((int)U32(row.AsSpan(4)));
            int length=row[8];
            if(offset>0)first=Math.Min(first,offset);
            Check(length>0 && index+9+length<=first);
            var field=r.Read(index+9,length);
            if(version==2)for(int j=0;j<field.Length;j++)field[j]^=255;
            entries[i]=(CString(field),offset,size);
            index+=9+length;
        }
        for(int i=0;i<count;i++)
        {
            var (name,offset,size)=entries[i];
            if(offset==0 || offset==r.Length)continue;
            long end=i+1<count?entries[i+1].Offset:r.Length;
            long stored=end==0?size:end-offset;
            Check(stored>=0 && offset>=index && offset<=r.Length-stored);
            if(version==2 && stored!=size)
                r.Add(name,offset,stored,Storage.AstLzss,size);
            else
            {
                bool masked=version==2 && stored>=4 && r.Dword(offset)==0xb8b1af76;
                r.Add(name,offset,stored,masked?Storage.Xor:Storage.Plain,key:255);
            }
        }
    }

    private static void AdvEngine(DirectoryReader r)
    {
        int count=Count(r.Dword(8));
        long start=r.Dword(12);
        int stored=checked((int)r.Dword(16)),length=checked((int)r.Dword(20));
        Check(length==38*count && stored>0 && 24+stored<=start && start<r.Length);
        var index=LegacyCompression.Lzss(r.Read(24,stored),r.Cancellation,length);
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(i*38,38);
            string name=CString(row[..30]);
            long offset=start+U32(row[30..]),size=U32(row[34..]);
            Check(offset<=r.Length-size);
            if(size>12 && name.EndsWith(".cmp",StringComparison.OrdinalIgnoreCase) && At(r.Read(offset,4),"CMP\0"u8))
            {
                long header=r.Dword(offset+8);
                if(header<size)
                {
                    offset+=header;size-=header;
                    if(size>=17 && r.Byte(offset)==0 && r.Dword(offset+5)==size-17)
                    {
                        r.Add(name,offset+17,size-17,Storage.Lzss);
                        continue;
                    }
                }
            }
            bool acd=size>8 && name.EndsWith(".acd",StringComparison.OrdinalIgnoreCase) && At(r.Read(offset,4),"ACD\0"u8);
            r.Add(name,offset,size,acd?Storage.AdvScript:Storage.Plain);
        }
    }

    private static readonly Lazy<byte[]> AbogadoTables=new(()=>{
        using var stream=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.AbogadoTables")
            ??throw new InvalidDataException("缺少 Abogado 映射表");
        byte[] table=new byte[128*256];
        stream.ReadExactly(table);
        return table;
    });

    private static void Abogado(DirectoryReader r)
    {
        int count=Count(r.Word(0)), mode=r.Word(2);
        long end=4+72L*count;
        Check(mode<=1 && end<r.Length);
        for(int i=0;i<count;i++)
        {
            byte[] row=r.Read(4+i*72L,72);
            string name=CString(row.AsSpan(0,64),true);
            long offset=U32(row.AsSpan(64)),size=U32(row.AsSpan(68));
            Check(offset>=end && offset<=r.Length-size);
            int key=mode==0 || offset+size>r.Length-4?-1:unchecked((int)r.Dword(offset+size));
            r.Add(name,offset,size,key is >=0 and <128?Storage.Abogado:Storage.Plain,key:(byte)key);
        }
    }

    private static void Carriere(DirectoryReader r)
    {
        Check(r.Dword(4)==0x869e919a);
        int count=Count(r.Dword(8));long end=12+272L*count;
        for(int i=0;i<count;i++)
        {
            byte[] row=r.Read(12+i*272L,272);
            string name=CString(row.AsSpan(0,260));
            long offset=U32(row.AsSpan(260));
            int length=checked((int)U32(row.AsSpan(264)));
            long size=U32(row.AsSpan(268));
            Check(offset>=end);
            r.Add(name,offset,size,size!=length?Storage.Lzss:Storage.Plain,length);
        }
    }

    private static void DogenzakaV1(DirectoryReader r)
    {
        int count=Count(r.Dword(0));long end=4+count*8L;
        for(int i=0;i<count;i++)
        {
            var row=r.Read(4+8L*i,8);
            long outer=U32(row),length=U32(row.AsSpan(4));
            Check(outer>=end && length>=12 && outer<=r.Length-length);
            var inner=r.Read(outer,12);
            uint type=U32(inner),relative=U32(inner.AsSpan(4)),info=U32(inner.AsSpan(8));
            uint size=info&0x3fffffff;
            Check(type>0 && type<=0xffff && relative>=12 && relative<=length-size);
            long pos=outer+relative;
            string name=r.Auto(FormattableString.Invariant($"{r.Stem}#{i:D5}"),pos,size);
            bool packed=info>>30!=2;
            if(packed && size>=4 && r.Dword(pos)==0x464952ff)name=Path.ChangeExtension(name,".waz");
            r.Add(name,pos,size,packed?Storage.Lzss:Storage.Plain);
        }
    }

    private static void Pajamas(DirectoryReader r)
    {
        Check(At(r.Read(0,11),"GAMEDAT PAC"u8));
        int width=r.Byte(11) switch {(byte)'K'=>16,(byte)'2'=>32,_=>0};
        Check(width>0);
        int count=Count(r.Dword(12));
        long index=16L+width*count,start=index+8L*count;
        Check(start<r.Length);
        for(int i=0;i<count;i++)
        {
            string name=CString(r.Read(16+(long)i*width,width));
            byte[] row=r.Read(index+8L*i,8);
            long pos=start+U32(row),size=U32(row.AsSpan(4));
            Check(pos<=r.Length-size);
            bool masked=size>=5 && name.EndsWith("textdata.bin",StringComparison.OrdinalIgnoreCase) &&
                r.Dword(pos)==0x9d3c6b95 && r.Byte(pos+4)==0x63;
            r.Add(name,pos,size,masked?Storage.PajamasScript:Storage.Plain);
        }
    }

    private static void Ai6Win(DirectoryReader r)
    {
        int count=Count(r.Dword(0));
        long end=4+272L*count;
        Check(end<r.Length);
        for(int i=0;i<count;i++)
        {
            byte[] row=r.Read(4+i*272L,272);
            var field=row.AsSpan(0,260);
            int length=field.IndexOf((byte)0);
            if(length<0)length=field.Length;
            for(int j=0;j<length;j++)
            {
                field[j]-=(byte)(length+1-j);
                Check(field[j]>=0x20 && field[j]!=0x7f);
            }
            string name=CString(field[..length]);
            long size=BinaryPrimitives.ReadUInt32BigEndian(row.AsSpan(260));
            int expanded=checked((int)BinaryPrimitives.ReadUInt32BigEndian(row.AsSpan(264)));
            long pos=BinaryPrimitives.ReadUInt32BigEndian(row.AsSpan(268));
            Check(pos>=end);
            r.Add(name,pos,size,size==expanded?Storage.Plain:Storage.Lzss,expanded);
        }
    }

    private static void SlgSzs(DirectoryReader r)
    {
        Check(r.Byte(4) is >=(byte)'0' and <=(byte)'9' && At(r.Read(5,3),"0__"u8));
        int count=Count(r.Dword(12));long end=16+272L*count;
        for(int i=0;i<count;i++)
        {
            byte[] row=r.Read(16+i*272L,272);
            string name=CString(row.AsSpan(0,256)).Replace(';','/');
            long pos=BinaryPrimitives.ReadInt64LittleEndian(row.AsSpan(256));
            long size=U32(row.AsSpan(264));
            Check(pos>=end);
            r.Add(name,pos,size,Storage.Xor,key:0x90);
        }
    }

    private static void StudioEgo(DirectoryReader r)
    {
        long dataOffset=r.Dword(4);
        int folders=Count(r.Dword(8)),count=Count(r.Dword(12));
        long index=16+8L*folders,nameAt=index+16L*count;
        Check(nameAt<dataOffset && dataOffset<r.Length);
        var directory=new (int Parent,int Last,string Name)[folders];
        var paths=new string?[folders];
        for(int i=0;i<folders;i++)
        {
            var row=r.Read(16+i*8L,8);
            int parent=unchecked((int)U32(row)),last=checked((int)U32(row.AsSpan(4)));
            Check(parent>=-1 && parent<folders && parent!=i && last<=count && (i==0 || last>=directory[i-1].Last));
            directory[i]=(parent,last,parent==-1?"":Name());
        }
        int current=0;
        for(int i=0;i<folders;i++)
        {
            string prefix=Folder(i,0);
            while(current<directory[i].Last)
            {
                var row=r.Read(index+16L*current++,16);
                long pos=U32(row),size=U32(row.AsSpan(4));
                Check(pos>=dataOffset && pos<=r.Length-size);
                bool script=size>28 && At(r.Read(pos,4),"SCR "u8) && r.Dword(pos+4)!=0 && r.Dword(pos+8) is 1 or 2;
                r.Add(prefix+Name(),pos,size,script?Storage.EgoScript:Storage.Plain);
            }
        }
        Check(current==count);
        string Name()
        {
            Check(nameAt<dataOffset);
            int n=r.Byte(nameAt++);
            Check(n>0 && nameAt+n<=dataOffset);
            string name=CString(r.Read(nameAt,n));nameAt+=n;
            return name;
        }
        string Folder(int i,int depth)
        {
            Check(depth<=32);
            if(paths[i]!=null)return paths[i]!;
            var (parent,_,name)=directory[i];
            return paths[i]=parent==-1?"":Folder(parent,depth+1)+name+"/";
        }
    }

    private static void AaruFl4(DirectoryReader r)
    {
        Check(r.Byte(4)=='0');
        long start=r.Word(8),at=r.Dword(14);
        var index=r.Read(at,checked((int)r.Dword(10)));
        int i=checked((int)U32(index));
        Check(i>=4 && i<index.Length);
        while(i<=index.Length-4)
        {
            uint relative=U32(index.AsSpan(i));
            if(relative==uint.MaxValue)return;
            Check(i<=index.Length-9);
            long length=U32(index.AsSpan(i+4)),pos=start+relative;
            int n=index[i+8];i+=9;
            Check(n>0 && i+n<=index.Length && pos>=start && pos<=r.Length-length &&
                (pos+length<=at || pos>=at+index.Length));
            string name=CString(index.AsSpan(i,n));i+=n;
            var h=r.Read(pos,(int)Math.Min(length,16));
            int skip=At(h,"PD2A"u8)?16:At(h,"PD"u8)?10:0;
            if(skip>0)
            {
                Check(length>skip);
                int expanded=checked((int)U32(h.AsSpan(skip-4)));
                r.Add(name,pos+skip,length-skip,Storage.Lzss,expanded);
            }
            else if(At(h,"RD1.0"u8))
            {
                Check(h.Length>=14);
                skip=U16(h.AsSpan(6));Check(skip>=14 && skip<length);
                int chunks=checked((int)U32(h.AsSpan(10)));
                r.Add(name,pos+skip,length-skip,Storage.AaruRle,chunks);
            }
            else r.Add(name,pos,length);
        }
        Check(i==index.Length);
    }

    private static void System98(DirectoryReader r)
    {
        using var side=r.OpenCompanion(CompanionPath(r.PathName,"LIB/SYSTEM98")!);
        var catalog=new DirectoryReader(side,r.Cancellation);
        byte[] h=catalog.Read(0,6);
        int count=Count(U16(h.AsSpan(4))),size=count*22;
        byte[] index=At(h,"Cat0"u8)?r.Read(6,size):At(h,"Cat1"u8)?
            RestoreSystem98(catalog.Read(6,checked((int)(catalog.Length-6))),size,r.Cancellation):
            throw new InvalidDataException("System-98 的目录标记无效");
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(22*i,22);
            string name=CString(row[..12]).TrimEnd();
            long length=U32(row[14..]),pos=U32(row[18..]);
            Check(pos>=4 && pos<=r.Length-length);
            if(row[12]==0)r.Add(name,pos,length);
            else
            {
                Check(length>10);
                r.Add(name,pos+10,length-10,Storage.Sys98Lzss,checked((int)r.Dword(pos+6)));
            }
        }
    }

    private static void GsPack(DirectoryReader r)
    {
        Check(At(r.Read(0,9),"DataPack5"u8) || At(r.Read(0,7),"GsPack5"u8) || At(r.Read(0,7),"GsPack4"u8));
        byte[] h=r.Read(0,72);
        int width=U16(h.AsSpan(50))<5?72:104;
        int stored=checked((int)U32(h.AsSpan(52))),flags=checked((int)U32(h.AsSpan(56)));
        int count=Count(U32(h.AsSpan(60)));
        long start=U32(h.AsSpan(64)),at=U32(h.AsSpan(68));
        Check(at>=72 && start<r.Length && stored<=0xffffff && (flags&~3)==0);
        byte[] index=r.Read(at,stored==0?count*width:stored);
        if(stored!=0)
        {
            if((flags&1)!=0)for(int i=0;i<index.Length;i++)index[i]^=(byte)i;
            index=LegacyCompression.Lzss(index,r.Cancellation,count*width);
        }
        long indexEnd=at+(stored==0?index.Length:stored);
        Check(start>=72);
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(i*width,width);
            if(row[0]==0)continue;
            string name=CString(row[..64]);
            long pos=start+U32(row[64..]),len=U32(row[68..]);
            Check(pos+len<=at || pos>=indexEnd);
            if((flags&2)!=0)
            {
                uint key=0;
                foreach(char ch in name)key=unchecked(key*37+(uint)(ch|0x20));
                byte[] mask=new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(mask,key);
                r.Add(name,pos,len,Storage.GsPayload,mask:mask);
            }
            else
                r.Add(r.Auto(name,pos,len),pos,len);
        }
    }

    private static void GsSymbol(DirectoryReader r)
    {
        Check(At(r.Read(0,16),"GsSYMBOL5BINDATA"u8) && r.Dword(164)>=208);
        int count=Count(r.Dword(168)),size=checked((int)r.Dword(188));
        long indexOffset=r.Dword(184),dataOffset=r.Dword(200);
        uint key=r.Dword(192);
        Check(indexOffset>=r.Dword(164) && indexOffset+size<=dataOffset && 24*count==r.Dword(196));
        byte[] index=r.Read(indexOffset,size);
        if(key!=0)for(int i=0;i<index.Length;i++)index[i]^=(byte)(i&key);
        index=LegacyCompression.Lzss(index,r.Cancellation,24*count);
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(24*i,24);
            long pos=dataOffset+U32(row),len=U32(row[4..]);
            int expanded=checked((int)U32(row[8..]));
            r.Add(FormattableString.Invariant($"{i:D5}"),pos,len,len>0?Storage.Lzss:Storage.Plain,expanded);
        }
    }

    private static void KaguyaLin2(DirectoryReader r)
    {
        int count=Count(r.Dword(4));
        long index=8,end=r.Length;
        for(int i=0;i<count;i++)
        {
            int n=r.Word(index);index+=2;
            Check(n is >0 and <=4096 && index+n+10<=end);
            var field=r.Read(index,n);
            for(int j=0;j<n;j++)field[j]^=255;
            string name=CString(field);index+=n;
            var row=r.Read(index,10);index+=10;
            long pos=U32(row),length=U32(row.AsSpan(4));
            int flags=U16(row.AsSpan(8));
            end=Math.Min(end,pos);
            Check(end>=index && pos<=r.Length-length && flags<=2);
            if(flags!=1)r.Add(name,pos,length);
            else
            {
                Check(length>4);
                r.Add(name,pos+4,length-4,Storage.LinLzss,checked((int)r.Dword(pos)));
            }
        }
    }

    private static void KaguyaUf(DirectoryReader r)
    {
        long index=r.Dword(4),at=index+4,pos=8;
        Check(index>=8 && at<r.Length);
        while(at<r.Length)
        {
            int n=checked((int)r.Dword(at));
            Check(n is >0 and <=256 && at+10+n<=r.Length);
            byte[] field=r.Read(at+4,n);
            for(int i=0;i<n;i++)field[i]^=255;
            string name=CString(field).TrimStart('/','\\');
            int flags=r.Word(at+4+n);
            long size=r.Dword(at+6+n);
            at+=10+n;pos+=10+n;
            Check(pos<=index-size && flags<=1);
            if(flags==1)
            {
                Check(pos+4<=index-size);
                r.Add(name,pos+4,size,Storage.UfLzss,checked((int)r.Dword(pos)));
                pos+=4;
            }
            else r.Add(name,pos,size);
            pos+=size;
        }
        Check(pos<=index);
    }

    private static void LeafLac(DirectoryReader r)
    {
        int count=Count(r.Dword(4));long end=8+40L*count;
        for(int i=0;i<count;i++)
        {
            byte[] row=r.Read(8+i*40L,40);
            for(int j=0;j<31 && row[j]!=0;j++)row[j]^=255;
            string name=CString(row.AsSpan(0,31));
            long size=U32(row.AsSpan(32)),pos=U32(row.AsSpan(36));
            Check(pos>=end && pos<=r.Length-size);
            if(row[31]==0 || size<=4)r.Add(name,pos,size);
            else
            {
                int skip=r.Dword(pos)==size?4:0;
                Check(size>=skip+4);
                int length=Math.Max(1,checked((int)r.Dword(pos+skip)));
                r.Add(name,pos+skip+4,size-skip-4,Storage.Lzss,length);
            }
        }
    }
}
