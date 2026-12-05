using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void EngineDirectory(DirectoryReader r,string tag)
    {
        switch(tag)
        {
            case "ALD": AliceAld(r);break;
            case "AOIMY": case "AOIMY/UNICODE": AoiMy(r,tag=="AOIMY/UNICODE");break;
            case "VFS/AOI": AoiVfs(r);break;
            case "DSK/PFT": AbogadoDsk(r);break;
            case "PAK/SYSTEM21": System21(r);break;
            case "GPC": case "SNR": case "SND": EushullyDirectory(r,tag);break;
            case "HIM4": case "HIM5": case "DDP2": case "DDP3": ShsDirectory(r,tag);break;
            case "DAT/EGO/1": EgoVariable(r);break;
            case "DAT/LNK2": AilLnk2(r);break;
            default:VariantDirectory(r,tag);break;
        }
    }

    private static void AliceAld(DirectoryReader r)
    {
        long footer=r.Length-16;
        Check(footer>=8 && r.Dword(footer) is 0x014c4e or 0x012020 && r.Dword(footer+4)==16);
        int count=Count(r.Word(footer+9));
        long table=(r.Dword(0)&0xffffff)*256L;
        Check(table>=3+3L*count && table<footer);
        for(int i=0;i<count;i++)
        {
            long pos=(r.Dword(3+3*i)&0xffffff)*256L;
            if(pos==0)break;
            Check(pos>=table && pos<footer-16);
            int width=checked((int)r.Dword(pos));
            long size=r.Dword(pos+4);
            Check(width is >16 and <=1024 && pos+width<=footer && size<=footer-pos-width);
            r.Add(CString(r.Read(pos+16,width-16)),pos+width,size);
        }
    }

    private static string WideText(ReadOnlySpan<byte> raw)
    {
        int size=0;
        for(;size+1<raw.Length;size+=2)
            if(raw[size]==0 && raw[size+1]==0)break;
        Check(size>0);
        return Unicode.GetString(raw[..size]);
    }

    private static void AoiMy(DirectoryReader r,bool wide)
    {
        int start=wide?24:16,nameLength=wide?32:16,width=nameLength+8;
        int count=Count(BinaryPrimitives.ReadUInt32BigEndian(r.Read(wide?16:8,4)));
        long end=start+width*(long)count;
        for(int i=0;i<count;i++)
        {
            var row=r.Read(start+width*(long)i,width);
            long offset=BinaryPrimitives.ReadUInt32BigEndian(row.AsSpan(nameLength));
            long size=BinaryPrimitives.ReadUInt32BigEndian(row.AsSpan(nameLength+4));
            Check(offset>=end);
            string name=wide?WideText(row.AsSpan(0,nameLength)):CString(row.AsSpan(0,nameLength));
            r.Add(name,offset,size,Storage.Aoi);
        }
    }

    private static void AoiVfs(DirectoryReader r)
    {
        Check(r.Word(0) is 0x4656 or 0x4c56 && r.Dword(12)==r.Length);
        bool wide=r.Word(2)>=512;
        int count=Count(r.Word(4)),width=r.Word(6),indexLength=checked((int)r.Dword(8));
        Check(width>=(wide?23:32) && width<=2048 && indexLength>=count*(long)width);
        long end=16+count*(long)width;
        byte[]? names=null;
        if(wide)
        {
            int chars=checked((int)r.Dword(end));
            Check(chars>0 && chars<=4*1024*1024);
            names=r.Read(end+8,2*chars);
            end+=8+names.Length;
        }
        for(int i=0;i<count;i++)
        {
            byte[] row=r.Read(16+i*(long)width,width);
            int p=wide?10:19;
            long offset=U32(row.AsSpan(p)),size=U32(row.AsSpan(p+4));
            bool packed=row[p+12]!=0;
            Check(offset>=end);
            string name;
            if(names==null)name=CString(row.AsSpan(0,19));
            else
            {
                int nameAt=checked(2*(int)U32(row));
                Check(nameAt>=0 && nameAt<=names.Length-2);
                name=WideText(names.AsSpan(nameAt,Math.Min(names.Length-nameAt,2048)));
            }
            r.Add(name,offset,size,packed?Storage.Unsupported:Storage.Plain);
        }
    }

    private static void AbogadoDsk(DirectoryReader r)
    {
        byte[] index=Sidecar(r,r.Stem+".pft");
        Check(index.Length>=8);
        int at=U16(index),unit=U16(index.AsSpan(2)),count=Count(U32(index.AsSpan(4)));
        Check(at>=8 && unit>0);
        string? ext=r.Stem.ToUpperInvariant() switch
        {
            "BACK" or "BUST" or "EVENT" or "SYSTEM" or "VISUAL" or "SETTEI" or "THUMB" or "GRAPHIC" or "GRPFILE"=>".KG",
            "SCENE" or "SCENARIO"=>".SCF",
            "SOUND" or "PCM1" or "PCM2" or "PCM" or "ADPCM" or "EFCFILE" or "PCMFILE"=>".ADP",
            _=>null
        };
        for(int i=0;i<count;i++)
        {
            Check(at<=index.Length-8);
            if(index[at]==0){at+=8;continue;}
            Check(at<=index.Length-16);
            string name=CString(index.AsSpan(at,8));
            if(ext!=null)name=Path.ChangeExtension(name,ext);
            r.Add(name,unit*(long)U32(index.AsSpan(at+8)),U32(index.AsSpan(at+12)));
            at+=16;
        }
    }

    private static void System21(DirectoryReader r)
    {
        var mode=r.Dword(0);
        Check(mode is 0x798af589 or 0x978fad8f);
        long start=r.Dword(4);
        Check(start>12 && start<r.Length);
        int[] widths=mode==0x798af589?[20,52,100]:[100];
        foreach(int width in widths)
        {
            int stride=width+4;
            if((start-12)%stride!=0)continue;
            try
            {
                int count=Whole(start-12,stride);
                long offset=start;
                for(int i=0;i<count;i++)
                {
                    byte[] row=r.Read(12L+i*(long)stride,stride);
                    uint size=U32(row.AsSpan(width));
                    r.Add(CString(row.AsSpan(0,width)),offset,size);
                    offset+=size;
                }
                Check(offset==r.Length);
                return;
            }
            catch(Exception ex) when(ex is InvalidDataException or System.Text.DecoderFallbackException){r.Rows.Clear();}
        }
        throw new InvalidDataException("System21 没有成立的目录宽度");
    }

    private static void EushullyDirectory(DirectoryReader r,string tag)
    {
        bool images=tag=="GPC",audio=tag=="SND";
        byte[] directory=Sidecar(r,r.Stem+(images?".gph":".snh"));
        var indexing=new List<(string Name,long Offset)>();
        for(int at=0;at<directory.Length;)
        {
            int length=directory[at++];
            Check(length>0 && length<=directory.Length-at-4 && indexing.Count<200000);
            var name=directory.AsSpan(at,length);
            for(int i=0;i<name.Length;i++)name[i]^=255;
            at+=length;
            long offset=U32(directory.AsSpan(at));
            indexing.Add((Japanese.GetString(name)+(images?".gpcf":audio?".wav":""),offset));
            at+=4;
        }
        indexing.Sort((a,b)=>a.Offset.CompareTo(b.Offset));
        for(int i=0;i<indexing.Count;i++)
        {
            var row=indexing[i];
            long end=i+1==indexing.Count?r.Length:indexing[i+1].Offset;
            r.Add(row.Name,row.Offset,end-row.Offset,audio && end-row.Offset>=22?Storage.EushullyWave:Storage.Plain);
        }
    }

    private static byte[] RestoreEushullyWave(byte[] bytes)
    {
        long length=U32(bytes.AsSpan(17));
        Check(length<=bytes.Length-21);
        return WrapArchiveWave(bytes.AsSpan(1,16),bytes.AsSpan(21,(int)length));
    }

    private static void EgoVariable(DirectoryReader r)
    {
        long end=4L+r.Dword(0);
        Check(end>20 && end<r.Length);
        for(long at=4;at<end;)
        {
            byte[] h=r.Read(at,16);
            long length=U32(h),off=U32(h.AsSpan(8)),size=U32(h.AsSpan(12));
            Check(length is >16 and <=256 && length<=end-at && off>=end);
            r.Add(CString(r.Read(at+16,(int)length-16)),off,size);
            at+=length;
        }
    }

    private static void ShsDirectory(DirectoryReader r,string tag)
    {
        int count=Count(r.Dword(4));
        bool ddp=tag is "DDP2" or "DDP3";
        if(tag is "HIM4" or "DDP2")
        {
            int width=tag=="HIM4"?4:16;
            long table=tag=="HIM4"?8:32,end=table+count*(long)width;
            for(int i=0;i<count;i++)
            {
                string name=(ddp?r.Stem+"#":"")+i.ToString("D5");
                long pos=table+i*(long)width;
                long offset=r.Dword(pos);
                Check(offset>=end);
                if(ddp)AddShs(name,offset,r.Dword(pos+8),r.Dword(pos+4));
                else AddShs(name,offset+8,r.Dword(offset),r.Dword(offset+4));
            }
            return;
        }
        long sectionTable=ddp?32:8,sectionEnd=sectionTable+count*8L;
        int nameAt=ddp?17:5;
        for(int s=0;s<count;s++)
        {
            long here=sectionTable+s*8L;
            long size=r.Dword(here),start=r.Dword(here+4);
            if(size==0)continue;
            Check(start>=sectionEnd && size<=r.Length-start);
            for(long p=start,end=start+size;p<end;)
            {
                int length=r.Byte(p);
                if(length<=nameAt)
                {
                    Check(length==0);
                    break;
                }
                Check(length<=end-p);
                byte[] row=r.Read(p,length);
                string name=CString(row.AsSpan(nameAt));
                long offset=ddp?U32(row.AsSpan(1)):BinaryPrimitives.ReadUInt32BigEndian(row.AsSpan(1));
                Check(offset>=sectionEnd);
                if(ddp)AddShs(name,offset,U32(row.AsSpan(9)),U32(row.AsSpan(5)));
                else AddShs(name,offset+8,r.Dword(offset),r.Dword(offset+4));
                p+=length;
            }
        }

        void AddShs(string name,long offset,long packed,long unpacked)
        {
            long length=packed>0?packed:unpacked;
            Check(length>0 && length<=r.Length-offset);
            int n=(int)Math.Min(unpacked,12);
            byte[] preview=packed>0?ExpandShs(r.Read(offset,(int)Math.Min(length,96)),n,r.Cancellation):r.Read(offset,n);
            r.Add(ContentName(name,preview,ddp),offset,length,packed<=0?Storage.Plain:Storage.Shs,
                packed<=0?0:checked((int)unpacked),ddp?(byte)1:(byte)0);
        }
    }

    private static void AilLnk2(DirectoryReader r)
    {
        int count=Count(r.Dword(4)*2L);
        long offset=8+4L*count;
        for(int i=0;i<count;i++)
        {
            long size=r.Dword(8+4L*i);
            if(size==0 || size==uint.MaxValue)continue;
            Check(size<=r.Length-offset);
            if(size<6){r.Add($"{r.Stem}#{i:D5}",offset,size);offset+=size;continue;}
            uint signature=r.Dword(offset);
            bool compressed=(signature&0xffff)==1;
            bool ogg=size>=8 && At(r.Read(offset+4,4),"OggS"u8);
            int head=compressed||signature!=0&&!ogg?6:4;
            int expanded=compressed?checked((int)r.Dword(offset+2)):0;
            long body=offset+head,len=size-head;
            int sample=checked((int)Math.Min(len,64));
            byte[] h=r.Read(body,sample);
            byte[] preview=compressed?DecodeAil(h,Math.Min(expanded,12),r.Cancellation):h;
            var name=ContentName($"{r.Stem}#{i:D5}",preview,false);
            r.Add(name,body,len,compressed?Storage.Ail:Storage.Plain,expanded);
            offset+=size;
        }
        Check(r.Length-offset<=512*1024);
    }

    private static string ContentName(string name,ReadOnlySpan<byte> preview,bool ddp)
    {
        if(preview.Length<4)return name;
        string? extension=U32(preview) switch
        {
            0x78534444 when ddp=>".hxb",
            0x00020100 or 0x00000a00 or 0x00020000 or 0x000a0000=>".tga",
            0x46464952=>".wav",
            0x5367674f=>".ogg",
            0x474e5089=>".png",
            0xba010000=>".mpg",
            _=>preview[..2].SequenceEqual("BM"u8)?".bmp":preview[0]==255&&preview[1]==216&&preview[2]==255?".jpg":null
        };
        return extension==null?name:Path.ChangeExtension(name,extension);
    }
}
