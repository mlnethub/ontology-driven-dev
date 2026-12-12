using System.Globalization;
using System.Text;

namespace TechBase.Core.Rules;

public sealed class ExpressionException(string message) : Exception(message);

/// <summary>
/// 规则/网关条件表达式求值器。
/// 取代 Python 版的 simpleeval：只支持安全子集（比较、算术、and/or/not、in、括号、字面量、标识符），
/// 不支持函数调用、属性访问、下标、推导式——既够用又不会成为注入面。
/// 语法示例：<c>amount &gt; 10000</c>、<c>status == '草稿' and dept in ['财务部','销售部']</c>。
/// </summary>
public sealed class ExpressionEvaluator
{
    private readonly string _text;
    private readonly IReadOnlyDictionary<string, object?> _variables;
    private readonly List<Token> _tokens;
    private int _position;

    private ExpressionEvaluator(string text, IReadOnlyDictionary<string, object?> variables)
    {
        _text = text;
        _variables = variables;
        _tokens = Tokenize(text);
    }

    /// <summary>求值并转成布尔；任何错误（语法、未知标识符、类型不匹配）都返回 false。</summary>
    public static bool TryEvaluate(string expression, IReadOnlyDictionary<string, object?> variables, out bool result)
    {
        result = false;
        if (string.IsNullOrWhiteSpace(expression))
        {
            return false;
        }

        try
        {
            var value = new ExpressionEvaluator(expression, variables).EvaluateRoot();
            result = ToBool(value);
            return true;
        }
        catch (Exception)
        {
            // 与 Python 版一致：表达式求值失败一律当作「条件不成立」
            result = false;
            return false;
        }
    }

    public static bool ToBool(object? value) => value switch
    {
        null => false,
        bool b => b,
        double d => Math.Abs(d) > double.Epsilon,
        string s => s.Length > 0,
        List<object?> list => list.Count > 0,
        _ => true,
    };

    private object? EvaluateRoot()
    {
        var value = ParseOr();
        if (_tokens[_position].Kind != TokenKind.End)
        {
            throw new ExpressionException($"表达式存在多余内容：「{_tokens[_position].Text}」");
        }

        return value;
    }

    private object? ParseOr()
    {
        var left = ParseAnd();
        while (MatchKeyword("or"))
        {
            var right = ParseAnd();
            left = ToBool(left) || ToBool(right);
        }

        return left;
    }

    private object? ParseAnd()
    {
        var left = ParseNot();
        while (MatchKeyword("and"))
        {
            var right = ParseNot();
            left = ToBool(left) && ToBool(right);
        }

        return left;
    }

    private object? ParseNot()
    {
        if (MatchKeyword("not"))
        {
            return !ToBool(ParseNot());
        }

        return ParseComparison();
    }

    private object? ParseComparison()
    {
        var left = ParseAdditive();
        if (_position < _tokens.Count)
        {
            var token = _tokens[_position];
            if (token.Kind == TokenKind.Operator && token.Text is "==" or "!=" or "<" or "<=" or ">" or ">=")
            {
                _position++;
                var right = ParseAdditive();
                return Compare(token.Text, left, right);
            }

            if (token.Kind == TokenKind.Identifier && token.Text == "in")
            {
                _position++;
                var right = ParseAdditive();
                return Contains(right, left);
            }
        }

        return left;
    }

    private object? ParseAdditive()
    {
        var left = ParseMultiplicative();
        while (_position < _tokens.Count && _tokens[_position].Kind == TokenKind.Operator
               && _tokens[_position].Text is "+" or "-")
        {
            var op = _tokens[_position++].Text;
            var right = ParseMultiplicative();
            left = op == "+" ? Add(left, right) : Arithmetic(op, left, right);
        }

        return left;
    }

    private object? ParseMultiplicative()
    {
        var left = ParseUnary();
        while (_position < _tokens.Count && _tokens[_position].Kind == TokenKind.Operator
               && _tokens[_position].Text is "*" or "/" or "%")
        {
            var op = _tokens[_position++].Text;
            left = Arithmetic(op, left, ParseUnary());
        }

        return left;
    }

    private object? ParseUnary()
    {
        if (_position < _tokens.Count && _tokens[_position].Kind == TokenKind.Operator && _tokens[_position].Text == "-")
        {
            _position++;
            return Arithmetic("*", -1d, ParseUnary());
        }

        return ParsePrimary();
    }

    private object? ParsePrimary()
    {
        if (_position >= _tokens.Count)
        {
            throw new ExpressionException("表达式意外结束");
        }

        var token = _tokens[_position++];
        switch (token.Kind)
        {
            case TokenKind.Number:
                return token.Number;
            case TokenKind.String:
                return token.Text;
            case TokenKind.Identifier:
                return token.Text switch
                {
                    "true" or "True" => true,
                    "false" or "False" => false,
                    "null" or "None" => null,
                    _ => _variables.TryGetValue(token.Text, out var value)
                        ? value
                        : throw new ExpressionException($"未知标识符：{token.Text}"),
                };
            case TokenKind.Operator when token.Text == "(":
            {
                var value = ParseOr();
                Expect(")");
                return value;
            }

            case TokenKind.Operator when token.Text == "[":
            {
                var items = new List<object?>();
                if (!MatchOperator("]"))
                {
                    do
                    {
                        items.Add(ParseOr());
                    }
                    while (MatchOperator(","));

                    Expect("]");
                }

                return items;
            }

            default:
                throw new ExpressionException($"无法解析：{token.Text}（表达式：{_text}）");
        }
    }

