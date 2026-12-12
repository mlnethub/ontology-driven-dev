using Microsoft.Extensions.FileProviders;
using TechBase.Api.Security;
using TechBase.Shared;

namespace TechBase.Api.Hosting;

/// <summary>解析 models / migrations / frontend/dist 的真实路径（bin 目录与仓库目录都要能找到）。</summary>
public static class PathResolver
{
    public static string ResolveDirectory(string configured, string fallbackRelative)
    {
        foreach (var candidate in Candidates(configured, fallbackRelative))
        {
            if (Directory.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return configured;
    }

    private static IEnumerable<string> Candidates(string configured, string fallbackRelative)
    {
        yield return configured;
        yield return Path.Combine(AppContext.BaseDirectory, configured);
        yield return Path.Combine(Directory.GetCurrentDirectory(), configured);

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            yield return Path.Combine(directory.FullName, configured);
            if (!string.Equals(configured, fallbackRelative, StringComparison.Ordinal))
            {
                yield return Path.Combine(directory.FullName, fallbackRelative);
            }

            directory = directory.Parent;
        }
    }
}

/// <summary>前端静态托管 + SPA 回落（与 Flask 底座行为一致）。</summary>
public static class FrontendHosting
{
    public static void MapFrontend(this WebApplication app, string distDirectory)
    {
        if (!Directory.Exists(distDirectory) || !File.Exists(Path.Combine(distDirectory, "index.html")))
        {
            app.MapGet("/", () => ApiResults.Fail("前端未构建，请先在 frontend/ 执行 npm install && npm run build", ErrorCodes.NotFound, 404));
            return;
        }

        var provider = new PhysicalFileProvider(distDirectory);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = provider });

        var indexPath = Path.Combine(distDirectory, "index.html");
        app.MapFallback(async context =>
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.SendFileAsync(indexPath).ConfigureAwait(false);
        });
    }
}
