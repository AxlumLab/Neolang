using System.Text;
using Neo.Compiler.Diagnose;

namespace Neo.Compiler.Syntax;

public sealed class Lexer(NeoSourceFile file)
{
    private static readonly Dictionary<char, TokenType> SingleCharTokens = new()
    {
        ['+'] = TokenType.Add,
        ['-'] = TokenType.Sub,
        ['*'] = TokenType.Mul,
        ['%'] = TokenType.Mod,

        ['<'] = TokenType.Lt,
        ['>'] = TokenType.Gt,
        ['='] = TokenType.Assign,
        ['!'] = TokenType.LNot,

        ['&'] = TokenType.BitAnd,
        ['|'] = TokenType.BitOr,
        ['^'] = TokenType.BitXor,
        ['~'] = TokenType.BitNot,

        ['('] = TokenType.LParen,
        [')'] = TokenType.RParen,
        ['{'] = TokenType.LBraces,
        ['}'] = TokenType.RBraces,
        ['['] = TokenType.LBracket,
        [']'] = TokenType.RBracket,

        ['.'] = TokenType.Dot,
        [':'] = TokenType.Colon,
        [';'] = TokenType.Semicolon,
        [','] = TokenType.Comma,
        ['?'] = TokenType.Question,
    };

    private readonly string _src = file.Content;
    private readonly List<Token> _tokens = [];

    private int _tokenStart;
    private int _lexLine = 1;
    private int _lexIdx;
    private int _lexCursor = 1;

    public DiagnosticCollector Diagnostics { get; } = new();

    public IReadOnlyList<Token> Tokens => _tokens;
    internal int TokenIndex { get; set; }

    public bool Lex()
    {
        _tokens.Clear();
        Diagnostics.Clear();
        TokenIndex = 0;
        _lexIdx = 0;
        _lexLine = 1;
        _lexCursor = 1;

        while (_lexIdx < _src.Length)
        {
            SkipSpace();
            if (_lexIdx >= _src.Length)
            {
                break;
            }

            _tokenStart = _lexIdx;
            var c = _src[_lexIdx];

            if (SingleCharTokens.TryGetValue(c, out var type))
            {
                var next = GetChar(_lexIdx + 1);
                if (TryLexCompoundOperator(type, next))
                {
                    continue;
                }

                PushToken(type, c.ToString());
                Move();
                continue;
            }

            switch (c)
            {
                case '/':
                {
                    var next = GetChar(_lexIdx + 1);
                    switch (next)
                    {
                        case '/':
                            Move(2);
                            LexComment(doubleSlash: true);
                            break;
                        case '*':
                            Move(2);
                            LexComment(doubleSlash: false);
                            break;
                        case '=':
                            PushToken(TokenType.DivAssign, "/=");
                            Move(2);
                            break;
                        default:
                            PushToken(TokenType.Div, "/");
                            Move();
                            break;
                    }
                    continue;
                }
                case '\'' when _lexIdx + 2 < _src.Length && _src[_lexIdx + 2] == '\'':
                    PushToken(TokenType.CharLit, _src[_lexIdx + 1].ToString());
                    Move(3);
                    continue;
                case '\'':
                    return FailAtCurrent("unterminated or invalid character literal");
                case '"' when !LexText():
                    return false;
                case '"':
                    continue;
            }

            if (c == '\0')
            {
                break;
            }

            if (IsDigit(c))
            {
                if (!LexNumber())
                {
                    return false;
                }
                continue;
            }

            if (IsLetter(c))
            {
                LexIdentifier();
                continue;
            }

            return FailAtCurrent($"unexpected character '{c}'");
        }

        _tokens.Add(new Token(TokenType.Eof, string.Empty, _lexLine, _lexCursor));
        return true;
    }

    public void PrintDiagnostics(TextWriter? writer = null) => Diagnostics.PrintAll(writer);

    public void DebugPrint(DebugOutput output)
    {
        output.BeginRoot("LexerResult");
        output.PrintItem("version", "0.1.202511");
        output.PrintItem("source", file.FullPath);
        output.PrintArray("tokens", _tokens, static (o, t) => o.PrintItem(t.TypeName, t.Value));
        output.EndRoot();
    }

    public Token PreviousToken()
    {
        if (TokenIndex > 0)
        {
            TokenIndex--;
        }
        return Current();
    }

    public Token PeekPrevious()
    {
        if (TokenIndex > 0 && TokenIndex - 1 < _tokens.Count)
        {
            return _tokens[TokenIndex - 1];
        }
        return Token.Invalid;
    }

    public Token NextToken()
    {
        TokenIndex++;
        if (TokenIndex >= _tokens.Count)
        {
            TokenIndex = Math.Max(0, _tokens.Count - 1);
        }
        return Current();
    }

