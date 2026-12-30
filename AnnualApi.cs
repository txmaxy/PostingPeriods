using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MyWebApi;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed class AnnualRequest
{
    public string CompanyDB { get; init; } = "";
    public int Year { get; init; }
    public string UserName { get; init; } = "";
    public string Password { get; init; } = "";
    public bool DryRun { get; init; }
    public bool AllowOfprOnly { get; init; }
}

internal static class AnnualApi
{
    internal const int Port = 5188;
    internal const string Route = "/api/annual-periods";
    internal static string Address => $"http://127.0.0.1:{Port}{Route}";

    internal static WebApplication Build(int port = Port, Func<AnnualTarget, ServiceLayer>? factory = null,
        string? stateRoot = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Listen(IPAddress.Loopback, port);
            server.Limits.MaxRequestBodySize = 16 * 1024;
            server.AddServerHeader = false;
        });
        var app = builder.Build();
        app.MapPost(Route, async (HttpContext context) =>
        {
            var request = context.Request;
            context.Response.Headers.CacheControl = "no-store";
            if (request.Host.Host is not ("127.0.0.1" or "localhost") ||
                request.Headers.ContainsKey("Origin") || request.QueryString.HasValue)
                return Results.BadRequest(new { message = "仅支持本机 JSON 请求，请勿在 URL 传入参数。" });
            if (!request.HasJsonContentType()) return Results.StatusCode(415);

            AnnualRequest? input;
            AnnualTarget target;
            try
            {
                input = await request.ReadFromJsonAsync<AnnualRequest>();
                if (input == null) return Results.BadRequest(new { message = "请填写请求内容。" });
                target = new AnnualTarget(input.CompanyDB, input.Year);
            }
            catch (JsonException) { return Results.BadRequest(new { message = "请检查 JSON 字段名、年份、DryRun 和 AllowOfprOnly 的类型。" }); }
            catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }

            // HTTP 调用必须每次提供凭据，不读取也不保存桌面窗口的凭据。
            var login = new Credentials { UserName = input.UserName, Password = input.Password };
            await using var sap = factory?.Invoke(target) ?? new ServiceLayer(target, allowPin: true);
            var result = await AnnualOpening.Run(sap, login, input.DryRun, _ => { }, _ => true,
                stateFolder: stateRoot == null ? null : Path.Combine(stateRoot, target.CompanyDB),
                confirmOfprOnly: input.AllowOfprOnly ? _ => true : null);
            return Results.Json(result, statusCode: result.HttpStatus);
        });
        return app;
    }
}
