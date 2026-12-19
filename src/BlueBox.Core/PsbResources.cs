using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal sealed record PsbResourceEntry(string Name,long Offset,int Length,string Format,int Width=0,int Height=0,
    int CroppedWidth=0,int CroppedHeight=0,int X=0,int Y=0,bool Texture=false)
{
    internal PsbTextureReference? TextureSource { get; init; }
}

internal static partial class PsbResources
{
    internal const string Tag="PSB/EMOTE";
    internal const string Owner="ArcFormats|GameRes.Formats.Emote.PsbOpener";
    internal const string ModelSourceTag="PSB/EMOTE/Source";
    internal const string ModelMetadataTag="PSB/EMOTE/Metadata";
    internal const string ModelMetadataFileName="model.emote.json";
    internal const string ViewerModelTag="PSB/EMOTE/Viewer";
    internal const string ViewerModelFileName="viewer.psb";
    internal const string PreviewImageTag="PSB/EMOTE/Preview";
    internal const string PreviewImageFileName="preview.png";
    private const int MaxIndexLength=32*1024*1024;
    private const int MaxDataLength=128*1024*1024;
    private sealed record ResourceIndex(List<PsbResourceEntry> Entries,PsbModelMetadata? Model,byte[]? ClearedIndex,
        Func<IReadOnlyDictionary<string,object?>>? Pose, PimgContainer? Pimg = null)
    {
        public bool HasEntries => Entries.Count > 0 || Pimg != null;
    }
    private static readonly uint[] TableKeys=[970396437,742877301,1308327063,391022973,695532908,149203383,189014298,
        1679359657,1195030893,640493411,1143812729,946443172,439510497];
    private static readonly byte[] PngSignature=[137,80,78,71,13,10,26,10];

    private static bool KnownExtension(string extension) => extension.ToLowerInvariant() is ".psb" or ".pimg" or ".dpak" or ".psbz" or ".psp";
    internal static bool Matches(ReadOnlySpan<byte> head,string extension) =>
        KnownExtension(extension) && (head.StartsWith("PSB\0"u8) || Lz4Frame.HasMarker(head));

    internal static int HeaderLength(int version)=>version switch {2=>40,3=>44,4=>56,_=>throw Bad("版本待支持。")};

    private static InvalidDataException Bad(string message)=>new("PSB "+message);
    private static bool ParseError(Exception ex)=>ex is IOException or InvalidDataException or OverflowException or
        DecoderFallbackException or UnauthorizedAccessException or ArgumentException;

    internal static int Inspect(Stream input,CancellationToken token)
    {
        using var expanded=Unwrap(input,0,input.Length,token);
        var file=expanded??input;
        return Index(file,0,file.Length,token).Count;
    }

    internal static IEnumerable<ResourceSlice> Read(string path,CancellationToken token,Action<string,string,string>? reject)
    {
        using var input=File.OpenRead(path);
        foreach(var slice in ReadContainer(input,path,"",Path.GetFileName(path),0,input.Length,true,false,token,reject))
            yield return slice;
    }

    internal static IEnumerable<ResourceSlice> ReadStandalone(Stream input,string path,CancellationToken token,
        Action<string,string,string> reject) =>
        ReadContainer(input,path,"",Path.GetFileName(path),0,input.Length,false,false,token,reject,standaloneDecode:true);

    internal static IEnumerable<ResourceSlice> Expand(IEnumerable<ResourceSlice> slices,CancellationToken token,Action<string,string,string> reject,
        Action<string,string,string,string,string>? nestedFailure = null)
    {
        foreach(var original in slices)
        {
            yield return original;
            if(original.Decoder is Tag or ModelSourceTag or ViewerModelTag || !KnownExtension(Path.GetExtension(original.Name)) ||
                original.Regions!=null || original.OpenPayload!=null || original.XorKey!=0)continue;
            token.ThrowIfCancellationRequested();
            using Stream input=original.Decoded!=null?new MemoryStream(original.Decoded,false):File.OpenRead(original.Source);
            long offset=original.Decoded!=null?0:original.Offset;
            long length=original.Decoded?.LongLength??original.Length;
            if(length<4 || offset<0 || offset>input.Length || length>input.Length-offset)continue;
            foreach(var slice in ReadContainer(input,original.Source,original.Name+".layers/",original.Name,offset,length,
                original.Decoded==null,true,token,reject,original.Offset,nestedFailure:nestedFailure))yield return slice;
        }
    }

