using System.Net;
using System.Text.Json.Nodes;

namespace MyWebApi.Tests;

internal sealed class ProidTests(int targetYear = 2027) : HttpMessageHandler
{
    private const string Lines = "CH_FA1002_PROID_1Collection";
    private static readonly string[] Flags =
        ["U_InvDn", "U_PuchDn", "U_PuchInv", "U_SaleDn", "U_SaleInv", "U_WorCls", "U_WorIssue", "U_WorRcv"];
    private readonly JsonObject source = Template(targetYear - 1);
    private JsonObject? created;
    internal int writes;
    internal bool ignoreFlag, lostResponse, incomplete, missing;

    private static JsonObject Template(int year = 2026)
    {
        var rows = new JsonArray();
        for (int i = 1; i <= 12; i++)
        {
            var row = new JsonObject
            {
                ["Code"] = year.ToString(), ["LineId"] = i, ["Object"] = "CHFA1002PROID",
                ["LogInst"] = null, ["U_PridCod"] = $"{year}-{i:00}", ["U_Extra"] = $"text-{i}"
            };
            foreach (string field in Flags) row[field] = i <= 9 ? "Y" : "N";
            rows.Add(row);
        }
        return new JsonObject
        {
            ["Code"] = year.ToString(), ["Name"] = year.ToString(), ["DocEntry"] = 5, ["Canceled"] = "N", [Lines] = rows
        };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri?.AbsolutePath != "/b1s/v1/CHFA1002PROID") throw new Exception("Wrong UDO path");
        if (request.Method == HttpMethod.Get)
        {
            if (!Uri.UnescapeDataString(request.RequestUri.Query).Contains($"Code eq '{targetYear - 1}' or Code eq '{targetYear}'"))
                throw new Exception("Wrong template query");
            var docs = new JsonArray();
            if (!missing) docs.Add(source.DeepClone());
            if (created != null) docs.Add(created.DeepClone());
            var result = new JsonObject { ["value"] = docs };
            if (incomplete) result["odata.nextLink"] = "more";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result.ToJsonString()) };
        }

        if (request.Method != HttpMethod.Post || ++writes != 1 || created != null) throw new Exception("Unexpected UDO write");
        var doc = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
        if (doc.Count != 3 || doc["Code"]!.ToString() != targetYear.ToString() || doc["Name"]!.ToString() != targetYear.ToString() ||
            doc[Lines]!.AsArray().Count != 12) throw new Exception("Wrong header");
        for (int i = 0; i < 12; ++i)
        {
            var row = doc[Lines]![i]!.AsObject();
            if (row.Count != 10 || row["U_PridCod"]!.ToString() != $"{targetYear}-{i + 1:00}" ||
                row["U_Extra"]!.ToString() != $"text-{i + 1}" || Flags.Any(f => row[f]!.ToString() != "Y"))
                throw new Exception("Wrong details");
            row["Code"] = targetYear.ToString();
            row["LineId"] = i + 1;
        }
        doc["Canceled"] = "N";
        doc["DocEntry"] = 6;
        created = doc;
        if (lostResponse) throw new TaskCanceledException("timeout");
        if (ignoreFlag) created[Lines]![11]!["U_WorRcv"] = "N";
        return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(doc.ToJsonString()) };
    }

    private async Task<string> Run(bool apply = true, bool confirm = true, string? error = null)
    {
        var messages = new List<string>();
        await using var sap = new ServiceLayer(new AnnualTarget("EXAMPLE", targetYear), this);
        try
        {
            await new Proid(sap, messages.Add).Run(apply, _ => confirm);
            if (error != null) throw new Exception("Expected error " + error);
        }
        catch (Exception e) when (error != null && (e is InvalidOperationException or TaskCanceledException)
                                  && e.Message.Contains(error)) { messages.Add(e.Message); }
        return string.Join("\n", messages);
    }

    internal static async Task Check(Action<bool, string> assert)
    {
        var t = new ProidTests();
        string preview = await t.Run(apply: false);
        assert(t.writes == 0 && preview.Contains("24 个 N"), "PROID read only, count source flags");
        await t.Run(confirm: false);
        assert(t.writes == 0, "PROID cancel before creation");
        var result = await t.Run();
        assert(t.writes == 1 && result.Contains("96 个标志均为 Y") &&
            JsonNode.DeepEquals(Template(), t.source), "PROID 12 new period codes, all Y, preserve source and non-flags");
        result = await t.Run();
        assert(t.writes == 1 && result.Contains("无需重复"), "PROID repeat without duplicate");
        t = new ProidTests { ignoreFlag = true };
        await t.Run(error: "U_WorRcv");
        await t.Run(error: "U_WorRcv");
        assert(t.writes == 1, "PROID detect wrong readback and refuse overwrite");
        t = new ProidTests { lostResponse = true };
        await t.Run(error: "timeout");
        await t.Run();
        assert(t.writes == 1, "PROID do not repeat write after lost response");
        t = new ProidTests { incomplete = true };
        await t.Run(error: "不完整");
        assert(t.writes == 0, "PROID fail on paging");
        t = new ProidTests();
        t.source[Lines]![2]!["U_PridCod"] = "2026-02";
        await t.Run(error: "期间编码异常");
        assert(t.writes == 0, "PROID block duplicate template month");
        t = new ProidTests();
        t.source[Lines]![0]!["U_InvDn"] = null;
        await t.Run(error: "不是 Y/N");
        assert(t.writes == 0, "PROID block malformed template flag");
    }
}