    public Token PeekNext() => TokenIndex + 1 >= _tokens.Count ? Token.Invalid : _tokens[TokenIndex + 1];

    public Token Current()
    {
        if (TokenIndex < 0 || TokenIndex >= _tokens.Count)
        {
            return Token.Invalid;
        }
        return _tokens[TokenIndex];
    }

    public bool ExpectToken(TokenType type) => PeekNext().Type == type;

    private bool TryLexCompoundOperator(TokenType type, char next)
    {
        switch (type)
        {
            case TokenType.Assign when next == '=':
                PushToken(TokenType.Eq, "==");
                Move(2);
                return true;
            case TokenType.LNot when next == '=':
                PushToken(TokenType.Neq, "!=");
                Move(2);
                return true;
            case TokenType.Add when next == '=':
                PushToken(TokenType.AddAssign, "+=");
                Move(2);
                return true;
            case TokenType.Add when next == '+':
                PushToken(TokenType.Inc, "++");
                Move(2);
                return true;
            case TokenType.Sub when next == '=':
                PushToken(TokenType.SubAssign, "-=");
                Move(2);
                return true;
            case TokenType.Sub when next == '-':
                PushToken(TokenType.Dec, "--");
                Move(2);
                return true;
            case TokenType.Sub when next == '>':
                PushToken(TokenType.Arrow, "->");
                Move(2);
                return true;
            case TokenType.Mul when next == '=':
                PushToken(TokenType.MulAssign, "*=");
                Move(2);
                return true;
            case TokenType.Colon when next == ':':
                PushToken(TokenType.DoubleColon, "::");
                Move(2);
                return true;
            case TokenType.Mod when next == '=':
                PushToken(TokenType.ModAssign, "%=");
                Move(2);
                return true;
            case TokenType.Lt when next == '=':
                PushToken(TokenType.Le, "<=");
                Move(2);
                return true;
            case TokenType.Lt when next == '<':
                if (GetChar(_lexIdx + 2) == '=')
                {
                    PushToken(TokenType.ShlAssign, "<<=");
                    Move(3);
                }
                else
                {
                    PushToken(TokenType.Shl, "<<");
                    Move(2);
                }
                return true;
            case TokenType.Gt when next == '=':
                PushToken(TokenType.Ge, ">=");
                Move(2);
                return true;
            case TokenType.Gt when next == '>':
                if (GetChar(_lexIdx + 2) == '=')
                {
                    PushToken(TokenType.ShrAssign, ">>=");
                    Move(3);
                }
                else
                {
                    PushToken(TokenType.Shr, ">>");
                    Move(2);
                }
                return true;
            case TokenType.BitAnd when next == '=':
                PushToken(TokenType.AndAssign, "&=");
                Move(2);
                return true;
            case TokenType.BitAnd when next == '&':
                PushToken(TokenType.LAnd, "&&");
                Move(2);
                return true;
            case TokenType.BitOr when next == '=':
                PushToken(TokenType.OrAssign, "|=");
                Move(2);
                return true;
            case TokenType.BitOr when next == '|':
                PushToken(TokenType.LOr, "||");
                Move(2);
                return true;
            case TokenType.BitXor when next == '=':
                PushToken(TokenType.XorAssign, "^=");
                Move(2);
                return true;
            default:
                return false;
        }
    }

    private void SkipSpace()
    {
        while (_lexIdx < _src.Length)
        {
            var c = _src[_lexIdx];
            if (!char.IsWhiteSpace(c))
            {
                break;
            }

            if (c == '\n')
            {
                _lexLine++;
                _lexCursor = 0;
            }

            _lexIdx++;
            _lexCursor++;
        }
    }

    private char GetChar(int idx) => idx >= 0 && idx < _src.Length ? _src[idx] : '\0';

    private void Move(int count = 1)
    {
        _lexIdx += count;
        _lexCursor += count;
    }

    private void PushToken(TokenType type, string value)
        => _tokens.Add(new Token(type, value, _lexLine, _lexCursor)
        { StartOffset = _tokenStart, EndOffset = _tokenStart + (type == TokenType.CharLit ? 3 : value.Length) });

    private void PushTokenAt(TokenType type, string value, int line, int cursor)
        => _tokens.Add(new Token(type, value, line, cursor) { StartOffset = _tokenStart, EndOffset = _lexIdx });

