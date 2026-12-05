namespace BlueBox.Core;

internal static class UnityResourceRoles
{
    internal static (string Category, string Group, string Evidence)? Classify(AssetRecord asset)
    {
        if (asset.UnityPathSource is not { } source || asset.UnityVirtualPath is not { } path) return null;
        string bundle = Path.GetFileNameWithoutExtension(asset.Package).ToLowerInvariant();
        var folders = MetaAssets.Parts(path).SkipLast(1).Select(p => p.ToLowerInvariant()).ToArray();
        string? role = folders.Reverse().Append(bundle).FirstOrDefault(p => asset.Kind switch
        {
            "image" => p is "bg" or "background" or "backgrounds" or "cg" or "plus_cg" or "gallery_images" or "gallery_thumbnails" or
                "sprites" or "character" or "characters" or "portrait" or "portraits" or "gui" or "menu" or "ui",
            "audio" => p is "music" or "audio_music" or "sound" or "sound_effects" or "voice" or "voices" ||
                MetaAssets.Words(p).Any(s => s is "bgm" or "sfx" or "se"),
            _ => false
        });
        const string bundlePath = "AssetBundle (142)";
        if (role == null && asset.IsImage && source == bundlePath)
        {
            for (int i = 0; i + 2 < folders.Length; i++)
                if (folders[i] == "art" && folders[i + 1] == "images" && folders[i + 2] == bundle)
                    return ("立绘", "", $"{source} 虚拟路径「{path}」 · 图像目录与同名封包对应");
        }
        if (role == null) return null;
        string category = (asset.Kind, role) switch
        {
            ("image", "bg" or "background" or "backgrounds") => "背景",
            ("image", "gallery_images" or "gallery_thumbnails" or "cg" or "plus_cg") => "CG",
            ("image", "gui" or "menu" or "ui") => "界面",
            ("image", _) => "立绘",
            ("audio", "voice" or "voices") => "语音",
            ("audio", "music" or "audio_music") => "音乐",
            ("audio", _) when MetaAssets.Words(role).Contains("bgm") => "音乐",
            _ => "音效"
        };
        return (category, role is "gallery_images" or "gallery_thumbnails" ? "画廊" : "",
            $"{source} 虚拟路径「{path}」 · 用途词段「{role}」");
    }
}
