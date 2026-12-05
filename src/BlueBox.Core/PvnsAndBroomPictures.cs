namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private readonly record struct PvnsBlock(int Start, int Length)
    {
        internal ReadOnlySpan<byte> View(ReadOnlySpan<byte> source) => source.Slice(Start, Length);
    }

    private static (byte[] Body, string Ext) ReadPvnsPsb(ReadOnlySpan<byte> file, CancellationToken token)
    {
        Need(file.Length >= 39 && file.StartsWith("PSBP"u8));
        var body = file[..^19];
        var footer = file[^19..];
        Span<byte> header = stackalloc byte[16];
        for (int i = 0; i < header.Length; i++)
            header[i] = (byte)((file[i + 4] ^ footer[16 + (i & 1)]) - footer[i]);
        int table = I(header, 0), dataTable = I(header, 4), method = U(header, 8);
        int width = U(header, 10), height = U(header, 12), depth = U(header, 14);
        int count = PixelCount(width, height);
        Need(depth is 24 or 32 && method is 2 or 3);
        int channels = depth / 8;
        var raster = new byte[channels * count];
        var plane = new byte[count];
        Span<PvnsBlock> flags = stackalloc PvnsBlock[channels];
        Span<PvnsBlock> data = stackalloc PvnsBlock[channels];
        if (method == 3)
            Need(table != dataTable && dataTable >= 20 && dataTable <= body.Length - channels * 4);
        int flagsLimit = method == 3 && dataTable > table ? dataTable : body.Length;
        int controlEnd = ReadPvnsTable(body, table, flagsLimit, flags);
        if (method == 2) dataTable = controlEnd;
        int dataLimit = dataTable < table ? table : body.Length;
        ReadPvnsTable(body, dataTable, dataLimit, data);
        for (int c = 0; c < channels; c++)
        {
            token.ThrowIfCancellationRequested();
            var control = flags[c].View(body);
            var packed = data[c].View(body);
            if (method == 2)
            {
                ReadPvnsLz(control, packed, plane, token);
                byte value = 0;
                for (int i = 0; i < plane.Length; i++)
                {
                    value += plane[i];
                    raster[i * channels + c] = value;
                }
            }
            else
                UnpackPvnsTiles(control, packed, plane, raster, width, height, channels, c, token);
        }
        return Raster(width, height, raster, channels, false, channels == 4, token);
    }

    private static int ReadPvnsTable(ReadOnlySpan<byte> data, int at, int limit, Span<PvnsBlock> blocks)
    {
        Need(at >= 20 && at <= limit - blocks.Length * 4);
        int contents = at + blocks.Length * 4;
        for (int i = 0; i < blocks.Length; i++, at += 4)
        {
            int size = I(data, at);
            Need(size >= 0 && size <= limit - contents);
            blocks[i] = new(contents, size);
            contents += size;
        }
        return contents;
    }

    private static void UnpackPvnsTiles(ReadOnlySpan<byte> control, ReadOnlySpan<byte> packed, Span<byte> plane,
        Span<byte> raster, int width, int height, int channels, int c, CancellationToken token)
    {
        Need(control.Length >= 12);
        int tileBytes = I(control, 0), solidBytes = I(control, 4), raw = I(control, 8);
        Need(tileBytes >= 0 && tileBytes <= control.Length - 12 &&
             solidBytes >= 0 && solidBytes <= control.Length - 12 - tileBytes && raw >= 0 && raw <= plane.Length);
        var map = new BurikoBits(control.Slice(12, tileBytes));
        var solids = control.Slice(12 + tileBytes, solidBytes);
        ReadPvnsLz(control[(12 + tileBytes + solidBytes)..], packed, plane[..raw], token);
        int literalAt = 0, solidAt = 0;
        for (int sy = 0; sy < height; sy += 8)
        for (int sx = 0; sx < width; sx += 8)
        {
            token.ThrowIfCancellationRequested();
            bool uniform = map.Take(1) != 0;
            byte value = uniform ? ReadByte(solids, ref solidAt) : (byte)0;
            for (int y = sy; y < Math.Min(sy + 8, height); y++)
            for (int x = sx; x < Math.Min(sx + 8, width); x++)
            {
                if (!uniform)
                {
                    Need(literalAt < raw);
                    value = plane[literalAt++];
                }
                raster[(y * width + x) * channels + c] = value;
            }
        }
        Need(literalAt == raw);
    }

    private static void ReadPvnsLz(ReadOnlySpan<byte> flags, ReadOnlySpan<byte> data, Span<byte> plane,
        CancellationToken token)
    {
        Span<byte> window = stackalloc byte[4096];
        window.Clear();
        int cursor = 0, frame = 0xfee, dst = 0;
        var bits = new BurikoBits(flags);
        while (dst < plane.Length)
        {
            if ((dst & 0xfff) == 0) token.ThrowIfCancellationRequested();
            if (bits.Take(1) == 0)
                plane[dst++] = window[frame++ & 4095] = ReadByte(data, ref cursor);
            else
            {
                int word = ReadWord(data, ref cursor);
                int count = (word & 15) + 3, src = word >> 4;
                Need(count <= plane.Length - dst);
                for (int end = dst + count; dst < end; dst++)
                    plane[dst] = window[frame++ & 4095] = window[src++ & 4095];
            }
        }
    }

    private static ReadOnlySpan<byte> ErpHeaderKey =>
        [0x7d,0x45,0x59,0x26,0x8d,0x45,0x98,0x26,0x69,0x68,0x57,0x52,0x76,0x85,0x12,0x18,0x62,0x47,0x7f,0x84];

    // Tables are grouped by field, then by edition. Each group covers the 31 format IDs.
    private static readonly byte[] ErpHeaderProfiles = Convert.FromHexString(
        "86BDAD4BBC1DAA4C23AB168CE2297FE1F3AC9A0930D47D7B327073815B3C47" +
        "2E90206C59B28371121387C4F43ED9930BDCB370CC53DA96A6A2B84307D368" +
        "368953E97E073A801813D5D2702BCBC7A3F5E48E2948DCAE0EBBC9A83CA750" +
        "332A40B450DA96E78B5406851BD7790A83B99C0D632E5D6BF239EE55CE4DA0" +
        "54D5187472793798BA4F499DB740E776C11C913B2C1D2B5D6F1E8E82C6BC33" +
        "28B185F4FA9CEF733400227678454AD85D0F3FB9A9A046CD9391662CE32610" +
        "A735BB4282607126B169B62D0F6DA3B0CA104FDC00A2A6049B7EC6FFFEFA7C" +
        "95340DA43C306EBBD135F53AA9BF8A3D31FA19456D7E249BAF1B65B902FF0C" +
        "D074771E54BED144E09DFE40C8310BB25E92F10A846435F29B199E830C147A");
    private static readonly byte[] ErpChannelProfiles = Convert.FromHexString(
        "5CECC5CB76EF0866BE0E059E1F8D11CDE55F1A56D601A9A4440377B80CF7F0" +
        "8509E18D1F56D24BCBC3EF1008E0366AAC577C94EC2DFEDF418C5AC77721EA" +
        "C4AF4B98F3CF5B621F23E532412769154FE24D16B7F7F8217258ECD38AFB8B" +
        "36026FB51294311E78F407FDED9FC217D02C75AF2F65E4B3A538CF2014918A" +
        "F0AE9CF8C5AD730055CD0FE5383F446B4E84BE39EE88EBE8F9D8A8E2E95815" +
        "178F1AD99471BD1147AD3979C5C0EB096C52634E8DEA90D649CCD788059AB6" +
        "D989AED21C0B95C0DF433F972746F14ADD13E699D1DE4941DB90E98FC8C415" +
        "46ABF2429E8F7DFBCE015C660EA181470423D4D01197C016FC8BA3D6F706B0" +
        "87E1DD0DBA3D086A8CB5D4E7E6EDA6DFA5A4CA6EA151F9A2029F7DCE1282EE" +
        "FDF8025E92136557AF12182590CBEC381B8BA5E79387B346BB7EBFC48FC0A4" +
        "F33A576115B41CDF5B91D1999F0BEE858263AFA2C40CB1A133E3AE7BC12BBE" +
        "AE6B6A286175C958260C523073DE7095DCE6ADDBB5DD63A5A77AF1A206E0A6" +
        "F42809D789D0D54B88F37A01CA454161B8F660D3745C06E655AEDC54C7041E" +
        "DC07FE6CB2BF83194E4F7887EAC5B830ED86DD2436BD96490181223B94A4D5" +
        "5936AF416FD937ECAA5057E94EC532B93B21F3388DCDF54DC18539843C9078" +
        "514D98B2A74A4C3A80AD2C9153D6BA7797DFFFE834823B2759D45B4E6B5835" +
        "9E7E955CE5FFA673148C7134C79D46132920CBD0A83CFA645976C0CDA9C96B" +
        "C2E264402AFF83BAD847176E18E42342B8745B54484377E3A12781ACC61D01" +
        "4F489BEF639EB09FF5F07CC6BDA37250ED0FFE831AB7DD30332A8A49265695" +
        "56382D9C6DA5A3535AB72E90377027B032EF555EFD48C2E018CEB34BBBD654" +
        "FECA34F44A031E9F97F91553468799243A8AC71B3F79319A9BBE0E865D07D4");

    private static bool BroomErpHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 20 || (I(header, 0) & 0xffffff00u) != 0x26594500u) return false;
        int id = header[0] ^ ErpHeaderKey[0];
        int method = I(header, 16) ^ I(ErpHeaderKey, 16) ^ id;
        return id < 31 && method is >= 0 and <= 12;
    }

    private static (byte[] Body, string Ext) ReadBroomErp(ReadOnlySpan<byte> file, CancellationToken token)
    {
        Need(BroomErpHeader(file));
        int id = file[0] ^ ErpHeaderKey[0];
        int method = I(file, 16) ^ I(ErpHeaderKey, 16) ^ id;
        int fields = I(file, 4) ^ I(ErpHeaderKey, 4);
        int w = I(file, 8) ^ I(ErpHeaderKey, 8), h = I(file, 12) ^ I(ErpHeaderKey, 12);
        for (int edition = 2; edition >= 0; edition--)
        {
            int key = 31 * edition + id;
            int depth = fields ^ ErpHeaderProfiles[key];
            int width = w ^ ErpHeaderProfiles[key + 93], height = h ^ ErpHeaderProfiles[key + 186];
            if (depth is not (8 or 24) || width < 1 || height < 1 || (long)width * height > MaxPixels / 16)
                continue;
            return RestoreBroomErp(file[20..], width * 4, height * 4, depth, method, key, id, token);
        }
        throw new InvalidDataException("无法识别 ERP 图像头。");
    }

    private static (byte[] Body, string Ext) RestoreBroomErp(ReadOnlySpan<byte> data, int width, int height, int depth,
        int method, int key, int id, CancellationToken token)
    {
        int count = PixelCount(width, height);
        if (depth == 8)
        {
            Need(data.Length >= 1024);
            var indices = new byte[count];
            int cursor = 1024;
            for (int dst = 0; dst < indices.Length;)
            {
                if ((dst & 0xfff) == 0) token.ThrowIfCancellationRequested();
                byte index = (byte)(ReadByte(data, ref cursor) ^ 13);
                int run = ReadByte(data, ref cursor) ^ 9;
                Need(run <= indices.Length - dst);
                indices.AsSpan(dst, run).Fill(index);
                dst += run;
            }
            return FromPalette(width, height, indices, data[..1024], width, token, bottomUp: false);
        }

        var raster = new byte[count * 3];
        if (method == 0)
            UnpackErpInterleaved(data, raster, count, key, id, token);
        else
            UnpackErpPlanes(data, raster, count, method, key, id, token);
        return Raster(width, height, raster, 3, false, false, token);
    }

    private static void UnpackErpInterleaved(ReadOnlySpan<byte> data, Span<byte> raster, int count, int key, int id,
        CancellationToken token)
    {
        var counts = ErpCountKey(key, id);
        var b = ErpColorKey(key, 2);
        var g = ErpColorKey(key, 1);
        var r = ErpColorKey(key, 0);
        for (int dst = 0, cursor = 0; dst < count;)
        {
            if ((dst & 0xfff) == 0) token.ThrowIfCancellationRequested();
            byte blue = (byte)(ReadByte(data, ref cursor) ^ b.Next());
            byte green = (byte)(ReadByte(data, ref cursor) ^ g.Next());
            byte red = (byte)(ReadByte(data, ref cursor) ^ r.Next());
            int run = Math.Min(count - dst, ReadByte(data, ref cursor) ^ counts.Next() ^ 0xe9);
            for (int end = dst + run; dst < end; dst++)
            {
                raster[dst * 3] = blue;
                raster[dst * 3 + 1] = green;
                raster[dst * 3 + 2] = red;
            }
        }
    }

    private static ReadOnlySpan<byte> ErpChannelOrder => [0,1,2, 0,2,1, 1,0,2, 1,2,0, 2,0,1, 2,1,0];

    private static void UnpackErpPlanes(ReadOnlySpan<byte> data, Span<byte> raster, int count, int method, int key, int id,
        CancellationToken token)
    {
        bool sharedRuns = method <= 6;
        int cursor = 0;
        var order = ErpChannelOrder.Slice(3 * (method - (sharedRuns ? 1 : 7)), 3);
        List<byte>? runs = null;
        if (sharedRuns)
        {
            runs = new();
            var counts = ErpCountKey(key, id);
            int total = 0;
            while (true)
            {
                if ((runs.Count & 0xfff) == 0) token.ThrowIfCancellationRequested();
                byte run = (byte)(ReadByte(data, ref cursor) ^ counts.Next() ^ 0xe9);
                if (run == 0) break;
                Need(run <= count - total);
                runs.Add(run);
                total += run;
            }
            Need(total == count);
        }

        foreach (int channel in order)
        {
            token.ThrowIfCancellationRequested();
            int start = 2 - channel;
            var pixels = ErpColorKey(key, channel);
            int dst = 0;
            if (runs != null)
            {
                foreach (int run in runs)
                {
                    byte color = (byte)(ReadByte(data, ref cursor) ^ pixels.Next());
                    for (int end = dst + run; dst < end; dst++)
                        raster[dst * 3 + start] = color;
                }
                continue;
            }

            var counts = ErpCountKey(key, id);
            while (cursor < data.Length)
            {
                if ((dst & 0xfff) == 0) token.ThrowIfCancellationRequested();
                byte pix = ReadByte(data, ref cursor);
                int run = ReadByte(data, ref cursor) ^ counts.Next() ^ 0xe9;
                if (run == 0) break;
                byte color = (byte)(pix ^ pixels.Next());
                for (int end = dst + Math.Min(run, count - dst); dst < end; dst++)
                    raster[dst * 3 + start] = color;
            }
            Need(dst == count);
        }
    }

    private static ErpRollingKey ErpCountKey(int key, int id) => new(id ^ 0x68, ErpChannelProfiles[6 * 93 + key]);

    private static ErpRollingKey ErpColorKey(int key, int channel) =>
        new(ErpChannelProfiles[channel * 93 + key], ErpChannelProfiles[(channel + 3) * 93 + key]);

    private struct ErpRollingKey(int initial, int add)
    {
        private int value = initial;

        internal int Next()
        {
            int current = value;
            value += add;
            if (value > 255) value -= 255;
            return current;
        }
    }
}
