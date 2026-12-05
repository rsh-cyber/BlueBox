namespace BlueBox.Core;

internal static partial class NitroplusScenario
{
    private enum LexemeKind { Word, Quoted, Symbol }
    private enum BlockHeader { Unknown, Plain, If, ElseIf, Else, While, Select, Case }

    private readonly record struct Lexeme(LexemeKind Kind, string Value, Location At)
    {
        internal bool IsSymbol(string symbol) => Kind == LexemeKind.Symbol && Value == symbol;
    }

    private sealed partial class Reader(string text, CancellationToken token)
    {
        private const int MaxNesting = 64;
        private const int MaxLexemes = 250_000;
        private const int MaxStatementLexemes = 1024;
        private int position;
        private int line = 1;
        private int lexemes;

        private bool AtEnd => position == text.Length;
        private char Current => AtEnd ? '\0' : text[position];
        private Location Here => new(position, line);
        private bool At(string value, StringComparison comparison = StringComparison.Ordinal) =>
            text.AsSpan(position).StartsWith(value, comparison);

        internal void ReadDocument()
        {
            while (SkipTrivia() && At("#include"))
            {
                int directiveLine = line;
                MoveTo(position + "#include".Length);
                SkipTrivia();
                if (ReadLexeme() is not { Kind: LexemeKind.Quoted, At.Line: var pathLine } || directiveLine != pathLine)
                    throw Invalid("包含指令缺少字面源路径");
            }
            int declarations = 0;
            while (SkipTrivia())
            {
                var keyword = ReadLexeme();
                if (keyword.Kind != LexemeKind.Word || keyword.Value is not ("chapter" or "scene" or "function"))
                    throw Invalid("缺少已知 NSS 声明");
                ReadIdentifier(allowSigil: false);
                var parameters = new HashSet<string>(StringComparer.Ordinal);
                if (keyword.Value == "function") ReadParameters(parameters);
                ExpectSymbol("{");
                ReadBlock(parameters, collect: true, depth: 1);
                declarations++;
            }
            if (declarations == 0) throw Invalid("缺少已知 NSS 声明");
        }

        private void ReadParameters(HashSet<string> parameters)
        {
            ExpectSymbol("(");
            if (SkipTrivia() && Current == ')')
            {
                MoveTo(position + 1);
                return;
            }
            while (true)
            {
                string name = ReadIdentifier(allowSigil: true).TrimStart('$', '#', '@');
                if (name.Length == 0 || !parameters.Add(name) || parameters.Count > 128)
                    throw Invalid("函数参数无法唯一核验");
                SkipTrivia();
                var delimiter = ReadLexeme();
                if (delimiter.IsSymbol(")")) return;
                if (!delimiter.IsSymbol(",")) throw Invalid("函数参数列表未闭合");
            }
        }

        private string ReadIdentifier(bool allowSigil)
        {
            SkipTrivia();
            if (allowSigil && Current is '$' or '#' or '@') MoveTo(position + 1);
            var identifier = ReadLexeme();
            if (identifier.Kind is LexemeKind.Word or LexemeKind.Quoted && !string.IsNullOrWhiteSpace(identifier.Value))
                return identifier.Value;
            throw Invalid("缺少 NSS 标识");
        }

        private void ReadBlock(HashSet<string> parameters, bool collect, int depth, bool selection = false)
        {
            if (depth > MaxNesting) throw Invalid("代码嵌套超出核验范围");
            var delimiters = new Stack<string>();
            var statement = new List<Lexeme>();
            string? choice = null;
            bool canElse = false;
            while (SkipTrivia())
            {
                if (At("<pre ", StringComparison.OrdinalIgnoreCase))
                {
                    bool standalone = statement.Count == 0 && delimiters.Count == 0;
                    if (collect && !standalone) Pending.Add("受控制流限定的对话块待核。");
                    ReadDialogue(parameters, collect && standalone, depth);
                    if (delimiters.Count > 0) throw Invalid("对话块位于未闭合表达式内");
                    statement.Clear();
                    choice = null;
                    canElse = false;
                    continue;
                }

                var item = ReadLexeme();
                if (delimiters.Count == 0 && item.IsSymbol("}"))
                {
                    if (collect && statement.Count > 0) Pending.Add("块尾未闭合语句待核。");
                    return;
                }
                if (delimiters.Count == 0 && item.IsSymbol("{"))
                {
                    BlockHeader header = ReadBlockHeader(statement);
                    bool knownBlock = header switch
                    {
                        BlockHeader.Unknown => false,
                        BlockHeader.Else or BlockHeader.ElseIf => canElse,
                        BlockHeader.Case => selection,
                        _ => true,
                    };
                    if (collect && !knownBlock) Pending.Add("未识别的控制块或表达式待核。");
                    ReadBlock(parameters, collect && knownBlock, depth + 1, header == BlockHeader.Select);
                    statement.Clear();
                    choice = null;
                    canElse = knownBlock && header is BlockHeader.If or BlockHeader.ElseIf;
                    continue;
                }
                if (delimiters.Count == 0 && (item.IsSymbol(";") || item.IsSymbol(":")))
                {
                    if (collect) choice = ReadCommand(statement, parameters, choice);
                    statement.Clear();
                    canElse = false;
                    continue;
                }
                if (item.Kind == LexemeKind.Symbol)
                {
                    if (item.Value is "(" or "[")
                    {
                        if (delimiters.Count == MaxNesting) throw Invalid("表达式嵌套超出核验范围");
                        delimiters.Push(item.Value == "(" ? ")" : "]");
                    }
                    else if (item.Value is ")" or "]")
                    {
                        if (!delimiters.TryPop(out string? expected) || expected != item.Value)
                            throw Invalid("表达式括号未配对");
                    }
                    else if (item.Value is "{" or "}") throw Invalid("表达式与代码块边界交叉");
                }
                if (statement.Count == MaxStatementLexemes) throw Invalid("单条语句超出核验范围");
                statement.Add(item);
            }
            throw Invalid("代码块未闭合");
        }

