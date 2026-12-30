using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace MyWebApi.Tests;

// Host this build on an ephemeral loopback port. This verification path never requests writes.
internal static class LiveCheck
{
    internal static async Task Verify(AnnualTarget target)
    {
        var login = Credentials.Load(target) ?? throw new InvalidOperationException("请先在窗口保存本账套的凭据。");
        await using var app = AnnualApi.Build(0);
        await app.StartAsync();
        try
        {
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            using var response = await client.PostAsJsonAsync(app.Urls.Single() + AnnualApi.Route, new
            {
                target.CompanyDB, target.Year, login.UserName, login.Password, DryRun = true
            });
            var result = JsonNode.Parse(await response.Content.ReadAsStringAsync());
            Console.WriteLine($"{DateTimeOffset.Now:O} HTTP {(int)response.StatusCode} {result}");
            if (!response.IsSuccessStatusCode || result?["dryRun"]?.GetValue<bool>() != true ||
                result["companyDB"]?.ToString() != target.CompanyDB || result["year"]?.GetValue<int>() != target.Year)
                throw new InvalidOperationException("只读接口检查未通过。");
        }
        finally { await app.StopAsync(); }
    }
}