    private bool LexText()
    {
        var start = _lexIdx + 1;
        var startLine = _lexLine;
        var startCursor = _lexCursor;
        var result = new StringBuilder();
        Move();

        while (_lexIdx < _src.Length)
        {
            var current = GetChar(_lexIdx);
            switch (current)
            {
                case '\0':
                case '\r':
                case '\n':
                {
                    var prev = GetChar(_lexIdx - 1);
                    if (prev != '\\')
                    {
                        return Fail(startLine, startCursor, "unterminated string literal");
                    }

                    result.Append(_src.AsSpan(start, _lexIdx - start));
                    if (current == '\n')
                    {
                        _lexLine++;
                        _lexCursor = 0;
                    }
                    Move();
                    start = _lexIdx;
                    continue;
                }
                case '"':
                    result.Append(_src.AsSpan(start, _lexIdx - start));
                    Move();
                    PushTokenAt(TokenType.StringLit, result.ToString(), startLine, startCursor);
                    return true;
                default:
                    Move();
                    break;
            }
        }

        return Fail(startLine, startCursor, "unterminated string literal");
    }

    private bool LexNumber()
    {
        var start = _lexIdx;
        var startLine = _lexLine;
        var startCursor = _lexCursor;
        var isFloat = false;
        var isHex = false;

        var first = GetChar(_lexIdx);
        if (first == '0')
        {
            var next = GetChar(_lexIdx + 1);
            if (next is 'x' or 'X')
            {
                Move(2);
                isHex = true;
                while (_lexIdx < _src.Length && IsHexDigit(_src[_lexIdx]))
                {
                    Move();
                }
            }
        }

        while (_lexIdx < _src.Length)
        {
            var c = _src[_lexIdx];
            if (IsDigit(c))
            {
                Move();
            }
            else if (c == '.' && !isFloat && !isHex)
            {
                isFloat = true;
                Move();
            }
            else if ((c is 'e' or 'E') && !isHex)
            {
                isFloat = true;
                Move();
                if (_lexIdx < _src.Length && (_src[_lexIdx] == '+' || _src[_lexIdx] == '-'))
                {
                    Move();
                }
            }
            else
            {
                break;
            }
        }

        var suffixStart = _lexIdx;
        while (_lexIdx < _src.Length && char.IsAsciiLetter(_src[_lexIdx]))
        {
            Move();
        }

        var text = _src[start.._lexIdx];
        var suffix = _src[suffixStart.._lexIdx];

        TokenType type;
        if (isFloat || suffix.IndexOfAny(['f', 'F']) >= 0)
        {
            type = TokenType.FloatLit;
        }
        else if (isHex)
        {
            type = TokenType.HexLit;
        }
        else if (!isFloat && suffix.IndexOfAny(['l', 'L']) >= 0 && suffix.IndexOfAny(['u', 'U']) < 0)
        {
            // Keep compatibility with original C++ lexer behavior where f/F/l/L suffix marked FloatLit only if float;
            // integer suffixes like 10L / 10UL remain IntLit so NumberLiteralExpr.ParseNumberToken handles them accurately.
            type = TokenType.IntLit;
        }
        else
        {
            type = TokenType.IntLit;
        }

        PushTokenAt(type, text, startLine, startCursor);
        return true;
    }

    private void LexIdentifier()
    {
        var start = _lexIdx;
        var startLine = _lexLine;
        var startCursor = _lexCursor;

        while (_lexIdx < _src.Length && (IsLetter(_src[_lexIdx]) || IsDigit(_src[_lexIdx])))
        {
            Move();
        }

        var idText = _src[start.._lexIdx];
        var keyword = Token.CheckIdentifier(idText);
        PushTokenAt(keyword != TokenType.Unknown ? keyword : TokenType.Identifier, idText, startLine, startCursor);
    }

    private void LexComment(bool doubleSlash)
    {
        if (doubleSlash)
        {
            while (_lexIdx < _src.Length)
            {
                var ahead = GetChar(_lexIdx);
                if (ahead is '\0' or '\r' or '\n')
                {
                    break;
                }
                Move();
            }
            return;
        }

        while (_lexIdx < _src.Length)
        {
            var current = GetChar(_lexIdx);
            if (current == '*' && GetChar(_lexIdx + 1) == '/')
            {
                Move(2);
                break;
            }

            if (current == '\n')
            {
                _lexLine++;
                _lexCursor = 0;
            }

            Move();
        }
    }

    private bool FailAtCurrent(string message) => Fail(_lexLine, _lexCursor, message);

    private bool Fail(int line, int cursor, string message)
    {
        Diagnostics.Error(new SourceLoc(line, cursor, file), message);
        return false;
    }

    private static bool IsDigit(char ch) => ch is >= '0' and <= '9';
    private static bool IsHexDigit(char ch) => IsDigit(ch) || ch is >= 'a' and <= 'f' or >= 'A' and <= 'F';
    private static bool IsLetter(char ch) => ch == '_' || ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
}