    private static IEnumerable<ResourceSlice> ReadContainer(Stream input,string path,string prefix,string container,long offset,long length,
        bool direct,bool optional,CancellationToken token,Action<string,string,string>? reject,long sourceOffset=0,
        bool standaloneDecode=false,Action<string,string,string,string,string>? nestedFailure=null)
    {
        void Fail(string member, string stage, Exception error)
        {
            if (nestedFailure != null) nestedFailure(path,member,error.Message,container,stage);
            else reject?.Invoke(path,member,error.Message);
        }
        string indexStage = "psb-wrapper";
        MemoryStream? expanded=null;
        ResourceIndex? index=null;
        try
        {
            if(optional && !Matches(ReadRange(input,offset,4),Path.GetExtension(container)))yield break;
            expanded=Unwrap(input,offset,length,token);
            indexStage = "psb-index";
            bool includeModel=standaloneDecode || Path.GetExtension(container).Equals(".psb",StringComparison.OrdinalIgnoreCase);
            index=expanded!=null?ReadIndex(expanded,0,expanded.Length,includeModel,token):
                ReadIndex(input,offset,length,includeModel,token);
        }
        catch(Exception ex) when(ParseError(ex)){Fail(container,indexStage,ex);}
        using var owned=expanded;
        if(index==null || index.Entries.Count==0)yield break;
        var entries=index.Entries;
        var model=index.Model;
        List<PsbModelTexture>? textures=model!=null?[]:null;
        Dictionary<PsbTextureReference,PsbResourceEntry>? textureSources=index.Pose!=null?[]:null;
        if(model!=null && !optional && !standaloneDecode)
        {
            prefix=container+".layers/";
            yield return new ResourceSlice(path,CatalogArchives.SafeName(container),offset,length,null,ModelSourceTag);
        }
        var reader=expanded??input;
        long start=expanded!=null?0:offset;
        bool directPayload=direct && expanded==null;
        string? parent=optional || model!=null?container:null;
        for(int i=0;i<entries.Count;i++)
        {
            token.ThrowIfCancellationRequested();
            var entry=entries[i];
            ResourceSlice? slice=null;
            try
            {
                if(entry.Length>MaxDataLength)throw Bad("单项资源超过处理上限。");
                byte[] body=ReadRange(reader,start+entry.Offset,entry.Length);
                var (name,format,payload)=Decode(entry,body,token);
                string safeName=CatalogArchives.SafeName(prefix+name);
                slice=new ResourceSlice(path,safeName,directPayload?start+entry.Offset:sourceOffset,entry.Length,
                    directPayload && ReferenceEquals(body,payload)?null:payload,Tag) {
                    ArchiveIndex=i, OriginalName=entry.Name, ParentResource=parent, X=entry.X,Y=entry.Y,
                    W=entry.Texture?entry.CroppedWidth:entry.Width,H=entry.Texture?entry.CroppedHeight:entry.Height,
                    Role=AnimationOrLayer(container,entry,name),FrameInfo=format
                };
                if(entry.Texture && textures!=null)
                {
                    textures.Add(new(safeName[prefix.Length..],entry.CroppedWidth,entry.CroppedHeight,entry.Width,entry.Height,
                        format,entry.X,entry.Y));
                    if(entry.TextureSource is {} reference)textureSources?.Add(reference,entry);
                }
            }
            catch(Exception ex) when(ParseError(ex)){Fail(prefix+entry.Name,"psb-layer",ex);}
            if(slice!=null)yield return slice;
        }
        if(model!=null && textures is {Count:>0})
        {
            ResourceSlice? viewer=null;
            long modelLength=expanded?.Length??length;
            if(index.ClearedIndex is {} cleared && textures.Count==entries.Count && modelLength<=MaxDataLength)
            {
                try
                {
                    string viewerName=CatalogArchives.SafeName(prefix+ViewerModelFileName);
                    token.ThrowIfCancellationRequested();
                    byte[] plain=ReadRange(reader,start,(int)modelLength);
                    int names=BinaryPrimitives.ReadInt32LittleEndian(cleared.AsSpan(12));
                    int chunks=BinaryPrimitives.ReadInt32LittleEndian(cleared.AsSpan(24));
                    // The original PSB layout, chunk tables and payload stay byte-for-byte intact.
                    cleared.AsSpan(names,chunks-names).CopyTo(plain.AsSpan(names));
                    BinaryPrimitives.WriteUInt16LittleEndian(plain.AsSpan(6),0);
                    viewer=new ResourceSlice(path,viewerName,sourceOffset,modelLength,plain,ViewerModelTag)
                    {
                        ParentResource=parent,OriginalName=ViewerModelFileName
                    };
                }
                catch(Exception ex) when(ParseError(ex)){Fail(prefix+ViewerModelFileName,"psb-viewer",ex);}
            }
            if(viewer!=null)yield return viewer;
            var composed=ComposePreview(index.Pose,textureSources,reader,start,modelLength,token);
            PsbModelPreview? preview=null;
            string? skipped=composed.SkipReason;
            if(composed.Raster is {} raster)
            {
                if(textures.Any(texture=>texture.Name.Equals(PreviewImageFileName,StringComparison.OrdinalIgnoreCase)))
                    skipped="预览文件名与已有纹理路径冲突。";
                else
                {
                    string previewName=CatalogArchives.SafeName(prefix+PreviewImageFileName);
                    byte[] png=PgdPng.Encode(raster,token);
                    preview=new(PreviewImageFileName,raster.Width,raster.Height,composed.ObjectName,composed.MotionName,
                        composed.LayerCount,composed.VisibleLayers);
                    yield return new ResourceSlice(path,previewName,sourceOffset,png.Length,png,PreviewImageTag)
                    {
                        ParentResource=parent,OriginalName=PreviewImageFileName,W=raster.Width,H=raster.Height,Role="静态预览"
                    };
                }
            }
            string name=CatalogArchives.SafeName(prefix+ModelMetadataFileName);
            byte[] body=JsonSerializer.SerializeToUtf8Bytes(model with
            {
                Textures=textures.ToArray(),ViewerModel=viewer?.OriginalName,Container=expanded!=null?"LZ4":null,
                Preview=preview,PreviewSkipReason=skipped,PreviewRendererRevision=PsbPortraitComposer.Revision
            },DataJson.Options);
            yield return new ResourceSlice(path,name,sourceOffset,body.Length,body,ModelMetadataTag)
            {
                ParentResource=parent,OriginalName=ModelMetadataFileName
            };
        }
    }