        private static BlockHeader ReadBlockHeader(List<Lexeme> statement) => statement switch
        {
            [] => BlockHeader.Plain,
            [{ Kind: LexemeKind.Word, Value: "else" }] => BlockHeader.Else,
            [{ Kind: LexemeKind.Word, Value: "select" }] => BlockHeader.Select,
            [{ Kind: LexemeKind.Word, Value: "if" }, ..] when HasCondition(statement, 1) => BlockHeader.If,
            [{ Kind: LexemeKind.Word, Value: "while" }, ..] when HasCondition(statement, 1) => BlockHeader.While,
            [{ Kind: LexemeKind.Word, Value: "else" }, { Kind: LexemeKind.Word, Value: "if" }, ..]
                when HasCondition(statement, 2) => BlockHeader.ElseIf,
            [{ Kind: LexemeKind.Word, Value: "case" }, { Kind: LexemeKind.Word or LexemeKind.Quoted }, ..] => BlockHeader.Case,
            _ => BlockHeader.Unknown,
        };

        private static bool HasCondition(List<Lexeme> statement, int start)
        {
            if (statement.Count < start + 3 || !statement[start].IsSymbol("(")) return false;
            int depth = 0;
            for (int at = start; at < statement.Count; at++)
            {
                if (statement[at].IsSymbol("(")) depth++;
                else if (statement[at].IsSymbol(")") && --depth == 0) return at == statement.Count - 1;
            }
            return false;
        }

        private void ExpectSymbol(string value)
        {
            SkipTrivia();
            if (!ReadLexeme().IsSymbol(value)) throw Invalid("缺少操作符 " + value);
        }

        private Lexeme ReadLexeme()
        {
            if (AtEnd) throw Invalid("语句意外结束");
            if (++lexemes > MaxLexemes) throw Invalid("脚本语句数量超出核验范围");
            Location start = Here;
            if (Current == '"')
            {
                int end = position + 1;
                while (end < text.Length && text[end] is not ('"' or '\r' or '\n')) end++;
                if (end == text.Length || text[end] != '"') throw Invalid("引号未闭合");
                MoveTo(end + 1);
                return new(LexemeKind.Quoted, text[(start.Start + 1)..end], start);
            }
            if (IsWord(Current))
            {
                int end = position + 1;
                while (end < text.Length && IsWord(text[end])) end++;
                MoveTo(end);
                return new(LexemeKind.Word, text[start.Start..end], start);
            }
            char symbol = Current;
            MoveTo(position + 1);
            return new(LexemeKind.Symbol, symbol.ToString(), start);
        }

        private static bool IsWord(char value) => char.IsAsciiLetterOrDigit(value) || value == '_' ||
            value >= '\u0080' && !char.IsWhiteSpace(value);

        private bool SkipTrivia()
        {
            while (!AtEnd)
            {
                token.ThrowIfCancellationRequested();
                if (char.IsWhiteSpace(Current)) MoveTo(AfterNewline(position));
                else if (At("//") || At(".//") || At(">//") || At("..")) SkipLine();
                else if (At("/*")) SkipBlockComment();
                else return true;
            }
            return false;
        }

        private void SkipLine()
        {
            int end = text.AsSpan(position).IndexOfAny('\r', '\n');
            MoveTo(end < 0 ? text.Length : position + end);
        }

        private void SkipBlockComment()
        {
            bool quoted = false;
            for (int end = position + 2; end < text.Length; end++)
            {
                if (text[end] is '\r' or '\n') quoted = false;
                else if (text[end] == '"') quoted = !quoted;
                else if (!quoted && text[end] == '*' && end + 1 < text.Length && text[end + 1] == '/')
                {
                    MoveTo(end + 2);
                    return;
                }
            }
            throw Invalid("块注释未闭合");
        }

        private int AfterNewline(int at) => text[at] == '\r' && at + 1 < text.Length && text[at + 1] == '\n' ? at + 2 : at + 1;

        private void MoveTo(int next)
        {
            for (; position < next; position++)
            {
                if ((position & 0xffff) == 0) token.ThrowIfCancellationRequested();
                if (text[position] == '\r' || text[position] == '\n' && (position == 0 || text[position - 1] != '\r')) line++;
            }
        }

        private InvalidDataException Invalid(string problem) => new($"NSS 第 {line} 行 · {problem}。");
    }
}
