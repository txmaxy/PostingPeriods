using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace MyWebApi.Tests;

internal static class AnnualTests
{
    // One pair of in-memory SAP endpoints per company, retaining server state across retries.
    private sealed class Company(string db, int year)
    {
        internal readonly SapStub Periods = new(year, db);
        internal readonly ProidTests Settings = new(year);
        internal bool RejectSettings;
        internal int SettingsCalls;
        internal System.Net.HttpStatusCode? ReadError;
        internal void WithoutSettings() => Periods.Metadata = Periods.Metadata.Replace(
            """<EntitySet Name="CHFA1002PROID" EntityType="SAPB1.CHFA1002PROID"/>""", "");
        internal int Logins;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource? Hold;
    }

    private sealed class Router(Company data) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            bool settings = request.RequestUri!.Segments.Last() == "CHFA1002PROID";
            if (settings)
            {
                data.SettingsCalls++;
                if (request.Method == HttpMethod.Get && data.ReadError is { } status)
                    return new HttpResponseMessage(status);
            }
            if (request.RequestUri.Segments.Last() == "Login")
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                if (body["UserName"]?.ToString() != "account-" + body["CompanyDB"] ||
                    body["Password"]?.ToString() != "stub-password") throw new Exception("Credential mismatch");
                data.Logins++;
                data.Entered.TrySetResult();
                if (data.Hold != null) await data.Hold.Task.WaitAsync(ct);
            }
            if (settings && request.Method == HttpMethod.Post)
            {
                if (data.Periods.MonthReads < 2 || data.Periods.States.Any(v => v != "ltLocked"))
                    throw new Exception("UDO submitted before confirmed lock");
                if (data.RejectSettings) return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest);
            }
            using var invoker = new HttpMessageInvoker(settings ? data.Settings : data.Periods, disposeHandler: false);
            return await invoker.SendAsync(request, ct);
        }
    }

    internal static async Task Check(Action<bool, string> assert, string root)
    {
        const int year = 2032; // includes leap day
        var a = new Company("DEMO_A", year);
        var b = new Company("DEMO_B", year);
        var c = new Company("DEMO_C", 2035);
        var companies = new Dictionary<string, Company> { ["DEMO_A"] = a, ["DEMO_B"] = b, ["DEMO_C"] = c };
        await using var app = AnnualApi.Build(0, t => new ServiceLayer(t, new Router(companies[t.CompanyDB])), root);
        await app.StartAsync();
        try
        {
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            var url = app.Urls.Single() + AnnualApi.Route;
            async Task<JsonNode> Post(object body, int status)
            {
                using var response = await client.PostAsJsonAsync(url, body);
                var json = await response.Content.ReadAsStringAsync();
                if (json.Contains("stub-password") || json.Contains("account-")) throw new Exception("Reflected credentials");
                if ((int)response.StatusCode != status) throw new Exception($"Unexpected HTTP {(int)response.StatusCode}: {json}");
                return JsonNode.Parse(json)!;
            }
            object Request(string db, bool preview = false, int y = year) => new
            {
                CompanyDB = db, Year = y, UserName = "account-" + db, Password = "stub-password", DryRun = preview
            };
            object AllowFallback(string db) => new
            {
                CompanyDB = db, Year = year, UserName = "account-" + db, Password = "stub-password", AllowOfprOnly = true
            };

            await Post(Request("../invalid"), 400);
            await Post(Request("DEMO_A", y: 0), 400);
            await Post(new { CompanyDB = "DEMO_A", Year = year }, 400);
            await Post(new { CompanyDB = "DEMO_A", Year = year, DryRn = true, UserName = "x", Password = "stub-password" }, 400);
            assert(a.Logins == 0, "API rejects invalid DB, year, missing credentials or unknown fields");

            a.Settings.missing = true;
            var result = await Post(Request("DEMO_A"), 409);
            assert(result["stage"]!.ToString() == "template" && a.Periods.Creates == 0, "missing prior year blocks all writes");
            result = await Post(AllowFallback("DEMO_A"), 409);
            assert(result["stage"]!.ToString() == "template" && a.Periods.Creates == 0, "fallback flag cannot bypass missing prior year");
            a.Settings.missing = false;
            foreach (var status in new[] { System.Net.HttpStatusCode.Forbidden, System.Net.HttpStatusCode.BadRequest,
                         System.Net.HttpStatusCode.NotFound, System.Net.HttpStatusCode.InternalServerError })
            {
                a.ReadError = status;
                result = await Post(AllowFallback("DEMO_A"), 409);
                assert(result["stage"]!.ToString() == "template" && a.Periods.Creates == 0,
                    $"failed UDO query {(int)status} never enables OFPR only");
            }
            a.ReadError = null;
            result = await Post(Request("DEMO_A", true), 200);
            assert(result["periods"]!["status"]!.ToString() == "planned" && a.Periods.Creates == 0 && a.Settings.writes == 0,
                "HTTP read-only preview without writes");

            a.Periods.FailMonth = 2;
            result = await Post(Request("DEMO_A"), 409);
            assert(result["stage"]!.ToString() == "periods" && result["periods"]!["lockedMonths"]!.GetValue<int>() == 11 &&
                a.Settings.writes == 0, "no UDO until all leap-year months lock");
            b.Periods.Exists = true;
            result = await Post(Request("DEMO_B"), 409);
            assert(b.Periods.Updates == 0 && b.Settings.writes == 0 && result["periods"]!["status"]!.ToString() == "blocked",
                "same year and same SAP key in another company cannot reuse recovery marker");

            a.Periods.FailMonth = 0;
            result = await Post(AllowFallback("DEMO_A"), 200);
            assert(a.Periods.Creates == 1 && a.Periods.Updates == 13 && a.Settings.writes == 1 &&
                result["periods"]!["status"]!.ToString() == "resumed" && result["proid"]!["verifiedFlags"]!.GetValue<int>() == 96,
                "resume pending month then create and verify settings");
            result = await Post(Request("DEMO_A"), 200);
            assert(result["proid"]!["status"]!.ToString() == "existing" && a.Settings.writes == 1 &&
                a.Periods.Creates == 1 && a.Periods.Updates == 13, "completed request is idempotent");

            c.RejectSettings = true;
            result = await Post(Request("DEMO_C", y: 2035), 409);
            assert(result["stage"]!.ToString() == "proid" && result["periods"]!["lockedMonths"]!.GetValue<int>() == 12,
                "API keeps confirmed period result on UDO failure");
            c.RejectSettings = false;
            result = await Post(Request("DEMO_C", y: 2035), 200);
            assert(c.Periods.Creates == 1 && c.Periods.Updates == 12 && c.Settings.writes == 1 &&
                result["companyDB"]!.ToString() == "DEMO_C" && result["year"]!.GetValue<int>() == 2035,
                "third company and another year resume only UDO");
            await Post(Request("DEMO_C", true, 2035), 200);
            assert(c.Settings.writes == 1 && c.Logins == c.Periods.Logouts, "each HTTP request logs out of its own company");

            var hold = new Company("DEMO_HOLD", year) { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
            companies.Add("DEMO_HOLD", hold);
            var active = Post(Request("DEMO_HOLD", true), 200);
            try
            {
                await hold.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Post(Request("DEMO_HOLD"), 409);
                assert(hold.Logins == 1, "concurrent duplicate rejected before second login");
            }
            finally { hold.Hold.SetResult(); }
            await active;

            var cancelled = new Company("DEMO_CANCEL", year);
            await using var sap = new ServiceLayer(new AnnualTarget("DEMO_CANCEL", year), new Router(cancelled));
            var account = new Credentials { UserName = "account-DEMO_CANCEL", Password = "stub-password" };
            int confirms = 0;
            var outcome = await AnnualOpening.Run(sap, account, false, _ => { }, _ => { confirms++; return false; }, stateFolder: root);
            assert(!outcome.Success && confirms == 1 && cancelled.Periods.Creates == 0 && cancelled.Settings.writes == 0,
                "desktop cancellation prevents both writes");

            var missing = new Company("NO_UDO", year);
            missing.WithoutSettings();
            companies.Add("NO_UDO", missing);
            result = await Post(Request("NO_UDO", true), 200);
            assert(result["proid"]!["status"]!.ToString() == "missing" && result["periods"]!["status"]!.ToString() == "planned"
                && missing.Periods.Creates == 0 && missing.SettingsCalls == 0, "missing UDO preview uses OFPR only and never writes");
            result = await Post(Request("NO_UDO"), 409);
            assert(result["stage"]!.ToString() == "confirmationRequired" && missing.Periods.Creates == 0 &&
                missing.SettingsCalls == 0, "API requires explicit consent before OFPR-only creation");
            result = await Post(AllowFallback("NO_UDO"), 200);
            assert(result["proid"]!["status"]!.ToString() == "skipped" && result["periods"]!["lockedMonths"]!.GetValue<int>() == 12 &&
                missing.Periods.Creates == 1 && missing.Periods.Updates == 12 && missing.SettingsCalls == 0,
                "confirmed OFPR only creates and locks all months without UDO requests");
            result = await Post(Request("NO_UDO"), 200);
            assert(result["periods"]!["status"]!.ToString() == "existing" && missing.Periods.Creates == 1 &&
                missing.Periods.Updates == 12 && missing.SettingsCalls == 0, "existing locked OFPR is idempotent without new consent");

            var ui = new Company("UI_NO_UDO", year);
            ui.WithoutSettings();
            int prompts = 0;
            async Task<AnnualResult> Desktop(bool preview, bool accept)
            {
                await using var session = new ServiceLayer(new AnnualTarget("UI_NO_UDO", year), new Router(ui));
                var login = new Credentials { UserName = "account-UI_NO_UDO", Password = "stub-password" };
                return await AnnualOpening.Run(session, login, preview, _ => { },
                    _ => throw new Exception("Unexpected combined dialog"), stateFolder: Path.Combine(root, "UI_NO_UDO"),
                    confirmOfprOnly: text =>
                    {
                        if (!text.Contains("UI_NO_UDO") || !text.Contains("2032") || !text.Contains("仅同步 OFPR")
                            || !text.Contains("CH_FA1002_PROID")) throw new Exception("Incomplete confirmation");
                        prompts++;
                        return accept;
                    });
            }
            outcome = await Desktop(true, true);
            assert(outcome.Success && prompts == 0 && ui.Periods.Creates == 0, "desktop preview never prompts or writes");
            outcome = await Desktop(false, false);
            assert(outcome.Stage == "cancelled" && prompts == 1 && ui.Periods.Creates == 0 && ui.SettingsCalls == 0,
                "desktop OFPR refusal cancels all writes");
            ui.Periods.FailMonth = 4;
            outcome = await Desktop(false, true);
            assert(!outcome.Success && prompts == 2 && outcome.Periods.LockedMonths == 11 && ui.SettingsCalls == 0,
                "desktop acceptance requires one prompt and verifies all locks");
            ui.Periods.FailMonth = 0;
            outcome = await Desktop(false, true);
            assert(outcome.Success && prompts == 3 && outcome.Proid.Status == "skipped" && ui.Periods.Creates == 1 &&
                ui.Periods.Updates == 13 && ui.SettingsCalls == 0, "OFPR only resumes pending month after fresh confirmation");

            var broken = new Company("NO_METADATA", year);
            companies.Add("NO_METADATA", broken);
            broken.Periods.Metadata = broken.Periods.Metadata.Replace("EntityContainer", "MissingContainer");
            result = await Post(AllowFallback("NO_METADATA"), 409);
            assert(result["stage"]!.ToString() == "metadata" && broken.Periods.Creates == 0, "missing entity list never implies absent UDO");
            var renamed = new Company("BAD_UDO", year);
            companies.Add("BAD_UDO", renamed);
            renamed.Periods.Metadata = renamed.Periods.Metadata.Replace("CHFA1002PROID", "CH_FA1002_PROID");
            result = await Post(AllowFallback("BAD_UDO"), 409);
            assert(result["stage"]!.ToString() == "metadata" && renamed.Periods.Creates == 0, "renamed UDO requires manual review");
        }
        finally { await app.StopAsync(); }
    }
}
