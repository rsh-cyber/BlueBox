using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const int UnityFsCompressionMask=0x3f;
    private const int UnityFsInfoAtEnd=0x80;
    private const int UnityFsAlignData=0x200;
    private const int UnityFsIndexLimit=32*1024*1024;
    private const int UnityFsSpoolLimit=256*1024*1024;

    private sealed record UnityFsBlock(long Stored,uint StoredLength,long Offset,uint Length,int Codec);
    private sealed record UnityFsMember(string Name,long Offset,long Length);

    private sealed class UnityFsPack(DirectoryReader file,UnityFsBlock[] blocks,UnityFsMember[] members,long length,byte key):IDisposable
    {
        internal UnityFsMember[] Members=>members;
        private sealed record BlockCache(int Index,byte[] Bytes);
        private BlockCache? cache;
        private FileStream? spool;
        private int spoolIndex=-1;

        internal byte[] Read(long at,int count,bool headerOnly=false)
        {
            Check(at>=0 && at<=length && count>=0 && count<=length-at && count<=LegacyCompression.MaxOutput);
            byte[] result=new byte[count];
            for(int dest=0;dest<count;)
            {
                file.Cancellation.ThrowIfCancellationRequested();
                int slot=BlockAt(at);
                var block=blocks[slot];
                long rel=at-block.Offset;
                int step=(int)Math.Min(count-dest,block.Length-rel);
                var slice=result.AsSpan(dest,step);
                if(block.Codec==0)
                {
                    ReadUnityFsBytes(file,block.Stored+rel,slice,key);
                }
                else if(block.Codec==1 && (headerOnly || block.Length>LegacyCompression.MaxOutput || block.StoredLength>LegacyCompression.MaxOutput))
                {
                    if(!TryReadSpool(slot,block,rel,slice,headerOnly))
                    {
                        using var packed=OpenPackedBlock(block);
                        UnityFsLzma.DecodeSlice(packed,block.Length,rel,slice,file.Cancellation);
                    }
                }
                else
                {
                    var cached=cache;
                    if(cached?.Index!=slot)
                    {
                        byte[] packed=ReadUnityFsBytes(file,block.Stored,checked((int)block.StoredLength),key);
                        byte[] decoded=DecodeUnityFsBlock(packed,checked((int)block.Length),block.Codec,file.Cancellation);
                        cache=cached=new(slot,decoded);
                    }
                    cached.Bytes.AsSpan((int)rel,step).CopyTo(slice);
                }
                dest+=step;
                at+=step;
            }
            return result;
        }

        private BufferedStream OpenPackedBlock(UnityFsBlock block)=>
            new(new UnityFsBlockStream(file,block.Stored,block.StoredLength,key),65536);

        private bool TryReadSpool(int slot,UnityFsBlock block,long offset,Span<byte> slice,bool headerOnly)
        {
            if(spoolIndex!=slot)
            {
                if(headerOnly || block.Length>UnityFsSpoolLimit || block.StoredLength>UnityFsSpoolLimit)return false;
                CloseSpool();
                spoolIndex=slot;
                spool=CreateSpool(block);
            }
            if(spool==null)return false;
            try
            {
                spool.Position=offset;
                for(int copied=0;copied<slice.Length;)
                {
                    file.Cancellation.ThrowIfCancellationRequested();
                    int count=Math.Min(65536,slice.Length-copied);
                    spool.ReadExactly(slice.Slice(copied,count));
                    copied+=count;
                }
                return true;
            }
            catch(IOException)
            {
                if(!headerOnly)CloseSpool();
                return false;
            }
        }

        private FileStream? CreateSpool(UnityFsBlock block)
        {
            FileStream? expanded=null;
            try
            {
                string path=Path.Combine(Path.GetTempPath(),$"bluebox-unityfs-{Guid.NewGuid():N}.tmp");
                expanded=new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,1,
                    FileOptions.RandomAccess|FileOptions.DeleteOnClose);
                using var packed=OpenPackedBlock(block);
                UnityFsLzma.DecodeTo(packed,block.Length,expanded,file.Cancellation);
                file.Cancellation.ThrowIfCancellationRequested();
                FileStream ready=expanded;
                expanded=null;
                return ready;
            }
            catch(Exception error) when(IsUnityFsReadFailure(error) || error is UnauthorizedAccessException)
            {
                // A slice can still be decodable even if the block tail is damaged or temporary storage is unavailable.
                return null;
            }
            finally { expanded?.Dispose(); }
        }

        public void Dispose()=>CloseSpool();

        private void CloseSpool()
        {
            spool?.Dispose();
            spool=null;
        }

        private int BlockAt(long at)
        {
            int low=0,high=blocks.Length-1;
            while(low<=high)
            {
                int mid=low+(high-low)/2;
                var item=blocks[mid];
                if(at<item.Offset)high=mid-1;
                else if(at>=item.Offset+item.Length)low=mid+1;
                else return mid;
            }
            throw new InvalidDataException("UnityFS 的逻辑区间未找到对应分块。");
        }

        internal SourceRegion Resolve(string original,long offset,long size)
        {
            string name=original.Replace('\\','/');
            if(name.StartsWith("archive:/",StringComparison.OrdinalIgnoreCase))name=name[9..].TrimStart('/');
            var item=Array.Find(members,m=>m.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
            if(item==null)
            {
                string leaf=Path.GetFileName(name);
                foreach(var member in members)
                {
                    if(!Path.GetFileName(member.Name).Equals(leaf,StringComparison.OrdinalIgnoreCase))continue;
                    Check(item==null);
                    item=member;
                }
            }
            if(item==null)throw new InvalidDataException("UnityFS 外置资源名称未找到唯一匹配。");
            Check(offset>=0 && offset<=item.Length && size>=0 && size<=item.Length-offset);
            return new(file.PathName,item.Offset+offset,size);
        }
    }

    private sealed class UnityFsBlockStream(DirectoryReader file,long start,long length,byte key):Stream
    {
        private long position;
        public override bool CanRead=>true;
        public override bool CanSeek=>false;
        public override bool CanWrite=>false;
        public override long Length=>length;
        public override long Position { get=>position; set=>throw new NotSupportedException(); }

        public override int Read(byte[] buffer,int offset,int count)=>Read(buffer.AsSpan(offset,count));

        public override int Read(Span<byte> buffer)
        {
            int count=(int)Math.Min(buffer.Length,length-position);
            ReadUnityFsBytes(file,start+position,buffer[..count],key);
            position+=count;
            return count;
        }

        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Flush() { }
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }

    private sealed record UnityFsView(UnityFsPack Pack,UnityFsMember Member);

    internal static bool HasUnityFsSignature(ReadOnlySpan<byte> prefix,out byte key)
    {
        ReadOnlySpan<byte> signature="UnityFS\0"u8;
        key=0;
        if(prefix.Length<signature.Length)return false;
        byte candidate=(byte)(prefix[0]^signature[0]);
        for(int i=1;i<signature.Length;i++)
            if((prefix[i]^candidate)!=signature[i])return false;
        key=candidate;
        return true;
    }

    internal static bool ProbeUnityFs(string path,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var input=File.OpenRead(path);
            using var pack=ReadUnityFsIndex(new DirectoryReader(input,token));
            return true;
        }
        catch(Exception e) when(IsUnityFsReadFailure(e) || e is UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsUnityFsReadFailure(Exception error)=>
        error is InvalidDataException or IOException or OverflowException or DecoderFallbackException;

    private static byte[] ReadUnityFsBytes(DirectoryReader file,long at,int count,byte key)
    {
        byte[] bytes=new byte[count];
        ReadUnityFsBytes(file,at,bytes,key);
        return bytes;
    }

    private static void ReadUnityFsBytes(DirectoryReader file,long at,Span<byte> bytes,byte key)
    {
        long length=file.Length;
        Check(at>=0 && at<=length && bytes.Length<=length-at);
        var handle=file.SourceStream.SafeFileHandle;
        for(int read=0;read<bytes.Length;)
        {
            file.Cancellation.ThrowIfCancellationRequested();
            int count=RandomAccess.Read(handle,bytes.Slice(read,Math.Min(65536,bytes.Length-read)),at+read);
            if(count==0)throw new EndOfStreamException();
            if(key!=0)
            {
                var chunk=bytes.Slice(read,count);
                for(int i=0;i<chunk.Length;i++)chunk[i]^=key;
            }
            read+=count;
        }
    }

    private static long AlignUnityFs(long offset)=>checked((offset+15)&~15L);

    private static byte[] DecodeUnityFsBlock(byte[] packed,int length,int codec,CancellationToken token)
    {
        if(codec==0)
        {
            Check(length==packed.Length);
            return packed;
        }
        return codec==1?UnityFsLzma.Decode(packed,length,token):Lz4Frame.DecodeBlock(packed,length,token);
    }

    private static UnityFsPack ReadUnityFsIndex(DirectoryReader file)
    {
        Check(file.Length>=34);
        Span<byte> prefix=stackalloc byte[8];
        ReadUnityFsBytes(file,0,prefix,0);
        Check(HasUnityFsSignature(prefix,out byte key));
        var head=ReadUnityFsBytes(file,0,(int)Math.Min(12+2*513+20+15,file.Length),key);
        int version=BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(8));
        Check(version is 6 or 7);
        var fields=new UnityFields(head,true,version,12);
        fields.CString(512);
        fields.CString(512);
        long len=fields.Long();
        int stored=fields.Int(),decoded=fields.Int(),flags=fields.Int(),compression=flags&UnityFsCompressionMask;
        Check(len==file.Length && stored is >0 and <=UnityFsIndexLimit && decoded is >=24 and <=UnityFsIndexLimit && compression<=3);
        int aligned=(int)AlignUnityFs(fields.Position);
        if(version==7)return ReadUnityFsTable(file,aligned,stored,decoded,flags,version,key);
        try
        {
            return ReadUnityFsTable(file,fields.Position,stored,decoded,flags,version,key);
        }
        catch(Exception e) when(IsUnityFsReadFailure(e) && aligned>fields.Position && aligned<=head.Length &&
            head.AsSpan(fields.Position,aligned-fields.Position).IndexOfAnyExcept((byte)0)<0)
        {
            // Some 2019.4 producers align the header while retaining format version 6.
            return ReadUnityFsTable(file,aligned,stored,decoded,flags,version,key);
        }
    }

    private static UnityFsPack ReadUnityFsTable(DirectoryReader file,long headerEnd,int stored,int decoded,int flags,int version,byte key)
    {
        long len=file.Length;
        bool last=(flags&UnityFsInfoAtEnd)!=0;
        Check(headerEnd<=len && stored<=len-headerEnd);
        long middle=last?len-stored:headerEnd;
        long body=last?headerEnd:middle+stored;
        if((flags&UnityFsAlignData)!=0)body=AlignUnityFs(body);
        long bodyEnd=last?middle:len;
        Check(body<=bodyEnd);
        byte[] index=DecodeUnityFsBlock(ReadUnityFsBytes(file,middle,stored,key),decoded,flags&UnityFsCompressionMask,file.Cancellation);

        var table=new UnityFields(index,true,version,16);
        int count=Count(table.Int());
        Check(count<=(index.Length-table.Position-4)/10);
        var segments=new UnityFsBlock[count];
        long packed=body,unpacked=0;
        for(int i=0;i<count;i++)
        {
            file.Cancellation.ThrowIfCancellationRequested();
            uint plain=table.UInt(),bytes=table.UInt();
            int codec=table.Short()&UnityFsCompressionMask;
            Check(plain>0 && bytes>0 && bytes<=bodyEnd-packed && codec<=3);
            if(codec==0)Check(plain==bytes);
            else if(codec==1)Check(bytes>=UnityFsLzma.MinimumBlockBytes);
            else Check(bytes is >=2 and <=LegacyCompression.MaxOutput && plain<=LegacyCompression.MaxOutput);
            segments[i]=new(packed,bytes,unpacked,plain,codec);
            packed+=bytes;
            unpacked=checked(unpacked+plain);
        }
        Check(packed==bodyEnd);
        int items=Count(table.Int());
        Check(items<=(index.Length-table.Position)/21);
        var directory=new UnityFsMember[items];
        var usedNames=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for(int i=0;i<items;i++)
        {
            file.Cancellation.ThrowIfCancellationRequested();
            long at=table.Long(),size=table.Long();
            table.Skip(4);
            string name=CatalogArchives.SafeName(table.CString(1024));
            Check(at>=0 && at<=unpacked && size>=0 && size<=unpacked-at && usedNames.Add(name));
            directory[i]=new(name,at,size);
        }
        Check(table.Position==index.Length);
        var pack=new UnityFsPack(file,segments,directory,unpacked,key);
        Check(key==0 || HasUnityFsSerializedCab(pack,file.Cancellation));
        return pack;
    }

    private static bool HasUnityFsSerializedCab(UnityFsPack pack,CancellationToken token)
    {
        foreach(var member in pack.Members)
        {
            token.ThrowIfCancellationRequested();
            if(member.Length<20 || !Path.GetFileName(member.Name).StartsWith("CAB-",StringComparison.OrdinalIgnoreCase))continue;
            try
            {
                byte[] header=pack.Read(member.Offset,(int)Math.Min(member.Length,48),headerOnly:true);
                if(!UnityAssetsHeader(header,member.Length))continue;
                int version=BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
                var (metadata,_,dataOffset)=UnityHeader(header,version);
                int headerSize=version==22?48:20;
                if(metadata>=13 && metadata<=dataOffset-headerSize)return true;
            }
            catch(Exception e) when(IsUnityFsReadFailure(e)) { }
        }
        return false;
    }

    private static void ReadUnityFsDirectory(DirectoryReader archive)
    {
        var pack=ReadUnityFsIndex(archive);
        archive.UnityBundle=pack;
        var unreadable=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var children=new List<DirectoryReader>();
        foreach(var member in pack.Members)
        {
            archive.Cancellation.ThrowIfCancellationRequested();
            if(member.Length<20 || member.Name.EndsWith(".resS",StringComparison.OrdinalIgnoreCase) ||
                member.Name.EndsWith(".resource",StringComparison.OrdinalIgnoreCase))continue;
            var child=new DirectoryReader(archive.SourceStream,archive.Cancellation,archive.Root,new(pack,member));
            try
            {
                byte[] header=ReadUnityAssetHeader(child);
                if(UnityAssetsHeader(header,member.Length))children.Add(child);
            }
            catch(Exception e) when(IsUnityFsReadFailure(e))
            {
                unreadable.Add(member.Name);
                archive.Rows.Add(new(member.Name,member.Offset,member.Length,Storage.UnityObjectPending,
                    Buffer:Encoding.UTF8.GetBytes(e.Message)));
            }
        }
        ReadUnityAssetMembers(children);
        foreach(var child in children)
        {
            var member=child.BundleView!.Member;
            if(child.Rows.Count==1 && child.Rows[0] is { Method:Storage.UnityObjectPending,Offset:0 })unreadable.Add(member.Name);
            foreach(var entry in child.Rows)
            {
                Check(archive.Rows.Count<200000);
                Storage storage=entry.Method switch
                {
                    Storage.UnityTexture=>Storage.UnityFsTexture,
                    Storage.UnityAudio=>Storage.UnityAudio,
                    Storage.UnityFsEncryptedText=>Storage.UnityFsEncryptedText,
                    Storage.UnityObjectPending=>Storage.UnityObjectPending,
                    _=>Storage.UnityFsData
                };
                long at=entry.Regions!=null?entry.Regions[0].Offset:checked(member.Offset+entry.Offset);
                archive.Rows.Add(entry with {Offset=at,Method=storage,Regions=null});
            }
        }
        if(archive.Rows.Any(e=>e.Method!=Storage.UnityObjectPending))return;
        foreach(var member in pack.Members)
            if(!unreadable.Contains(member.Name))
                archive.Rows.Add(new(member.Name,member.Offset,member.Length,Storage.UnityFsData));
    }

    private static byte[] RestoreUnityFsText(byte[] data,CancellationToken token)
    {
        if(data.AsSpan().StartsWith(new byte[]{137,80,78,71}))return data;
        uint state=0xbf8766f5;
        for(int i=0;i<data.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            state=(unchecked(0x343fdu*state+0x269ec3)>>16)&0x7fff;
            data[i]^=(byte)state;
        }
        return data;
    }
}
