namespace BlueBox.Core;

internal static class SiglusKeyCatalog
{
    internal const int ExtraKeySize = 16;

    // Public Scene.pck EASY_ANGOU_CODE and Gameexe.dat GAMEEXE_DAT_ANGOU_CODE.
    // https://github.com/Jirehlov/SiglusSceneScriptUtility/blob/main/src/siglus_ssu/const.py
    private static readonly byte[] SceneMaskBytes = Convert.FromHexString(
        "70F8A6B0A1A5284FB52F48FAE1E94BDEB74F62958BE00380E7CF0F6B9201EBF8" +
        "A288CE630438D26D8CD28876A792718F4EB68D017988830AF9E92CDB67DB9114D" +
        "59A4E79172308960E1D15F9A5A06F5817C8A946DA22FFFD871242FBA9B8676C9" +
        "16764F9D11EE450646FF20BDE40E747F103CC2AAD7F3421A06426986CED69F4B" +
        "523086E7D92F6EB93F07A895EF9F87AAFE8A948C2AC116B2B33A7400DDC7DA75" +
        "BCFC831D177528D82AC41B873A54F267C0F39DA5B374ADEA4490B7C17A343AE7" +
        "7066473C043A3185A0F9F024C7E8B019F2DAE725413FF96AE0B3458CFE30078" +
        "BEE3F561E4877CFC80AFC48D463A5DD036BCE5607768084FBBABE27807E873BF");
    private static readonly byte[] GameexeMaskBytes = Convert.FromHexString(
        "D829B9163D1A76D0879B2D0C7BD1A919229F91736A35B17ED1B5E7E6D5F506D6" +
        "BABFF3453FF161DD4C676A6F74EC7A6F26740EDB274CA5F10E2D70C4405D4FDA" +
        "9EC5497BBDE8DFEECAF492DEE47610DD2A52DC734E548C303D9AB29BB8932955" +
        "FA7AC9DA1097E5B62302DD384C9B1F9AD549E9340F282D1B52395C368956A796" +
        "14BE2EC53E085F47A9DF889FD4CC691F309FE7CD8045F3E72A1D16B2F154C86C" +
        "2B0DD465F7E336D4A53BD1794C54F02AB4B256452EAB7B88C5FA74AD03B89ED5" +
        "F56FDCFA444931F68332FFC2B1E9E1983D6F310DACB108839D0D10D141F900BA" +
        "1ACF1371E486212F2365C345A0C392489DEADD312CE9E21022AAE1AD2CC42D7F");

    // Public resource-key example. Acceptance depends on both binary companions.
    // https://github.com/xmoezzz/siglus_static_key_tool/blob/main/README.md#resource-crack-mode
    private static readonly byte[][] PublishedCandidates = [Convert.FromHexString("360FC96E2ED38B0F66A570C323A36E94")];

    internal static ReadOnlySpan<byte> SceneMask => SceneMaskBytes;
    internal static ReadOnlySpan<byte> GameexeMask => GameexeMaskBytes;

    internal static IEnumerable<byte[]> DistinctCandidates(IReadOnlyList<byte[]>? candidates)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (byte[] candidate in candidates ?? PublishedCandidates)
        {
            if (candidate is { Length: ExtraKeySize } && seen.Add(Convert.ToHexString(candidate)))
                yield return candidate;
        }
    }
}
