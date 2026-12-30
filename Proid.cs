using System.Text.Json.Nodes;

namespace MyWebApi;

internal sealed record ProidResult(string Status, int? DocEntry, int Rows, int VerifiedFlags);

internal sealed class Proid(ServiceLayer sap, Action<string> report)
{
    private string Code => sap.Target.Code;
    private string Previous => sap.Target.Previous;
    internal ProidResult Progress { get; private set; } = new("notStarted", null, 0, 0);
    internal const string Lines = "CH_FA1002_PROID_1Collection";
    internal static readonly string[] Flags =
    [
        "U_InvDn", "U_PuchDn", "U_PuchInv", "U_SaleDn",
        "U_SaleInv", "U_WorCls", "U_WorIssue", "U_WorRcv"
    ];

    private static JsonObject[] Details(JsonObject header, string code)
    {
        if (header["Code"]?.ToString() != code || header["Name"]?.ToString() != code ||
            header["Canceled"]?.ToString() != "N" || header[Lines] is not JsonArray { Count: 12 } rows ||
            rows.Any(r => r is not JsonObject))
            throw new InvalidOperationException($"CH_FA1002_PROID {code} 表头、取消状态或明细数量不正确。");
        var result = rows.Select(r => r!.AsObject()).OrderBy(r => r["LineId"]?.GetValue<int>()).ToArray();
        for (int i = 0; i < result.Length; ++i)
        {
            var row = result[i];
            if (row["Code"]?.ToString() != code || row["LineId"]?.GetValue<int>() != i + 1)
                throw new InvalidOperationException($"{code} 第 {i + 1} 行主键或顺序不正确。");
            foreach (var flag in Flags)
                if (row[flag]?.ToString() is not ("Y" or "N"))
                    throw new InvalidOperationException($"{code} 第 {i + 1} 行的 {flag} 不是 Y/N，已停止。");
        }
        return result;
    }

    private JsonObject Build(JsonObject source)
    {
        var template = Details(source, Previous);
        var lines = new JsonArray();
        for (int i = 0; i < template.Length; ++i)
        {
            var row = template[i];
            if (row["U_PridCod"]?.ToString() != $"{Previous}-{i + 1:00}")
                throw new InvalidOperationException($"{Previous} 年模板第 {i + 1} 行期间编码异常。");

            // 只复制业务字段，Code、LineId、Object、LogInst 交给 SAP 生成。
            var copy = new JsonObject();
            foreach (var (field, value) in row.Where(p => p.Key.StartsWith("U_", StringComparison.Ordinal)))
                copy[field] = value?.ToString() is "Y" or "N" ? JsonValue.Create("Y") : value?.DeepClone();
            copy["U_PridCod"] = $"{Code}-{i + 1:00}";
            lines.Add(copy);
        }
        return new JsonObject { ["Code"] = Code, ["Name"] = Code, [Lines] = lines };
    }

    private ProidResult Verify(JsonObject expected, JsonObject actual, string status)
    {
        var rows = Details(actual, Code);
        int flags = 0;
        for (int i = 0; i < rows.Length; ++i)
        {
            foreach (var (field, value) in expected[Lines]![i]!.AsObject())
            {
                if (!rows[i].ContainsKey(field) || !JsonNode.DeepEquals(rows[i][field], value))
                    throw new InvalidOperationException($"CH_FA1002_PROID {Code} 第 {i + 1} 行 {field} 不符，未覆盖原值。");
                if (value?.ToString() == "Y") flags++;
            }
        }
        report($"CH_FA1002_PROID {Code}（DocEntry={actual["DocEntry"]}）核对通过，12 行，{flags} 个标志均为 Y。");
        return Progress = new(status, actual["DocEntry"]?.GetValue<int>(), rows.Length, flags);
    }

    private async Task<(JsonObject Source, JsonObject? Target)> ReadPair()
    {
        var data = await sap.ReadProid();
        var sources = data.Where(d => d["Code"]?.ToString() == Previous).ToArray();
        var others = data.Where(d => d["Code"]?.ToString() != Previous).ToArray();
        if (sources.Length != 1 || others.Length > 1 ||
            others.Any(d => d["Code"]?.ToString() != Code))
            throw new InvalidOperationException($"{Previous} 模板缺失、重复或 {Code} 名称冲突，已停止。");
        return (sources[0], others.SingleOrDefault());
    }

    internal async Task<ProidResult> Run(bool apply, Func<string, bool> confirm)
    {
        var (source, target) = await ReadPair();
        var expected = Build(source);
        if (target != null)
        {
            Verify(expected, target, "existing");
            report($"{Code} 年度设置已存在，无需重复创建。");
            return Progress;
        }

        int changes = source[Lines]!.AsArray().Sum(r => r!.AsObject().Count(p =>
            p.Key.StartsWith("U_", StringComparison.Ordinal) && p.Value?.ToString() == "N"));
        report($"{Previous} 模板共 12 行，其中 {changes} 个 N 将改为 Y。");
        if (!apply) { report($"将新增 {Code} 年度设置。"); return Progress = new("planned", null, 0, 0); }
        if (!confirm($"在 {sap.Target.CompanyDB} 新增 {Code} 年度 CH_FA1002_PROID？"))
            return Progress = new("cancelled", null, 0, 0);

        report($"正在提交 CH_FA1002_PROID {Code}，提交后将重新查询。");
        Progress = new("submitting", null, 0, 0);
        await sap.CreateProid(expected);
        Progress = new("verifying", null, 0, 0);
        var (afterSource, afterTarget) = await ReadPair();
        if (!JsonNode.DeepEquals(source, afterSource))
            throw new InvalidOperationException($"创建后发现 {Previous} 模板变化，请检查两个年度的设置。");
        Verify(expected, afterTarget ?? throw new InvalidOperationException($"提交后未读到 {Code} 年度设置，请先只读检查。"), "created");
        report($"{Previous} 年模板回读一致。");
        return Progress;
    }
}
