using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal sealed class AvgImageRoles
{
    private readonly Dictionary<string,HashSet<string>> roles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,string> families = new(StringComparer.OrdinalIgnoreCase);

    public AvgImageRoles(ProjectSession project, CancellationToken token)
    {
        foreach (var scene in project.Assets.Where(a => Regex.IsMatch(a.Name, @"^SEEN\d+\.TXT(?:\.pack)?$", RegexOptions.IgnoreCase))) {
            token.ThrowIfCancellationRequested();
            try {
                foreach (var (name,role) in AvgScenario.Load(scene,project.Root).ImageUses()) {
                    if (!roles.TryGetValue(name,out var found)) roles.Add(name, found = []);
                    found.Add(role);
                }
            } catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        // Infer a naming convention only from several distinct resources in this project.
        foreach (var group in roles.Where(k => CharacterFamily(k.Key).Length>0).GroupBy(k=>CharacterFamily(k.Key))) {
            var distinct = group.SelectMany(k => k.Value).Distinct().ToArray();
            if (group.Count() >= 3 && distinct.Length == 1) families[group.Key]=distinct[0];
        }
    }

    private static string CharacterFamily(string name) =>
        Regex.Match(name, @"^((?:CG|FG)[A-Z]+)\d",RegexOptions.CultureInvariant).Groups[1].Value;

    public (string Role,string Evidence) Classify(AssetRecord asset,string root,string stem)
    {
        var family=CharacterFamily(stem);
        bool direct=roles.TryGetValue(stem,out var found);
        if(!direct && family.Length==0)return ("","");
        try {
            if(!SafeFiles.Within(asset.RawPath,root))return ("其他图像","缺少可验证的 PDT 来源");
            using var stream=File.OpenRead(asset.RawPath);
            Span<byte> header=stackalloc byte[32];
            if(stream.ReadAtLeast(header,32,false)!=32 ||
                !(header[..5].SequenceEqual("PDT10"u8)||header[..5].SequenceEqual("PDT11"u8)) ||
                BitConverter.ToUInt32(header[8..])!=stream.Length || BitConverter.ToInt32(header[12..])<=0 || BitConverter.ToInt32(header[16..])<=0)
                return ("其他图像","PDT 表头未确认");
            int mask=BitConverter.ToInt32(header[28..]);
            if(mask<0 || (mask>0 && (mask<32 || mask>=stream.Length)))return ("其他图像","PDT 蒙版位置无效");
            string? role=direct ? (found!.Count==1?found.First():null) : families.GetValueOrDefault(family);
            if(role=="立绘" && mask>0 || role=="CG" && mask==0)
                return (direct?role:role+"候选",direct ? (role=="立绘"?"剧本图层叠加指令和 PDT 蒙版":"事件图鉴调用和无蒙版 PDT") : "同项目已验证的命名规律和 PDT 蒙版状态");
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException) { }
        return ("其他图像","图像用途证据不足或冲突");
    }
}