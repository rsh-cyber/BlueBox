using System.Text;
using Microsoft.ML.OnnxRuntime;

namespace BlueBox.Core;

internal static class ToolSearch
{
    internal const string Model = "multilingual-e5-small-int8/4D24E2BC/passage-v1";
    private static readonly object EncoderLock = new();
    private static E5Encoder? encoder;

    private static Dictionary<string,float[]>? Encode(string[] texts, bool passage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (EncoderLock)
        {
            try
            {
                if (encoder == null && !File.Exists(Path.Combine(AppContext.BaseDirectory, "models", "e5", "model_int8.onnx")))
                    return null;
                encoder ??= new E5Encoder();
                return encoder.Encode(texts, token, passage);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException
                or OnnxRuntimeException or InvalidOperationException)
            {
                encoder?.Dispose();
                encoder = null;
                return null;
            }
        }
    }

    internal static Dictionary<string,float[]>? EncodeCards(IEnumerable<LibraryTool> tools, CancellationToken token)
    {
        var cards = tools.ToDictionary(c => c.Id, c => string.Join(' ', c.Name, c.Category, c.Summary,
            string.Join(' ', c.Tags), string.Join(' ', c.Extensions), c.Usage));
        var vectors = Encode(cards.Values.ToArray(), true, token);
        return vectors == null ? null : cards.ToDictionary(p => p.Key, p => vectors[p.Value]);
    }

    internal static string Normalize(string? text) =>
        (text ?? "").Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant();

    private static string Hex(string? hint) =>
        Normalize(hint).Replace("0x", "").Replace(" ", "").Replace("-", "");

    private static bool Applicable(LibraryTool tool, ToolQuery q, bool aiRecipe)
    {
        if (tool.Conditions is not { } c) return true; // Legacy local cards are always marked unknown.
        if (q.Stage != null && !c.Stages.Contains(q.Stage) || q.InputKind != null && !c.InputKinds.Contains(q.InputKind))
            return false;
        if (q.HasProject == false && c.InputKinds is ["project"]) return false;
        return tool.Id switch
        {
            "local-engine-dry-run" => !aiRecipe,
            "voice-align" => q.HasDialogue != false,
            "verify-range" or "verify-pixels" => q.HasReference != false,
            _ => true
        };
    }

    private static bool Transposed(string query, string keyword)
    {
        if (query.Length < 6 || query.Length != keyword.Length) return false;
        for (int i = 0; i < query.Length - 1; i++)
            if (query[i] != keyword[i])
                return query[i] == keyword[i+1] && query[i+1] == keyword[i]
                    && query.AsSpan(i+2).SequenceEqual(keyword.AsSpan(i+2));
        return false;
    }

