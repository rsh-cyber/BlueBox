using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using BlueBox.Core;

internal static class Task026PsbTests
{
    // Independent PSB writer: two-pixel RL icon, 320×480 screen, one object motion,
    // one differential timeline, and one named catalog state. The v2 trie uses 4096 slots,
    // and v4 adds empty extra tables.
    private const string V2 = "eNrtnNlzVFUQh797ZyZzs8yYZSZVKQKVPEgoHiwtIA8mxhhSAoGHVEIU0Kpg9mAWIVGJhk1lX8QNxQ23gAYwyr4vLqAgIv4F/hm+hd+9mUCFssxT3vq7dfr06e5zbnfXPM49tfVVuMCs1Bh8CrZrDGkMa4xoNFZCnOy4Q5RsxTjkkdCuMCHSiJCDRzoZZJJFjFzFPkSSqePZSfzTKE1pEeU3kdny1dKszEOq42lJV/mXUSItnTbtcCmkQfVFqFCFSXkTqtpRVYVM19pRncXqRD4zeViV51Ig2yPyPqoTZstWol7MkCxSZKl6UsaTiphDubrzmM55nLnqUDXzqNLJ85XFAu0r15sqqGMRT2hdq3MXsZBnJGvU73oW87xWKzRW6rTlLFUfnqNR2bXTobyW0aX88zEMwzAMwzAMwzAMwzAMwzAMwzAMwzCM/8f/DwB00Ec7AyxnBVvYwTt8wH4+4Uu+5iDD/MBpLnKTP/l7CnP5dRL/m3ye0tbrmcju1LxKT2+gvcSLwdweyDbWBHMXr0i+yuvyv8Yg6+hnAxvZxBss5S02s5OtbGO77D3sook9vM1e9vEu7/G+bM0M8REf8jHdfMr3NHCALzjBV3wm3zes5RDf8h2dHOaIIo4yQgs/ckz6cU5yisuc4SznOM8FXpbvEle4yk/8zC9Uc43r/Mbv3KCVP7jFam7zF3fsp2oYhmEYhmEYhmEYhmEYhmEYhmEYhmFMQiw/HiJMlHQ8MsnAIRZ88J9NDrkkSOKSRV7w6X0+xbFI3L8wwMXfFSxcamhmWIHFMSceQYJATbuvRsdVN+5fLaDJ/5bfm6EEiu4FZYwFJR0/LLh7IBVW6YD3jzO2388ucOT9x1Z33BSSyVMVUvwMoyRDXrne5umUB/PMvq/mjKtpQQK5wcUISbT0E8mQKUdN8Nzxk5Jh79/R0VEvLL1grB3RYF8B3b39nb09NPW2DNDX3dnVStOa1hf6O6hbMvYSiXQcxw2FE7PKR+8CPy6Bkg==";
    private const string V4 = "eNq1lMdPFFEcxz8zy7IDwkrbTYhI4KAYDkajEiOIBo2KeiBgRROVjlIUsGDvvffee+8Ne+/14tGL/4O39TuzuxKMCSfezPu9X59fe1NQlEcE0D+0f4j4pe1xQ4x2vHaLC2cZwiPcQZn3O14DD3E2n0SSMOXHRSRu4rGIIppOxBBLAl4646Pj1vh25F3ICmFuxdd2ZUpWQKkidymPYYKm4s8mQ1gUFbIwSWGs8nOTqwx9kiYpa0NZpdBVtKE801UJP93ppswTSBavp6S95CFTvAzVIlUwTZpZqkk2g6TRhxxVp7f8DKCvKjSUfuTJ8xBFMVx2OfpSLoXkM1B0gfzmM4JxgiNV7yJGMVlUsfZUeZvIGNVhElMUXSVVimsCNYrf73QKcRrFb5ZeMatZzzZ2sY8DHOMEpznPVe7wkPd84lsHduplO/IVHA5hi/W0XZtC53Q99Q42kxnOWenAChqcs4Y5gnNZIPl8FrKIJpawlGUsV41WsooNrGEt68SvYyMlbGYLW9nNdnawU7xSTrGXPeynloNcVvePcJSbHOeQZCeZxxnOco5qLnBRGpe4QhnXuC78Bre4zWPuco/7tPCA2ZI94glPecZzXqjPr3jNG97yjnI+8JFZfOYLX4n1e10aMY/GxtKoRKutsc7lidMoJKixPg1jjJpvj7Gf9Fi31758JraVQ5iajVJ10yeh4XUjgINGtqKeMGp67Wuqw74XVqqKlvZXKTqo5DNsNeceh9QGG2D9NIL2dnSOIPE/pmaY5RLLUhZC7Ag9+FxWjr5mycu/cca1ovFhNNIJIMH5yfgQaQcSLVa8imCZYU++COt3IBCw7L9ZcrAcHscumdr6pur6Okrqy5pprK2uKaekoXxaUxWFo+0K26/9KYEoDMN0RST1yAn8Ae6CgVo=";

