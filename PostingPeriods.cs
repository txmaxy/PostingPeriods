using System.Globalization;
using System.Text.Json.Nodes;

namespace MyWebApi;

internal sealed record PeriodResult(string Status, int? CategoryId, int LockedMonths);

internal sealed class PostingPeriods(ServiceLayer sap, Action<string> report, string? stateFolder = null)
{
    private int Year => sap.Target.Year;
    private const string Locked = "ltLocked";
    private readonly DateOnly First = new(sap.Target.Year, 1, 1);
    private string Code => sap.Target.Code;
    private readonly string pending = Path.Combine(stateFolder ?? sap.Target.Folder, sap.Target.Code + ".pending");
    internal PeriodResult Progress { get; private set; } = new("notStarted", null, 0);

    private static int Id(JsonNode? row) =>
        int.TryParse(row?["AbsoluteEntry"]?.ToString(), out int id) && id > 0
            ? id : throw new InvalidOperationException("SAP 未返回有效的 AbsoluteEntry。");

    private static DateOnly Date(JsonNode row, string field)
    {
        string value = row[field]?.ToString().Split('T')[0] ?? "";
        return DateOnly.TryParseExact(value, ["yyyy-MM-dd", "yyyyMMdd"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var day) ? day : throw new InvalidOperationException($"无法识别 {field}。");
    }

    private static JsonObject[] Rows(JsonNode? response, string collection)
    {
        if (response is JsonObject obj)
        {
            if (obj.Any(p => p.Key.EndsWith("nextLink", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("SAP 返回分页，未取全账期，已停止。");
            response = obj["value"] ?? obj[collection];
        }
        if (response is not JsonArray array || array.Any(r => r is not JsonObject))
            throw new InvalidOperationException($"SAP 返回的 {collection} 格式不完整，已停止。");
        return array.Select(r => r!.AsObject()).ToArray();
    }

    private async Task<JsonObject[]> Months(int categoryId) =>
        Rows(await sap.Invoke("GetFinancePeriods", new { PeriodCategoryParams = new { AbsoluteEntry = categoryId } }),
            "FinancePeriods");

    private JsonObject[] ValidateMonths(JsonObject[] rows)
    {
        var months = rows.OrderBy(r => Date(r, "PostingDateFrom")).ToArray();
        if (months.Length != 12 || months.Select(Id).Distinct().Count() != 12)
            throw new InvalidOperationException("不是 12 个不同的月度账期，已停止。");
        for (int i = 0; i < months.Length; i++)
        {
            var start = First.AddMonths(i);
            var row = months[i];
            if (Date(row, "PostingDateFrom") != start || Date(row, "PostingDateTo") != start.AddMonths(1).AddDays(-1)
                || string.IsNullOrEmpty(row["PeriodStatus"]?.ToString()))
                throw new InvalidOperationException($"{start:yyyy-MM} 过账起止日期或状态异常，已停止。");
        }
        return months;
    }

    private void Show(JsonObject[] rows)
    {
        foreach (var row in rows)
            report($"{Date(row, "PostingDateFrom"):yyyy-MM-dd}  至  {Date(row, "PostingDateTo"):yyyy-MM-dd}" +
                   $"     #{Id(row)}     {(row["PeriodStatus"]?.ToString() == Locked ? "已锁定" : row["PeriodStatus"])}");
    }

    private object CreateBody(PeriodApi api)
    {
        var category = new JsonObject
        {
            [api.CategoryField] = Code,
            ["PeriodName"] = Code,
            ["BeginningofFinancialYear"] = First.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["SubPeriodType"] = "spt_Months",
            ["NumberOfPeriods"] = 12
        };
        if (api.CreateLocked) category["PeriodStatus"] = Locked;
        return new { PeriodCategory = category };
    }

    private void CheckCodes(JsonObject[] months)
    {
        for (int i = 0; i < months.Length; ++i)
            if (months[i]["PeriodCode"]?.ToString() != $"{Code}-{i + 1:00}")
                throw new InvalidOperationException($"实际月份编码与 {Code}-{i + 1:00} 不一致，未写入年度设置。");
    }

    private async Task LockAndVerify(int categoryId, JsonObject[] months)
    {
        if (months.Any(r => r["PeriodStatus"]!.ToString() is not ("ltUnlocked" or Locked)))
            throw new InvalidOperationException("发现结算中或其他非预期状态，已停止，请在 SAP 中核查。");

        foreach (var row in months.Where(r => r["PeriodStatus"]!.ToString() != Locked))
        {
            // 保留 SAP 生成的日期、名称、期间标识，排除只读字段和旧版状态开关。
            var update = new JsonObject { ["AbsoluteEntry"] = Id(row), ["PeriodStatus"] = Locked };
            foreach (var key in new[] { "PeriodCode", "PeriodName", "PostingDateFrom", "PostingDateTo",
                         "ValueDateFrom", "ValueDateTo", "TaxDateFrom", "TaxDateTo", "PeriodIndicator" })
                if (row[key] is JsonNode value) update[key] = value.DeepClone();
            try { await sap.Invoke("UpdateFinancePeriod", new { FinancePeriod = update }); }
            catch (Exception error)
            {
                report($"#{Id(row)} 锁定未确认，继续处理其他月份。{error.Message}");
            }
        }

        var after = ValidateMonths(await Months(categoryId));
        Progress = new("verifying", categoryId, after.Count(r => r["PeriodStatus"]!.ToString() == Locked));
        Show(after);
        if (!after.Select(Id).SequenceEqual(months.Select(Id)) ||
            after.Any(r => r["PeriodStatus"]!.ToString() != Locked))
            throw new InvalidOperationException("回读未通过，可能还有月份未锁定。请检查上方结果后重试。");
        CheckCodes(after);
        if (File.Exists(pending)) File.Delete(pending);
        report($"{Year} 全年已核实，12 / 12 个自然月均已锁定。");
    }

    internal async Task<PeriodResult> Run(bool apply, Func<string, bool> confirm)
    {
        var api = await sap.ReadSchema();
        report($"已核对 SAP 接口。年度编码字段为 {api.CategoryField}。");
        var keys = Rows(await sap.Invoke("GetPeriods", api.GetPeriodsByPost ? new { } : null),
            "PeriodCategoryParamsCollection").Select(Id).ToArray();
        if (keys.Length == 0 || keys.Distinct().Count() != keys.Length)
            throw new InvalidOperationException("账套未返回有效的年度列表，无法确认是否重复。");

        report($"正在检查 {keys.Length} 个年度及其过账日期…");
        int? existing = null;
        foreach (int key in keys)
        {
            var category = await sap.Invoke("GetPeriod", new { PeriodCategoryParams = new { AbsoluteEntry = key } });
            string? code = category?[api.CategoryField]?.ToString();
            if (category == null || string.IsNullOrWhiteSpace(code))
                throw new InvalidOperationException($"无法读取年度 #{key} 的编码，已停止。");

            bool overlaps;
            if (category["FromPostingDate"] != null && category["ToPostingDate"] != null)
            {
                var from = Date(category, "FromPostingDate");
                var to = Date(category, "ToPostingDate");
                if (from > to) throw new InvalidOperationException($"年度 #{key} 日期异常。");
                overlaps = from < First.AddYears(1) && to >= First;
            }
            else
            {
                var periods = await Months(key);
                if (periods.Length == 0) throw new InvalidOperationException($"无法确认年度 #{key} 的日期范围。");
                overlaps = periods.Any(p => Date(p, "PostingDateFrom") < First.AddYears(1) && Date(p, "PostingDateTo") >= First);
            }

            if (!overlaps && code != Code) continue;
            if (!overlaps || code != Code || existing != null || category["SubPeriodType"]?.ToString() != "spt_Months"
                || category["NumberOfPeriods"]?.ToString() != "12")
                throw new InvalidOperationException($"年度 #{key} 与 {Year} 的编码、日期或月度设置冲突，未写入。");
            existing = key;
        }

        int id;
        JsonObject[] months;
        if (existing is int current)
        {
            id = current;
            months = ValidateMonths(await Months(id));
            Progress = new("existing", id, months.Count(r => r["PeriodStatus"]!.ToString() == Locked));
            Show(months);
            if (Progress.LockedMonths == 12)
            {
                CheckCodes(months);
                if (apply && File.Exists(pending) && File.ReadAllText(pending) == id.ToString(CultureInfo.InvariantCulture))
                    File.Delete(pending);
                report($"{Year} 已存在，12 / 12 个自然月均已锁定，无需写入。");
                return Progress;
            }
            bool canResume = File.Exists(pending) && File.ReadAllText(pending) == id.ToString(CultureInfo.InvariantCulture);
            Progress = Progress with { Status = canResume ? "pending" : "blocked" };
            if (!apply) { report(canResume ? "上次创建未完成，可继续锁定。" : "已有未锁定的月份，不能接管原有账期。"); return Progress; }
            if (!canResume)
                throw new InvalidOperationException("该年度已存在，未发现本机未完成的创建记录，不修改原有账期。");
            if (!confirm($"继续锁定上次创建的 {Year} 年度（#{id}）中尚未锁定的月份？"))
                return Progress = Progress with { Status = "cancelled" };
        }
        else
        {
            report($"未发现与 {Year} 重叠的账期。");
            if (File.Exists(pending)) throw new InvalidOperationException("存在未完成的创建记录，请先核对 SAP，防止重复创建。");
            if (!apply) { report("只读检查完成，未写入。"); return Progress = new("planned", null, 0); }
            if (!confirm($"确认在 {sap.Target.CompanyDB} 创建 {Year} 年的 12 个自然月账期并锁定？"))
                return Progress = new("cancelled", null, 0);

            Directory.CreateDirectory(Path.GetDirectoryName(pending)!);
            report("正在创建年度。若连接中断，请先只读核对，切勿重复提交。");
            Progress = new("submitting", null, 0);
            var created = await sap.Invoke("CreatePeriod", CreateBody(api));
            id = Id(created?["PeriodCategoryParams"] ?? created);
            if (keys.Contains(id)) throw new InvalidOperationException("SAP 返回了已有年度的编号，未修改。");
            Progress = new("locking", id, 0);
            report($"SAP 已返回新年度 #{id}，正在检查并锁定各月。");
            try { File.WriteAllText(pending, id.ToString(CultureInfo.InvariantCulture)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                report("无法保存恢复记录，继续尝试锁定。若未完成请在 SAP 中核查。");
            }
            months = ValidateMonths(await Months(id));
        }

        await LockAndVerify(id, months);
        return Progress = new(existing == null ? "created" : "resumed", id, 12);
    }
}