    private bool MatchKeyword(string keyword)
    {
        if (_position < _tokens.Count
            && _tokens[_position].Kind == TokenKind.Identifier
            && string.Equals(_tokens[_position].Text, keyword, StringComparison.Ordinal))
        {
            _position++;
            return true;
        }

        return false;
    }

    private bool MatchOperator(string op)
    {
        if (_position < _tokens.Count && _tokens[_position].Kind == TokenKind.Operator && _tokens[_position].Text == op)
        {
            _position++;
            return true;
        }

        return false;
    }

    private void Expect(string op)
    {
        if (!MatchOperator(op))
        {
            throw new ExpressionException($"缺少「{op}」");
        }
    }

    private static object Compare(string op, object? left, object? right)
    {
        if (op is "==" or "!=")
        {
            var equal = AreEqual(left, right);
            return op == "==" ? equal : !equal;
        }

        var comparison = CompareValues(left, right);
        return op switch
        {
            "<" => comparison < 0,
            "<=" => comparison <= 0,
            ">" => comparison > 0,
            ">=" => comparison >= 0,
            _ => throw new ExpressionException($"不支持的比较运算符：{op}"),
        };
    }

    private static bool AreEqual(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        if (IsNumber(left) && IsNumber(right))
        {
            return Math.Abs(ToNumber(left) - ToNumber(right)) < 1e-9;
        }

        if (left is string ls && right is string rs)
        {
            return string.Equals(ls, rs, StringComparison.Ordinal);
        }

        if (left is bool lb && right is bool rb)
        {
            return lb == rb;
        }

        return false;
    }

    private static int CompareValues(object? left, object? right)
    {
        if (IsNumber(left) && IsNumber(right))
        {
            return ToNumber(left).CompareTo(ToNumber(right));
        }

        if (left is string ls && right is string rs)
        {
            return string.CompareOrdinal(ls, rs);
        }

        throw new ExpressionException("只能比较两个数字或两个字符串");
    }

    private static bool Contains(object? haystack, object? needle) => haystack switch
    {
        List<object?> list => list.Any(item => AreEqual(item, needle)),
        string text => needle is string value && text.Contains(value, StringComparison.Ordinal),
        _ => throw new ExpressionException("in 的右侧必须是列表或字符串"),
    };

    private static object Add(object? left, object? right)
    {
        if (left is string ls && right is string rs)
        {
            return ls + rs;
        }

        return Arithmetic("+", left, right);
    }

    private static object Arithmetic(string op, object? left, object? right)
    {
        if (!IsNumber(left) || !IsNumber(right))
        {
            throw new ExpressionException($"运算符 {op} 两侧必须是数字");
        }

        var l = ToNumber(left);
        var r = ToNumber(right);
        return op switch
        {
            "+" => l + r,
            "-" => l - r,
            "*" => l * r,
            "/" => Math.Abs(r) < 1e-12 ? throw new ExpressionException("除数不能为 0") : l / r,
            "%" => Math.Abs(r) < 1e-12 ? throw new ExpressionException("除数不能为 0") : l % r,
            _ => throw new ExpressionException($"不支持的运算符：{op}"),
        };
    }

    private static bool IsNumber(object? value) => value is double or int or long or decimal or float;

    private static double ToNumber(object? value) => Convert.ToDouble(value, CultureInfo.InvariantCulture);

    private enum TokenKind
    {
        Number,
        String,
        Identifier,
        Operator,
        End,
    }

    private readonly record struct Token(TokenKind Kind, string Text, double Number);

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var index = 0;
        while (index < text.Length)
        {
            var ch = text[index];
            if (char.IsWhiteSpace(ch))
            {
                index++;
                continue;
            }

            if (char.IsDigit(ch) || (ch == '.' && index + 1 < text.Length && char.IsDigit(text[index + 1])))
            {
                var start = index;
                while (index < text.Length && (char.IsDigit(text[index]) || text[index] == '.'))
                {
                    index++;
                }

                var raw = text[start..index];
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    throw new ExpressionException($"非法数字：{raw}");
                }

                tokens.Add(new Token(TokenKind.Number, raw, number));
                continue;
            }

            if (ch is '\'' or '"')
            {
                var quote = ch;
                var builder = new StringBuilder();
                index++;
                while (index < text.Length && text[index] != quote)
                {
                    if (text[index] == '\\' && index + 1 < text.Length)
                    {
                        index++;
                    }

                    builder.Append(text[index]);
                    index++;
                }

                if (index >= text.Length)
                {
                    throw new ExpressionException("字符串未闭合");
                }

                index++;
                tokens.Add(new Token(TokenKind.String, builder.ToString(), 0));
                continue;
            }

            if (char.IsLetter(ch) || ch == '_')
            {
                var start = index;
                while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] == '_'))
                {
                    index++;
                }

                tokens.Add(new Token(TokenKind.Identifier, text[start..index], 0));
                continue;
            }

            var two = index + 1 < text.Length ? text.Substring(index, 2) : string.Empty;
            if (two is "==" or "!=" or "<=" or ">=")
            {
                tokens.Add(new Token(TokenKind.Operator, two, 0));
                index += 2;
                continue;
            }

            if ("+-*/%<>()[],".Contains(ch, StringComparison.Ordinal))
            {
                tokens.Add(new Token(TokenKind.Operator, ch.ToString(), 0));
                index++;
                continue;
            }

            throw new ExpressionException($"非法字符：{ch}");
        }

        tokens.Add(new Token(TokenKind.End, string.Empty, 0));
        return tokens;
    }
}
