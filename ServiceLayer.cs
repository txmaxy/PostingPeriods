using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MyWebApi;

internal sealed class ServiceLayer : IAsyncDisposable
{
    private readonly HttpClient client;
    private readonly bool useNetwork;
    private bool loggedIn;
    private PeriodApi? schema;

    internal AnnualTarget Target { get; }

    internal ServiceLayer(AnnualTarget target, bool allowPin) : this(target, new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        CookieContainer = new CookieContainer(),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        ServerCertificateCustomValidationCallback = (request, cert, _, errors) =>
            SapServer.ValidateCertificate(request.RequestUri, cert, errors, allowPin)
    })
    {
        useNetwork = true;
    }

    internal ServiceLayer(AnnualTarget target, HttpMessageHandler handler)
    {
        Target = target;
        client = new HttpClient(handler) { BaseAddress = SapServer.Root, Timeout = TimeSpan.FromSeconds(90) };
    }

    internal async Task Login(Credentials account)
    {
        if (useNetwork && (SapServer.Root.Scheme != Uri.UriSchemeHttps ||
            SapServer.Root.Host.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase) ||
            !SapServer.Root.AbsolutePath.EndsWith("/b1s/v1/", StringComparison.Ordinal)))
            throw new InvalidOperationException("请在 SapServer.local.cs 设置以 /b1s/v1/ 结尾的 HTTPS 服务地址并重新编译。");
        await Send("Login", new
        {
            Target.CompanyDB, account.UserName, account.Password, Language = 15
        });
        loggedIn = true;
        schema = null;
    }

    internal async Task<PeriodApi> ReadSchema() => schema ??= PeriodApi.Parse(await Send("$metadata", null));

    // 本账套的 UDO 服务名和底层表名不同。一次读取模板和目标，防止把分页结果当成空记录。
    internal const string ProidEndpoint = "CHFA1002PROID";

    internal async Task<JsonObject[]> ReadProid()
    {
        string filter = $"?$filter=Code eq '{Target.Previous}' or Code eq '{Target.Code}' or Name eq '{Target.Code}'";
        var result = JsonNode.Parse(await Send(ProidEndpoint + filter, null));
        if (result is not JsonObject obj ||
            obj.Any(p => p.Key.EndsWith("nextLink", StringComparison.OrdinalIgnoreCase)) ||
            obj["value"] is not JsonArray rows || rows.Any(r => r is not JsonObject))
            throw new InvalidOperationException("CH_FA1002_PROID 查询结果不完整，已停止。");
        return rows.Select(r => r!.AsObject()).ToArray();
    }

    internal async Task CreateProid(JsonObject body)
    {
        if (body["Code"]?.ToString() != Target.Code || body["Name"]?.ToString() != Target.Code)
            throw new InvalidOperationException($"仅允许新增目标年度 {Target.Code} 的 CH_FA1002_PROID。");
        await Send(ProidEndpoint, body);
    }

    internal async Task<JsonNode?> Invoke(string action, object? data)
    {
        var json = await Send("CompanyService_" + action, data);
        return string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json);
    }

    private async Task<string> Send(string path, object? data)
    {
        using var request = new HttpRequestMessage(data == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (data != null)
            request.Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json");
        if (path != "$metadata")
        {
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.TryAddWithoutValidation("Prefer", "odata.maxpagesize=0");
        }
        using var response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            // 登录错误可能回显输入，禁止打印请求、响应全文或会话信息。
            string detail = "";
            try
            {
                var error = JsonNode.Parse(body)?["error"];
                if (error?["code"] is JsonValue code && int.TryParse(code.ToString(), out int number))
                    detail = $" · SAP {number}";
                if (path != "Login" && error?["message"] is JsonObject message)
                    detail += " " + message["value"]?.ToString();
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { }
            if (path == "Login") detail += " 请核对账套、SAP 用户、密码及许可。";
            throw new InvalidOperationException($"{path} 失败（HTTP {(int)response.StatusCode}{detail}）");
        }
        return body;
    }

    public async ValueTask DisposeAsync()
    {
        try { if (loggedIn) await Send("Logout", new { }); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            // Do not mask a posting failure if the server already expired the session.
        }
        finally { client.Dispose(); }
    }
}