    private static PsbPortraitResult ComposePreview(Func<IReadOnlyDictionary<string,object?>>? pose,
        Dictionary<PsbTextureReference,PsbResourceEntry>? textures,Stream reader,long start,long length,CancellationToken token)
    {
        if(pose==null || textures==null)return new(null,"缺少可核验的默认姿态对象。");
        const int maximumMeshBytes=2*1024*1024;
        int meshBytes=0;
        Dictionary<PsbMeshTransform.Resource,byte[]> meshes=[];
        ReadOnlyMemory<byte>? ReadMeshResource(object reference)
        {
            token.ThrowIfCancellationRequested();
            if(reference is not PsbMeshTransform.Resource chunk || chunk.Offset<0 || chunk.Offset>length ||
                chunk.Length is <=0 or >PsbMeshTransform.MaxResourceLength || chunk.Length>length-chunk.Offset)
                return null;
            if(meshes.TryGetValue(chunk,out var saved))return saved;
            if(chunk.Length>maximumMeshBytes-meshBytes)throw Bad("网格组合资源累计超过读取预算。");
            byte[] bytes=ReadRange(reader,start+chunk.Offset,chunk.Length);
            meshes.Add(chunk,bytes);
            meshBytes+=chunk.Length;
            return bytes;
        }
        try
        {
            return PsbPortraitComposer.Compose(pose(),name=>textures.TryGetValue(name,out var entry)
                ? DecodeTexture(entry,ReadRange(reader,start+entry.Offset,entry.Length),token) : null,token,
                combinatorResource:ReadMeshResource);
        }
        catch(Exception ex) when(ParseError(ex)) { return new(null,ex.Message); }
    }

