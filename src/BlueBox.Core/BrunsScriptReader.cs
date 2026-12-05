using System.Text;

namespace BlueBox.Core;

public sealed class ScriptLiteral
{
    public string Script { get; set; } = "";
    public int Line { get; set; }
    public int ByteOffset { get; set; }
    public string Text { get; set; } = "";
    public string RawLiteral { get; set; } = "";
}
public sealed class BrunsScriptResult
{
    public string Encoding { get; set; } = "";
    public List<ScriptLiteral> Literals { get; } = [];
    public List<DialogueLine> Fragments { get; } = [];
}
public static class BrunsScriptReader
{
    public static BrunsScriptResult Read(byte[] bytes,string script,CancellationToken token=default)
    {
        if(bytes.Length>4*1024*1024)throw new InvalidDataException("BSO 超过当前 4 MiB 脚本读取上限。");
        Encoding encoding=DataJson.Japanese;int bom=0;
        if(bytes.AsSpan().StartsWith(new byte[]{239,187,191})){encoding=new UTF8Encoding(false,true);bom=3;}
        else if(bytes.AsSpan().StartsWith(new byte[]{255,254})){encoding=new UnicodeEncoding(false,false,true);bom=2;}
        var source=encoding.GetString(bytes,bom,bytes.Length-bom);
        var parser=new Reader(source,token);var roots=parser.Parse();
        if(!roots.Any(n=>Head(n).StartsWith("a3:",StringComparison.Ordinal)))
            throw new NotSupportedException("BSO 不是当前已验证的 a3 文本脚本配置。");
        var result=new BrunsScriptResult{Encoding=encoding.CodePage==932?"CP932":encoding.WebName};
        void Visit(Node node,bool quoted,string scope)
        {
            token.ThrowIfCancellationRequested();
            if(node.IsString)
            {
                result.Literals.Add(new(){Script=script,Line=node.Line,ByteOffset=bom+encoding.GetByteCount(source.AsSpan(0,node.Start)),
                    Text=node.Value,RawLiteral=source.Substring(node.Start,node.End-node.Start)});
                return;
            }
            if(node.Children==null)return;
            var head=Head(node);
            quoted|=node.Quoted||head=="quote";
            if(head is "a3:define-set" or "a3:define-sub")scope=head+"@"+node.Start;
            if(!quoted&&head=="a3:send-string"&&node.Children.Count>=2&&node.Children[1].IsString)
            {
                var value=node.Children[1];var offset=bom+encoding.GetByteCount(source.AsSpan(0,value.Start));
                result.Fragments.Add(new(){Id="BRUNS:"+script.Replace('\\','/')+":"+offset,TextId=result.Fragments.Count,
                    ScriptOffset=offset,SourceScript=script,SourceLine=value.Line,SourceScope=scope,
                    Original=value.Value,RawText=source.Substring(value.Start,value.End-value.Start),
                    Kind="script-text",VoiceStatus="not-parsed"});
            }
            foreach(var child in node.Children)Visit(child,quoted,scope);
        }
        foreach(var root in roots)Visit(root,false,"root");
        return result;
    }
    private static string Head(Node node)=>node.Children is {Count:>0}&&!node.Children[0].IsString?node.Children[0].Value:"";
    private sealed class Node
    {
        public int Start,End,Line;
        public bool IsString,Quoted;
        public string Value="";
        public List<Node>? Children;
    }
    private sealed class Reader(string source,CancellationToken token)
    {
        private int _position,_line=1,_nodes;
        public List<Node> Parse(){var nodes=new List<Node>();White();while(_position<source.Length){nodes.Add(Read(0));White();}return nodes;}
        private void Next(){if(source[_position++]=='\n')_line++;}
        private void White()
        {
            while(_position<source.Length)
            {
                if(char.IsWhiteSpace(source[_position])){Next();continue;}
                if(source[_position]==';'){while(_position<source.Length&&source[_position]!='\n')Next();continue;}
                break;
            }
        }
        private Node Read(int depth)
        {
            if(depth>64||++_nodes>1000000)throw new InvalidDataException("BSO 嵌套或节点数量超出限制。");
            if((_nodes&511)==0)token.ThrowIfCancellationRequested();
            White();if(_position>=source.Length)throw new InvalidDataException("BSO 表达式被截断。");
            var node=new Node{Start=_position,Line=_line};var first=source[_position];
            if(first=='(')
            {
                node.Children=[];Next();White();
                while(_position<source.Length&&source[_position]!=')'){node.Children.Add(Read(depth+1));White();}
                if(_position>=source.Length)throw new InvalidDataException("BSO 括号未闭合，行 "+node.Line);
                Next();node.End=_position;return node;
            }
            if(first==')')throw new InvalidDataException("BSO 多余的右括号，行 "+_line);
            if(first=='\''){Next();node.Children=[Read(depth+1)];node.Quoted=true;node.End=_position;return node;}
            if(first=='"')
            {
                node.IsString=true;Next();var text=new StringBuilder();var closed=false;
                while(_position<source.Length)
                {
                    var c=source[_position];Next();
                    if(c=='"'){closed=true;break;}
                    if(c=='\\')
                    {
                        if(_position>=source.Length)throw new InvalidDataException("BSO 字符串转义被截断。");
                        var escaped=source[_position];Next();
                        if(escaped is '"' or '\\')text.Append(escaped);
                        else{text.Append('\\');text.Append(escaped);}
                    }
                    else text.Append(c);
                }
                if(!closed)throw new InvalidDataException("BSO 字符串未闭合，行 "+node.Line);
                node.Value=text.ToString();node.End=_position;return node;
            }
            while(_position<source.Length&&!char.IsWhiteSpace(source[_position])&&source[_position] is not ('(' or ')' or ';'))
            {
                if(char.IsControl(source[_position]))throw new InvalidDataException("BSO 包含未验证的控制字节。");
                Next();
            }
            node.Value=source.Substring(node.Start,_position-node.Start);node.End=_position;return node;
        }
    }
}