// v1 的函数、HTTP 方法和字段拼写以目标账套的 $metadata 为准。
internal sealed record PeriodApi(string CategoryField, bool GetPeriodsByPost, bool CreateLocked, bool HasProid)
{
    internal static PeriodApi Parse(string xml)
    {
        var schema = XDocument.Parse(xml);
        XElement Find(string type, string name) =>
            schema.Descendants().FirstOrDefault(x => x.Name.LocalName == type && (string?)x.Attribute("Name") == name)
            ?? throw new InvalidOperationException($"SAP 元数据缺少 {name}，已停止。");

        string ActionMethod(string name, string? argument)
        {
            var action = Find("FunctionImport", "CompanyService_" + name);
            var method = action.Attributes().FirstOrDefault(a => a.Name.LocalName == "HttpMethod")?.Value;
            var args = action.Elements().Where(x => x.Name.LocalName == "Parameter")
                .Select(x => (string?)x.Attribute("Name")).ToArray();
            if (method is not ("GET" or "POST") ||
                (argument == null ? args.Length != 0 : method != "POST" || args.Length != 1 || args[0] != argument))
                throw new InvalidOperationException($"SAP {name} 的方法或参数与预期不符，已停止。");
            return method;
        }

        bool post = ActionMethod("GetPeriods", null) == "POST";
        ActionMethod("GetPeriod", "PeriodCategoryParams");
        ActionMethod("GetFinancePeriods", "PeriodCategoryParams");
        ActionMethod("CreatePeriod", "PeriodCategory");
        ActionMethod("UpdateFinancePeriod", "FinancePeriod");

        static Dictionary<string, string> Fields(XElement element) => element.Elements()
            .Where(x => x.Name.LocalName == "Property")
            .ToDictionary(x => (string)x.Attribute("Name")!, x => (string)x.Attribute("Type")!);

        var category = Fields(Find("ComplexType", "PeriodCategory"));
        var month = Fields(Find("ComplexType", "FinancePeriod"));
        string code = category.ContainsKey("PeriodCategoryProperty") ? "PeriodCategoryProperty" : "PeriodCategory";
        foreach (string key in new[] { code, "BeginningofFinancialYear", "NumberOfPeriods", "PeriodName", "SubPeriodType" })
            if (!category.ContainsKey(key)) throw new InvalidOperationException($"SAP 年度缺少字段 {key}。");
        foreach (string key in new[] { "AbsoluteEntry", "PostingDateFrom", "PostingDateTo", "PeriodStatus" })
            if (!month.ContainsKey(key)) throw new InvalidOperationException($"SAP 月度缺少字段 {key}。");

        void CheckEnum(string typeName, string member)
        {
            // 部分 v1 服务将枚举公开为字符串。
            if (typeName == "Edm.String") return;
            var type = Find("EnumType", typeName.Split('.').Last());
            if (!type.Elements().Any(x => (string?)x.Attribute("Name") == member))
                throw new InvalidOperationException($"SAP {typeName} 未声明 {member}。");
        }
        CheckEnum(category["SubPeriodType"], "spt_Months");
        CheckEnum(month["PeriodStatus"], "ltLocked");
        // 仅根据当前登录会话的完整实体集判断，不能把请求失败或模板空结果当成未部署。
        var entities = schema.Descendants().Where(e => e.Name.LocalName == "EntityContainer")
            .SelectMany(e => e.Elements()).Where(e => e.Name.LocalName == "EntitySet")
            .Select(e => (string?)e.Attribute("Name")).ToHashSet(StringComparer.Ordinal);
        if (entities.Count == 0 || entities.Contains(null))
            throw new InvalidOperationException("SAP 元数据没有完整的实体列表，无法判断 CH_FA1002_PROID 是否可用。");
        bool hasProid = entities.Contains(ServiceLayer.ProidEndpoint);
        if (!hasProid && schema.Descendants().Any(e =>
            e.Name.LocalName is "EntitySet" or "EntityType" or "ComplexType" &&
            (e.Attribute("Name")?.Value.Replace("_", "").StartsWith(ServiceLayer.ProidEndpoint,
                StringComparison.OrdinalIgnoreCase) ?? false)))
            throw new InvalidOperationException("发现 CH_FA1002_PROID 相关定义，但接口名称或配置不一致，请核对注册信息。");
        return new(code, post, category.TryGetValue("PeriodStatus", out var status) && status == month["PeriodStatus"], hasProid);
    }
}