    internal static bool IsPriorModelMetadata(string path,byte[] records)
    {
        const int maximum=2*1024*1024;
        if(records.Length>maximum)return false;
        using var input=File.OpenRead(path);
        if(input.Length is <=0 or >maximum)return false;
        try
        {
            byte[] previousBytes=ReadRange(input,0,(int)input.Length);
            var previous=JsonSerializer.Deserialize<PsbModelMetadata>(previousBytes,DataJson.LineOptions);
            var next=JsonSerializer.Deserialize<PsbModelMetadata>(records,DataJson.LineOptions);
            if(previous==null || next==null || previous.PreviewRendererRevision<0 ||
                previous.PreviewRendererRevision>=next.PreviewRendererRevision ||
                (previous.Container!=null && !string.Equals(previous.Container,next.Container,StringComparison.Ordinal)))return false;
            if(!previousBytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(previous,DataJson.Options)))return false;
            static byte[] SourceFields(PsbModelMetadata model)=>JsonSerializer.SerializeToUtf8Bytes(model with
            {Container=null,Preview=null,PreviewSkipReason=null,PreviewRendererRevision=0},DataJson.Options);
            return SourceFields(previous).AsSpan().SequenceEqual(SourceFields(next));
        }
        catch(JsonException){return false;}
    }

    internal static bool IsPriorModelMetadata(string path,string newerPath)
    {
        using var input=File.OpenRead(newerPath);
        return input.Length is >0 and <=2*1024*1024 && IsPriorModelMetadata(path,ReadRange(input,0,(int)input.Length));
    }

    private static string AnimationOrLayer(string container,PsbResourceEntry entry,string name)
    {
        if(AssetKinds.Classify(name).Kind!="image")return "";
        if(entry.Texture)return "动画纹理";
        if(container.Replace('\\','/').Split('/').Contains("cgthum",StringComparer.OrdinalIgnoreCase))return "CG 缩略图";
        return entry.Format=="layer" || Path.GetExtension(container).Equals(".pimg",StringComparison.OrdinalIgnoreCase)?"分层图像":"";
    }

    private static MemoryStream? Unwrap(Stream input,long start,long length,CancellationToken token)
    {
        if(length<4 || !Lz4Frame.HasMarker(ReadRange(input,start,4)))return null;
        if(length>MaxDataLength)throw Bad("LZ4 容器超过处理上限。");
        return new MemoryStream(Lz4Frame.Decode(ReadRange(input,start,(int)length),MaxDataLength,token),false);
    }

    private static List<PsbResourceEntry> Index(Stream input,long start,long length,CancellationToken token) =>
        ReadIndex(input,start,length,false,token).Entries;

    internal static PimgContainer ReadPimg(Stream input, CancellationToken token) =>
        ReadIndex(input, 0, input.Length, false, token, pimg: true).Pimg ?? throw Bad("缺少图层索引。");

    private static ResourceIndex ReadIndex(Stream input,long start,long length,bool includeModel,CancellationToken token,
        bool pimg = false)
    {
        if(start<0 || start>input.Length || length<40 || length>input.Length-start)throw Bad("容器头或边界不符。");
        var initial=ReadRange(input,start,(int)Math.Min(length,56));
        if(!initial.AsSpan().StartsWith("PSB\0"u8))throw Bad("容器标记不符。");
        int version=BinaryPrimitives.ReadUInt16LittleEndian(initial.AsSpan(4));
        int minimum=HeaderLength(version),flags=BinaryPrimitives.ReadUInt16LittleEndian(initial.AsSpan(6));
        if(length<minimum || (flags&~3)!=0)throw Bad("容器版本或保护标志待支持。");

        ResourceIndex ReadTables(int mask,uint key)
        {
            token.ThrowIfCancellationRequested();
            var header=initial.AsSpan(0,minimum).ToArray();
            var protection=new TableMask(key);
            if((mask&1)!=0)protection.Apply(header.AsSpan(8,version==4?48:32),token);
            int limit=BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(32));
            if(limit<=minimum || limit>length || limit>MaxIndexLength)throw Bad("索引长度越界。");
            var index=ReadRange(input,start,limit);
            header.CopyTo(index,0);
            if((mask&2)!=0)
            {
                int first=BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
                int stop=BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(24));
                if(first<minimum || stop<=first || stop>limit)throw Bad("保护表范围越界。");
                protection.Apply(index.AsSpan(first,stop-first),token);
            }
            if (pimg) return new([], null, null, null, PsbScenario.ReadPimgIndex(index, input, version, token));
            var entries=PsbScenario.ReadResourceIndex(index,length,version,includeModel,token,out var model,out bool embeddedTextures,out var pose);
            return new(entries,model,version==2 && mask==2 && (flags&1)==0 && model!=null && embeddedTextures?index:null,pose);
        }

        // Some repacked v3 images retain the header mask flag after the offsets
        // have been restored. Verify their checksum before trying the plain index.
        bool plainV3Header=version==3 && flags==1 &&
            MappedPayload.Adler(initial.AsSpan(8,32))==BinaryPrimitives.ReadUInt32LittleEndian(initial.AsSpan(40));
        InvalidDataException? error=null;
        if(flags==0 || version==2 || plainV3Header)
        {
            try
            {
                var plain=ReadTables(0,0);
                if(!plainV3Header || plain.HasEntries)return plain;
            }
            catch(InvalidDataException ex) when(ex.Message != "not-pimg"){error=ex;}
            catch(DecoderFallbackException) when(version==2 || plainV3Header){error=Bad("明文名称表无效。");}
        }
        if(flags!=0 || version==2)
        {
            int mask=version==2?2:flags;
            foreach(uint key in TableKeys)
            {
                try
                {
                    var result=ReadTables(mask,key);
                    if(result.HasEntries)return result;
                }
                catch(InvalidDataException ex) when(ex.Message != "not-pimg"){error??=ex;}
                catch(DecoderFallbackException){}
            }
            if(version==2 && RecoverLegacyV2Index(input,start,length,initial,ReadTables,token) is {} recovered)return recovered;
            if(flags!=0)throw Bad("已登记的表参数均未通过索引校验。");
        }
        throw error??Bad("资源索引待核。");
    }

    private static ResourceIndex? RecoverLegacyV2Index(Stream input,long start,long length,byte[] header,
        Func<int,uint,ResourceIndex> readTables,CancellationToken token)
    {
        int names=BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
        int chunks=BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(24));
        int indexEnd=BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(32));
        int root=BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(36));
        if(names<40 || root<=names || chunks<=root || chunks>indexEnd || indexEnd>length || indexEnd>MaxIndexLength)
            return null;
        int nameLength=root-names;
        const int maxProbeBytes=64*1024;
        const int maxNameWork=64*1024*1024;
        if(nameLength is <12 or >maxProbeBytes)return null;

        // Some v2 writers mask the name, object and string tables even with a zero flag word.
        // A compact trie starts with a two-byte array count. Each possible first mask word can
        // be derived from that packed header, then checked against the complete trie and index.
        byte[] encrypted=ReadRange(input,start+names,nameLength+1);
        uint first=BinaryPrimitives.ReadUInt32LittleEndian(encrypted);
        Span<byte> prefix=stackalloc byte[Math.Min(32,nameLength)];
        byte[] probe=new byte[encrypted.Length];
        foreach(int width in new[]{2,1,3,4})
        {
            int remaining=maxNameWork;
            foreach(uint word in LegacyV2MaskWords(first,nameLength,width))
            {
                token.ThrowIfCancellationRequested();
                uint key=TableMask.FirstWordKey(word);
                var mask=new TableMask(key);
                encrypted.AsSpan(0,prefix.Length).CopyTo(prefix);
                mask.Apply(prefix,token);
                if(!PlausibleLegacyTriePrefix(prefix,nameLength,width))continue;

                remaining-=probe.Length;
                if(remaining<0)break;
                encrypted.CopyTo(probe,0);
                mask=new TableMask(key);
                mask.Apply(probe,token);
                if(!PsbScenario.HasCompleteNameTrie(probe,token))continue;
                try
                {
                    var result=readTables(2,key);
                    if(result.HasEntries)return result;
                }
                catch(InvalidDataException){}
                catch(DecoderFallbackException){}
            }
        }
        return null;
    }

    private static IEnumerable<uint> LegacyV2MaskWords(uint first,int nameLength,int width)
    {
        int maxCount=Math.Min(ushort.MaxValue,(nameLength-9)/(width+1));
        uint tag=0x0eu | ((uint)(12+width)<<24);
        for(int count=1;count<=maxCount;count++)
        {
            uint word=first^(tag|((uint)count<<8));
            if(word>=0x01000000)yield return word;
        }
        // The mask stream advances as soon as a shifted word reaches zero, so
        // the first word may occupy fewer than four bytes.
        for(int count=1;count<=maxCount;count++)
        {
            uint word=(first^(0x0eu|((uint)count<<8)))&0x00ffffff;
            if(word>=0x00010000)yield return word;
        }
        for(uint low=0;low<=byte.MaxValue;low++)
        {
            uint word=(first^(0x0eu|(low<<8)))&0x0000ffff;
            if(word>=0x100)yield return word;
        }
        yield return (first^0x0eu)&0xff;
    }

    private static bool PlausibleLegacyTriePrefix(ReadOnlySpan<byte> prefix,int nameLength,int width)
    {
        if(prefix[0]!=0x0e || prefix[3]!=12+width)return false;
        int count=BinaryPrimitives.ReadUInt16LittleEndian(prefix[1..]);
        if(count==0 || count>(nameLength-9)/(width+1))return false;
        int stop=4+Math.Min(count,(prefix.Length-4)/width)*width;
        for(int at=4;at<stop;at+=width)
        {
            uint value=0;
            for(int i=0;i<width;i++)value|=(uint)prefix[at+i]<<(8*i);
            if(value>=count)return false;
        }
        return true;
    }

    private static byte[] ReadRange(Stream input,long start,int count)
    {
        if(start<0 || start>input.Length || count<0 || count>input.Length-start)throw Bad("读取区段越界。");
        input.Position=start;
        byte[] bytes=new byte[count];
        input.ReadExactly(bytes);
        return bytes;
    }

    private struct TableMask(uint key)
    {
        private const uint First=0x075bcd15;
        private uint a=First,b=0x159a55e5,c=0x1f123bb5,d=key,pending;

        internal static uint FirstWordKey(uint word)
        {
            uint mixed=First^(First<<11);
            uint shiftedKey=word^mixed^(mixed>>8);
            return shiftedKey^(shiftedKey>>19);
        }
        internal void Apply(Span<byte> data,CancellationToken token)
        {
            for(int i=0;i<data.Length;i++)
            {
                if((i&65535)==0)token.ThrowIfCancellationRequested();
                if(pending==0)
                {
                    uint mixed=a^(a<<11);
                    pending=mixed^d^(mixed>>8)^(d>>19);
                    a=b;b=c;c=d;d=pending;
                }
                data[i]^=(byte)pending;
                pending>>=8;
            }
        }
    }

    private static (string Name,string Format,byte[] Body) Decode(PsbResourceEntry entry,byte[] body,CancellationToken token)
    {
        if(entry.Texture)return (entry.Name+".png",entry.Format,PgdPng.Encode(DecodeTexture(entry,body,token),token));
        var data=body.AsSpan();
        if(data.Length>=20 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8) &&
            BinaryPrimitives.ReadUInt32LittleEndian(data[4..])+8L==data.Length)
            return (Path.ChangeExtension(entry.Name,".webp"),"WebP",body);
        if(TlgImage.HasSignature(data))
            return (Path.ChangeExtension(entry.Name,".tlg"),"TLG",body);
        if(data.StartsWith(PngSignature))return (Path.ChangeExtension(entry.Name,".png"),"PNG",body);
        if(data.StartsWith(new byte[]{255,216,255}))return (Path.ChangeExtension(entry.Name,".jpg"),"JPEG",body);
        if(entry.Format=="layer")throw Bad("图层载荷标记待核。");
        return (entry.Name,"资源块",body);
    }

    private static PgdRaster DecodeTexture(PsbResourceEntry entry,byte[] input,CancellationToken token)
    {
        int width=entry.CroppedWidth,height=entry.CroppedHeight,fullWidth=entry.Width,fullHeight=entry.Height;
        byte[] pixels;
        if(entry.Format=="RL")
        {
            pixels=ExpandRuns(input,width,height,token);
        }
        else if(entry.Format=="DXT5")
        {
            long fullBytes=16L*((fullWidth+3)/4)*((fullHeight+3)/4);
            long croppedBytes=16L*((width+3)/4)*((height+3)/4);
            if(input.Length==croppedBytes)
            {
                pixels=new byte[width*height*4];
                LegacyPictures.DdsBlocks(input,width,height,5,pixels,token);
            }
            else if(input.Length==fullBytes)
            {
                byte[] full=new byte[fullWidth*fullHeight*4];
                LegacyPictures.DdsBlocks(input,fullWidth,fullHeight,5,full,token);
                pixels=new byte[width*height*4];
                for(int y=0;y<height;y++)full.AsSpan(y*fullWidth*4,width*4).CopyTo(pixels.AsSpan(y*width*4));
            }
            else throw Bad("DXT5 压缩块数与纹理尺寸不符。");
        }
        else
        {
            int depth=entry.Format switch {"RGBA8"=>4,"A8L8" or "RGBA4444"=>2,"L8"=>1,_=>throw Bad("纹理编码 "+entry.Format+" 待支持。")};
            int stride=fullWidth*depth;
            if((long)stride*(height-1)+width*depth>input.Length || input.Length>(long)stride*fullHeight)
                throw Bad("纹理数据与行宽不符。");
            pixels=new byte[width*height*4];
            for(int y=0;y<height;y++)
            {
                token.ThrowIfCancellationRequested();
                var row=input.AsSpan(y*stride,width*depth);
                var output=pixels.AsSpan(y*width*4,width*4);
                if(depth==4){row.CopyTo(output);continue;}
                for(int x=0;x<width;x++)
                {
                    var p=output.Slice(x*4,4);
                    int at=x*depth;
                    if(entry.Format=="RGBA4444")
                    {
                        int color=BinaryPrimitives.ReadUInt16LittleEndian(row[at..]);
                        for(int c=0;c<4;c++)p[c]=(byte)(((color>>(4*c))&15)*17);
                    }
                    else
                    {
                        p[0]=p[1]=p[2]=row[at];
                        p[3]=depth==2?row[at+1]:(byte)255;
                    }
                }
            }
        }
        return new PgdRaster{Width=width,Height=height,Bgra=pixels};
    }

    private static byte[] ExpandRuns(ReadOnlySpan<byte> input,int width,int height,CancellationToken token)
    {
        byte[] output=new byte[width*height*4];
        int p=0,written=0;
        while(p<input.Length && written<output.Length)
        {
            if((written&16383)==0)token.ThrowIfCancellationRequested();
            int flag=input[p++];
            bool repeat=(flag&128)!=0;
            int bytes=4*((flag&127)+(repeat?3:1));
            int take=repeat?4:bytes;
            if(take>input.Length-p || bytes>output.Length-written)throw Bad("RL 纹理游程越界。");
            var data=input.Slice(p,take);
            if(repeat)
            {
                for(int at=0;at<bytes;at+=4)data.CopyTo(output.AsSpan(written+at,4));
            }
            else data.CopyTo(output.AsSpan(written,bytes));
            p+=take;
            written+=bytes;
        }
        if(written!=output.Length || p!=input.Length)throw Bad("RL 纹理长度不符。");
        return output;
    }
}
