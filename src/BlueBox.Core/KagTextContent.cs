using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static class KagTextContent
{
    internal static void Classify(string name,string body,IReadOnlyList<DialogueLine> rows)
    {
        if(rows.Count==0)return;
        string role=KirikiriAssets.TextRole(name,rows);
        string stem=Path.GetFileNameWithoutExtension(name);
        var lines=body.ReplaceLineEndings("\n").Split('\n');
        bool Has(string text)=>body.Contains(text,StringComparison.OrdinalIgnoreCase);
        bool Filename(string pattern)=>Regex.IsMatch(stem,pattern,RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        bool Match(string text,string pattern)=>Regex.IsMatch(text,pattern,RegexOptions.CultureInvariant);
        if(role=="script-text"){
            var meaningful=lines.Select(l=>l.Trim()).Where(l=>l.Length>0 && !l.StartsWith(';')).ToArray();
            if(meaningful.Length>=3 && meaningful[0]=="(const) [" && meaningful.All(l=>Match(l,@"^(?:\(const\)\s*\[|void,?|-?\d+,?|\],?)$")))
                role="technical-text";
            else if(Filename(@"(?:^|[_-])(?:endroll|staffroll|credits)(?:$|[_\d-])") && rows.All(l=>l.Speaker.Length==0 && l.VoiceName.Length==0)
                && rows.Select(l=>l.Original.Trim()).Count(s=>Match(s,@"^【(?:原画|キャスト|音楽|企画[^】]*|デバッグ|主題歌)】$"))>=3
                && rows.All(l=>l.Original.Length<=128 && !Match(l.Original,@"[。「」！？]")))
                role="credits-text";
            else if(Filename(@"(?:^|[_-])test[_-]?movie$") && Has("[opmovie") && Has("[edmovie ") && Has("[cancelskip]") && rows.All(l=>l.Speaker.Length==0 && l.VoiceName.Length==0 && l.Original.Length<=32))
                role="test-text";
            else if(Filename(@"^test") && lines.Take(12).Any(s=>s.StartsWith(';') && s.Contains("テスト用")))role="test-text";
            else if(Filename(@"^about$") && Has("このソフトについて") && Has("@title") && Has("http"))role="system-text";
            else if(Filename(@"(?:menu$|^config_)") && Has("@playtimeline") && (Has("*page0") || Has("メニュー呼び出し")))role="system-text";
            else if(Filename(@"plugin") && Has("*drawsceneplaymenu") && Has("*listupcategory"))role="system-text";
        }
        // Optional example sections end at the next executable label. Real chapters may contain the same words.
        var exampleLines=new HashSet<int>();
        if(role=="script-text" && (Has("[macro ") || Has("[iscript]") || Has("@iscript"))){
            bool returned=false,example=false;
            for(int i=0;i<lines.Length;i++){
                string s=lines[i].Trim();
                if(s.StartsWith('*'))example=returned=false;
                if(returned && s.StartsWith(';') && s.Contains("サンプル") && (s.Contains("実行されない") || s.Contains("実行はされない")))example=true;
                if(example)exampleLines.Add(i+1);
                if(s.Length>0 && !s.StartsWith(';'))returned=s.Equals("[return]",StringComparison.OrdinalIgnoreCase)||s.Equals("@return",StringComparison.OrdinalIgnoreCase);
            }
        }
        bool plugin=Has("typeof(global.") && (Has("[iscript]") || Has("@iscript"));
        foreach(var line in rows){
            string selected=role;
            if(selected=="script-text" && exampleLines.Contains(line.SourceLine))selected="test-text";
            if(selected=="script-text" && plugin && line.SourceLine>0 && line.SourceLine<=lines.Length){
                string raw=lines[line.SourceLine-1].Trim();
                if(Match(raw,@"^(?://|[{}]\s*$|(?:if|elsif)\s*\(|\(?[a-zA-Z_]\w*(?:\.\w+)+\s*(?:[(!=<>]|&&)|[a-zA-Z_]\w*\(\);$)"))selected="technical-text";
            }
            if(selected!="script-text"){line.Kind=selected;line.SourceScope="KAG "+line.TextFolder;}
        }
    }
}
