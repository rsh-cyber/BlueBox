using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class Task023UnityObjectsTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-023 Unity 5.3 streamed RGB24 preserves orientation", () =>
        {
            string path = FixturePath(root, "unity53", "shared.assets");
            File.WriteAllBytes(Path.ChangeExtension(path, ".assets.resS"), [0, 0, 0, 0, 10, 20, 30, 40, 50, 60]);
            WriteAssets(path, "5.3.7f1", 15, [(28, 3, Texture("5.3", 3, 1, 2, [], "shared.assets.resS", 4, 6))]);
            AssertPng(Read(path).Single(), 1, 2, [40, 50, 60, 255, 10, 20, 30, 255]);
        });
        test("TASK-023 Unity 2019.4 inline RGBA keeps all four channels", () =>
        {
            string path = FixturePath(root, "unity2019", "resources.assets");
            WriteAssets(path, "2019.4.20f1", 21, [(28, 7, Texture("2019.4", 4, 1, 1, [12, 34, 56, 78]))]);
            AssertPng(Read(path).Single(), 1, 1, [12, 34, 56, 78]);
        });
        test("TASK-023 Unity 2021 streamed R8 skips a nonempty platform blob", () =>
        {
            string path = FixturePath(root, "unity2021", "shared.assets");
            File.WriteAllBytes(Path.ChangeExtension(path, ".assets.resS"), [0, 0, 0, 25, 200]);
            WriteAssets(path, "2021.3.18f1", 22, [(28, 9, Texture("2021.3", 63, 2, 1, [], "shared.assets.resS", 3, 2))]);
            AssertPng(Read(path).Single(), 2, 1, [25, 25, 25, 255, 200, 200, 200, 255]);
        });
        test("TASK-023 Unity 2022.3 mipmap limit fields and RG16 channels", () =>
        {
            string path = FixturePath(root, "unity2022", "test.assets");
            WriteAssets(path, "2022.3.21f1", 22, [(28, 1, Texture("2022.3", 62, 1, 1, [47, 132]))]);
            AssertPng(Read(path).Single(), 1, 1, [47, 132, 0, 255]);
        });
        test("TASK-023 Unity TypeTree locates reordered fields and aligned arrays", () =>
        {
            string path = FixturePath(root, "unity-tree", "changed.assets");
            var tree = new (byte Level, string Type, string Name, int Size, int Flags)[]
            {
                (0, "Texture2D", "Base", -1, 0), (1, "string", "m_Name", -1, 0x4000),
                (1, "vector", "m_NewVariableField", -1, 0), (2, "Array", "Array", -1, 0x4000),
                (3, "int", "size", 4, 0), (3, "UInt8", "data", 1, 0),
                (1, "int", "m_TextureFormat", 4, 0), (1, "int", "m_Height", 4, 0),
                (1, "TypelessData", "image data", -1, 0x4000), (2, "Array", "Array", -1, 0),
                (3, "int", "size", 4, 0), (3, "UInt8", "data", 1, 0), (1, "int", "m_Width", 4, 0)
            };
            byte[] body = Bytes(w =>
            {
                WriteString(w, "changed");
                w.Write(3); w.Write(new byte[] { 13, 19, 22 }); Align(w);
                w.Write(3); w.Write(1); w.Write(3); w.Write(new byte[] { 81, 92, 103 }); Align(w);
                w.Write(1);
            });
            WriteAssets(path, "2023.2.6f1", 22, [(28, 8, body)], tree: tree);
            AssertPng(Read(path).Single(), 1, 1, [81, 92, 103, 255]);
        });
        test("TASK-023 Unity PNG decodes Alpha8 and DXT alpha channels", () =>
        {
            AssertPng(LegacyPictures.UnityTexture(1, 1, 1, [91], default), 1, 1, [255, 255, 255, 91]);
            AssertPng(LegacyPictures.UnityTexture(1, 1, 10, [0, 0xf8, 0, 0, 0, 0, 0, 0], default), 1, 1, [255, 0, 0, 255]);
            AssertPng(LegacyPictures.UnityTexture(1, 1, 12, [51, 15, 0, 0, 0, 0, 0, 0, 0xe0, 7, 0, 0, 0, 0, 0, 0], default),
                1, 1, [0, 255, 0, 51]);
        });
        test("TASK-023 Unity BC7 matches reference pixels in all eight modes and the reserved mode", () =>
        {
            // RGBA is from the independently compiled bcdec v0.985 reference, with its rows reversed for Unity.
            (string Block, string Rgba)[] blocks =
            [
                ("DF59718D9DD300C07492EA64AB4FB7EB",
                    "973E5FFF630094FFA44D53FFC6E700FF973E5FFFB05C46FFCFDE00FFD9D400FF973E5FFFD9D400FFCFDE00FF8A9C9DFFE2CB00FFC6E700FF95AC8DFFADCE6BFF"),
                ("E2D3DD3D08DBF0DBA93F4573101F84B5",
                    "54A185FFB68A91FFCB9F98FF6469B8FF3CF13CFF6C4FD1FF4E226EFF623675FF5C84A0FF7434E9FF774B7CFFA2768AFF623675FF54A185FF44D654FFA2768AFF"),
                ("1C7C6F522B5D0B651A782EA2D2157168",
                    "F7D600FF7852A0FF94A510FF6B29E7FFF7D600FFF2BAA6FF94A510FF6B29E7FFF2BAA6FFF2BAA6FFD6638CFF7DB065FFF7D600FFAB8979FF52D652FFAB8979FF"),
                ("78052A12C41758036895E45E8E8CB054",
                    "1D959FFF1D959FFF1D959FFF246AC8FF03BFB5FF1D959FFF1E48AFFF1E48AFFF1D959FFF10AAAAFF246AC8FF1E48AFFF10AAAAFF1E48AFFF246AC8FF1E48AFFF"),
                ("1035482FDF64BF83C8772290AD4D0993",
                    "08F77B4D3ED783C708F77B9FAD94949FAD9494B377B48C613ED783B308F77B9F77B48C61AD949489AD94948977B48CB377B48C6108F77B9F77B48C4D08F77B4D"),
                ("E0DDFA0AF571F005236CEA9579ADD78E",
                    "DB52AA27DB52C127BB567C3EEB50AA1CCB54C133CB549333EB50931CEB50C11CDB529327CB54C133EB50AA1CBB56AA3EBB567C3EBB56AA3ECB54C133BB56933E"),
                ("C0D9949DCD42881446A64A4DF4C8561B",
                    "80C977617BCC826995BC47426AD6A98277CE8B6FA6B2202888C4645599BA3E3C91BE504877CE8B6F9DB7353677CE8B6F73D0947577CE8B6F80C9776191BE5048"),
                ("805190B091A55F9C44420B737A2A091A",
                    "664896A4664896A4383592940C248E8638359294664896A40C248E860C248E86664896A4664896A4664896A482D320820C248E866D7D96CF7BB7479B7BB7479B"),
                ("0093C7D3B96CC58C54E6C44E27A3105B",
                    "00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000"),
            ];
            foreach (var item in blocks)
                AssertPng(LegacyPictures.UnityTexture(4, 4, 25, Convert.FromHexString(item.Block), default),
                    4, 4, Convert.FromHexString(item.Rgba));

            // A partial mode 6 block retains the first pixel and its non-opaque alpha.
            AssertPng(LegacyPictures.UnityTexture(1, 1, 25,
                Convert.FromHexString("40323993512866330000000000000000"), default), 1, 1, [200, 50, 20, 102]);
        });
        test("TASK-023 Unity ResourceManager uses the referenced file and signed PathID", () =>
        {
            string path = FixturePath(root, "unity-resources", "resources.assets");
            string other = Path.Combine(Path.GetDirectoryName(path)!, "shared.assets");
            string global = Path.Combine(Path.GetDirectoryName(path)!, "globalgamemanagers");
            WriteAssets(path, "2019.4.20f1", 21, [(49, -457, Text("short", "notes"))]);
            WriteAssets(other, "2019.4.20f1", 21, [(49, -457, Text("unrelated", "other"))]);
            byte[] map = Bytes(w =>
            {
                w.Write(1); WriteString(w, "internal/reports/page"); w.Write(2); w.Write(-457L);
            });
            WriteAssets(global, "2019.4.20f1", 21, [(147, 10, map)], [Path.GetFileName(other), Path.GetFileName(path)]);
            var text = Read(path).Single();
            Require(text.OriginalName == "internal/reports/page" && text.UnityVirtualPath == text.OriginalName &&
                text.UnityPathSource == "ResourceManager (147)" && text.UnityClassId == 49, "ResourceManager path proof missing");
            Require(Read(other).Single().OriginalName == "unrelated", "ResourceManager under the wrong fileID");
        });
        test("TASK-023 Unity AssetBundle maps its local PathID without flattening the path", () =>
        {
            string path = FixturePath(root, "unity-container", "catalog.assets");
            byte[] map = Bytes(w =>
            {
                WriteString(w, "catalog"); w.Write(1); w.Write(0); w.Write(41L); w.Write(1);
                WriteString(w, "assets/scenes/bg/test.png"); w.Write(0); w.Write(1); w.Write(0); w.Write(41L);
            });
            WriteAssets(path, "2019.4.20f1", 21,
                [(28, 41, Texture("2019.4", 3, 1, 1, [10, 30, 170])), (142, 52, map)]);
            var image = Read(path).Single();
            Require(image.OriginalName == "assets/scenes/bg/test.png" && image.UnityVirtualPath == image.OriginalName &&
                image.UnityPathSource == "AssetBundle (142)" && image.UnityClassId == 28, "AssetBundle path proof missing");
            AssertPng(image, 1, 1, [10, 30, 170, 255]);
        });
    }

    private static string FixturePath(string root, string folder, string name)
    {
        string path = Path.Combine(root, folder);
        Directory.CreateDirectory(path);
        return Path.Combine(path, name);
    }

    private static ResourceSlice[] Read(string path)
    {
        var rejected = new List<string>();
        var result = LegacyArchives.Read(path, "ASSETS/UNITY", default,
            (_, name, message) => rejected.Add(name + " " + message)).ToArray();
        Require(rejected.Count == 0, string.Join(" / ", rejected));
        return result;
    }

    private static void AssertPng(ResourceSlice slice, int width, int height, byte[] expected)
    {
        Require(slice.Decoded != null, "Texture was not normalized");
        AssertPng(slice.Decoded!, width, height, expected);
    }

    private static void AssertPng(byte[] png, int width, int height, byte[] expected)
    {
        Require(png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "Invalid PNG signature");
        Require(BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) == width &&
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) == height && png[24] == 8 && png[25] == 6, "Unexpected PNG IHDR");
        using var data = new MemoryStream();
        for (int at = 8; at < png.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            if (png.AsSpan(at + 4, 4).SequenceEqual("IDAT"u8)) data.Write(png, at + 8, length);
            at += length + 12;
        }
        data.Position = 0;
        using var inflate = new ZLibStream(data, CompressionMode.Decompress);
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int filter = inflate.ReadByte();
            Require(filter is 0 or 1, "Unexpected PNG filter");
            int start = y * width * 4;
            var row = rgba.AsSpan(start, width * 4);
            inflate.ReadExactly(row);
            if (filter == 1)
                for (int i = 4; i < row.Length; i++) row[i] = unchecked((byte)(row[i] + row[i - 4]));
        }
        Require(rgba.AsSpan().SequenceEqual(expected), "Unexpected RGBA bytes " + Convert.ToHexString(rgba));
    }

    private static byte[] Texture(string layout, int format, int width, int height, byte[] inline,
        string side = "", long offset = 0, uint size = 0) => Bytes(w =>
    {
        WriteString(w, "tile");
        if (layout != "5.3") { w.Write(4); w.Write(true); Align(w); }
        w.Write(width); w.Write(height); w.Write(size == 0 ? inline.Length : (int)size);
        bool wide = layout is "2021.3" or "2022.3";
        if (wide) w.Write(0);
        w.Write(format); w.Write(1); w.Write(true);
        if (layout == "5.3") w.Write(true);
        else
        {
            if (wide) w.Write(false);
            w.Write(false);
            if (layout == "2022.3") { Align(w); WriteString(w, "pixels"); }
            w.Write(false);
        }
        Align(w);
        if (layout != "5.3") w.Write(0);
        w.Write(1); w.Write(2);
        for (int i = 0; i < (layout == "5.3" ? 4 : 6); i++) w.Write(0);
        w.Write(0); w.Write(1);
        if (wide) { w.Write(5); w.Write(new byte[] { 10, 50, 60, 70, 80 }); Align(w); }
        w.Write(inline.Length); w.Write(inline);
        if (inline.Length == 0)
        {
            if (wide) w.Write(offset); else w.Write(checked((uint)offset));
            w.Write(size); WriteString(w, side);
        }
    });

    private static byte[] Text(string name, string body) => Bytes(w =>
    {
        WriteString(w, name); w.Write(body.Length); w.Write(Encoding.UTF8.GetBytes(body));
    });

    private static byte[] Bytes(Action<BinaryWriter> write)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        write(writer);
        return bytes.ToArray();
    }

    internal static void WriteAssets(string path, string unity, int version, (int Type, long Id, byte[] Body)[] objects,
        string[]? externals = null, (byte Level, string Type, string Name, int Size, int Flags)[]? tree = null)
    {
        int[] classes = objects.Select(x => x.Type).Distinct().ToArray();
        int head = version == 22 ? 48 : 20;
        byte[] meta = Bytes(w =>
        {
            WriteCString(w, unity); w.Write(19); w.Write(tree != null); w.Write(classes.Length);
            foreach (int kind in classes)
            {
                w.Write(kind);
                if (version >= 17) { w.Write(false); w.Write((short)-1); }
                w.Write(new byte[16]);
                if (tree != null)
                {
                    using var strings = new MemoryStream();
                    using var names = new BinaryWriter(strings, Encoding.UTF8, leaveOpen: true);
                    var offsets = new List<(int Type, int Name)>();
                    foreach (var node in tree)
                    {
                        int t = (int)strings.Position; WriteCString(names, node.Type);
                        int n = (int)strings.Position; WriteCString(names, node.Name);
                        offsets.Add((t, n));
                    }
                    w.Write(tree.Length); w.Write((int)strings.Length);
                    for (int i = 0; i < tree.Length; i++)
                    {
                        var node = tree[i];
                        w.Write((short)1); w.Write(node.Level); w.Write((byte)0); w.Write(offsets[i].Type); w.Write(offsets[i].Name);
                        w.Write(node.Size); w.Write(i); w.Write(node.Flags);
                        if (version >= 19) w.Write(0L);
                    }
                    w.Write(strings.ToArray());
                    if (version >= 21) w.Write(0);
                }
            }
            w.Write(objects.Length);
            int at = 0;
            foreach (var item in objects)
            {
                Align(w);
                w.Write(item.Id);
                if (version == 22) w.Write((long)at); else w.Write(at);
                w.Write(item.Body.Length); w.Write(version >= 17 ? Array.IndexOf(classes, item.Type) : item.Type);
                if (version < 16) w.Write((ushort)item.Type);
                if (version < 17) { w.Write((short)-1); w.Write(false); }
                at += (item.Body.Length + 7) & ~7;
            }
            w.Write(0);
            w.Write(externals?.Length ?? 0);
            foreach (string file in externals ?? []) { WriteCString(w, ""); w.Write(new byte[20]); WriteCString(w, file); }
            if (version >= 20) w.Write(0);
            w.Write((byte)0);
        });
        int dataAt = (head + meta.Length + 15) & ~15;
        int length = dataAt + objects.Sum(item => (item.Body.Length + 7) & ~7);
        var header = new byte[head];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8), version);
        if (version == 22)
        {
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(20), meta.Length);
            BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(24), length);
            BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(32), dataAt);
        }
        else
        {
            BinaryPrimitives.WriteInt32BigEndian(header, meta.Length);
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), length);
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(12), dataAt);
        }
        using var output = File.Create(path);
        output.Write(header); output.Write(meta); output.Write(new byte[dataAt - head - meta.Length]);
        foreach (var item in objects)
        {
            output.Write(item.Body);
            output.Write(new byte[-item.Body.Length & 7]);
        }
    }

    private static void Align(BinaryWriter writer) => writer.Write(new byte[(int)-writer.BaseStream.Position & 3]);
    private static void WriteCString(BinaryWriter w, string text) { w.Write(Encoding.UTF8.GetBytes(text)); w.Write((byte)0); }
    private static void WriteString(BinaryWriter w, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        w.Write(bytes.Length); w.Write(bytes); Align(w);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
