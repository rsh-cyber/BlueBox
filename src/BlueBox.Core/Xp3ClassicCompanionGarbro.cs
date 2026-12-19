// GARbro XP3 data fields, adapted from morkt/GARbro (MIT).
// Copyright (C) 2016-2018 by morkt
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to
// deal in the Software without restriction, including without limitation the
// rights to use, copy, modify, merge, publish, distribute, sublicense, and/or
// sell copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS
// IN THE SOFTWARE.

namespace BlueBox.Core;

internal static partial class Xp3CxGarbroProfiles
{
    private static Xp3ClassicParameters? ReadClassicCompanion(NrbfReader reader, ClassNode profile,
        Xp3ClassicParameters parameters)
    {
        if (!reader.HasLibrary(profile, "ArcFormats") || profile.Layout.Name != KiriKiri + parameters.Kind)
            return null;

        if (parameters.Kind is Xp3ClassicKind.PureMoreCrypt or Xp3ClassicKind.RhapsodyCrypt)
        {
            if (!Text("<FileListName>k__BackingField", out string? list)) return null;
            parameters = parameters with { FileListName = list };
            if (parameters.Kind == Xp3ClassicKind.PureMoreCrypt)
            {
                if (!Text("<CharMap>k__BackingField", out string? map) ||
                    !Text("<LayerNameSuffix>k__BackingField", out string? suffix, nullable: true))
                    return null;
                parameters = parameters with { CharMap = map, LayerNameSuffix = suffix };
            }
        }
        else
        {
            string field = parameters.Kind == Xp3ClassicKind.ChainReactionCrypt ?
                "m_list_bin" : "ChainReactionCrypt+m_list_bin";
            if (!Text(field, out string? list)) return null;
            parameters = parameters with { ListBin = list };
        }
        return Xp3ClassicCompanions.Valid(parameters) ? parameters : null;

        bool Text(string field, out string? text, bool nullable = false)
        {
            text = null;
            if (!profile.TryGet(field, out var value)) return false;
            if (value.IsNull) return nullable;
            if (reader.Resolve(value) is not StringNode node) return false;
            text = node.Text;
            return true;
        }
    }
}
