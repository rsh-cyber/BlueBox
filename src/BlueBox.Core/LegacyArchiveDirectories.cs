using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadVariable(DirectoryReader r,string type)
    {
        switch(type)
        {
            case "BIN/ABEL": Abel(r);break;
            case "DAT/ACHV": NamesAfterRows(r,20,Count(r.Dword(12)),16,r.Dword(16));break;
            case "CFP/CAPYBARA": Capybara(r,true);break;
            case "DAT/CAPYBARA": Capybara(r,false);break;
            case "BSA": Bishop(r);break;
            case "AQA": Aqa(r);break;
            case "MAI": Mai(r);break;
            case "ARC/ONE-UP": OneUp(r);break;
            case "PACK2/Palette": Palette(r);break;
            case "MGD": Mgd(r);break;
            case "DAT/EGO/0": Ego(r);break;
            case "PCK": Crowd(r);break;
            case "ARC/KISS": Kiss(r);break;
            case "CCF":case "ARY":case "RAD":case "NSC":case "OPK": Offsets(r,type);break;
            case "PMA": Pma(r);break;
            case "DAT/NNNN":
                var plain=LegacyCompression.Mokopro(r.Read(0,checked((int)r.Length),LegacyCompression.MaxOutput),r.Cancellation);
                r.Memory(r.FileName,plain);break;
            case "PB": Kaas(r);break;
            case "LPK/KOGADO": Hypatia(r);break;
            case "XPK": Xpk(r);break;
            case "LWG": Lwg(r);break;
            case "PAK/KEY": KeyPak(r);break;
            case "VPK1": Vpk(r);break;
            case "WSM4": Wsm4(r);break;
            case "MC/SERAPH": Seraph(r);break;
            case "DAT/SCN": ParsleyScenario(r);break;
            case "ARC/AZURITE": Azurite(r);break;
            case "MNV": Mnv(r);break;
            case "LIB":case "LIBU": Malie(r,type=="LIBU",0,r.Length,"",0);break;
            case "IFX": Ifx(r);break;
            default:ReadAdditional(r,type);break;
        }
    }

    private static void Abel(DirectoryReader r)
    {
        Check(r.Dword(0)==r.Length);
        int count=Count(r.Dword(4));long indexLen=r.Dword(8), at=r.Dword(20);
        Check(at>=24 && at+count*12L<=indexLen && indexLen<r.Length);
        for(int i=0;i<count;i++,at+=12)
        {
            byte[] entry=r.Read(at,12);
            string name=r.CString(U32(entry),indexLen).TrimStart('\\','/');
            long pos=U32(entry.AsSpan(4));Check(pos>=indexLen);
            r.Add(name,pos,U32(entry.AsSpan(8)));
        }
    }
    private static void NamesAfterRows(DirectoryReader r,long start,int count,int width,long length)
    {
        long namesAt=start+(long)count*width;
        long namesEnd=namesAt+length;
        Check(namesEnd<=r.Length && length>0);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(start+i*width,width);
            string name=r.CString(namesAt,namesEnd);
            namesAt+=Japanese.GetByteCount(name)+1;
            long pos=U32(row), packed=U32(row.AsSpan(4));
            Check(pos>=namesEnd);
            r.Add(name,pos,packed);
        }
    }
    private static void Capybara(DirectoryReader r,bool newer)
    {
        int field=newer?20:16,table=newer?32:24,width=newer?12:8;
        long names=r.Dword(field); int size=checked((int)r.Dword(field+4));
        int count=Whole(names-table,width);
        using var list=new StringReader(Japanese.GetString(r.Read(names,size)));
        for(int i=0;i<count;i++)
        {
            string? name=list.ReadLine();
            Check(name!=null);
            if(name!.Length==0)continue;
            Check(name!=":END");
            byte[] row=r.Read(table+(long)i*width,width);
            long pos=U32(row);Check(pos>=names+size);
            r.Add(name,pos,U32(row.AsSpan(4)));
        }
    }
    private static void Bishop(DirectoryReader r)
    {
        int version=r.Word(8),count=Count(r.Word(10));
        Check(version is >=1 and <=3);
        long table=r.Dword(12),names=table+count*12L;
        int width=version==1?40:12;
        Check(table>=16 && table+(long)width*count<=r.Length);
        var stack=new List<string>();
        for(int i=0;i<count;i++)
        {
            byte[] raw=r.Read(table+(long)i*width,width);
            string name=version==1?CString(raw.AsSpan(0,32)):r.CString(names+U32(raw),r.Length);
            if(name.StartsWith('>'))
            {
                Check(stack.Count<32);
                stack.Add(CatalogArchives.SafeName(name[1..]));
                continue;
            }
            if(name.StartsWith('<'))
            {
                Check(stack.Count>0);stack.RemoveAt(stack.Count-1);continue;
            }
            if(stack.Count>0)name=string.Join('/',stack.Append(name));
            int field=version==1?32:4;
            long pos=U32(raw.AsSpan(field)), len=U32(raw.AsSpan(field+4));
            Check(pos>=16 && pos+len<=table);
            r.Add(name,pos,len);
        }
        Check(stack.Count==0);
    }
    private static void Aqa(DirectoryReader r)
    {
        int count=Count(r.Dword(12));
        ushort mask=unchecked((ushort)(101*r.Dword(8)+778));
        int bytes=count*144;long data=24L+bytes;
        var index=r.Read(24,bytes);
        for(int i=0;i<index.Length;i+=2){
            index[i]^=(byte)mask;index[i+1]^=(byte)(mask>>8);
        }
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(i*144,144);
            r.Add(CString(row[..128]),data+U32(row[136..]),U32(row[128..]));
        }
    }
    private static void Mai(DirectoryReader r)
    {
        Check(r.Dword(4)==r.Length);
        int count=Count(r.Dword(8)),folders=r.Word(14);
        var map=new Dictionary<int,string>();
        long p=16+count*24L,end=p+folders*8L;
        Check(end<=r.Length && (folders==0 || r.Byte(13)==2));
        int previous=-1;
        for(int i=0;i<folders;i++)
        {
            byte[] dir=r.Read(p+i*8L,8);
            int first=checked((int)U32(dir.AsSpan(4)));Check(first<count && first>previous);
            map.Add(first,CString(dir.AsSpan(0,4)));previous=first;
        }
        string current="";
        for(int i=0;i<count;i++)
        {
            if(map.TryGetValue(i,out var name))current=name+"/";
            var row=r.Read(16+i*24L,24);
            long pos=U32(row.AsSpan(16)),size=U32(row.AsSpan(20));Check(pos>=end);
            r.Add(current+CString(row.AsSpan(0,16)),pos,size);
        }
    }
    private static void OneUp(DirectoryReader r)
    {
        int count=Count(r.Dword(8));long data=r.Dword(4),p=12;
        Check(data>p && data<r.Length);
        for(int i=0;i<count;i++)
        {
            int bytes=checked((int)r.Dword(p));
            Check(bytes is >=2 and <=1024 && bytes%2==0 && p+8+bytes<=data);
            string name=CStringUtf16(r.Read(p+4,bytes));
            long size=r.Dword(p+4+bytes);
            r.Add(name,data,size);data+=size;p+=8+bytes;
        }
        Check(data==r.Length);
    }
    private static string CStringUtf16(ReadOnlySpan<byte> name)
    {
        Check(name.Length>0 && name.Length%2==0);
        string s=Unicode.GetString(name).TrimEnd('\0');
        Check(s.Length>0);
        return s;
    }
    private static void Palette(DirectoryReader r)
    {
        int count=Count(r.Dword(6));long at=10, first=r.Length;
        for(int i=0;i<count;i++)
        {
            int n=r.Byte(at++);
            Check(n>0);
            byte[] field=r.Read(at,n+8);
            for(int j=0;j<n;j++)field[j]^=255;
            long pos=U32(field.AsSpan(n)), size=U32(field.AsSpan(n+4));
            r.Add(CString(field.AsSpan(0,n)),pos,size);
            at+=n+8;first=Math.Min(first,pos);
        }
        Check(first>=at);
    }
    private static void Mgd(DirectoryReader r)
    {
        int count=Count(r.Word(32));long at=34,first=r.Length;
        Check(r.Word(3)!=100);
        for(int i=0;i<count;i++)
        {
            int n=r.Byte(at+1);Check(n>0);
            var raw=r.Read(at+2,n+8);
            long pos=U32(raw.AsSpan(n+4)),size=U32(raw.AsSpan(n));
            r.Add(CString(raw.AsSpan(0,n)),pos,size);at+=n+10;first=Math.Min(first,pos);
        }
        Check(first>=at);
    }
    private static void Ego(DirectoryReader r)
    {
        long end=4L+r.Dword(0),at=4;Check(end>20 && end<r.Length);
        while(at<end)
        {
            int size=checked((int)r.Dword(at));
            Check(size is >12 and <=256 && at+size<=end);
            var row=r.Read(at,size);long pos=U32(row.AsSpan(4));Check(pos>=end);
            r.Add(CString(row.AsSpan(12)),pos,U32(row.AsSpan(8)));
            at+=size;
        }
    }
    private static void Crowd(DirectoryReader r)
    {
        int count=Count(r.Dword(0));
        long stop=r.Length,at=4L+count*12;
        for(int i=0;i<count;i++)stop=Math.Min(stop,r.Dword(8+i*12L));
        Check(at<stop);
        for(int i=0;i<count;i++)
        {
            byte[] row=r.Read(4+i*12L,12);
            string name=r.CString(at,stop,260);
            at+=Japanese.GetByteCount(name)+1;
            r.Add(name,U32(row.AsSpan(4)),U32(row.AsSpan(8)));
        }
    }
    private static void Kiss(DirectoryReader r)
    {
        int count=Count(r.Dword(0));long at=4,first=r.Length;
        var entries=new List<(string Name,long Pos)>();
        for(int i=0;i<count;i++)
        {
            string name=r.CString(at,first);
            at+=Japanese.GetByteCount(name)+1;
            long pos=BinaryPrimitives.ReadInt64LittleEndian(r.Read(at,8));at+=8;
            Check(pos>=at && pos<r.Length && (i==0 || pos>entries[^1].Pos));
            first=Math.Min(pos,first);
            entries.Add((name,pos));
        }
        Check(at<=first);
        for(int i=0;i<count;i++)
        {
            var item=entries[i];long end=i+1<count?entries[i+1].Pos:r.Length;
            r.Add(item.Name,item.Pos,end-item.Pos);
        }
    }
    private static void Offsets(DirectoryReader r,string type)
    {
        int count=type switch{"CCF"=>Count(r.Dword(4)),"OPK"=>Count(r.Dword(16)),"NSC"=>Whole(r.Dword(4)-8L,4),_=>Count(r.Dword(0))};
        int table=type switch{"CCF"=>8,"OPK"=>20,_=>4};
        long end=table+4L*(count+(type is "OPK" or "ARY" or "NSC"?1:0));
        long relative=type=="CCF"?end:0;
        long pos=relative+r.Dword(table);
        Check(pos>=end);
        for(int i=0;i<count;i++)
        {
            long next=i+1==count && type is "CCF" or "RAD"?r.Length:relative+r.Dword(table+(i+1)*4L);
            Check(next>pos);
            string name=r.Stem+"#"+i.ToString(type=="RAD"?"D3":"D4");
            if(type=="OPK"){
                long names=r.Dword(table+count*4L);
                name=CString(r.Read(names+i*8L,8))+".ogg";
            }
            else if(type!="RAD")name=r.Auto(name,pos,next-pos);
            r.Add(name,pos,next-pos);pos=next;
        }
        if(type is "ARY" or "NSC")Check(pos==r.Length);
    }
    private static void Pma(DirectoryReader r)
    {
        var src=r.Read(0,checked((int)r.Length),LegacyCompression.MaxOutput);
        for(int i=0;i<src.Length;i++)src[i]^=0x21;
        var b=LegacyCompression.Inflate(src,r.Cancellation);Check(b.Length>=19);
        int count=Count(U32(b)),at=4;
        for(int i=0;i<count;i++)
        {
            Check(at+15<=b.Length);
            int start=at+1,length=checked((int)U32(b.AsSpan(start+2)));
            Check(At(b.AsSpan(start),"BM"u8) && length>=54 && length<=b.Length-start);
            r.Memory(r.Stem+"#"+i+".bmp",b.AsSpan(start,length).ToArray());at=start+length;
        }
        Check(at==b.Length);
    }
    private static void Kaas(DirectoryReader r)
    {
        int count=Count(r.Dword(0));Check(count<=4095);
        long end=16+count*8L;
        bool voice=r.FileName.Equals("voice.pb",StringComparison.OrdinalIgnoreCase);
        for(int i=0;i<count;i++)
        {
            long at=16+i*8L;var row=r.Read(at,8);
            long offset=U32(row);Check(offset>=end);
            r.Add(i.ToString("D4")+(voice?".pb":""),offset,U32(row.AsSpan(4)));
        }
    }
    private static void Hypatia(DirectoryReader r)
    {
        Check(r.Length>0x2800);
        for(int i=0;i<512;i++)
        {
            var b=r.Read(i*16L,16);
            if(b[0]==0)break;
            long pos=0x2800L+r.Dword(0x2000+i*4L),end=0x2800L+r.Dword(0x2004+i*4L);
            Check(end>pos);
            r.Add(CString(b),pos,end-pos);
        }
    }
    private static void Xpk(DirectoryReader r)
    {
        long at=10,first=r.Length;
        uint Field(){
            var b=r.Read(at,5);Check(b[0]==4);at+=5;
            return BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(1));
        }
        int count=Count(Field());
        for(int i=0;i<count;i++)
        {
            long pos=Field();uint size=Field();Field();at+=2;first=Math.Min(first,pos);
            string name=r.CString(at,first);at+=Japanese.GetByteCount(name)+1;
            r.Add(name,pos,size);
        }
        Check(at<=first);
    }
    private static void Lwg(DirectoryReader r)
    {
        int count=Count(r.Dword(12));long at=24, directory=at+r.Dword(20);
        long data=directory+4,end=data+r.Dword(directory);
        Check(end<=r.Length);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(at,18);int n=row[17];
            Check(n>0 && at+18+n<=directory);
            long pos=data+U32(row.AsSpan(9)),size=U32(row.AsSpan(13));
            if(size!=0){
                Check(pos+size<=end);
                r.Add(CString(r.Read(at+18,n))+".wcg",pos,size);
            }
            at+=18+n;
        }
        Check(at==directory);
    }
    private static void KeyPak(DirectoryReader r)
    {
        int count=Count(r.Dword(4));long start=r.Dword(0), unit=r.Dword(12);
        Check(start>0x24 && start<=32*1024*1024 && start<r.Length && unit>0 && start%unit==0);
        long at=0x24;int flags=r.Byte(0x21);
        var index=r.Read(0x24,checked((int)(start-0x24)));
        while(at+count*8L<=start && U32(index.AsSpan((int)(at-0x24)))!=start/unit)at+=4;
        Check(at+count*8L<=start);
        long nameAt=(flags&2)!=0?r.Dword(at-4):0;
        for(int i=0;i<count;i++)
        {
            string name=i.ToString("D5");
            if((flags&2)!=0){
                name=r.CString(nameAt,start);nameAt+=Japanese.GetByteCount(name)+1;
            }
            long pos=checked(unit*r.Dword(at+i*8L)),size=r.Dword(at+i*8L+4);Check(pos>=start);
            r.Add(r.Auto(name,pos,size),pos,size);
        }
    }
    private static void Vpk(DirectoryReader r)
    {
        int count=Count(r.Dword(8));long index=r.Dword(12);Check(index==count*20L && index+r.Dword(4)==r.Length);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(32+20L*i,20);string name=CString(row.AsSpan(0,4));
            name+="_"+U16(row.AsSpan(4)).ToString("D2")+"_"+U16(row.AsSpan(6))+"_"+U32(row.AsSpan(8)).ToString("D3")+".wav";
            long pos=U32(row.AsSpan(12));Check(pos>=32+index);
            r.Add(name,pos,U32(row.AsSpan(16)));
        }
    }
    private static void Wsm4(DirectoryReader r)
    {
        int count=Count(r.Dword(12));long data=r.Dword(4),table=r.Dword(16);
        Check(r.Dword(20)==count && table>=68+count*424L && table+count*36L<=data);
        for(int i=0;i<count;i++)
        {
            string name=CString(r.Read(68+i*424L,64));
            var row=r.Read(table+i*36L,8);long pos=U32(row);Check(pos>=data);
            r.Add(name,pos,U32(row.AsSpan(4)));
        }
    }
    private static void Seraph(DirectoryReader r)
    {
        int count=Count(r.Dword(8));long at=20;
        Check(r.Dword(16)+20L==r.Length);
        for(int i=0;i<count;i++)
        {
            long length=r.Dword(at);
            r.Add(r.Stem+"#"+i.ToString("D4")+".cb",at+4,length);at+=4+length;
        }
        Check(at==r.Length);
    }
    private static void ParsleyScenario(DirectoryReader r)
    {
        const int data=0x1400;
        Check(r.Length>data);
        for(int i=0;i+40<=data;i+=40)
        {
            byte[] row=r.Read(i,40);if(row[0]==0)break;
            r.Add(CString(row.AsSpan(0,32)),data+U32(row.AsSpan(32)),U32(row.AsSpan(36)));
        }
    }
    private static void Azurite(DirectoryReader r)
    {
        long at=4,end=4+((long)r.Dword(0));
        Check(end>=14 && end<r.Length);
        while(at<end)
        {
            int n=r.Byte(at++);
            Check(n>0 && at+n+12<=end);
            var row=r.Read(at,n+12);
            for(int i=0;i<n;i++)row[i]=unchecked((byte)(row[i]+n-i));
            string name=CString(row.AsSpan(0,n));
            uint size=BinaryPrimitives.ReadUInt32BigEndian(row.AsSpan(n)),raw=BinaryPrimitives.ReadUInt32BigEndian(row.AsSpan(n+4)),
                pos=BinaryPrimitives.ReadUInt32BigEndian(row.AsSpan(n+8));
            Check(pos>=end);
            r.Add(name,pos,size,raw==size?Storage.Plain:Storage.Lzss,checked((int)raw));
            at+=n+12;
        }
    }
    private static void Mnv(DirectoryReader r)
    {
        int count=Count(r.Dword(0));
        foreach(int n in new[]{100,68,44})
        {
            long end=4+count*(n+8L);
            if(end>=r.Length || r.Dword(8+n)!=end)continue;
            for(int i=0;i<count;i++)
            {
                var row=r.Read(4+i*(n+8L),n+8);
                long pos=U32(row.AsSpan(n+4));
                Check(pos>=end);
                r.Add(CString(row.AsSpan(0,n)),pos,U32(row.AsSpan(n)));
            }
            return;
        }
        Check(false);
    }
    private static void Malie(DirectoryReader r,bool wide,long start,long bound,string path,int depth)
    {
        Check(depth<=16 && At(r.Read(start,4),wide?"LIBU"u8:"LIB\0"u8));
        int count=Count(wide?r.Dword(start+8):(uint)r.Word(start+8));
        long table=start+16,end=wide?table:table+48L*count;
        var entries=new List<(string Name,long Offset,long Size)>();
        for(int i=0;i<count;i++)
        {
            string name;long size,offset;
            if(wide){
                long at=end+68;
                Check(at+12<=bound);
                name=CStringUtf16(r.Read(end,68).AsSpan());size=r.Dword(at);
                offset=checked(start+BinaryPrimitives.ReadInt64LittleEndian(r.Read(at+4,8)));
                end=at+12;
            }else{
                var row=r.Read(table+i*48L,48);
                name=CString(row.AsSpan(0,36));size=U32(row.AsSpan(36));offset=start+U32(row.AsSpan(40));
            }
            entries.Add((name,offset,size));
        }
        foreach(var x in entries){
            string name=path+x.Name;
            Check(x.Offset>=end && x.Offset<=bound && x.Size<=bound-x.Offset);
            if(x.Size>=16 && Path.GetExtension(x.Name).Length==0 && At(r.Read(x.Offset,4),wide?"LIBU"u8:"LIB\0"u8))
                Malie(r,wide,x.Offset,x.Offset+x.Size,CatalogArchives.SafeName(name)+"/",depth+1);
            else r.Add(name,x.Offset,x.Size);
        }
    }
    private static void Ifx(DirectoryReader r)
    {
        Check(r.Length>65536);
        for(int i=0,at=32;at<65536;i++,at+=16)
        {
            byte[] row=r.Read(at,16);
            if(U16(row)==0)continue;
            long pos=U32(row.AsSpan(4)),size=U32(row.AsSpan(8));Check(pos>=65536);
            r.Add(r.Auto(r.Stem+"#"+i.ToString("D5"),pos,size),pos,size);
        }
    }
}
