using System.Text;

namespace BlueBox.Core;

internal static partial class RenpyScenario
{
    private enum TokenKind { Word, Symbol, Literal, RenpyLiteral, OpaqueLiteral }

    private readonly record struct Lexeme(TokenKind Kind, string Value, int Start, int End)
    {
        internal bool Is(string syntax) => (Kind is TokenKind.Word or TokenKind.Symbol) && Value == syntax;
    }

    private sealed class Statement(int indent, int offset, int number, Lexeme[] tokens)
    {
        internal int Indent { get; } = indent;
        internal int Offset { get; } = offset;
        internal int Number { get; } = number;
        internal Lexeme[] Tokens { get; } = tokens;
        internal int End { get; set; }
        internal int ChildIndent { get; set; }
        internal bool HasBlock => ChildIndent != 0;
        internal bool EndsWithColon => Tokens[^1].Is(":");
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // Ren'Py language basics: logical lines extend through strings, groups, and explicit continuations.
    private static List<Statement> Lex(byte[] bytes, CancellationToken token)
    {
        string text = StrictUtf8.GetString(bytes);
        var statements = new List<Statement>();
        var tokens = new List<Lexeme>();
        var delimiters = new Stack<char>();
        int position = text.StartsWith('\uFEFF') ? 1 : 0;
        int number = 1, startLine = 1, indent = 0, statementOffset = 0, priorPosition = 0;
        bool continued = false;

        while (position < text.Length)
        {
            token.ThrowIfCancellationRequested();
            char current = text[position];
            if (current is '\n' or '\r')
            {
                if (delimiters.Count == 0) FinishStatement();
                position = AfterNewline(text, position);
                number++;
                continue;
            }
            if (current is ' ' or '\t')
            {
                if (tokens.Count == 0)
                {
                    if (current == '\t') throw InvalidLine(number, "缩进含制表符");
                    indent++;
                }
                position++;
                continue;
            }
            if (current == '#')
            {
                while (position < text.Length && text[position] is not ('\r' or '\n')) position++;
                continue;
            }

            int start = position;
            if (tokens.Count == 0 && !continued)
            {
                startLine = number;
                statementOffset += StrictUtf8.GetByteCount(text.AsSpan(priorPosition, start - priorPosition));
                priorPosition = start;
            }
            continued = false;

            if (IsWordPart(current))
            {
                while (position < text.Length && IsWordPart(text[position])) position++;
                string word = text[start..position];
                if (position < text.Length && IsQuote(text[position]) && IsStringPrefix(word))
                    tokens.Add(ScanLiteral(text, start, ref position, ref number, prefixed: true));
                else
                    tokens.Add(new(TokenKind.Word, word, start, position));
            }
            else if (IsQuote(current))
                tokens.Add(ScanLiteral(text, start, ref position, ref number, prefixed: false));
            else if (current == '\\' && position + 1 < text.Length && text[position + 1] is '\n' or '\r')
            {
                if (tokens.Count == 0) throw InvalidLine(number, "逻辑续行缺少起始语句");
                position = AfterNewline(text, position + 1);
                number++;
                continued = true;
            }
            else
            {
                if (char.IsControl(current)) throw InvalidLine(number, "含异常控制字符");
                if (current is '(' or '[' or '{')
                {
                    if (delimiters.Count == 128) throw InvalidLine(number, "括号嵌套超出安全范围");
                    delimiters.Push(current);
                }
                else if (current is ')' or ']' or '}')
                {
                    char opening = current switch { ')' => '(', ']' => '[', _ => '{' };
                    if (!delimiters.TryPop(out char found) || found != opening)
                        throw InvalidLine(number, "括号边界不匹配");
                }
                tokens.Add(new(TokenKind.Symbol, current.ToString(), start, ++position));
            }
            if (tokens.Count > 4096) throw InvalidLine(startLine, "单条逻辑语句过长");
        }

        if (delimiters.Count != 0 || continued)
            throw InvalidLine(startLine, "逻辑语句未闭合");
        FinishStatement();

        // Enforce one child indentation per parent. The reader only enters understood blocks.
        var parents = new Stack<Statement>();
        for (int index = 0; index < statements.Count; index++)
        {
            var statement = statements[index];
            while (parents.TryPeek(out var ancestor) && ancestor.Indent >= statement.Indent)
                parents.Pop().End = index;
            if (parents.TryPeek(out var parent))
            {
                if (parent.ChildIndent != 0 && parent.ChildIndent != statement.Indent)
                    throw InvalidLine(statement.Number, "不一致的块缩进");
                parent.ChildIndent = statement.Indent;
            }
            else if (statement.Indent != 0)
                throw InvalidLine(statement.Number, "文件根级语句缩进异常");
            if (parents.Count == 128) throw InvalidLine(statement.Number, "块嵌套超出安全范围");
            parents.Push(statement);
        }
        while (parents.TryPop(out var parent)) parent.End = statements.Count;
        return statements;

        void FinishStatement()
        {
            if (tokens.Count > 0)
            {
                if (statements.Count == 200_000) throw InvalidLine(number, "逻辑语句数量超出安全范围");
                statements.Add(new(indent, statementOffset, startLine, tokens.ToArray()));
                tokens.Clear();
            }
            indent = 0;
            continued = false;
        }
    }

    private static Lexeme ScanLiteral(string text, int start, ref int position, ref int number, bool prefixed)
    {
        char quote = text[position];
        bool triple = IsTriple(text, position, quote);
        bool opaque = triple || prefixed;
        int firstLine = number;
        int body = position += triple ? 3 : 1;
        while (position < text.Length)
        {
            char current = text[position];
            if (current == quote && (!triple || IsTriple(text, position, quote)))
            {
                string literal = opaque ? "" : text[body..position];
                position += triple ? 3 : 1;
                var kind = opaque ? TokenKind.OpaqueLiteral : quote == '`' ? TokenKind.RenpyLiteral : TokenKind.Literal;
                return new(kind, literal, start, position);
            }
            if (current == '\\')
            {
                position++;
                if (position == text.Length) break;
                if (text[position] is '\r' or '\n') opaque = true;
            }
            if (text[position] is '\r' or '\n')
            {
                position = AfterNewline(text, position);
                number++;
            }
            else
            {
                if (text[position] == '\0') throw InvalidLine(number, "字符串含空字节");
                position++;
            }
        }
        throw InvalidLine(firstLine, "字符串未闭合");
    }

    private static int AfterNewline(string text, int position) =>
        position + (text[position] == '\r' && position + 1 < text.Length && text[position + 1] == '\n' ? 2 : 1);

    private static bool IsTriple(string text, int at, char quote) =>
        at + 2 < text.Length && text[at + 1] == quote && text[at + 2] == quote;

    private static bool IsQuote(char value) => value is '\'' or '"' or '`';
    private static bool IsWordPart(char value) => value == '_' || char.IsLetterOrDigit(value) || char.IsSurrogate(value);

    private static bool IsStringPrefix(string word) => word.ToLowerInvariant() is "r" or "b" or "u" or "f" or "t" or "br" or "rb" or "fr" or "rf" or "tr" or "rt";

    private static InvalidDataException InvalidLine(int number, string reason) => new($"Ren'Py 第 {number} 行：{reason}。");
}
