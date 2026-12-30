using MyWebApi;
using MyWebApi.Tests;

if (args is ["--live-check", var companyDB, var year] && int.TryParse(year, out int targetYear))
{
    await LiveCheck.Verify(new AnnualTarget(companyDB, targetYear));
    return;
}
if (args.Length != 0) throw new ArgumentException("Unknown test mode.");

var root = Path.Combine(AppContext.BaseDirectory, "test-runs", Guid.NewGuid().ToString("N"));
int passed = 0;

void Assert(bool ok, string name)
{
    if (!ok) throw new Exception("FAIL " + name);
    Console.WriteLine("PASS " + name);
    passed++;
}

async Task<string> Run(SapStub server, string key, bool apply = true, bool confirm = true, string? error = null)
{
    var output = new List<string>();
    try
    {
        await using var session = new ServiceLayer(new AnnualTarget("DEMO_TEST", 2027), server);
        await session.Login(new Credentials { UserName = "dummy", Password = "DUMMY_SECRET" });
        await new PostingPeriods(session, output.Add, Path.Combine(root, key)).Run(apply, _ => confirm);
        if (error != null) throw new Exception("Expected failure: " + error);
    }
    catch (Exception e) when (error != null && e is InvalidOperationException or TaskCanceledException
                             && e.Message.Contains(error))
    {
        output.Add(e.Message);
    }
    return string.Join("\n", output);
}

var stub = new SapStub();
string result = await Run(stub, "read", apply: false);
Assert(stub.Creates == 0 && stub.Updates == 0 && stub.Logouts == 1 && result.Contains("只读检查完成"), "read-only");
stub = new SapStub();
await Run(stub, "cancel", confirm: false);
Assert(stub.Creates == 0 && stub.Updates == 0, "cancel before writing");
stub = new SapStub();
result = await Run(stub, "new");
Assert(stub.Creates == 1 && stub.Updates == 12 && stub.MonthReads == 2 && result.Contains("12 / 12"), "create, lock and verify all dates");
result = await Run(stub, "new");
Assert(stub.Creates == 1 && stub.Updates == 12 && result.Contains("无需写入"), "idempotent repeat");
stub = new SapStub { Exists = true };
await Run(stub, "existing", error: "不修改原有");
Assert(stub.Updates == 0 && stub.Creates == 0, "protect pre-existing unlocked months");
stub = new SapStub { Overlap = true };
await Run(stub, "overlap", error: "冲突");
Assert(stub.Creates == 0, "block overlapping posting dates");
stub = new SapStub { Paged = true };
await Run(stub, "page", error: "分页");
Assert(stub.Creates == 0, "stop on incomplete list");
stub = new SapStub { BadDate = true };
await Run(stub, "dates", error: "2027-02");
Assert(stub.Updates == 0, "detect truncated February before any updates");
stub = new SapStub { FailMonth = 4 };
result = await Run(stub, "resume", error: "回读未通过");
Assert(stub.Updates == 12 && stub.States.Count(s => s == "ltLocked") == 11 && result.Contains("#104"), "partial failure reported");
stub.FailMonth = 0;
result = await Run(stub, "resume");
Assert(stub.Creates == 1 && stub.Updates == 13 && result.Contains("12 / 12"), "resume just the pending month");
stub = new SapStub { IgnoreWrites = true };
await Run(stub, "ignored", error: "回读未通过");
Assert(stub.MonthReads == 2 && stub.Updates == 12, "HTTP success without state change is not success");
stub = new SapStub { LostResponse = true };
await Run(stub, "timeout", error: "超时");
await Run(stub, "timeout", error: "不修改原有");
Assert(stub.Creates == 1 && stub.Updates == 0, "no automatic retry after ambiguous create");
stub = new SapStub { LoginFails = true };
result = await Run(stub, "secret", error: "401");
Assert(!result.Contains("DUMMY_SECRET") && stub.Creates == 0 && stub.Logouts == 0, "login error redaction");
stub = new SapStub();
stub.Metadata = stub.Metadata.Replace("ltLocked", "missing");
await Run(stub, "schema", error: "未声明");
Assert(stub.Creates == 0 && stub.Logouts == 1, "missing locked status fails closed");
stub = new SapStub();
stub.Metadata = stub.Metadata.Replace("Name=\"PeriodCategory\" Type=\"Edm.String\"", "Name=\"PeriodCategoryProperty\" Type=\"Edm.String\"")
    .Replace("Name=\"CompanyService_GetPeriods\" m:HttpMethod=\"POST\"", "Name=\"CompanyService_GetPeriods\" m:HttpMethod=\"GET\"")
    .Replace("<Property Name=\"PeriodName\"", "<Property Name=\"PeriodStatus\" Type=\"SAPB1.PeriodStatusEnum\"/><Property Name=\"PeriodName\"");
result = await Run(stub, "direct");
Assert(stub.Creates == 1 && stub.Updates == 0 && result.Contains("12 / 12"), "variant schema supports locking on create");
await ProidTests.Check(Assert);
await AnnualTests.Check(Assert, root);
Console.WriteLine($"{passed} tests passed. No SAP network calls.");
