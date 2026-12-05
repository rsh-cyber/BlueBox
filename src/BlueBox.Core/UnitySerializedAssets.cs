using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record UnityObject(long Id, int Type, long Offset, long Size, UnityTypeNode[]? Tree, string? ScriptHash);

    private sealed record UnityAssetIndex(DirectoryReader Reader, UnityVersion Unity, int Format,
        int Platform, bool BigEndian, bool HasTypeTree, List<UnityObject> Objects, string[] Externals)
    {
        internal string Name => Reader.BundleView?.Member.Name ?? Reader.FileName;

        internal UnityFields Fields(UnityObject obj) => new(Reader, obj.Offset, obj.Size, BigEndian, Format);
    }

    private readonly record struct UnityVersion(int Major, int Minor, int Patch)
    {
        internal bool AtLeast(int major, int minor = 0) => Major > major || Major == major && Minor >= minor;

        internal static UnityVersion Parse(string text)
        {
            ReadOnlySpan<char> rest = text;
            int major = TakeNumber(ref rest);
            TakeDot(ref rest);
            int minor = TakeNumber(ref rest);
            TakeDot(ref rest);
            int patch = TakeNumber(ref rest);
            Check(major is >= 2 and <= 9999 || major == 0 && minor == 0 && patch == 0);
            return new(major, minor, patch);
        }

        private static void TakeDot(ref ReadOnlySpan<char> text)
        {
            Check(!text.IsEmpty && text[0] == '.');
            text = text[1..];
        }

        private static int TakeNumber(ref ReadOnlySpan<char> text)
        {
            int length = 0;
            while (length < text.Length && char.IsAsciiDigit(text[length])) length++;
            Check(int.TryParse(text[..length], NumberStyles.None, CultureInfo.InvariantCulture, out int value));
            text = text[length..];
            return value;
        }
    }

    internal static bool UnityAssetsHeader(ReadOnlySpan<byte> data,long length)
    {
        if(data.Length<20)return false;
        int version=BinaryPrimitives.ReadInt32BigEndian(data[8..]);
        if(version is <9 or >22 || data[16]>1 || data[17]!=0 || data[18]!=0 || data[19]!=0)return false;
        if(version==22 && data.Length<48)return false;
        var (meta,end,body)=UnityHeader(data,version);
        return meta>0 && end==length && body>=meta && body<=length &&
            body>=(version==22?48:20) && body<=32*1024*1024;
    }

    private static (long Meta,long Length,long Body) UnityHeader(ReadOnlySpan<byte> data,int version)
    {
        if(version==22)
            return (BinaryPrimitives.ReadUInt32BigEndian(data[20..]),BinaryPrimitives.ReadInt64BigEndian(data[24..]),
                BinaryPrimitives.ReadInt64BigEndian(data[32..]));
        return (BinaryPrimitives.ReadUInt32BigEndian(data),BinaryPrimitives.ReadUInt32BigEndian(data[4..]),
            BinaryPrimitives.ReadUInt32BigEndian(data[12..]));
    }

    private static void ReadUnityAssets(DirectoryReader reader)
    {
        var index = ReadUnityAssetIndex(reader);
        var paths = new UnityVirtualPaths([index.Name]);
        if (reader.BundleView == null) AddUnityResourceManagerPaths(index, paths);
        AddUnityContainerPaths(index, paths);
        ReadUnityObjects(index, paths);
    }

    private static void ReadUnityAssetMembers(List<DirectoryReader> children)
    {
        var indexes = new List<UnityAssetIndex>(children.Count);
        foreach (var child in children)
        {
            try { indexes.Add(ReadUnityAssetIndex(child)); }
            catch (Exception e) when (IsInvalidUnityObject(e))
            {
                child.Add(child.BundleView!.Member.Name, 0, child.Length, Storage.UnityObjectPending,
                    mask: Encoding.UTF8.GetBytes(e.Message));
            }
        }
        var paths = new UnityVirtualPaths(indexes.Select(index => index.Name));
        foreach (var index in indexes) AddUnityContainerPaths(index, paths);
        foreach (var index in indexes) ReadUnityObjects(index, paths);
    }

    private static byte[] ReadUnityAssetHeader(DirectoryReader reader)
    {
        int count = (int)Math.Min(reader.Length, 48);
        return reader.BundleView is { } view ? view.Pack.Read(view.Member.Offset, count, headerOnly: true) : reader.Read(0, count);
    }

    private static UnityAssetIndex ReadUnityAssetIndex(DirectoryReader reader, byte[]? header = null)
    {
        header ??= reader.Read(0, (int)Math.Min(reader.Length, 48));
        Check(UnityAssetsHeader(header, reader.Length));
        int version = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
        var (_, _, body) = UnityHeader(header, version);
        var metadata = new UnityFields(reader.Read(0, (int)body), header[16] != 0, version, version == 22 ? 48 : 20);
        var unity = UnityVersion.Parse(metadata.CString(96));
        int platform = metadata.Int();
        bool trees = version < 13 || metadata.Flag();
        int typeCount = UnityCount(metadata.Int(), 65535);
        var types = new (int Id, UnityTypeNode[]? Tree, string? ScriptHash)[typeCount];
        var legacyTypes = new Dictionary<int, (UnityTypeNode[]? Tree, string? ScriptHash)>();
        for (int i = 0; i < typeCount; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            types[i] = ReadUnityType(metadata, trees, false, reader.Cancellation);
            if (version < 16) legacyTypes.TryAdd(types[i].Id, (types[i].Tree, types[i].ScriptHash));
        }

        bool widePathIds = version >= 14 || metadata.Int() != 0;
        int count = UnityCount(metadata.Int());
        var objects = new List<UnityObject>(count);
        var seen = new HashSet<long>();
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            if (version >= 14) metadata.Align();
            long id = widePathIds ? metadata.Long() : metadata.Int();
            long delta = metadata.Offset(), size = metadata.UInt();
            int type = metadata.Int();
            Check(seen.Add(id) && delta >= 0 && delta <= reader.Length - body && size <= reader.Length - body - delta);
            int classId;
            UnityTypeNode[]? tree;
            string? scriptHash;
            if (version >= 16)
            {
                Check((uint)type < types.Length);
                (classId, tree, scriptHash) = types[type];
            }
            else
            {
                classId = (ushort)metadata.Short();
                (tree, scriptHash) = legacyTypes.GetValueOrDefault(type);
            }
            if (version < 17) metadata.Skip(2);
            if (version is 15 or 16) metadata.Flag();
            if (classId is 28 or 49 or 83 or 114 or 115 or 128 or 142 or 147 || reader.BundleView != null)
                objects.Add(new(id, classId, body + delta, size, tree, scriptHash));
        }

        if (version >= 11)
        {
            int scripts = UnityCount(metadata.Int());
            for (int i = 0; i < scripts; i++)
            {
                metadata.Skip(4);
                if (version >= 14) metadata.Align();
                metadata.Skip(version >= 14 ? 8 : 4);
            }
        }
        var externals = new string[UnityCount(metadata.Int())];
        for (int i = 0; i < externals.Length; i++)
        {
            metadata.CString(1024);
            metadata.Skip(20);
            externals[i] = metadata.CString(1024);
        }
        if (version >= 20 && metadata.Remaining >= 4)
        {
            int references = UnityCount(metadata.Int(), 65535);
            for (int i = 0; i < references; i++)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                ReadUnityType(metadata, trees, true, reader.Cancellation);
            }
        }
        metadata.CString(1024);
        return new(reader, unity, version, platform, metadata.BigEndian, trees, objects, externals);
    }

    private static int UnityCount(int count, int limit = 200000)
    {
        Check(count >= 0 && count <= limit);
        return count;
    }

    private static bool IsInvalidUnityObject(Exception e) =>
        e is IOException or InvalidDataException or OverflowException or DecoderFallbackException or UnauthorizedAccessException;

    internal static Dictionary<(int Class, long PathId, long Offset, long Size), UnityScriptObject> IndexUnityScriptObjects(
        FileStream source, string root, CancellationToken token, int maxObjects = 200000)
    {
        var result = new Dictionary<(int Class, long PathId, long Offset, long Size), UnityScriptObject>();
        var reader = new DirectoryReader(source, token, root);
        if (HasUnityFsSignature(reader.Read(0, (int)Math.Min(48L, reader.Length)), out _))
        {
            using var pack = ReadUnityFsIndex(reader);
            foreach (var member in pack.Members)
            {
                token.ThrowIfCancellationRequested();
                if (member.Length < 20 || member.Name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) ||
                    member.Name.EndsWith(".resource", StringComparison.OrdinalIgnoreCase)) continue;
                var child = new DirectoryReader(source, token, root, new(pack, member));
                try { Add(child, member.Offset); }
                catch (Exception error) when (IsInvalidUnityObject(error)) { }
            }
        }
        else Add(reader, 0);
        return result;

        void Add(DirectoryReader member, long origin)
        {
            byte[] header = ReadUnityAssetHeader(member);
            if (!UnityAssetsHeader(header, member.Length)) return;
            var index = ReadUnityAssetIndex(member, header);
            foreach (var item in index.Objects)
            {
                token.ThrowIfCancellationRequested();
                if (item.Type is not (114 or 115)) continue;
                Check(result.Count < maxObjects);
                result.TryAdd((item.Type, item.Id, checked(item.Offset + origin), item.Size), ReadUnityScriptObject(index, item, null));
            }
        }
    }

    private static UnityScriptObject ReadUnityFixedScriptObject(UnityAssetIndex index, UnityObject obj, UnityScriptObject result)
    {
        try
        {
            var fields = index.Fields(obj);
            SkipUnityObjectPrefix(index, fields, named: true);
            if (obj.Type == 115)
            {
                string scriptName = fields.AlignedString();
                int? order = index.Unity.AtLeast(3, 4) ? fields.Int() : null;
                string hash = Convert.ToHexString(fields.Bytes(index.Unity.AtLeast(5) ? 16 : 4));
                if (!index.Unity.AtLeast(3)) fields.AlignedString();
                string className = fields.AlignedString();
                string scriptNamespace = index.Unity.AtLeast(3) ? fields.AlignedString() : "";
                string assembly = fields.AlignedString();
                if (!index.Unity.AtLeast(2018, 2))
                {
                    fields.Flag(); // m_IsEditorScript in older players.
                    if (fields.Remaining > 0) fields.Align();
                }
                Check(fields.Remaining == 0);
                return result with { Name = scriptName, ExecutionOrder = order, PropertiesHash = hash,
                    ClassName = className, Namespace = scriptNamespace, AssemblyName = assembly };
            }

            Check(obj.Type == 114);
            int editorPrefix = fields.Position;
            int pathSize = fields.Version >= 14 ? 8 : 4;
            fields.Skip(4 + pathSize); // m_GameObject.
            fields.Skip(1); // m_Enabled.
            fields.Align();
            int fileId = fields.Int();
            long pathId = pathSize == 8 ? fields.Long() : fields.Int();
            string name = fields.AlignedString();
            string? member = fileId == 0 ? index.Name :
                fileId > 0 && fileId <= index.Externals.Length ? index.Externals[fileId - 1] : null;
            return result with { Name = name, ManagedFormat = index.Format, ManagedBigEndian = index.BigEndian,
                ManagedEditorPrefixBytes = editorPrefix, Script = pathId != 0 && member != null ? new(fileId, pathId, member) : null };
        }
        catch (Exception error) when (IsInvalidUnityObject(error)) { return result; }
    }

    private static void ReadUnityObjects(UnityAssetIndex index, UnityVirtualPaths paths)
    {
        var reader = index.Reader;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in index.Objects)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            if (item.Type is 142 or 147) continue;
            if (item.Type is not (28 or 49 or 83))
            {
                string fallback = reader.BundleView != null ? item.Id.ToString("X16", CultureInfo.InvariantCulture) :
                    item.Id.ToString("D4", CultureInfo.InvariantCulture) + " [" + item.Type + "]";
                reader.Add(fallback, item.Offset, item.Size);
                if (item.Type is 114 or 115)
                {
                    var scriptPath = paths.Find(index.Name, item.Id);
                    reader.Rows[^1] = reader.Rows[^1] with
                    {
                        UnityClassId = item.Type,
                        VirtualPath = scriptPath?.Path,
                        VirtualPathSource = scriptPath?.Source,
                        UnityScript = ReadUnityScriptObject(index, item, scriptPath?.Path)
                    };
                }
                continue;
            }

            var hint = paths.Find(index.Name, item.Id);
            string name = hint?.Path ?? item.Id.ToString("D4", CultureInfo.InvariantCulture) + " [" + item.Type + "]";
            int first = reader.Rows.Count;
            try
            {
                var fields = index.Fields(item);
                if (item.Type == 28 && item.Tree != null)
                {
                    var texture = ReadUnityTextureTree(fields, item.Tree, reader.Cancellation);
                    name = UniqueUnityName(hint?.Path ?? SafeUnityName(texture.Name) ?? name, item.Id, names);
                    AddUnityTexture(reader, texture, name, item);
                }
                else
                {
                    SkipUnityObjectPrefix(index, fields, named: true);
                    string original = fields.AlignedString();
                    name = UniqueUnityName(hint?.Path ?? SafeUnityName(original) ?? name, item.Id, names);
                    switch (item.Type)
                    {
                        case 28:
                            AddUnityTexture(reader, ReadUnityTextureLayout(fields, original, index.Unity), name, item);
                            break;
                        case 49:
                            long size = fields.UInt();
                            Check(size <= item.Size - fields.Position);
                            bool encrypted = reader.BundleView != null && item.Tree != null &&
                                item.Tree.Any(node => node.Name == "m_Script" && (node.Flags & 0x04000000) != 0);
                            reader.Add(name, item.Offset + fields.Position, size,
                                encrypted ? Storage.UnityFsEncryptedText : Storage.Plain);
                            break;
                        case 83:
                            AddUnityAudio(reader, fields, name, item.Offset, item.Size);
                            break;
                    }
                }
                for (int i = first; i < reader.Rows.Count; i++)
                    reader.Rows[i] = reader.Rows[i] with { VirtualPath = hint?.Path, VirtualPathSource = hint?.Source, UnityClassId = item.Type };
            }
            catch (Exception e) when (IsInvalidUnityObject(e))
            {
                reader.Rows.RemoveRange(first, reader.Rows.Count - first);
                reader.Add(name, item.Offset, item.Size, Storage.UnityObjectPending, mask: Encoding.UTF8.GetBytes(e.Message));
            }
        }
    }

    private static string UniqueUnityName(string name, long id, HashSet<string> used)
    {
        if (used.Add(name)) return name;
        string extension = Path.GetExtension(name);
        string duplicate = name[..(name.Length - extension.Length)] + "-" + id.ToString(CultureInfo.InvariantCulture) + extension;
        Check(used.Add(duplicate));
        return duplicate;
    }

    private static string? SafeUnityName(string name)
    {
        if (name.Length == 0) return null;
        try { return CatalogArchives.SafeName(name); }
        catch (Exception e) when (e is InvalidDataException or ArgumentException) { return null; }
    }

    private static void SkipUnityObjectPrefix(UnityAssetIndex index, UnityFields fields, bool named)
    {
        // Player builds omit the editor-only Object and EditorExtension fields.
        if (index.Platform != -2) return;
        fields.Skip(4);
        if (!named) return;
        int pointerSize = fields.Version >= 14 ? 12 : 8;
        fields.Skip(pointerSize * (index.Unity.AtLeast(2018, 3) ? 3 : 2));
    }

    private static SourceRegion UnityExternal(DirectoryReader reader,string name,long at,long size)
    {
        Check(name.Length>0 && at>=0 && size>0);
        if(reader.BundleView!=null)return reader.BundleView.Pack.Resolve(name,at,size);
        string dir=Path.GetDirectoryName(reader.PathName)!;
        string path=SafeFiles.Child(dir,name);
        ProjectOrganizer.CheckPath(reader.Root,path);
        if(!File.Exists(path))throw new InvalidDataException("缺少 Unity 外置资源 "+name+"。");
        long length=new FileInfo(path).Length;
        Check(at<=length && size<=length-at);
        return new(path,at,size);
    }

    private static byte[] UnityRegionBytes(DirectoryReader reader,SourceRegion region,int count)
    {
        Check(count>=0 && count<=region.Length && count<=LegacyCompression.MaxOutput);
        if(reader.BundleView!=null)return reader.BundleView.Pack.Read(region.Offset,count);
        using var file=File.OpenRead(region.Path);
        Check(region.Offset<=file.Length-count);
        file.Position=region.Offset;
        byte[] bytes=new byte[count];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static byte[] RestoreUnityTexture(DirectoryReader reader,Entry entry,CancellationToken token)
    {
        var frame = entry.Frame!;
        int count = LegacyPictures.UnityTextureByteCount(frame.Width, frame.Height, frame.Depth);
        Check(count <= entry.Length);
        byte[] pixels=entry.Method==Storage.UnityFsTexture?reader.UnityBundle!.Read(entry.Offset,count):
            entry.Regions==null?reader.Read(entry.Offset,count,LegacyCompression.MaxOutput):UnityRegionBytes(reader,entry.Regions[0],count);
        return LegacyPictures.UnityTexture(frame.Width, frame.Height, frame.Depth, pixels, token);
    }

    private sealed class UnityFields
    {
        private readonly DirectoryReader? reader;
        private readonly long origin;
        private readonly int length;
        private byte[] data;
        private int start;

        internal int Version { get; }
        internal bool BigEndian { get; }
        internal int Position { get; private set; }
        internal int Remaining => length - Position;

        internal UnityFields(byte[] bytes, bool big, int version, int position = 0)
        {
            data = bytes;
            length = bytes.Length;
            Position = position;
            BigEndian = big;
            Version = version;
        }

        internal UnityFields(DirectoryReader source, long offset, long size, bool big, int version)
        {
            reader = source;
            origin = offset;
            length = (int)Math.Min(size, int.MaxValue);
            data = [];
            BigEndian = big;
            Version = version;
        }

        internal void Skip(int count)
        {
            Check(count >= 0 && count <= Remaining);
            Position += count;
        }

        internal void Align() => Skip((-Position) & 3);

        private ReadOnlySpan<byte> Peek(int count)
        {
            Check(count >= 0 && count <= Remaining);
            if (reader != null && (Position < start || Position - start > data.Length - count))
            {
                data = reader.Read(origin + Position, Math.Min(Remaining, Math.Max(4096, count)));
                start = Position;
            }
            return data.AsSpan(Position - start, count);
        }

        internal ReadOnlySpan<byte> Bytes(int count)
        {
            var result = Peek(count);
            Position += count;
            return result;
        }

        internal uint UInt() => unchecked((uint)ReadUnityInt(Bytes(4), BigEndian));

        internal int Int() => ReadUnityInt(Bytes(4), BigEndian);

        internal short Short()
        {
            var word = Bytes(2);
            return BigEndian ? BinaryPrimitives.ReadInt16BigEndian(word) : BinaryPrimitives.ReadInt16LittleEndian(word);
        }

        internal long Long()
        {
            var word = Bytes(8);
            return BigEndian ? BinaryPrimitives.ReadInt64BigEndian(word) : BinaryPrimitives.ReadInt64LittleEndian(word);
        }

        internal long Offset() => Version == 22 ? Long() : UInt();

        internal bool Flag()
        {
            int value = Bytes(1)[0];
            Check(value <= 1);
            return value != 0;
        }

        internal string CString(int limit)
        {
            var bytes = Peek(Math.Min(limit + 1, Remaining));
            int end = bytes.IndexOf((byte)0);
            Check(end >= 0);
            Position += end + 1;
            return UnityUtf8.GetString(bytes[..end]);
        }

        internal string String(int limit)
        {
            int size = Int();
            Check(size >= 0 && size <= limit);
            return UnityUtf8.GetString(Bytes(size));
        }

        internal string AlignedString(int limit = 1024)
        {
            string text = String(limit);
            Align();
            return text;
        }
    }
}
