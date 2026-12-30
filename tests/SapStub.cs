using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace MyWebApi.Tests;

internal sealed class SapStub(int targetYear = 2027, string companyDB = "DEMO_TEST") : HttpMessageHandler
{
    internal string Metadata = """
        <Schema xmlns:m="urn:metadata">
          <EntityContainer Name="ServiceLayer">
            <EntitySet Name="Items" EntityType="SAPB1.Item"/>
            <EntitySet Name="CHFA1002PROID" EntityType="SAPB1.CHFA1002PROID"/>
          </EntityContainer>
          <FunctionImport Name="CompanyService_GetPeriods" m:HttpMethod="POST"/>
          <FunctionImport Name="CompanyService_GetPeriod" m:HttpMethod="POST"><Parameter Name="PeriodCategoryParams"/></FunctionImport>
          <FunctionImport Name="CompanyService_GetFinancePeriods" m:HttpMethod="POST"><Parameter Name="PeriodCategoryParams"/></FunctionImport>
          <FunctionImport Name="CompanyService_CreatePeriod" m:HttpMethod="POST"><Parameter Name="PeriodCategory"/></FunctionImport>
          <FunctionImport Name="CompanyService_UpdateFinancePeriod" m:HttpMethod="POST"><Parameter Name="FinancePeriod"/></FunctionImport>
          <ComplexType Name="PeriodCategory">
            <Property Name="PeriodCategory" Type="Edm.String"/>
            <Property Name="BeginningofFinancialYear" Type="Edm.DateTime"/>
            <Property Name="NumberOfPeriods" Type="Edm.Int32"/>
            <Property Name="PeriodName" Type="Edm.String"/>
            <Property Name="SubPeriodType" Type="SAPB1.BoSubPeriodTypeEnum"/>
          </ComplexType>
          <ComplexType Name="FinancePeriod">
            <Property Name="AbsoluteEntry" Type="Edm.Int32"/>
            <Property Name="PostingDateFrom" Type="Edm.DateTime"/>
            <Property Name="PostingDateTo" Type="Edm.DateTime"/>
            <Property Name="PeriodStatus" Type="SAPB1.PeriodStatusEnum"/>
          </ComplexType>
          <EnumType Name="BoSubPeriodTypeEnum"><Member Name="spt_Months"/></EnumType>
          <EnumType Name="PeriodStatusEnum"><Member Name="ltLocked"/></EnumType>
        </Schema>
        """;
    internal bool Exists, Paged, LoginFails, LostResponse, BadDate, IgnoreWrites, Overlap;
    internal int FailMonth, Creates, Updates, Logouts, MonthReads;
    internal readonly string[] States = Enumerable.Repeat("ltUnlocked", 12).ToArray();

    private static HttpResponseMessage Response(string text, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        void Require(bool condition)
        {
            if (!condition) throw new Exception("Unexpected request: " + request.RequestUri);
        }
        Require(SapServer.Root.IsBaseOf(request.RequestUri!));
        var method = request.RequestUri!.Segments.Last();
        var body = request.Content == null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct));
        bool get = method == "$metadata" || method == "CompanyService_GetPeriods" &&
            Metadata.Contains("Name=\"CompanyService_GetPeriods\" m:HttpMethod=\"GET\"");
        Require(request.Method == (get ? HttpMethod.Get : HttpMethod.Post));
        string field = Metadata.Contains("PeriodCategoryProperty") ? "PeriodCategoryProperty" : "PeriodCategory";
        switch (method)
        {
            case "Login":
                Require(body!["CompanyDB"]!.ToString() == companyDB && body["Language"]!.GetValue<int>() == 15);
                return LoginFails ? Response("""{"error":{"code":-1,"message":{"value":"DUMMY_SECRET"}}}""",
                    HttpStatusCode.Unauthorized) : Response("{}");
            case "Logout": Logouts++; return Response("");
            case "$metadata": return Response(Metadata);
            case "CompanyService_GetPeriods":
                if (!get) Require(body is JsonObject { Count: 0 });
                if (Paged) return Response("""{"value":[{"AbsoluteEntry":5}],"odata.nextLink":"page2"}""");
                return Response(Exists ? """{"value":[{"AbsoluteEntry":5},{"AbsoluteEntry":9}]}"""
                    : """{"value":[{"AbsoluteEntry":5}]}""");
            case "CompanyService_GetPeriod":
                var year = body!["PeriodCategoryParams"]!["AbsoluteEntry"]!.GetValue<int>() == 5 ? targetYear - 1 : targetYear;
                return Response(new JsonObject
                {
                    [field] = year.ToString(), ["SubPeriodType"] = "spt_Months", ["NumberOfPeriods"] = 12,
                    ["FromPostingDate"] = year + "-01-01T00:00:00Z", ["ToPostingDate"] = Overlap ? targetYear + "-01-01" : year + "-12-31T00:00:00Z"
                }.ToJsonString());
            case "CompanyService_CreatePeriod":
                Creates++;
                var category = body!["PeriodCategory"]!.AsObject();
                Require(!Exists && category[field]!.ToString() == targetYear.ToString() && category["PeriodName"]!.ToString() == targetYear.ToString()
                    && category["SubPeriodType"]!.ToString() == "spt_Months" && category["NumberOfPeriods"]!.GetValue<int>() == 12
                    && category["BeginningofFinancialYear"]!.ToString() == targetYear + "-01-01");
                if (category["PeriodStatus"]?.ToString() == "ltLocked") Array.Fill(States, "ltLocked");
                else Require(category.Count == 5);
                Exists = true;
                if (LostResponse) throw new TaskCanceledException("模拟创建超时");
                return Response("""{"AbsoluteEntry":9}""");
            case "CompanyService_GetFinancePeriods":
                Require(Exists && body!["PeriodCategoryParams"]!["AbsoluteEntry"]!.GetValue<int>() == 9);
                MonthReads++;
                var rows = new JsonArray();
                for (int i = 11; i >= 0; --i)
                {
                    var start = new DateOnly(targetYear, i + 1, 1);
                    rows.Add(new JsonObject
                    {
                        ["AbsoluteEntry"] = 101 + i, ["PeriodStatus"] = States[i], ["PeriodCode"] = $"{targetYear}-{i+1:00}",
                        ["PostingDateFrom"] = start.ToString("yyyy-MM-dd") + "T00:00:00",
                        ["PostingDateTo"] = start.AddMonths(1).AddDays(BadDate && i == 1 ? -2 : -1).ToString("yyyy-MM-dd"),
                        ["TaxDateTo"] = targetYear + "-12-31", ["PeriodIndicator"] = "Default", ["Locked"] = "tNO"
                    });
                }
                return Response(new JsonObject { ["value"] = rows }.ToJsonString());
            case "CompanyService_UpdateFinancePeriod":
                Updates++;
                var row = body!["FinancePeriod"]!;
                var month = row["AbsoluteEntry"]!.GetValue<int>() - 100;
                Require(month is >= 1 and <= 12 && States[month-1] == "ltUnlocked"
                        && row["PeriodStatus"]!.ToString() == "ltLocked" && row["Locked"] == null
                        && row["PeriodIndicator"]!.ToString() == "Default" && row["TaxDateTo"]!.ToString() == targetYear + "-12-31");
                if (month == FailMonth) return Response("""{"error":{"code":-5}}""", HttpStatusCode.BadRequest);
                if (!IgnoreWrites) States[month - 1] = "ltLocked";
                return Response("", HttpStatusCode.NoContent);
            default: throw new Exception("Unexpected SAP call: " + method);
        }
    }
}
