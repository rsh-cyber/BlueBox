using System.Text;

namespace BlueBox.Core;

internal static class ModernIndieCatalog
{
    internal sealed record Format(string Tag, string Owner, string Kind, string Extensions, string[] Magic);

    private delegate string? Candidate(ScanInventory scan, ScanFile file, byte[] head);
    private delegate (int Count, string? Detail) Probe(Stream input, string path, string tag, CancellationToken token);
    private delegate IEnumerable<ResourceSlice> Open(string path, string tag, CancellationToken token,
        Action<string, string, string>? reject, string root);
    private sealed record Family(Candidate Candidate, Probe Inspect, Open Read, Format[] Formats);

    private static readonly Family[] Families =
    [
        new(GodotFormats.Candidate, GodotFormats.InspectDetail,
            (path, tag, token, reject, _) => GodotFormats.Read(path, tag, token, reject),
            [
                new("GODOT-PCK", "ArcFormats|GameRes.Formats.Godot.PckOpener", "archive", ".pck .exe", ["47445043"]),
                new("GODOT-STEX", "ArcFormats|GameRes.Formats.Godot.StexFormat", "image", ".stex", ["47445354"]),
                new("GODOT-CTEX", "ArcFormats|GameRes.Formats.Godot.CtexFormatP", "image", ".ctex", ["47535432"]),
                new("GODOT-OGG", "ArcFormats|GameRes.Formats.Godot.OggStrFormat", "audio", ".oggstr .oggvorbisstr", [])
            ]),
        new(GameMakerFormats.Candidate, GameMakerFormats.InspectDetail,
            (path, tag, token, reject, _) => GameMakerFormats.Read(path, tag, token, reject),
            [
                new("GAMEMAKER-WIN", "ArcFormats|GameRes.Formats.GameMaker.WinOpener", "archive", ".win .unx .ios .droid", ["464F524D"]),
                new("GAMEMAKER-QOI", "ArcFormats|GameRes.Formats.GameMaker.GMQoiFormat", "image", ".qoi", ["66696F71", "327A6F71"])
            ]),
        new(UnrealFormats.Candidate, (stream, path, tag, token) => UnrealFormats.InspectDetail(stream, path, tag, token),
            (path, tag, token, reject, _) => UnrealFormats.Read(path, tag, token, reject),
            [
                new("PAK/UE", "ArcFormats|GameRes.Formats.UnrealEngine.PakOpener", "archive", ".pak", []),
                new("UEXP/UE", "ArcFormats|GameRes.Formats.UnrealEngine.UAssetOpener", "archive", ".uasset .uexp", ["C1832A9E", "9E2A83C1"])
            ]),
        new(SrpgStudioFormats.Candidate, (stream, path, tag, token) => (SrpgStudioFormats.Inspect(stream, path, tag, token), null),
            (path, tag, token, reject, _) => SrpgStudioFormats.Read(path, tag, token, reject),
            [
                new("DTS/SRPG", "ArcExtra|GameRes.Formats.SRPGStudio.DtsOpener", "archive", ".dts", ["53445453"]),
                new("SRK/SRPG", "ArcExtra|GameRes.Formats.SRPGStudio.SrkOpener", "archive", ".srk", [])
            ]),
        new(PgmmFormats.Candidate, (stream, path, tag, token) => (PgmmFormats.Inspect(stream, path, tag, token), null),
            (path, tag, token, reject, root) => PgmmFormats.Read(path, tag, token, reject, root),
            [
                new("PGMM/PROJECT", "BlueBox|PixelGameMakerMV.Project", "archive", ".json", []),
                new("PGMM/ENC/IMAGE", "ArcFormats|GameRes.Formats.PGMM.PgmmImageFormat", "protected", ".png .gif .jpg .jpeg .bmp .tga .webp", []),
                new("PGMM/ENC/AUDIO", "ArcFormats|GameRes.Formats.PGMM.PgmmAudioFormat", "protected", ".ogg .wav .mp3", []),
                new("PGMM/ENC/TEXT", "ArcFormats|GameRes.Formats.PGMM.PgmmScriptFormat", "protected", ".txt .json .xml .lua .js .csv", []),
                new("PGMM/ENC/BIN", "ArcFormats|GameRes.Formats.PGMM.PgmmBinaryFormat", "protected", ".dat .bin .exe .dll .ttf .otf .woff", [])
            ]),
        new(GameCreatorFormats.Candidate, (stream, path, tag, token) => (GameCreatorFormats.Inspect(stream, path, tag, token), null),
            (path, tag, token, reject, _) => GameCreatorFormats.Read(path, tag, token, reject),
            [
                new("ZIP/GC", "ArcFormats|GameRes.Formats.GameCreator.GcZipOpener", "archive", ".mp4", []),
                new("GC/JSON", "ArcFormats|GameRes.Formats.GameCreator.GcZipJsonFormat", "archive", ".json", []),
                new("GC/AUDIO", "ArcFormats|GameRes.Formats.GameCreator.GcZipAudio", "archive", ".ogg .mp3", [])
            ]),
        new(ClickteamFormats.Candidate, (stream, path, tag, token) => ClickteamFormats.Inspect(stream, path, tag, token),
            (path, tag, token, reject, _) => ClickteamFormats.Read(path, tag, token, reject),
            [
                new("CCN", "ArcFormats|GameRes.Formats.Clickteam.CcnOpener", "archive", ".ccn .exe", ["50414D45", "50414D55", "43525546"])
            ]),
        new(IcnsFormats.Candidate, IcnsFormats.Inspect,
            (path, tag, token, reject, _) => IcnsFormats.Read(path, tag, token, reject),
            [new("ICNS", "BlueBox|IcnsFormats", "image", ".icns", ["69636E73"])]),
        new(Jpeg2000Formats.Candidate, Jpeg2000Formats.Inspect,
            (path, tag, token, reject, _) => Jpeg2000Formats.Read(path, tag, token, reject),
            [
                new("JP2", "BlueBox|Jpeg2000Formats", "image", ".jp2 .jpx", ["0000000C6A5020200D0A870A"]),
                new("J2K", "BlueBox|Jpeg2000Formats", "image", ".j2k .j2c .jpc", ["FF4FFF51"])
            ]),
        new(MusicSequenceFormats.Candidate, MusicSequenceFormats.Inspect,
            (path, tag, token, reject, _) => MusicSequenceFormats.Read(path, tag, token, reject),
            [
                new("MIDI", "BlueBox|MusicSequenceFormats", "audio", ".mid .midi", ["4D546864"]),
                new("MOD", "BlueBox|TrackerMusicFormats", "audio", ".mod", []),
                new("S3M", "BlueBox|TrackerMusicFormats", "audio", ".s3m", []),
                new("XM", "BlueBox|TrackerMusicFormats", "audio", ".xm", ["457874656E646564204D6F64756C653A20"]),
                new("IT", "BlueBox|TrackerMusicFormats", "audio", ".it", ["494D504D"])
            ]),
        new(SevenZipFormats.Candidate, SevenZipFormats.Inspect,
            (path, tag, token, reject, _) => SevenZipFormats.Read(path, tag, token, reject),
            [new(SevenZipFormats.Tag, SevenZipFormats.Owner, "archive", ".7z .001", ["377ABCAF271C"])]),
        new(CabinetArchives.Candidate, CabinetArchives.Inspect,
            (path, tag, token, reject, _) => CabinetArchives.Read(path, tag, token, reject),
            [
                new(CabinetArchives.CabinetTag, CabinetArchives.CabinetOwner, "archive", ".cab", []),
                new(CabinetArchives.UpdateTag, CabinetArchives.UpdateOwner, "archive", ".msu", [])
            ]),
        new(MsDeltaArchives.Candidate, MsDeltaArchives.Inspect,
            (path, tag, token, reject, _) => MsDeltaArchives.Read(path, tag, token, reject),
            [new(MsDeltaArchives.Tag, MsDeltaArchives.Owner, "archive", ".delta .dlt .patch", ["50413139", "50413330", "50413331"])]),
        new(PyInstallerArchives.Candidate, PyInstallerArchives.Inspect,
            (path, tag, token, reject, _) => PyInstallerArchives.Read(path, tag, token, reject),
            [new(PyInstallerArchives.Tag, PyInstallerArchives.Owner, "archive", ".pkg .exe .dll", [])])
    ];

