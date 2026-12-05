namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static bool Gx4ArchiveCandidate(ReadOnlySpan<byte> header,long length)=>header.Length>=21 &&
        U32(header) is >12 and <=16*1024*1024 && 4L+U32(header)<length && header[4]==0 &&
        U32(header[5..])==1 && U32(header[9..])==uint.MaxValue && U32(header[13..])==1 && U32(header[17..])==0;

    private static void ReadGx4Archive(DirectoryReader reader)
    {
        Check(reader.Length>=21 && Gx4ArchiveCandidate(reader.Read(0,21),reader.Length));
        int length=(int)reader.Dword(0);
        using var buffer=new MemoryStream(reader.Read(4,length),false);
        using var binary=new BinaryReader(buffer,Utf8);
        var index=new Gx4Table(binary,reader.Cancellation);
        var entries=index.Read();
        foreach(var row in entries)
        {
            long start=4L+length;
            Check(row.Offset>=0 && row.Offset<=reader.Length-start && row.Length>=0 && row.Length<=reader.Length-start-row.Offset);
            long offset=start+row.Offset;
            if(row.Length>=9)
            {
                var header=reader.Read(offset,9).AsSpan();
                if(At(header,"UnityRaw"u8))
                {
                    reader.Add(row.Name,offset,row.Length,Storage.Unsupported,role:index.Role);
                    continue;
                }
                if(header[0] is 0x5e or 0x5f && U32(header[1..])==row.Length)
                {
                    uint expanded=U32(header[5..]);
                    if(header[0]==0x5e)
                    {
                        Check(expanded<=row.Length-9);
                        reader.Add(row.Name,offset+9,expanded,role:index.Role);
                    }
                    else reader.Add(row.Name,offset,row.Length,Storage.EntergramQuickLz,role:index.Role);
                    continue;
                }
            }
            reader.Add(row.Name,offset,row.Length,role:index.Role);
        }
    }

    private readonly record struct Gx4Header(int Name,long Offset,long Length);
    private readonly record struct Gx4Entry(string Name,long Offset,long Length);

    // PackageFile indexes use a small set of NRBF records with fixed archive fields.
    // These table reads allocate no instances of the types named in the serialized stream.
    private sealed class Gx4Table(BinaryReader input,CancellationToken token)
    {
        private const string RootType="GX4.PackageFile`1+PFHeaders[[";
        private const string HeaderType="GX4.PackageFile`1+PFHeader[[";
        private readonly HashSet<int> _objects=[];
        private readonly HashSet<int> _libraries=[];
        private readonly Dictionary<int,int[]> _layouts=[];
        private readonly Dictionary<int,Gx4Header> _headers=[];
        private readonly Dictionary<int,string> _strings=[];
        internal string Role { get; private set; }="";

        internal List<Gx4Entry> Read()
        {
            Check(input.ReadByte()==0 && input.ReadInt32()==1 && input.ReadInt32()==-1 &&
                input.ReadInt32()==1 && input.ReadInt32()==0);
            Check(ReadTag()==5 && RegisterObject()==1);
            string root=Text();
            Check(root.StartsWith(RootType,StringComparison.Ordinal));
            Role=root.StartsWith(RootType+"UnityEngine.AudioClip",StringComparison.Ordinal)?"audio":
                root.StartsWith(RootType+"UnityEngine.Texture2D",StringComparison.Ordinal)?"image":"";
            Check(input.ReadInt32()==1 && Text()=="headers");
            byte kind=input.ReadByte();
            Check(kind is 2 or 4 or 5);
            if(kind==4)Check(Text().StartsWith(HeaderType,StringComparison.Ordinal) && _libraries.Contains(PositiveId()));
            Check(_libraries.Contains(PositiveId()));
            Check(ReadTag()==9);
            int array=PositiveId();
            Check(ReadTag()==7 && RegisterObject()==array && input.ReadByte()==0 && input.ReadInt32()==1);
            int count=Count(input.ReadInt32());
            Check(input.ReadByte()==4 && Text().StartsWith(HeaderType,StringComparison.Ordinal) && _libraries.Contains(PositiveId()));
            var keys=new int[count];
            for(int i=0;i<count;i++)
            {
                if((i&0x3ff)==0)token.ThrowIfCancellationRequested();
                int tag=ReadTag();
                keys[i]=tag==9?PositiveId():ReadHeader(tag);
            }
            for(int tag=ReadTag();tag!=11;tag=ReadTag())
            {
                token.ThrowIfCancellationRequested();
                if(tag==6)ReadStringRecord();
                else ReadHeader(tag);
                Check(_objects.Count<=2+count*3);
            }
            Check(input.BaseStream.Position==input.BaseStream.Length);
            var entries=new List<Gx4Entry>(count);
            foreach(int id in keys)
            {
                Check(_headers.TryGetValue(id,out var row));
                if(!_strings.TryGetValue(row.Name,out string? name))throw new InvalidDataException("GX4Lib 文件名引用无效");
                entries.Add(new(name,row.Offset,row.Length));
            }
            return entries;
        }

        private int ReadHeader(int tag)
        {
            Check(tag is 1 or 5);
            int id=RegisterObject();
            int[] layout;
            if(tag==1)
            {
                int parent=PositiveId();
                if(!_layouts.TryGetValue(parent,out layout!))throw new InvalidDataException("GX4Lib 条目布局引用无效");
            }
            else
            {
                Check(Text().StartsWith(HeaderType,StringComparison.Ordinal) && input.ReadInt32()==3);
                layout=new int[3];
                int mask=0;
                for(int i=0;i<3;i++)
                {
                    int field=Text() switch {"FileName"=>0,"readStartBytePos"=>1,"ByteLength"=>2,_=>-1};
                    Check(field>=0 && (mask&(1<<field))==0);
                    mask|=1<<field;
                    layout[i]=field;
                }
                foreach(int field in layout)Check(input.ReadByte()==(field==0?1:0));
                foreach(int field in layout)
                    if(field!=0)Check(input.ReadByte()==9);
                Check(_libraries.Contains(PositiveId()));
                _layouts.Add(id,layout);
            }

            int name=0;
            long offset=0,length=0;
            foreach(int field in layout)
            {
                if(field==0)
                {
                    int record=ReadTag();
                    Check(record is 6 or 9);
                    name=record==6?ReadStringRecord():PositiveId();
                }
                else if(field==1)offset=input.ReadInt64();
                else length=input.ReadInt64();
            }
            _headers.Add(id,new(name,offset,length));
            return id;
        }

        private int ReadStringRecord()
        {
            int id=RegisterObject();
            _strings.Add(id,CatalogArchives.SafeName(Text()));
            return id;
        }

        private int ReadTag()
        {
            int tag=input.ReadByte();
            while(tag==12)
            {
                int id=PositiveId();
                Check(_libraries.Count<16 && Text()=="GX4Lib" && _libraries.Add(id));
                tag=input.ReadByte();
            }
            return tag;
        }

        private int RegisterObject()
        {
            int id=PositiveId();
            Check(_objects.Add(id));
            return id;
        }

        private int PositiveId()
        {
            int id=input.ReadInt32();
            Check(id>0);
            return id;
        }

        private string Text()
        {
            int bytes=0;
            for(int shift=0;shift<14;shift+=7)
            {
                int value=input.ReadByte();
                bytes|=(value&127)<<shift;
                if(value<128)
                {
                    Check(bytes<=2048 && bytes<=input.BaseStream.Length-input.BaseStream.Position);
                    return Utf8.GetString(input.ReadBytes(bytes));
                }
            }
            throw new InvalidDataException("GX4Lib 文本长度无效");
        }
    }

    private static bool IceArchiveCandidate(ReadOnlySpan<byte> header,long length)=>header.Length>=8 &&
        U32(header) is >=8 and <=800004 && (U32(header)&3)==0 && U32(header)<length;

    private static void ReadIceGrp(DirectoryReader reader)
    {
        uint data=reader.Dword(0);
        Check(data is >=8 and <=800004 && (data&3)==0 && data<reader.Length);
        var table=reader.Read(0,(int)data).AsSpan();
        Check(U32(table[^4..])==reader.Length);
        bool explicitExtension=Path.GetExtension(reader.FileName).Equals(".grp",StringComparison.OrdinalIgnoreCase);
        bool recognizable=false;
        long start=data;
        for(int i=0;i<table.Length/4-1;i++)
        {
            long end=U32(table[((i+1)*4)..]);
            Check(end>=start && end<=reader.Length);
            if(end>start)
                recognizable|=ReadIceMember(reader,AssetOrdinal(reader.Stem,i,4),start,end-start);
            start=end;
        }
        Check(explicitExtension || recognizable);
    }

    private static bool ReadIceMember(DirectoryReader reader,string name,long offset,long length)
    {
        if(length>8)
        {
            var header=reader.Read(offset,(int)Math.Min(16,length)).AsSpan();
            if(At(header,"TPW"u8))
            {
                bool packed=header[3]!=0;
                if((!packed && At(header[4..],"BM"u8)) || (packed && header.Length>=13 && At(header[11..],"BM"u8)))name+=".bmp";
                if(packed)
                {
                    Check(length>=10);
                    reader.Add(name,offset,length,Storage.IceTpw,OutputLength(U32(header[4..])));
                }
                else reader.Add(name,offset+4,length-4);
                return true;
            }
            if(At(header,"zfd "u8))
            {
                reader.Add(name+".tga",offset+8,length-8,Storage.Zlib,OutputLength(U32(header[4..])));
                return true;
            }
            if(At(header[4..],"OggS"u8))
            {
                reader.Add(name+".ogg",offset+4,length-4);
                return true;
            }
            if(length>12 && (header[4]&15)==15 && At(header[5..],"RIFF"u8))
            {
                reader.Add(name+".wav",offset+4,length-4,Storage.Lzss,OutputLength(U32(header)));
                return true;
            }
            if(At(header[4..],"HDJ\0"u8) || length>12 && header[4]=='W' && At(header[8..],"RIFF"u8))
            {
                var ext=At(header[4..],"HDJ\0"u8)?(header.Length>=14 && At(header[12..],"BM"u8)?".bmp":
                    header.Length>=16 && At(header[12..],"MThd"u8)?".mid":""):".wav";
                reader.Add(name+ext,offset,length,Storage.Unsupported);
                return true;
            }
        }
        reader.Add(reader.Auto(name,offset,length),offset,length);
        return false;
    }
}
