namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void AddUnityAudio(DirectoryReader reader, UnityFields fields, string name, long origin, long size)
    {
        long count, offset;
        string side = "";
        if (fields.Version > 9)
        {
            fields.Skip(20);
            fields.Flag();
            fields.Align();
            fields.Skip(4);
            fields.Flag();
            fields.Flag();
            fields.Flag();
            fields.Align();
            side = fields.String(1024);
            fields.Align();
            offset = fields.Long();
            count = fields.Long();
            fields.Skip(4);
        }
        else
        {
            fields.Skip(16);
            count = fields.UInt();
            offset = 0;
        }
        Check(count > 0 && offset >= 0);

        SourceRegion? region = null;
        long at;
        if (side.Length == 0)
        {
            Check(count <= size - fields.Position);
            at = checked(origin + fields.Position);
        }
        else
        {
            region = UnityExternal(reader, side, offset, count);
            at = region.Offset;
        }

        int probeSize = (int)Math.Min(Fsb5Audio.HeaderProbeBytes, count);
        byte[] probe = region == null ? reader.Read(at, probeSize) : UnityRegionBytes(reader, region, probeSize);
        Storage storage = Storage.Plain;
        if (probe.AsSpan().StartsWith("FSB5"u8))
        {
            name = Path.ChangeExtension(name, Fsb5Audio.Extension(probe, count));
            storage = Storage.UnityAudio;
        }
        else if (!Path.HasExtension(name))
        {
            name = region == null ? reader.Auto(name, at, count) : DecodedMediaName(name, probe);
        }
        reader.Add(name, at, count, storage, regions: region == null ? null : [region]);
    }

    private static byte[] RestoreUnityAudio(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        Check(entry.Length is > 0 and <= GameAudioPorts.Limit);
        int count = (int)entry.Length;
        byte[] bank = reader.UnityBundle != null ? reader.UnityBundle.Read(entry.Offset, count) :
            entry.Regions == null ? reader.Read(entry.Offset, count, GameAudioPorts.Limit) :
            UnityRegionBytes(reader, entry.Regions[0], count);
        return Fsb5Audio.Decode(bank, token).Data;
    }
}
