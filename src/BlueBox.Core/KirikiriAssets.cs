using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static class KirikiriAssets
{
    internal const string LipDataCategory = "动态立绘数据";
    internal const string LipDataEvidence = "口型表 · 有限非负数值的逗号分隔振幅序列";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly UnicodeEncoding StrictUtf16Le = new(false, false, true);
    private static readonly UnicodeEncoding StrictUtf16Be = new(true, false, true);

    internal static Dictionary<(string Kind,string Stem),string> Catalog(ProjectSession project,CancellationToken token){
        var roles=new Dictionary<(string,string),string>();
        long budget=16*1024*1024;
        foreach(var a in project.Assets){
            string name=Path.GetFileName(a.Name).ToLowerInvariant();
            if(name is not ("cglist.csv" or "soundlist.csv"))continue;
            token.ThrowIfCancellationRequested();
            try{
                ProjectOrganizer.CheckPath(project.Root,a.RawPath);
                long size=new FileInfo(a.RawPath).Length;
                if(size>2*1024*1024 || size>budget || SafeFiles.HashFile(a.RawPath)!=a.Sha256)continue;
                budget-=size;
                using var csv=new StringReader(KagScript.Decode(File.ReadAllBytes(a.RawPath),out _));
                while(csv.ReadLine() is string line){
                    if(line.Length>8192 || line.StartsWith('#') || line.Contains('"'))continue;
                    var fields=line.Split(',',StringSplitOptions.TrimEntries);
                    if(fields.Length<2)continue;
                    for(int i=0;i<fields.Length;i++){
                        var field=fields[i];
                        if(field.Length==0 || field.Length>255 || field.IndexOfAny(['\\','/','%','&','|','*',':'])>=0)continue;
                        bool music=name=="soundlist.csv";
                        if(music && i!=0)break;
                        string id=Path.GetFileNameWithoutExtension(field).ToUpperInvariant();
                        bool thumb=id.EndsWith("_MINI") || id.StartsWith("THUM_") || id.EndsWith("_THUMB");
                        string role=music?"音乐":thumb?"CG 缩略图":"CG";
                        var key=(music?"audio":"image",id);
                        if(roles.TryGetValue(key,out var old) && old!=role)roles[key]="";
                        else roles[key]=role;
                    }
                }
            }catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException){}
        }
        return roles;
    }

    internal static string TextRole(string name){
        string path=name.Replace('\\','/').ToLowerInvariant();
        string[] parts=path.Split('/',StringSplitOptions.RemoveEmptyEntries);
        string file=parts.LastOrDefault()??"";
        if(file.StartsWith("dummy_",StringComparison.Ordinal)||file=="dummy.ks")return "test-text";
        if(parts.Contains("sysscn")||file=="sysmenu.ks")return "system-text";
        return "script-text";
    }

    // The KAG player can ship an editable movie-gallery sample under the same name as a real script.
    internal static string TextRole(string name,IReadOnlyList<DialogueLine> rows){
        string role=TextRole(name);
        if(role=="script-text" && Path.GetFileName(name).Equals("moviemode.ks",StringComparison.OrdinalIgnoreCase)
            && rows.Count>0 && rows.All(l=>l.Original.Contains("ダミー",StringComparison.OrdinalIgnoreCase)
                || l.Original.Contains("dummy",StringComparison.OrdinalIgnoreCase)))return "test-text";
        return role;
    }

    internal static (string Kind,string Category)? AuxiliaryAsset(string name,string rawPath,string root){
        string ext=Path.GetExtension(name).ToLowerInvariant();
        if(name.EndsWith(".vol.csv",StringComparison.OrdinalIgnoreCase))
            return IsLipAmplitudeTable(rawPath,root)?("metadata",LipDataCategory):null;
        if(ext is not (".sli" or ".txt" or ".amv" or ".pimg" or ".psb") || !SafeFiles.Within(rawPath,root))return null;
        try {
            using var file=File.OpenRead(rawPath); Span<byte> header=stackalloc byte[16];
            int count=file.ReadAtLeast(header,header.Length,false);var h=header[..count];
            if(ext is ".sli" or ".txt" && KirikiriSoundLoop.Candidate(h) &&
                KirikiriSoundLoop.Matches(file, ext == ".sli", default))return ("metadata",KirikiriSoundLoop.Category);
            if(ext==".amv" && count>=16 && h.StartsWith("AJPM"u8)
                && System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(h[4..])==file.Length)return ("animation","引擎动画");
            if(ext==".psb" && count==16){
                if(h.StartsWith("PSB\0"u8) && h[4] is 2 or 3 or 4 && h[5]==0)return ("other","PSB 对象");
                if(h.StartsWith(new byte[]{4,34,77,24}) && (h[4]&0xc2)==0x40 && (h[5]&0x8f)==0 && (h[5]>>4) is >=4 and <=7)
                    return ("other","LZ4 封装资源");
            }
            if(ext==".pimg" && count>=16 && h.StartsWith("PSB\0"u8) && h[4] is 2 or 3 && h[5]==0)
                return ("image","分层图像");
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException){}
        return null;
    }

    private static bool IsLipAmplitudeTable(string path, string root)
    {
        try
        {
            ProjectOrganizer.CheckPath(root, path);
            using var stream = File.OpenRead(path);
            if (stream.Length is <= 0 or > 2 * 1024 * 1024) return false;
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) return false;
            ReadOnlySpan<byte> payload = bytes;
            Encoding encoding = StrictUtf8;
            if (payload.StartsWith(new byte[] { 0xFF, 0xFE })) { encoding = StrictUtf16Le; payload = payload[2..]; }
            else if (payload.StartsWith(new byte[] { 0xFE, 0xFF })) { encoding = StrictUtf16Be; payload = payload[2..]; }
            else if (payload.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) payload = payload[3..];
            ReadOnlySpan<char> values = encoding.GetString(payload).AsSpan().Trim();
            // A CSV producer may wrap the entire amplitude sequence in a single quoted field.
            if (values.Length >= 2 && values[0] == '"' && values[^1] == '"') values = values[1..^1];
            while (true)
            {
                int separator = values.IndexOf(',');
                var field = (separator < 0 ? values : values[..separator]).Trim();
                if (field.IsEmpty || field.Contains('\0') ||
                    !double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out double amplitude) ||
                    !double.IsFinite(amplitude) || amplitude < 0) return false;
                if (separator < 0) return true;
                values = values[(separator + 1)..];
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        { return false; }
    }
}