    internal static void Run(string root, Action<string,Action> test)
    {
        test("PIMG v3 保留头保护标记的明文索引可展开，原件与像素完整", () =>
        {
            byte[] bytes = RepackedV3();
            byte[] original = (byte[])bytes.Clone();
            var source = new ResourceSlice("archive.xp3", "event.pimg", 0, bytes.Length, bytes);
            var items = PsbResources.Expand([source], default, (_, _, reason) => throw new Exception(reason)).ToArray();
            var layer = items.Single(item => item.Name == "event.pimg.layers/body#base.png");
            if (items[0] != source || layer.ParentResource != source.Name || !bytes.AsSpan().SequenceEqual(original))
                throw new Exception("误标的 PIMG 原件或图层关联发生变化。");
            CheckPixels(WrappedPictures.DecodePngPixels(layer.Decoded!, default));
            using var stream = new MemoryStream(bytes, writable: false);
            if (PsbResources.Inspect(stream, default) != 1)
                throw new Exception("独立探测与嵌套提取结果不一致。");
        });
        test("PIMG v3 错误校验值、截断资源及其他保护标记不能误判为明文", () =>
        {
            byte[] badChecksum = RepackedV3();
            badChecksum[40] ^= 1;
            byte[] tableFlag = RepackedV3();
            tableFlag[6] = 2;
            byte[] bothFlags = RepackedV3();
            bothFlags[6] = 3;
            foreach (byte[] invalid in new[] { badChecksum, RepackedV3()[..^1], tableFlag, bothFlags })
            {
                var source = new ResourceSlice("archive.xp3", "event.pimg", 0, invalid.Length, invalid);
                var errors = new List<string>();
                var items = PsbResources.Expand([source], default, (_, _, reason) => errors.Add(reason)).ToArray();
                if (items.Length != 1 || items[0] != source || errors.Count != 1)
                    throw new Exception("错误索引产生派生文件或丢失诊断。");
            }
        });
        test("PSB v2 零标志掩码使用不同种子仍能导出纹理像素", () =>
        {
            foreach(uint key in new uint[]{0xc37a1465,0xd954de70})
            {
                var bytes = ProtectedFixture(key);
                var source = new ResourceSlice("archive.xp3","parts/portrait.psb",0,bytes.Length,bytes);
                var errors = new List<string>();
                var items = PsbResources.Expand([source],CancellationToken.None,(_,_,reason)=>errors.Add(reason)).ToArray();
                if(errors.Count!=0 || items[0]!=source)
                    throw new Exception("受保护文件未形成完整模型套件。"+string.Join(" ",errors));
                var atlas = items.Single(item=>item.Name=="parts/portrait.psb.layers/body#base.png");
                if(atlas.ParentResource!=source.Name || atlas.Source!=source.Source || atlas.Role!="动画纹理")
                    throw new Exception("纹理未指向原 PSB。");
                CheckPixels(WrappedPictures.DecodePngPixels(atlas.Decoded!,CancellationToken.None));
                CheckMetadata(items,source.Name,2);
            }
        });
        test("PSB v2 查看副本只清除已验证的表掩码并保持原件", () =>
        {
            byte[] bytes = ProtectedFixture(0xc37a1465);
            bytes[6] = 2;
            byte[] original = (byte[])bytes.Clone();
            var source = new ResourceSlice("archive.xp3","parts/portrait.psb",0,bytes.Length,bytes);
            var items = PsbResources.Expand([source],CancellationToken.None,(_,_,reason)=>throw new Exception(reason)).ToArray();
            var viewer = items.SingleOrDefault(item=>item.Name=="parts/portrait.psb.layers/viewer.psb");
            if(viewer?.Decoded==null || viewer.ParentResource!=source.Name || viewer.Source!=source.Source ||
                items[0]!=source || !original.AsSpan().SequenceEqual(bytes))
                throw new Exception("缺少查看副本，或原模型字节发生变化。");
            if(!viewer.Decoded.AsSpan().SequenceEqual(Inflate(V2)))
                throw new Exception("查看副本的明文表或嵌入纹理与写入样本不符。");
            using var input = new MemoryStream(viewer.Decoded,false);
            if(PsbResources.Inspect(input,CancellationToken.None)!=1)
                throw new Exception("查看副本没有可直接读取的纹理索引。");
            var summary=items.Single(item=>item.Name=="parts/portrait.psb.layers/model.emote.json");
            using var json=JsonDocument.Parse(summary.Decoded!);
            if(json.RootElement.GetProperty("viewerModel").GetString()!="viewer.psb")
                throw new Exception("摘要未关联查看副本。");
        });
        test("PSB v4 独立模型同时保留原件、纹理和摘要", () =>
        {
            var folder = Path.Combine(root,"PSB独立模型");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder,"portrait.psb");
            var bytes = Inflate(V4);
            File.WriteAllBytes(path,bytes);
            var items = PsbResources.Read(path,CancellationToken.None,(_,_,reason)=>throw new Exception(reason)).ToArray();
            if(items.Length!=3 || items[0].Name!="portrait.psb" || items[0].ParentResource!=null ||
                items[0].Source!=path || items[0].Offset!=0 || items[0].Length!=bytes.Length)
                throw new Exception("独立模型缺少原件或贴图。");
            CheckMetadata(items,"portrait.psb",4);
            using var json=JsonDocument.Parse(items.Single(item=>item.Name.EndsWith(".emote.json",StringComparison.Ordinal)).Decoded!);
            if(json.RootElement.TryGetProperty("viewerModel",out _))
                throw new Exception("明文模型多出了查看副本关联。");
        });
        test("PSB v2 掩码区段和纹理块截断时拒绝派生资源", () =>
        {
            byte[] masked = ProtectedFixture(0xc37a1465);
            byte[] badNames = (byte[])masked.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(badNames.AsSpan(36),44);
            byte[] badPixel = (byte[])masked.Clone();
            badPixel[BinaryPrimitives.ReadInt32LittleEndian(badPixel.AsSpan(32))] = 0xff;
            foreach(var invalid in new[]{badNames,masked[..^1],badPixel})
            {
                var source = new ResourceSlice("archive.xp3","portrait.psb",0,invalid.Length,invalid);
                int errors=0;
                var items=PsbResources.Expand([source],CancellationToken.None,(_,_,_)=>errors++).ToArray();
                if(items.Length!=1 || items[0]!=source || errors!=1)
                    throw new Exception("损坏的模型产生了派生资源或缺少诊断。");
            }
        });
        test("PSB v4 DREF 读取保持原图层与像素", () =>
        {
            using var bundle = new PsbResources.DrefPictureBundle(new MemoryStream(Inflate(V4)),CancellationToken.None);
            var (image,x,y) = bundle.ReadPicture("body#base",CancellationToken.None);
            if(x!=0 || y!=0)throw new Exception("DREF 混用了模型部件原点。");
            CheckPixels(image);
        });
    }

    private static byte[] RepackedV3()
    {
        byte[] data = PlainMotionFixture(3);
        data[6] = 1;
        // Independently computed with zlib.adler32 over the eight v3 header offsets.
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(40), 0x4f1b0558);
        return data;
    }

    private static void CheckPixels(PgdRaster image)
    {
        if(image.Width!=2 || image.Height!=1 || !image.Bgra.SequenceEqual(new byte[]{1,2,3,4,20,40,60,255}))
            throw new Exception("PSB RL 纹理的尺寸或像素有误。");
    }

    private static void CheckMetadata(ResourceSlice[] items, string parent, int version)
    {
        var summary = items.Single(item=>item.Name==parent+".layers/model.emote.json");
        if(summary.ParentResource!=parent || summary.Source!=items[0].Source)
            throw new Exception("摘要缺少原模型关联。");
        using var json = JsonDocument.Parse(summary.Decoded!);
        var model = json.RootElement;
        var texture = model.GetProperty("textures").EnumerateArray().Single();
        var part = model.GetProperty("parts").EnumerateArray().Single();
        var motions = model.GetProperty("motions").EnumerateArray().ToArray();
        if(model.GetProperty("version").GetInt32()!=version || model.GetProperty("canvasWidth").GetInt32()!=320 ||
            model.GetProperty("canvasHeight").GetInt32()!=480 || texture.GetProperty("name").GetString()!="body#base.png" ||
            texture.GetProperty("sourceWidth").GetInt32()!=2 || texture.GetProperty("sourceHeight").GetInt32()!=1 ||
            texture.GetProperty("offsetX").GetInt32()!=-8 || texture.GetProperty("offsetY").GetInt32()!=4 ||
            part.GetProperty("name").GetString()!="body" || part.GetProperty("variants")[0].GetString()!="base" ||
            motions.Length!=2 || motions[0].GetProperty("name").GetString()!="idle" ||
            motions[0].GetProperty("layerCount").GetInt32()!=1 || motions[1].GetProperty("name").GetString()!="breath" ||
            !motions[1].GetProperty("difference").GetBoolean() || model.GetProperty("expressions")[0].GetString()!="smile")
            throw new Exception("PSB 画布、纹理尺寸、部件或动作摘要有误。");
    }

    internal static byte[] PlainMotionFixture(int version)
    {
        if (version == 4) return Inflate(V4);
        byte[] v2 = Inflate(V2);
        if (version == 2) return v2;
        if (version != 3) throw new ArgumentOutOfRangeException(nameof(version));
        var v3 = new byte[v2.Length + 4];
        v2.AsSpan(0, 40).CopyTo(v3);
        v2.AsSpan(40).CopyTo(v3.AsSpan(44));
        BinaryPrimitives.WriteUInt16LittleEndian(v3.AsSpan(4), 3);
        for (int at = 8; at <= 36; at += 4)
        {
            int pointer = BinaryPrimitives.ReadInt32LittleEndian(v2.AsSpan(at));
            if (pointer != 0) BinaryPrimitives.WriteInt32LittleEndian(v3.AsSpan(at), pointer + 4);
        }
        return v3;
    }

    private static byte[] Inflate(string fixture)
    {
        using var input = new MemoryStream(Convert.FromBase64String(fixture));
        using var zip = new ZLibStream(input,CompressionMode.Decompress);
        using var output = new MemoryStream();
        zip.CopyTo(output);
        return output.ToArray();
    }

    internal static byte[] ProtectedFixture(uint seed)
    {
        byte[] data = Inflate(V2);
        uint[] state = [123456789,362436069,521288629,seed];
        int start = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12));
        int end = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(24));
        uint mask = 0;
        for(int i=start;i<end;i++)
        {
            if(mask==0)
            {
                uint a = state[0] ^ (state[0]<<11);
                mask = a ^ (a>>8) ^ state[3] ^ (state[3]>>19);
                state = [state[1],state[2],state[3],mask];
            }
            data[i] ^= (byte)mask;
            mask >>= 8;
        }
        return data;
    }
}
