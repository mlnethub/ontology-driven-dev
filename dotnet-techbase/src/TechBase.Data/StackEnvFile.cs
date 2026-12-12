namespace TechBase.Data;

/// <summary>
/// 读底座栈的 <c>.env</c>（与 docker compose 同一份），避免把开发口令写进 appsettings.json。
/// 只做「按 key 取值」：不解析变量插值、不 source，值两侧的引号会去掉。
/// </summary>
public static class StackEnvFile
{
    /// <summary>从当前目录与程序所在目录逐级向上找 <paramref name="fileName"/>，返回第一个命中的 key 值。</summary>
    public static string? Read(string key, string fileName = ".env")
    {
        foreach (var path in CandidatePaths(fileName))
        {
            if (!File.Exists(path))
            {
                continue;
            }

            foreach (var line in File.ReadAllLines(path))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed[0] == '#')
                {
                    continue;
                }

                var separator = trimmed.IndexOf('=');
                if (separator <= 0 || !string.Equals(trimmed[..separator].Trim(), key, StringComparison.Ordinal))
                {
                    continue;
                }

                var value = trimmed[(separator + 1)..].Trim();
                if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0])
                {
                    value = value[1..^1];
                }

                return value.Length == 0 ? null : value;
            }
        }

        return null;
    }

    private static IEnumerable<string> CandidatePaths(string fileName)
    {
        yield return Path.Combine(Directory.GetCurrentDirectory(), fileName);

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            yield return Path.Combine(directory.FullName, fileName);
            directory = directory.Parent;
        }
    }
}
