namespace BlueBox.Core;

internal static class GameAudioAssets
{
    internal static string? Owner(string key)=>LegacyAudio.Owner(key)??GameAudioPorts.Owner(key);

    internal static void Publish(AssetRecord asset,string root,string gameRoot,string? expected,CancellationToken token,string? archiveReader)
    {
        if(asset.DecodedSize is <=0 or >GameAudioPorts.Limit)return;
        using var stream=File.OpenRead(asset.RawPath);
        byte[] h=new byte[(int)Math.Min(stream.Length,96)];stream.ReadExactly(h);
        string ext=Path.GetExtension(asset.Name).ToLowerInvariant();
        string? legacy=LegacyAudio.Candidate(h,ext,stream.Length);
        // This archive assigns .koe to ordinary RIFF entries. The name is not a Mebius format marker.
        if(archiveReader=="BIN/Xuse" && legacy==LegacyAudio.MebiusTag)legacy=null;
        if(legacy!=null && (expected==null || expected==legacy)){
            string? origin=legacy=="RPGMVO"?SafeFiles.Child(gameRoot,asset.Package):null;
            var normalized=LegacyAudio.Decode(asset.RawPath,asset.Name,legacy,token,origin,gameRoot);
            PublishResult(legacy,normalized.Extension,normalized.Data,normalized.Original && ext==normalized.Extension);
            return;
        }
        string? tag=GameAudioPorts.Candidate(h,ext,stream.Length);
        if(tag==null){
            if(expected!=null)throw new InvalidDataException("音频头在提取时未通过复核");
            return;
        }
        GameAudioPorts.Layout layout;
        try{layout=GameAudioPorts.Inspect(stream,tag);}
        catch(InvalidDataException) when(expected==null && tag=="WAV"){return;}
        if(expected!=null && layout.Tag!=expected)throw new InvalidDataException("音频实际格式与扫描记录不一致");
        // Keep complete standard PCM waves, including any loop, label or ancillary chunks.
        bool intactWave=tag=="WAV" && layout.Extension==".wav";
        var data=intactWave?null:GameAudioPorts.Decode(stream,layout,token);
        bool unchanged=ext==layout.Extension && (intactWave || layout.Offset==0 && layout.Bytes==stream.Length && layout.Xor==0);
        PublishResult(layout.Tag,layout.Extension,data,unchanged);

        void PublishResult(string reader,string extension,byte[]? bytes,bool keepOriginal){
            string path=asset.RawPath;
            if(!keepOriginal){
                if(bytes==null){stream.Position=0;bytes=new byte[(int)stream.Length];stream.ReadExactly(bytes);}
                path=SafeFiles.Child(Path.Combine(root,"音频转换"),asset.Id+extension);
                asset.PreviewSha256=SafeFiles.WriteNew(path,bytes);asset.PreviewByteLength=bytes.Length;
            }
            bool alreadyAudio=asset.Kind=="audio" && asset.Category!="其他音频";
            asset.Kind="audio";
            if(reader==LegacyAudio.MebiusTag)
                asset.Category=ext switch {".koe"=>"语音",".mse"=>"音效",".bgm"=>"音乐",_=>"其他音频"};
            else if(!alreadyAudio){
                var category=AssetKinds.Classify(Path.ChangeExtension(asset.Name,extension),asset.Package).Category;
                if(category=="其他音频" && (OrganizationChecks.VoiceDirectory(asset.Package) ||
                    OrganizationChecks.VoiceDirectory(asset.Name) ||
                    Path.GetFileNameWithoutExtension(asset.Name).StartsWith("voice_",StringComparison.OrdinalIgnoreCase)))category="语音";
                asset.Category=category;
            }
            asset.PreviewPath=path;asset.PayloadReader=Owner(reader);
            if(!keepOriginal || expected!=null)asset.State=LegacyAudio.Tag(reader)+" 音频已核验";
        }
    }
}
