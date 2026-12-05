using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public static partial class EmbeddedMultilingualText
{
    internal readonly record struct SlotLanguage(string Language, string? DeclaredKey = null);

    private enum WritingSystem { Ambiguous, Japanese, Han, Latin, Hangul, Cyrillic, Greek, Arabic, Other }

    private const string SimplifiedHan = "这们么说过还让给对没应为发经动现关点机头实问体从来时里个书长见进开车马门电话请谢爱欢乐声听觉样总战结线绝继续验变国图学无气汉语简吗会后认备试齐规连选买飞刘边达写该际伤东刚静远难视观决独宁单师养术复务";
    private const string TraditionalHan = "這們麼說過還讓給對沒應為發經動現關點機頭實問體從來時裡個書長見進開車馬門電話請謝愛歡樂聲聽覺樣總戰結線絕繼續驗變國圖學無氣漢語簡嗎會後認備試齊規連選買飛劉邊達寫該際傷東剛靜遠難視觀決獨寧單師養術復務";
    private static readonly Regex LatinWord = new(@"[A-Za-z\u00C0-\u024F]+", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> EnglishMarkers = new((
        "a again am an and are as at be been but by can come could did do does for from get go goodbye got had has have he hello her here him his how i if in is it its just let like may me might my no not now of on one or our out said say she so some than thank thanks that the their them then there these they this to too up us want was wait we well were what when where which who why will with would yes you your").Split(' '),
        StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> OtherLatinMarkers = new((
        "aux avec cette dans des elle est et je les leur mais moi nous pas peux plus pour quand que qui ses sur suis toi une vous être auf das dass der die ein eine du euch habe ich mit nicht sein sind und von was wir aunque aquí como estoy ella ellos eres esta esto gracias las los para pero por porque puedo qué somos tengo usted vamos vosotros").Split(' '),
        StringComparer.OrdinalIgnoreCase);

    // Compare aligned fields across the whole script. The per-slot thresholds below require
    // script-wide coverage, diverse text and sustained differences from the primary slot.
    internal static Dictionary<int, SlotLanguage> VerifySlots(IReadOnlyList<DialogueLine> rows, string[]? declarations,
        CancellationToken token)
    {
        if (rows.Count == 0 || rows.Count < 3 && declarations == null) return [];
        var slots = new Dictionary<int, SlotStatistics> { [0] = new() };
        foreach (var line in rows)
        {
            token.ThrowIfCancellationRequested();
            slots[0].Add(line.Original, line.Original);
            if (line.ScriptVariants == null) continue;
            foreach (var variant in line.ScriptVariants)
            {
                if (!slots.TryGetValue(variant.Slot, out var stats)) slots[variant.Slot] = stats = new();
                stats.Add(variant.Text, line.Original);
            }
        }
        if (slots.Count < 2) return [];

        if (declarations != null && slots.All(slot => !Conflicts(slot.Value, declarations[slot.Key])))
        {
            return slots.Where(slot => slot.Value.Nonempty > 0).ToDictionary(slot => slot.Key,
                slot => new SlotLanguage(CanonicalLanguageBucket(declarations[slot.Key])!, declarations[slot.Key]));
        }

        var eligible = slots.Where(slot => slot.Value.HasCorpusEvidence && (slot.Key == 0 ||
            Shares(slot.Value.Nonempty, rows.Count, 70) && Shares(slot.Value.Different, slot.Value.Nonempty, 60)))
            .ToDictionary(slot => slot.Key, slot => slot.Value);
        if (!eligible.TryGetValue(0, out var primary)) return [];

        var hanDirections = eligible.Values.Select(slot => slot.HanDirection(minimum: 2)).ToHashSet();
        int minHanVotes = hanDirections.Contains(1) && hanDirections.Contains(-1) ? 2 : 3;
        string original = primary.Classify(minHanVotes) ?? "other";
        var result = new Dictionary<int, SlotLanguage>();
        foreach (var (slot, stats) in eligible)
        {
            if (slot == 0) continue;
            string language = stats.Classify(minHanVotes) ?? "other";
            if (language == original && stats.Script == primary.Script) continue;
            if (stats.Script == WritingSystem.Latin && primary.Script == WritingSystem.Latin &&
                (language == "other" && !stats.HasOtherLatinEvidence || original == "other" && !primary.HasOtherLatinEvidence))
                continue;
            result[slot] = new(language);
        }
        if (result.Count > 0) result[0] = new(original);
        return result;
    }

    private static bool Conflicts(SlotStatistics stats, string declared)
    {
        string? bucket = CanonicalLanguageBucket(declared);
        if (stats.Classify(minHanVotes: 3) is { } observed) return bucket != observed;
        if (stats.Letters < 12) return false;
        return bucket switch
        {
            "ja" => stats.Script is WritingSystem.Latin or WritingSystem.Hangul or WritingSystem.Cyrillic or WritingSystem.Greek or WritingSystem.Arabic,
            "en" => stats.Script is not (WritingSystem.Latin or WritingSystem.Ambiguous) || stats.HasOtherLatinEvidence,
            "zh-Hans" or "zh-Hant" => stats.Script is not (WritingSystem.Han or WritingSystem.Ambiguous),
            _ => false,
        };
    }

    private static bool Shares(int part, int whole, int percent) => whole > 0 && 100L * part >= (long)percent * whole;

    private sealed class SlotStatistics
    {
        private readonly HashSet<string> examples = new(StringComparer.Ordinal);
        private int kana, han, latin, ascii, hangul, cyrillic, greek, arabic, other;
        private int simplified, traditional, words, english, otherLatin;
        internal int Letters { get; private set; }
        internal int Nonempty { get; private set; }
        internal int Different { get; private set; }
        internal bool HasCorpusEvidence => examples.Count >= 3 && Letters >= 12 && Script != WritingSystem.Ambiguous;
        internal bool HasOtherLatinEvidence => otherLatin >= 3 && otherLatin >= english * 2 && Shares(otherLatin, words, 12);
        internal WritingSystem Script =>
            kana >= 3 && Shares(kana, Letters, 18) && Shares(kana + han, Letters, 80) ? WritingSystem.Japanese :
            Shares(han, Letters, 85) && !Shares(kana, Letters, 2) ? WritingSystem.Han :
            Shares(latin, Letters, 80) ? WritingSystem.Latin :
            Shares(hangul, Letters, 80) ? WritingSystem.Hangul :
            Shares(cyrillic, Letters, 80) ? WritingSystem.Cyrillic :
            Shares(greek, Letters, 80) ? WritingSystem.Greek :
            Shares(arabic, Letters, 80) ? WritingSystem.Arabic :
            Shares(other, Letters, 80) ? WritingSystem.Other : WritingSystem.Ambiguous;

        internal string? Classify(int minHanVotes) => Script switch
        {
            WritingSystem.Japanese => "ja",
            WritingSystem.Latin when english >= 3 && english >= otherLatin * 2 && Shares(english, words, 18) &&
                Shares(latin, Letters, 97) && Shares(ascii, latin, 90) => "en",
            WritingSystem.Han => HanDirection(minHanVotes) switch { 1 => "zh-Hans", -1 => "zh-Hant", _ => null },
            _ => null,
        };

        internal int HanDirection(int minimum)
        {
            if (Script != WritingSystem.Han) return 0;
            if (Strong(simplified, traditional)) return 1;
            return Strong(traditional, simplified) ? -1 : 0;

            bool Strong(int winner, int loser) => winner - loser >= minimum && winner >= loser * 3 && Shares(winner, han, 2);
        }

        internal void Add(string text, string original)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            Nonempty++;
            int before = Letters;
            foreach (Rune rune in text.EnumerateRunes())
            {
                if (!Rune.IsLetter(rune)) continue;
                Letters++;
                int value = rune.Value;
                switch (value)
                {
                    case >= 0x3041 and <= 0x3096 or >= 0x30A1 and <= 0x30FA or >= 0xFF66 and <= 0xFF9D:
                        kana++; break;
                    case >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x323AF:
                        han++;
                        if (rune.IsBmp && SimplifiedHan.Contains((char)value)) simplified++;
                        if (rune.IsBmp && TraditionalHan.Contains((char)value)) traditional++;
                        break;
                    case >= 'A' and <= 'Z' or >= 'a' and <= 'z': latin++; ascii++; break;
                    case >= 0x00C0 and <= 0x024F or >= 0x1E00 and <= 0x1EFF: latin++; break;
                    case >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F or >= 0xAC00 and <= 0xD7AF: hangul++; break;
                    case >= 0x0400 and <= 0x052F or >= 0x2DE0 and <= 0x2DFF or >= 0xA640 and <= 0xA69F: cyrillic++; break;
                    case >= 0x0370 and <= 0x03FF or >= 0x1F00 and <= 0x1FFF: greek++; break;
                    case >= 0x0600 and <= 0x06FF or >= 0x0750 and <= 0x077F or >= 0x08A0 and <= 0x08FF: arabic++; break;
                    default: other++; break;
                }
            }
            if (Letters > before)
            {
                if (examples.Count < 3) examples.Add(text.Trim());
                if (!text.AsSpan().Trim().Equals(original.AsSpan().Trim(), StringComparison.OrdinalIgnoreCase)) Different++;
            }
            foreach (var match in LatinWord.EnumerateMatches(text))
            {
                words++;
                if (match.Length > 10) continue;
                string word = text.Substring(match.Index, match.Length);
                if (EnglishMarkers.Contains(word)) english++;
                if (OtherLatinMarkers.Contains(word)) otherLatin++;
            }
        }
    }
}
