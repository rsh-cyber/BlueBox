namespace BlueBox.Core;

internal sealed class DiscProjectProjection(ProjectSession child, string parentRoot, string entranceId)
{
    private readonly DiscProjectSource source = child.Document.DiscSource ?? throw new InvalidDataException("盘内项目缺少光盘来源记录。");

    internal string Source(string member) => source.Prefix + member.Replace('\\', '/');
    private string Id(string id) => id.Length == 0 ? id : source.Prefix + id;
    private string? OptionalId(string? id) => id == null ? null : Id(id);

    internal AssetRecord Asset(AssetRecord asset)
    {
        var copy = asset.Copy();
        copy.DiscEntrance = entranceId;
        copy.EntranceEngine = asset.EntranceEngine ?? child.Document.Engine;
        copy.Id = Id(asset.Id);
        copy.Package = Source(asset.Package);
        copy.ParentResource = OptionalId(asset.ParentResource);
        copy.DependencyAssetId = Id(asset.DependencyAssetId);
        copy.Category = string.IsNullOrEmpty(asset.BrowseCategory) ? asset.Category : asset.BrowseCategory;
        copy.EntranceBrowseGroup = string.IsNullOrEmpty(asset.BrowseGroup) ? null : asset.BrowseGroup;
        copy.EntranceCategoryEvidence = string.IsNullOrEmpty(asset.CategoryEvidence) ? null : asset.CategoryEvidence;
        if (asset.VideoMp4.Length > 0) copy.VideoMp4 = RelativeOutput(asset.VideoMp4);
        copy.HgFrames = asset.HgFrames?.Select(frame => frame with { Path = RelativeOutput(frame.Path) }).ToList();
        copy.ArtemisIptTiles = asset.ArtemisIptTiles?.Select(tile => tile with { AssetId = Id(tile.AssetId) }).ToList();
        copy.DynamicPortraits = asset.DynamicPortraits?.Select(model => model with
        {
            ModelId = Id(model.ModelId),
            Summary = model.Summary is { } summary ? summary with { PreviewAssetId = OptionalId(summary.PreviewAssetId) } : null
        }).ToList();
        return copy;
    }

    private string RelativeOutput(string path) => Path.GetRelativePath(parentRoot, SafeFiles.Child(child.Root, path));

    internal DialogueLine Line(DialogueLine line)
    {
        var copy = line.CopyForVoiceBinding();
        copy.Id = Id(line.Id);
        copy.SourceScript = Id(line.SourceScript);
        copy.ScriptVoiceCandidateId = OptionalId(line.ScriptVoiceCandidateId);
        copy.CandidateAssetId = OptionalId(line.CandidateAssetId);
        copy.IndexedVoiceEntries = line.IndexedVoiceEntries.Select(Id).ToList();
        if (line.VoiceCall is { } call) copy.VoiceCall = call with { Script = Id(call.Script) };
        if (line.ScriptCall is { } edge) copy.ScriptCall = edge with { Target = OptionalId(edge.Target) };
        if (line.DisplayPage is { } page) copy.DisplayPage = page with
        {
            FirstId = Id(page.FirstId),
            Macros = page.Macros.Select(macro => macro with { Script = Id(macro.Script) }).ToArray()
        };
        copy.PsbReference = Reference(line.PsbReference);
        copy.PatchReadings = line.PatchReadings?.Select(reading => reading with
            { Script = Id(reading.Script), PsbReference = Reference(reading.PsbReference) }).ToList();
        if (line.PatchSuggestion is { } suggestion)
            copy.PatchSuggestion = suggestion with { Id = Id(suggestion.Id), Script = Id(suggestion.Script) };
        return copy;
    }

    private PsbTextReference? Reference(PsbTextReference? reference) =>
        reference == null ? null : reference with { Reader = Id(reference.Reader) };
}
