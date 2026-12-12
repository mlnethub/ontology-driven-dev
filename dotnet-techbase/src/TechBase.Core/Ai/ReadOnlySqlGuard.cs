using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using TechBase.Core.Ontology;
using TechBase.Shared;

namespace TechBase.Core.Ai;

/// <summary>
/// 只读 SQL 守卫（架构文档 §10.2 / §10.3）：
/// 仅 SELECT（允许 WITH ... SELECT）、禁多语句、禁写关键字、表名必须在本体注册表的白名单内、
/// 强制 LIMIT。校验不通过抛中文 <see cref="BusinessException"/>。
/// </summary>
public sealed class ReadOnlySqlGuard
{
    /// <summary>写操作与副作用关键字（正则 \b 词边界，忽略大小写）。</summary>
    private static readonly string[] ForbiddenKeywords =
    [
        "insert", "update", "delete", "replace", "merge", "upsert",
        "drop", "alter", "truncate", "create", "attach", "detach", "pragma",
        "grant", "revoke", "copy", "call", "do", "execute", "set", "reset",
        "vacuum", "analyze", "comment", "refresh", "reindex", "cluster",
        "begin", "commit", "rollback", "savepoint", "prepare", "deallocate",
        "declare", "fetch", "close", "import", "export", "discard", "listen",
        "notify", "checkpoint", "reassign", "security", "rowlevel",
    ];

