using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class IndependentResources
{
    private const string NativeLooseMedia = "原生散装媒体";
    static bool IsPortable(string engine) => engine is "catalog-archives" or "advdx" or "reallive-voice";
    static readonly HashSet<string> Loose = new(StringComparer.OrdinalIgnoreCase){".png",".wav",".mp3",".ogg",".opus",".wma",".bmp",".jpg",".jpeg"};

    internal static void Attach(ScanInventory scan,List<GameCandidate> games)
    {
        var sources=scan.Findings.Where(f=>f.NativeReadable && IsPortable(f.EngineId)).ToLookup(scan.RootFor,StringComparer.OrdinalIgnoreCase);
        var roots=games.Select(g=>g.Root).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var owners=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        string Owner(ScanFile file)
        {
            if(owners.TryGetValue(file.Directory,out var owner))return owner;
            owner=scan.RootFor(file.Directory);
            while(!roots.Contains(owner) && !ScanInventory.Same(owner,scan.Selected) && scan.Inside(owner))
                owner=Path.GetDirectoryName(owner)!;
            return owners[file.Directory]=owner;
        }
        var files=scan.Files.Where(f=>Loose.Contains(f.Extension) || f.Extension is ".pak" or ".arc" or ".dat" or ".xp3" or ".bin")
            .ToLookup(Owner,StringComparer.OrdinalIgnoreCase);
        var nativeMedia = games.Any(game => StaticScenarioFiles.Profile(game) != null)
            ? scan.Files.Where(file => AssetKinds.Classify(file.Name).Kind is "image" or "audio" ||
                file.Extension is ".mid" or ".midi")
                .ToLookup(Owner, StringComparer.OrdinalIgnoreCase)
            : null;
        foreach(var group in games.GroupBy(g=>g.Root,StringComparer.OrdinalIgnoreCase).ToArray())
        {
            var main=group.Where(g=>!IsPortable(g.EngineId)).ToList();
            var portable=group.Where(g=>IsPortable(g.EngineId) && g.CanExtract).ToList();
            var targets=main.Count>0 ? main : group.OrderByDescending(g=>g.CanExtract).Take(1).ToList();
            foreach(var game in targets)
            {
                game.Evidence.AddRange(files[group.Key].Select(f=>f.AuxiliaryText).OfType<ScanEvidence>());
                var banks=sources[group.Key].ToList();
                foreach(var f in banks)
                {
                    if(f.EngineId==game.EngineId)continue;
                    if(f.Format is "WAV" or "OGG" or "MP3" or "PNG" or "BMP" or "JPEG" && game.CanExtract && game.EngineId is "avg32" or "reallive" or "systemnnn" or "bruns")continue;
                    if(game.EngineId=="reallive" && f.Format=="OVK" && game.Packages.Contains(f.File.Path))continue;
                    game.IndependentSources[f.File.Path]=f.ReaderKey??f.Format;
                    game.Packages.Remove(f.File.Path);
                    game.PackageCoverage.RemoveAll(row=>ScanInventory.Same(Path.Combine(game.Root,row.Source),f.File.Path));
                    game.PackageCoverage.AddRange(PackageCoverage.ForScan(game.Root,[f]));
                    game.EstimatedEntries+=f.Entries;
                    var source=Path.GetRelativePath(scan.Selected,f.File.Path);
                    foreach(var trial in scan.Report.ReaderTrials.Where(t=>t.Source==source && !game.ReaderTrials.Contains(t)))game.ReaderTrials.Add(trial);
                }
                if (game.CanExtract && StaticScenarioFiles.Profile(game) is { } profile && nativeMedia != null)
                {
                    var packages = game.Packages.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var file in nativeMedia[group.Key])
                    {
                        string relative = Path.GetRelativePath(game.Root, file.Path);
                        if (!packages.Contains(file.Path) && StaticScenarioFiles.IsLooseMedia(profile, game.Root, relative) &&
                            game.IndependentSources.TryAdd(file.Path, NativeLooseMedia))
                            game.EstimatedEntries++;
                    }
                }
                bool includeUnclaimed=game.EngineId is "kinetic" or "kirikiri" ||
                    (IsPortable(game.EngineId) && game.CanExtract) || !game.CanExtract || banks.Count>0 && game.IndependentSources.Count>0;
                if(includeUnclaimed || game.EngineId=="bgi")
                {
                    if(game.EngineId=="reallive-voice" && banks.Any(f=>f.Format=="NWK"))
                        game.Engine=banks.Any(f=>f.Format=="OVK")?"RealLive / OVK + NWK":"RealLive / NWK";
                    var known=game.Packages.Concat(game.LooseScenarios).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var companions=game.PackageReaders.Concat(game.IndependentSources)
                        .SelectMany(p=>LegacyArchives.CompanionPaths(p.Key,p.Value,game.Root))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach(var f in files[group.Key])
                    {
                        if(!known.Contains(f.Path) && !game.IndependentSources.ContainsKey(f.Path) && Loose.Contains(f.Extension) && (game.EngineId is "kinetic" or "kirikiri" || IsPortable(game.EngineId) || !game.CanExtract) &&
                           !(game.CanTrial && f.Length<=8*1024*1024 && f.Extension is ".png" or ".wav"))
                            { game.IndependentSources[f.Path]="散装媒体"; game.EstimatedEntries++; }
                        if(f.Extension is not (".pak" or ".arc" or ".dat" or ".xp3" or ".bin"))continue;
                        if(!includeUnclaimed && f.Extension!=".arc")continue;
                        string relative=Path.GetRelativePath(game.Root,f.Path);
                        if(f.AuxiliaryText!=null || known.Contains(f.Path) || companions.Contains(f.Path) || game.PackageCoverage.Any(row=>row.Source.Equals(relative,StringComparison.OrdinalIgnoreCase)) ||
                            IsUninstallList(f) || IsInnoUninstallLog(scan,f) || IsYurisConfiguration(scan,game,f))continue;
                        game.PackageCoverage.Add(new(){Source=relative,Format="待识别封包",Warning="未确认此来源的目录结构"});
                    }
                }
                if(banks.Any(f=>f.Format=="NWK"))
                {
                    game.Capability+="。NWK 语音可独立导出为 WAV，逐句对应需验证剧本引用。";
                    if(game.EngineId=="reallive-voice")
                        game.Capability="可按封包和槽号独立导出配音，NWK 转 WAV，OVK 保留 Ogg。逐句对应待剧本验证。";
                }
                if(game.IndependentSources.Count>0)
                {
                    var stage=game.Stages.FirstOrDefault(s=>s.Name=="资源提取");
                    if(stage!=null){stage.State="partial";stage.Description="逐一处理可读来源，分别报告其余封包";}
                }
            }
            if(sources[group.Key].Any())
                foreach(var other in portable.Except(targets))games.Remove(other);
        }
    }

    private static bool IsYurisConfiguration(ScanInventory scan, GameCandidate game, ScanFile file)
    {
        const int recordSize = 32 * sizeof(uint);
        if (game.EngineId != "yuris" || file.Length != recordSize || !ScanInventory.Same(file.Directory, game.Root))
            return false;
        bool engineSettings = file.Name.Equals("yscfg.dat", StringComparison.OrdinalIgnoreCase);
        if ((!engineSettings && !file.Name.Equals("yssfs.dat", StringComparison.OrdinalIgnoreCase)) ||
            !game.PackageCoverage.Any(row => row.Format == "YPF" && row.DirectoryReadable)) return false;

        var data = scan.Read(file, 0, recordSize, wholeFile: true).AsSpan();
        if (data.Length != recordSize) return false;
        // The save settings tool writes 32 DWORDs and changes only the storage location at +0x54.
        if (!engineSettings)
            return data[..0x54].IndexOfAnyExcept((byte)0) < 0 &&
                BinaryPrimitives.ReadUInt32LittleEndian(data[0x54..]) <= 3 && data[0x58..].IndexOfAnyExcept((byte)0) < 0;

        // The engine validates the active option ranges. Require the settings tool's fixed defaults
        // in the other initialized fields and zero in the unused words.
        if (data[0x2C] != 1 || data[0x40] != 2 || data[0x44] != 2 || data[0x48] != 1) return false;
        ReadOnlySpan<byte> maximumValues =
        [
            1, 1, 1, 1, 1, 1, 1, 3,
            3, 1, 1, 1, 1, 1, 1, 2,
            2, 2, 1, 0, 0, 0, 1, 0,
            0, 0, 0, 0, 0, 0, 0, 0
        ];
        for (int word = 0; word < maximumValues.Length; word++)
            if (BinaryPrimitives.ReadUInt32LittleEndian(data[(word * sizeof(uint))..]) > maximumValues[word]) return false;
        return true;
    }

    private static bool IsInnoUninstallLog(ScanInventory scan,ScanFile file)
    {
        const int headerSize=448, blockHeaderSize=12, recordSize=10;
        if(file.Extension!=".dat" || file.Length<headerSize)return false;
        var header=scan.Read(file,0,headerSize).AsSpan();
        if(header.Length!=headerSize)return false;
        int length=header[..64].IndexOf((byte)0);
        if(length<0 || header[length..64].IndexOfAnyExcept((byte)0)>=0 ||
            !(header[..length].SequenceEqual("Inno Setup Uninstall Log (b)"u8) ||
              header[..length].SequenceEqual("Inno Setup Uninstall Log (b) 64-bit"u8)))return false;

        // Inno Setup's packed header covers 444 bytes with CRC-32. The first
        // record block independently confirms the data format and boundaries.
        if(BinaryPrimitives.ReadUInt32LittleEndian(header[444..])!=CatalogArchives.Crc32(header[..444],0))return false;
        int records=BinaryPrimitives.ReadInt32LittleEndian(header[324..]);
        uint end=BinaryPrimitives.ReadUInt32LittleEndian(header[328..]);
        if(records<0 || end<headerSize || end>file.Length || headerSize+(long)records*recordSize>end)return false;
        if(records==0)return end==headerSize;

        var block=scan.Read(file,headerSize,blockHeaderSize).AsSpan();
        if(block.Length!=blockHeaderSize)return false;
        uint size=BinaryPrimitives.ReadUInt32LittleEndian(block);
        if(size is 0 or >4096 || size!=~BinaryPrimitives.ReadUInt32LittleEndian(block[4..]) ||
            headerSize+blockHeaderSize+(long)size>end)return false;
        var content=scan.Read(file,headerSize+blockHeaderSize,(int)size);
        return content.Length==size && CatalogArchives.Crc32(content)==BinaryPrimitives.ReadUInt32LittleEndian(block[8..]);
    }

    private static bool IsUninstallList(ScanFile file)
    {
        if(!Path.GetFileName(file.Path).Equals("Uninstall.dat",StringComparison.OrdinalIgnoreCase) ||
           file.Length is <=0 or >32768)return false;
        try
        {
            var lines=File.ReadAllLines(file.Path,DataJson.Japanese).Where(line=>!string.IsNullOrWhiteSpace(line)).ToArray();
            return lines.Length>0 && lines.All(line=>line.Length>3 && (line.StartsWith("dl ",StringComparison.Ordinal) ||
                line.StartsWith("rd ",StringComparison.Ordinal)) && !line.AsSpan(3).Trim().IsEmpty);
        }
        catch(IOException){return false;}
        catch(UnauthorizedAccessException){return false;}
    }

    internal static IEnumerable<ResourceSlice> Read(GameCandidate game,CancellationToken token,Action<string,string,string> reject)
    {
        foreach(var (path,format) in game.IndependentSources)
        {
            token.ThrowIfCancellationRequested();
            if(!SafeFiles.Within(path,game.Root))throw new InvalidDataException("独立来源超出所选游戏目录。");
            var entries = format switch
            {
                "散装媒体" => Media(path, token),
                NativeLooseMedia => new[] { new ResourceSlice(path, Path.GetFileName(path), 0, new FileInfo(path).Length) },
                DynamicPortraitModels.LooseSourceFormat => DynamicPortrait(path, game.Root),
                _ => CatalogArchives.Handles(format) ? CatalogArchives.Read(path, format, token, reject, game.Root)
                    : IndexedAudioAndPack.Read(path, format != "PKD/AdvDX", token, reject, format)
            };
            using var it=entries.GetEnumerator();
            while(true)
            {
                try { if(!it.MoveNext())break; }
                catch(Exception ex) when(ex is IOException or InvalidDataException or OverflowException or UnauthorizedAccessException)
                { reject(path,Path.GetFileName(path),ex.Message);break; }
                yield return it.Current;
            }
        }
    }

    private static IEnumerable<ResourceSlice> DynamicPortrait(string path, string root)
    {
        ProjectOrganizer.CheckPath(root, path);
        yield return new(path, Path.GetFileName(path), 0, new FileInfo(path).Length);
    }

    static IEnumerable<ResourceSlice> Media(string path,CancellationToken token)
    {
        long size=new FileInfo(path).Length;
        if(size<12 || size>64*1024*1024)throw new InvalidDataException("散装媒体长度超出当前校验范围。");
        var bytes=File.ReadAllBytes(path);
        string ext=Path.GetExtension(path).ToLowerInvariant();
        if(LegacyAudio.Candidate(bytes.AsSpan(0,Math.Min(96,bytes.Length)),ext,size) is {} legacy){
            LegacyAudio.Decode(path,Path.GetFileName(path),legacy,token);
            yield return new(path,Path.GetFileName(path),0,size,bytes,legacy);
            yield break;
        }
        if(GameAudioPorts.Candidate(bytes.AsSpan(0,Math.Min(96,bytes.Length)),ext,size) is {} audio){
            using var file=File.OpenRead(path);
            var track=GameAudioPorts.Inspect(file,audio);
            if(track.Extension is ".mp3" or ".ogg")GameAudioPorts.Decode(file,track,token);
            yield return new(path,Path.GetFileName(path),0,size,bytes,track.Tag);
            yield break;
        }
        if(WrappedPictures.Candidate(bytes.AsSpan(0,Math.Min(WrappedPictures.ProbeLength(ext),bytes.Length)),ext,size) is {} picture){
            WrappedPictures.Decode(path,picture,token);
            yield return new(path,Path.GetFileName(path),0,size,bytes,picture);
            yield break;
        }
        bool valid=ext switch {
            ".ogg"=>BurikoArchive.VorbisPages(bytes,token),
            ".jpg" or ".jpeg"=>HgJpeg.CheckStandalone(bytes),
            ".bmp"=>ValidBitmap(bytes),
            _=>TrialExtractor.WholeMedia(bytes)==ext
        };
        if(!valid)throw new InvalidDataException("散装媒体未通过内部格式校验。");
        yield return new(path,Path.GetFileName(path),0,size,bytes,"散装媒体");
    }

    internal static bool ValidBitmap(byte[] b)
    {
        if(b.Length<54 || b[0]!='B' || b[1]!='M' || BitConverter.ToUInt32(b,2)!=b.Length)return false;
        long offset=BitConverter.ToUInt32(b,10),header=BitConverter.ToUInt32(b,14);
        int width=BitConverter.ToInt32(b,18);long height=Math.Abs((long)BitConverter.ToInt32(b,22));
        int bits=BitConverter.ToUInt16(b,28);
        if(header<40 || offset<14+header || offset>b.Length || width<=0 || height<=0 || BitConverter.ToUInt16(b,26)!=1 ||
            bits is not (1 or 4 or 8 or 16 or 24 or 32) || BitConverter.ToUInt32(b,30)!=0)return false;
        return height<=(b.Length-offset)/(((long)width*bits+31)/32*4);
    }
}