    // Unsegmented phrases such as "把差分立绘按坐标拼成完整图片" may only share part of a tool name.
    private static bool SharesPhrase(string query, string name)
    {
        const int length = 4;
        for (int i = 0; i + length <= name.Length; i++)
        {
            var phrase = name.AsSpan(i, length);
            if (phrase.IndexOfAnyExceptInRange('\u3040', '\u9fff') < 0 && query.AsSpan().Contains(phrase, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static (string reason, double score) MatchText(LibraryTool card, string query, string[] terms)
    {
        if (query.Length == 0) return ("", 0);
        var keywords = new[] { card.Id, card.Name }.Concat(card.Tags)
            .Concat(card.Extensions).Concat(card.EngineHints).Select(Normalize).ToArray();
        if (keywords.Contains(query)) return ("精确匹配", 10);
        if (keywords.Any(k => Transposed(query, k))) return ("拼写相近", 8);
        if (keywords.Skip(1).Any(k => k.Length >= 2 && query.Contains(k, StringComparison.Ordinal)))
            return ("名称或标签", 6);
        if (keywords.Append(Normalize(card.Summary)).Any(k => k.Contains(query, StringComparison.Ordinal)))
            return ("关键词", 3);
        if (SharesPhrase(query, Normalize(card.Name))) return ("名称片段", 2);
        int hits = terms.Count(t => keywords.Any(k => k.Contains(t, StringComparison.Ordinal)));
        if (hits > 0) return ("部分关键词", 3d * hits / terms.Length);
        if (Normalize(card.Category) == query) return ("分类名称", 1);
        return ("", 0);
    }

    internal static ToolResults Rank(ToolQuery request, List<ToolLibrary.Entry> entries, CancellationToken token)
    {
        if (request.Limit is < 1 or > 100 || request.Offset < 0 || request.Source is not (null or "local" or "official"))
            throw new ArgumentException("请检查分页范围和工具来源。");
        foreach (var term in new[] { request.Query, request.Category, request.Runtime, request.Magic, request.Engine, request.Extension })
            if (term != null && (term.Length > 512 || term.Contains('\0'))) throw new ArgumentException("搜索条件过长或无效。");

        if (request.Stage is not (null or "inspect" or "extract" or "verify" or "ingest" or "project"))
            throw new ArgumentException("stage 仅支持 inspect、extract、verify、ingest、project。");
        if (request.InputKind is not (null or "file" or "directory" or "staging" or "project"))
            throw new ArgumentException("inputKind 仅支持 file、directory、staging、project。");
        if (request.RecipeKind is not (null or "ai-recipe" or "reader-route" or "declarative-archive"))
            throw new ArgumentException("recipeKind 仅支持 ai-recipe、reader-route、declarative-archive。");

        string query = Normalize(request.Query), extension = Normalize(request.Extension).TrimStart('.'),
            engine = Normalize(request.Engine), magic = Hex(request.Magic);
        if (magic.Length != 0 && (magic.Length % 2 != 0 || !magic.All(Uri.IsHexDigit)))
            throw new ArgumentException("文件签名需要偶数位十六进制字节。");
        var terms = query.Split([' ', '\t', '\r', '\n', ',', '，', '。', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s.Length >= 2).Distinct().Take(24).ToArray();
        bool aiRecipe = request.RecipeKind == "ai-recipe" ||
            query.Replace("-", "").Replace("_", "").Replace(" ", "").Contains("airecipe", StringComparison.Ordinal);
        var candidates = entries.Where(e => Applicable(e.Card, request, aiRecipe)
            && (request.Category == null || Normalize(e.Card.Category) == Normalize(request.Category))
            && (request.Runtime == null || Normalize(e.Card.Runtime) == Normalize(request.Runtime))).ToArray();

        bool useModel = request.Semantic && query.Length != 0;
        var vector = useModel ? Encode([query], false, token)?[query] : null;
        var missing = candidates.Where(e => e.Vector == null).Select(e => e.Card).ToArray();
        var extra = vector != null && missing.Length > 0 ? EncodeCards(missing, token) : null;
        bool wantsText = new[] { "剧本","编译脚本","台词读取","台词恢复","脚本结构","文字提取","文本恢复","脚本解码","scenario text","compiled script","シナリオ解析" }
            .Any(query.Contains);
        var ranked = new List<ToolCandidate>();
        foreach (var entry in candidates)
        {
            token.ThrowIfCancellationRequested();
            var card = entry.Card;
            var reasons = new List<string>();
            double score = 0;
            void Add(string why, double weight) { reasons.Add(why); score += weight; }

            var absent = new List<string>();
            var mismatches = new List<string>();
            void Feature(string label, string input, bool match, int weight)
            {
                if (input.Length == 0) return;
                if (match) Add(label, weight);
                else mismatches.Add(label + "未命中");
            }

            bool extMatch = extension != "" && card.Extensions.Any(s => Normalize(s).TrimStart('.') == extension);
            bool magicMatch = magic != "" && card.MagicHints.Any(s => Hex(s).Length >= 2 && magic.StartsWith(Hex(s), StringComparison.Ordinal));
            if (card.Extensions.Length > 0) Feature("扩展名", extension, extMatch, 4);
            Feature("引擎", engine, card.EngineHints.Any(s => Normalize(s) == engine), 3);
            Feature("文件签名", magic, magicMatch, 6);
            var (reason, textScore) = MatchText(card, query, terms);
            if (textScore > 0) Add(reason, textScore);

            var other = entry.Vector ?? extra?.GetValueOrDefault(card.Id);
            if (vector != null && other != null && !aiRecipe)
            {
                double cosine = 0;
                for (int i = 0; i < vector.Length; i++) cosine += vector[i] * other[i];
                // Weak similarity can break ties, never override a missing format or hard prerequisite.
                if (score > 0 && cosine >= 0.80 || cosine >= 0.92 && mismatches.Count == 0)
                    Add("语义相近", Math.Min(1.5, (cosine - 0.79) * 9));
            }
            if (card.Id=="probe-script" && wantsText && textScore == 0)
                Add("通用结构探测", 2);
            if (score == 0 && (query != "" || extension != "" || magic != "" || engine != "")) continue;
            if (request.Category != null) reasons.Add("分类");
            if (request.Runtime != null) reasons.Add("运行环境");
            if (card.Conditions != null)
            {
                if (request.Stage != null) reasons.Add("阶段");
                if (request.InputKind != null) reasons.Add("输入类型");
                if (card.Conditions.InputKinds is ["project"] && request.HasProject == null && request.InputKind != "project")
                    absent.Add("需已有项目");
                if (card.Id == "probe-script" && query != Normalize(card.Name) && query != card.Id)
                    absent.Add("仅探测原件结构。试读仍需核对真实指令和文字来源");
                if (card.Id == "verify-script-map" && request.InputKind == null)
                    absent.Add("需要原件、可读见证和 scriptMaps 暂存清单");
                if (card.Id == "patch" && request.HasPatch != true)
                    absent.Add("需有已核实的修正与补丁清单，先核对来源及增量");
                if (card.Id == "verify-audio" && !extMatch && !magicMatch)
                    absent.Add("需确认 Ogg 或 WAV 文件，或提供候选流的绝对偏移");
                if (card.Id == "voice-align" && request.HasDialogue == null) absent.Add("需台词证据");
                if (card.Id is "verify-pixels" or "verify-range" && request.HasReference == null)
                    absent.Add(card.Conditions.Prerequisite);
                if (card.Id == "local-engine-dry-run" && request.RecipeKind == null)
                    absent.Add("仅限 declarative-archive 或 reader-route");
                if (card.Id is "scan" or "extract" && request.InputKind == "file" &&
                    (extension.Length == 0 || !DiscImages.IsImagePath("sample." + extension)))
                    absent.Add("请选择所属游戏目录或支持的光盘镜像，不能直接传入单个资源封包");
                if (card.Id == "decode" && !extMatch && !magicMatch) absent.Add("需确认该文件类型可解码");
            }
            string applicability = card.Conditions == null ? "unknown"
                : absent.Count != 0 || mismatches.Count != 0 || textScore < 6 || card.Id == "inspect" && request.InputKind == null
                    ? "auxiliary" : "direct";
            ranked.Add(new(card.Id, entry.Source, card.Name, card.Category, card.Summary, card.Runtime,
                entry.Revision, entry.HasBackup, Math.Round(score, 4), reasons.ToArray(), applicability,
                absent.ToArray(), mismatches.ToArray()));
        }
        return new(ranked.OrderByDescending(x => x.Score).ThenBy(x => x.Id, StringComparer.Ordinal)
            .Skip(request.Offset).Take(request.Limit).ToArray(), ranked.Count,
            !request.Semantic ? "disabled" : !useModel ? "not-requested" : vector == null ? "unavailable" : "enabled",
            aiRecipe ? "ai-recipe 需人工复现。请逐项核对输入、依赖、步骤、预期输出和验证证据。" :
            wantsText && ranked.Any(c=>c.Id=="probe-script") ?
                "剧本目标可用 probe --mode script 检查本轮原件。媒体解码与剧本处理分开。对比样本试读一段并记录原件位置，单份为空时换样本，有证据才扩大范围。" :
            wantsText && ranked.Count==0 && request.Source!="local" ?
                "当前条件未命中。确认是否有可读原件，再按 inspect 阶段检索探测疑似编译剧本。缺少证据时保留未恢复。" : null);
    }
}
