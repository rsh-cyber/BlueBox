using System.Buffers.Binary;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyAudio
{
    private static readonly Dictionary<uint,byte[]> TinkLayouts=new()
    {
        [0x676e6f53]=Convert.FromHexString("343932333345443439313145343863363845424631444441434533413737353241384235324433443133433334653530394642452d45334546444533463244363100"),
        [0x6b6e6954]=Convert.FromHexString("44424233323036462d463137312d343838352d413133312d45433746424136464634393120436f707972696768742032303034204379626572776f726b73202254696e6b657242656c6c222e2c20616c6c207269676874732072657365727665642e00"),
    };

    private static Output Tink(byte[] source,CancellationToken token)
    {
        Require(source.Length>=27);
        int prefix=TinkLayouts.ContainsKey(U32(source,0))?0:12;
        if(!TinkLayouts.TryGetValue(U32(source,prefix),out var key))
            throw new InvalidDataException("Cyberworks 音轨的参数未登记");
        byte[] ogg=source[prefix..];
        "OggS"u8.CopyTo(ogg);
        int end=Math.Min(ogg.Length,0xe1f);
        for(int i=4,k=0;i<end;i++)
        {
            ogg[i]^=key[k++];
            if(k==key.Length)k=1;
        }
        return Ogg(ogg,token);
    }

    internal static byte[] Fsb5Ima(ReadOnlySpan<byte> data, int channels, int rate, int frames, CancellationToken token)
    {
        const int framesPerBlock = 64;
        int blockBytes = 36 * channels;
        int groupBytes = channels <= 2 ? 4 : 2;
        int groupFrames = 2 * groupBytes;
        int frameBytes = 2 * channels;
        var pcm = new byte[frames * frameBytes];
        for (int at = 0, firstFrame = 0; at < data.Length; at += blockBytes, firstFrame += framesPerBlock)
        {
            token.ThrowIfCancellationRequested();
            var block = data.Slice(at, blockBytes);
            int count = Math.Min(framesPerBlock, frames - firstFrame);
            for (int channel = 0; channel < channels; channel++)
            {
                // Xbox IMA groups the predictor with its index. FMOD's multichannel
                // variant stores the predictors together, followed by all indices.
                int predictorAt = (channels <= 2 ? 4 : 2) * channel;
                int indexAt = channels <= 2 ? predictorAt + 2 : 2 * channels + predictorAt;
                int sample = BinaryPrimitives.ReadInt16LittleEndian(block[predictorAt..]);
                int index = block[indexAt];
                if (index >= WaveSteps.Length) throw new InvalidDataException("FSB5 IMA-ADPCM 的步长索引无效。");
                int output = frameBytes * firstFrame + 2 * channel;
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(output), (short)sample);
                // Each block counts the predictor as a frame and leaves the last nibble unused.
                for (int i = 0; i < count - 1; i++)
                {
                    int source = 4 * channels + groupBytes * (i / groupFrames * channels + channel) + (i % groupFrames) / 2;
                    int code = (block[source] >> (4 * (i & 1))) & 15;
                    int step = WaveSteps[index];
                    int magnitude = code & 7;
                    int delta = (step >> 3) + ((magnitude & 1) == 0 ? 0 : step >> 2)
                        + ((magnitude & 2) == 0 ? 0 : step >> 1) + ((magnitude & 4) == 0 ? 0 : step);
                    sample = Sample16(sample + (code < 8 ? delta : -delta));
                    index = Math.Clamp(index + GameAdpAdjust[magnitude], 0, WaveSteps.Length - 1);
                    output += frameBytes;
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(output), (short)sample);
                }
            }
        }
        return GameAudioPorts.MakeWave(pcm, channels, rate, 16);
    }

    private static Output Rpgmvo(byte[] source,string origin,string? root,CancellationToken token)
    {
        Require(source.Length>=32);
        var folder=Path.GetDirectoryName(Path.GetFullPath(origin));
        for(int level=0;folder!=null && level<5;level++,folder=Path.GetDirectoryName(folder))
        {
            if(root!=null && !folder.Equals(root,StringComparison.OrdinalIgnoreCase) && !SafeFiles.Within(folder,root))break;
            token.ThrowIfCancellationRequested();
            foreach(string relative in new[]{"data","www/data"})
            {
                string config=Path.Combine(folder,relative,"System.json");
                var info=new FileInfo(config);
                if(!info.Exists || (info.Attributes&FileAttributes.ReparsePoint)!=0 || info.Length is <=0 or >4*1024*1024)continue;
                byte[]? key=null;
                try
                {
                    using var doc=JsonDocument.Parse(File.ReadAllBytes(config));
                    if(doc.RootElement.ValueKind==JsonValueKind.Object && doc.RootElement.TryGetProperty("encryptionKey",out var prop) &&
                        prop.ValueKind==JsonValueKind.String && prop.GetString() is {Length:32} hex)
                        key=Convert.FromHexString(hex);
                }
                catch(Exception e) when(e is JsonException or FormatException){continue;}
                if(key==null)continue;
                var body=source[16..];
                for(int i=0;i<key.Length;i++)body[i]^=key[i];
                if(BurikoArchive.VorbisPages(body,token))return new(body,".ogg");
            }
        }
        throw new InvalidDataException("RPG Maker 音轨缺少可验证的同作 System.json 配置或 Ogg 数据无效");
    }
}