    private static readonly Dictionary<string, (Family Family, Format Format)> ByTag = Families
        .SelectMany(family => family.Formats.Select(format => (Family: family, Format: format)))
        .ToDictionary(item => item.Format.Tag, StringComparer.Ordinal);

    internal static IEnumerable<KeyValuePair<string, string>> Owners => ByTag.Values
        .Select(item => KeyValuePair.Create(item.Format.Tag, item.Format.Owner));

    internal static bool TryFormat(string tag, out Format format)
    {
        bool found = ByTag.TryGetValue(tag, out var item);
        format = item.Format!;
        return found;
    }

    internal static bool Inspect(ScanInventory scan, ScanFile file, byte[] head, string? verifiedTag = null)
    {
        Family[] families = verifiedTag is null ? Families : [ByTag[verifiedTag].Family];
        foreach (var family in families)
        {
            string? tag = family.Candidate(scan, file, head);
            if (tag == null || verifiedTag != null && tag != verifiedTag) continue;
            var format = ByTag[tag].Format;
            string source = Path.GetRelativePath(scan.Selected, file.Path);
            try
            {
                using var fileStream = File.OpenRead(file.Path);
                using var stream = new ProbeStream(fileStream, scan);
                var (count, description) = family.Inspect(stream, file.Path, tag, scan.Token);
                if (count <= 0) continue;
                string detail = description ?? $"{tag} 的资源结构和 {count:N0} 个条目已核对";
                scan.Findings.Add(new()
                {
                    File = file, EngineId = "catalog-archives", Format = tag, ReaderKey = tag, Role = "archive",
                    Strong = true, NativeReadable = true, Entries = count, Description = detail,
                    RecognitionRoot = tag == "PGMM/PROJECT" ? Path.GetDirectoryName(file.Directory) : null
                });
                scan.Report.ReaderTrials.Add(new(source, format.Owner, "directory-read", "accepted", detail, "逐项读取并验证导出"));
                return true;
            }
            catch (Exception error) when (error is ProbeLimitException || error.InnerException is ProbeLimitException)
            {
                if (verifiedTag != null) return false;
                string detail = (error as ProbeLimitException ?? error.InnerException!).Message;
                scan.Findings.Add(new()
                {
                    File = file, EngineId = "catalog-archives", Format = tag, ReaderKey = tag, Role = "archive",
                    Strong = true, Description = $"{tag} 格式已识别，目录待试读", Warning = detail
                });
                scan.Report.ReaderTrials.Add(new(source, format.Owner, "candidate", "probe-deferred", detail,
                    "缩小扫描范围后重新检查"));
                return true;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException or OverflowException or
                DecoderFallbackException or UnauthorizedAccessException)
            {
                if (verifiedTag != null) return false;
                scan.Findings.Add(new()
                {
                    File = file, EngineId = "catalog-archives", Format = tag, ReaderKey = tag, Role = "archive",
                    Strong = true, Description = $"{tag} 格式已识别，资源结构未能读取", Warning = error.Message
                });
                string reason = error is NotSupportedException ? "unsupported" : "directory-invalid";
                scan.Report.ReaderTrials.Add(new(source, format.Owner, "candidate", reason, error.Message,
                    "查看结构或载荷限制"));
            }
        }
        return false;
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string, string, string>? reject, string root) => ByTag[tag].Family.Read(path, tag, token, reject, root);

    private sealed class ProbeLimitException() : IOException("现代格式目录读取达到本次扫描预算。");

    internal sealed class ProbeStream(Stream source, ScanInventory scan) : Stream
    {
        private bool _started;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => source.Length;
        public override long Position { get => source.Position; set => source.Position = value; }
        internal Stream Meter(Stream companion) => new ProbeStream(companion, scan);

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            scan.Token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(buffer.Length, Math.Max(0, Length - Position));
            if (count == 0) return 0;
            if (!scan.ReserveHeaderProbe(count, countHeader: !_started)) throw new ProbeLimitException();
            _started = true;
            return source.Read(buffer[..count]);
        }

        public override long Seek(long offset, SeekOrigin origin) => source.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