    private static readonly Regex SelectStartPattern = new(
        @"^\s*(select|with)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LimitPattern = new(
        @"\blimit\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TableKeywordPattern = new(
        @"\b(?:from|join)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 危险函数名。\b 词边界拦不住带下划线的函数：<c>\bset\b</c> 匹配不到 <c>set_config</c>
    /// （下划线是单词字符），AI 就能用 set_config 改写 request.jwt.claims —— 提权。
    /// 所以按函数名单独拦：GUC、序列（有写副作用）、大对象（可读写服务器文件）、外部连接。
    /// </summary>
    private static readonly string[] ForbiddenFunctionNames =
    [
        // GUC：改写 request.jwt.claims（提权）或读出 claim
        "set_config", "current_setting",
        // 序列：nextval / setval 有写副作用
        "nextval", "setval", "currval", "lastval",
        // 大对象：可读写服务器文件
        "lo_import", "lo_export", "lo_get", "lo_put", "lo_unlink", "lo_create",
        // 外部连接（装了 dblink 才有，但先禁）
        "dblink", "dblink_exec",
    ];

    /// <summary>
    /// pg_ 前缀的系统函数：pg_sleep（占资源）、pg_read_file（读文件）、
    /// pg_terminate_backend（杀连接）等，一律禁。
    /// </summary>
    private static readonly Regex PgFunctionPattern = new(
        @"\bpg_[a-z0-9_]*\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>FROM 列表里的别名不能是子句关键字，否则会挡住逗号后的第二张表。</summary>
    private static readonly HashSet<string> ClauseKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "all", "and", "as", "asc", "case", "collate", "cross", "desc", "distinct", "else", "end",
        "except", "fetch", "for", "full", "group", "having", "in", "inner", "intersect", "into",
        "is", "join", "lateral", "left", "limit", "natural", "not", "null", "offset", "on", "only",
        "or", "order", "outer", "recursive", "returning", "right", "set", "tablesample", "then",
        "true", "false", "union", "using", "when", "where", "window", "with",
    };

    private static readonly Regex CteNamePattern = new(
        @"(?<name>[a-zA-Z_][a-zA-Z0-9_$]*)\s+as\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly OntologyRegistry _registry;
    private readonly AiOptions _options;

    public ReadOnlySqlGuard(OntologyRegistry registry, IOptions<AiOptions> options)
    {
        _registry = registry;
        _options = options.Value;
    }

    /// <summary>
    /// 校验并规范化 SQL。返回可安全执行的语句（已去掉结尾分号，必要时补 LIMIT）。
    /// </summary>
    public string Validate(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw Reject("SQL 不能为空。");
        }

        var original = sql.Trim();
        var masked = MaskLiteralsAndComments(original);

        // 1) 多语句：只允许结尾一个分号
        var semicolon = masked.IndexOf(';', StringComparison.Ordinal);
        if (semicolon >= 0)
        {
            var tail = masked[(semicolon + 1)..].Trim();
            if (tail.Length > 0)
            {
                throw Reject("禁止多语句执行，一次只能执行一条只读查询。");
            }

            masked = masked[..semicolon].Trim();
            original = original[..original.LastIndexOf(';')].Trim();
        }

        // 2) 写操作关键字（优先于「只允许 SELECT」，让写请求拿到「去固定页面做」的话术）
        foreach (var keyword in ForbiddenKeywords)
        {
            if (Regex.IsMatch(masked, $@"\b{keyword}\b", RegexOptions.IgnoreCase))
            {
                throw Reject(ChatEvent.ReadOnlyDeniedText);
            }
        }

        // 3) 危险函数：GUC 改写 / 系统函数 / 资源消耗型函数
        foreach (var function in ForbiddenFunctionNames)
        {
            if (Regex.IsMatch(masked, $@"\b{function}\b", RegexOptions.IgnoreCase))
            {
                throw Reject($"只读查询禁止使用函数「{function}」（系统函数与 GUC 操作不可用）。");
            }
        }

        if (PgFunctionPattern.IsMatch(masked))
        {
            throw Reject("只读查询禁止使用 pg_* 系统函数（如 pg_sleep / pg_read_file）。");
        }

        // 4) 只允许 SELECT / WITH
        if (!SelectStartPattern.IsMatch(masked))
        {
            throw Reject("AI 只读查询仅允许 SELECT 语句（可使用 WITH ... SELECT）。");
        }

        // 5) 表名白名单
        var cteNames = ExtractCteNames(masked);
        foreach (var table in ExtractTables(masked))
        {
            if (cteNames.Contains(table.Name))
            {
                continue;
            }

            if (!IsAllowed(table))
            {
                throw Reject($"表「{table.Display}」不在只读白名单内，无法查询。");
            }
        }

        // 6) 强制 LIMIT（已有 limit 不放大）
        if (!LimitPattern.IsMatch(masked))
        {
            var maxRows = _options.MaxRows > 0 ? _options.MaxRows : 200;
            original = $"{original} limit {maxRows}";
        }

        return original;
    }

    private bool IsAllowed(TableRef table)
    {
        if (table.Schema.Length > 0
            && !string.Equals(table.Schema, "techbase", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return _registry.IsReadableTable(table.Name);
    }

    private static BusinessException Reject(string message) => new(message, ErrorCodes.SqlRejected);

    /// <summary>
    /// 遮蔽字符串字面量、双引号标识符、行注释与块注释：关键字判断只看「结构」，不看字面量内容。
    /// </summary>
    internal static string MaskLiteralsAndComments(string sql)
    {
        var builder = new StringBuilder(sql.Length);
        var i = 0;
        while (i < sql.Length)
        {
            var ch = sql[i];

            // 美元引用字符串 $$...$$ / $tag$...$tag$
            if (ch == '$')
            {
                var tagEnd = sql.IndexOf('$', i + 1);
                if (tagEnd > 0 && IsDollarTag(sql, i, tagEnd))
                {
                    var tag = sql[i..(tagEnd + 1)];
                    var close = sql.IndexOf(tag, tagEnd + 1, StringComparison.Ordinal);
                    var end = close >= 0 ? close + tag.Length : sql.Length;
                    for (var j = i; j < end; j++)
                    {
                        builder.Append(sql[j] == '\n' ? '\n' : ' ');
                    }

                    i = end;
                    continue;
                }
            }

            if (ch == '\'')
            {
                builder.Append(' ');
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '\'')
                        {
                            builder.Append("  ");
                            i += 2;
                            continue;
                        }

                        builder.Append(' ');
                        i++;
                        break;
                    }

                    builder.Append(sql[i] == '\n' ? '\n' : ' ');
                    i++;
                }

                continue;
            }

            if (ch == '"')
            {
                builder.Append(' ');
                i++;
                while (i < sql.Length && sql[i] != '"')
                {
                    builder.Append(sql[i] == '\n' ? '\n' : ' ');
                    i++;
                }

                if (i < sql.Length)
                {
                    builder.Append(' ');
                    i++;
                }

                continue;
            }

            if (ch == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n')
                {
                    builder.Append(' ');
                    i++;
                }

                continue;
            }

            if (ch == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                builder.Append("  ");
                i += 2;
                while (i < sql.Length && !(sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/'))
                {
                    builder.Append(sql[i] == '\n' ? '\n' : ' ');
                    i++;
                }

                if (i < sql.Length)
                {
                    builder.Append("  ");
                    i += 2;
                }

                continue;
            }

            builder.Append(ch);
            i++;
        }

        return builder.ToString();
    }

    private static bool IsDollarTag(string sql, int start, int end)
    {
        for (var i = start + 1; i < end; i++)
        {
            var ch = sql[i];
            if (!char.IsLetterOrDigit(ch) && ch != '_')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>提取 CTE 名称（WITH x AS (...)），避免把 CTE 别名当成物理表。</summary>
    private static HashSet<string> ExtractCteNames(string sql)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var with = Regex.Match(sql, @"\bwith\b", RegexOptions.IgnoreCase);
        if (!with.Success)
        {
            return names;
        }

        var rest = sql[(with.Index + with.Length)..];
        foreach (Match match in CteNamePattern.Matches(rest))
        {
            names.Add(match.Groups["name"].Value);
        }

        return names;
    }

    /// <summary>
    /// 提取 FROM / JOIN 后面的表（支持 schema 前缀与别名）。
    /// 逗号分隔的第二张表也必须抓出来：<c>from a, b</c> 里 b 抓不到就能绕过白名单。
    /// </summary>
    private static List<TableRef> ExtractTables(string sql)
    {
        var tables = new List<TableRef>();

        foreach (Match match in TableKeywordPattern.Matches(sql))
        {
            var pos = match.Index + match.Length;

            // 同一段 FROM 列表：from a, b, c
            while (true)
            {
                pos = SkipWhitespace(sql, pos);
                if (pos >= sql.Length)
                {
                    break;
                }

                if (sql[pos] == '(')
                {
                    // 派生表 / 子查询：不是物理表；跳过整段，再看别名与逗号
                    pos = SkipBalanced(sql, pos);
                    pos = SkipAlias(sql, pos);
                }
                else
                {
                    var first = ReadIdentifier(sql, pos);
                    if (first is null)
                    {
                        break;
                    }

                    pos = SkipWhitespace(sql, first.Value.End);

                    var schema = string.Empty;
                    var name = first.Value.Text;
                    if (pos < sql.Length && sql[pos] == '.')
                    {
                        var afterDot = SkipWhitespace(sql, pos + 1);
                        var second = ReadIdentifier(sql, afterDot);
                        if (second is not null)
                        {
                            schema = first.Value.Text;
                            name = second.Value.Text;
                            pos = SkipWhitespace(sql, second.Value.End);
                        }
                    }

                    tables.Add(new TableRef(schema, name));

                    // 表别名（as x / x）：跳过它，别让它挡住后面的逗号
                    pos = SkipAlias(sql, pos);
                }

                pos = SkipWhitespace(sql, pos);
                if (pos < sql.Length && sql[pos] == ',')
                {
                    pos++;
                    continue;
                }

                break;
            }
        }

        return tables;
    }

    /// <summary>跳过一个可选的表别名（as x 或裸 x）；子句关键字不算别名。</summary>
    private static int SkipAlias(string sql, int pos)
    {
        pos = SkipWhitespace(sql, pos);
        if (pos >= sql.Length)
        {
            return pos;
        }

        if (MatchesKeyword(sql, pos, "as"))
        {
            pos = SkipWhitespace(sql, pos + 2);
            var alias = ReadIdentifier(sql, pos);
            return alias is null ? pos : alias.Value.End;
        }

        var identifier = ReadIdentifier(sql, pos);
        if (identifier is null || ClauseKeywords.Contains(identifier.Value.Text))
        {
            return pos;
        }

        return identifier.Value.End;
    }

    /// <summary>位置处是否是完整的关键字（后面不能还是单词字符）。</summary>
    private static bool MatchesKeyword(string sql, int pos, string keyword)
    {
        if (pos + keyword.Length > sql.Length)
        {
            return false;
        }

        if (!sql.AsSpan(pos, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var next = pos + keyword.Length;
        return next >= sql.Length || !(char.IsLetterOrDigit(sql[next]) || sql[next] == '_');
    }

    /// <summary>跳过成对括号（从 '(' 开始，返回右括号之后的位置）。</summary>
    private static int SkipBalanced(string sql, int start)
    {
        var depth = 0;
        for (var i = start; i < sql.Length; i++)
        {
            if (sql[i] == '(')
            {
                depth++;
            }
            else if (sql[i] == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i + 1;
                }
            }
        }

        return sql.Length;
    }

    private static int SkipWhitespace(string sql, int pos)
    {
        while (pos < sql.Length && char.IsWhiteSpace(sql[pos]))
        {
            pos++;
        }

        return pos;
    }

    private static (string Text, int End)? ReadIdentifier(string sql, int start)
    {
        if (start >= sql.Length)
        {
            return null;
        }

        var ch = sql[start];
        if (!char.IsLetter(ch) && ch != '_')
        {
            return null;
        }

        var end = start + 1;
        while (end < sql.Length)
        {
            var c = sql[end];
            if (!char.IsLetterOrDigit(c) && c != '_' && c != '$')
            {
                break;
            }

            end++;
        }

        return (sql[start..end], end);
    }

    private readonly record struct TableRef(string Schema, string Name)
    {
        public string Display => Schema.Length > 0 ? $"{Schema}.{Name}" : Name;
    }
}
