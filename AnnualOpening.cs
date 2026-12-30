using System.Collections.Concurrent;
using System.Security.Authentication;
using System.Text.Json.Serialization;

namespace MyWebApi;

internal sealed record AnnualResult(string CompanyDB, int Year, bool DryRun, string Stage,
    PeriodResult Periods, ProidResult Proid, string Message, [property: JsonIgnore] int HttpStatus)
{
    public bool Success => HttpStatus == 200;
}

internal static class AnnualOpening
{
    // 同一账套串行保护，避免重叠的年度请求同时读取上一年的未完成记录。
    private static readonly ConcurrentDictionary<string, byte> Active = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<AnnualResult> Run(ServiceLayer sap, Credentials account, bool dryRun,
        Action<string> report, Func<string, bool> confirm, Action? onLogin = null, string? stateFolder = null,
        Func<string, bool>? confirmOfprOnly = null)
    {
        var target = sap.Target;
        var periods = new PostingPeriods(sap, report, stateFolder);
        var proid = new Proid(sap, report);
        ProidResult? missingProid = null;
        string stage = "login";
        AnnualResult Result(int status, string message) =>
            new(target.CompanyDB, target.Year, dryRun, stage, periods.Progress, missingProid ?? proid.Progress, message, status);

        if (string.IsNullOrWhiteSpace(account.UserName) || string.IsNullOrEmpty(account.Password))
            return Result(400, "请提供当前账套的 SAP 用户名和密码。");
        if (!Active.TryAdd(target.CompanyDB, 0))
            return Result(409, "该账套已有任务在运行，请稍后再试。");

        bool approved = false;
        bool ConfirmOnce(string action)
        {
            if (approved) return true;
            if (missingProid != null)
                return approved = confirmOfprOnly?.Invoke(
                    $"账套  {target.CompanyDB}\n目标年度  {target.Code}\n\n" +
                    "当前账套未提供 CH_FA1002_PROID。是否继续仅同步 OFPR？\n\n" +
                    "选择“是”将创建或补锁月度账期，核实 12 个月均已锁定，跳过自定义年度设置。\n" +
                    "分步锁定期间可能暂时允许过账。选择“否”将取消本次操作，不写入。") == true;
            return approved = confirm(
                $"账套  {target.CompanyDB}\n目标年度  {target.Code}　模板年度  {target.Previous}\n\n" +
                "创建并锁定 12 个自然月，回读通过后新增 CH_FA1002_PROID，所有 Y/N 开关设为 Y。\n" +
                "已完成的步骤将跳过。分步锁定期间可能暂时允许过账。\n\n确认执行？");
        }

        try
        {
            await sap.Login(account);
            onLogin?.Invoke();
            report($"已登录 {target.CompanyDB}。正在检查账套的接口定义。");
            stage = "metadata";
            var schema = await sap.ReadSchema();
            if (schema.HasProid)
            {
                stage = "template";
                await proid.Run(false, ConfirmOnce);
            }
            else
            {
                missingProid = new("missing", null, 0, 0);
                report("当前账套未提供 CH_FA1002_PROID，正在核查 SAP 原生账期（OFPR）。");
            }

            stage = "periods";
            var first = await periods.Run(!dryRun, ConfirmOnce);
            if (first.Status == "blocked")
                return Result(409, "存在非本机创建的未锁定账期，未写入。");
            if (first.Status == "cancelled")
            {
                if (missingProid != null && confirmOfprOnly == null)
                {
                    stage = "confirmationRequired";
                    return Result(409, "当前账套未提供 CH_FA1002_PROID，未写入。确认仅同步 OFPR 时请传 AllowOfprOnly=true。");
                }
                stage = "cancelled";
                return Result(409, "已取消，未写入。");
            }
            if (dryRun)
            {
                stage = "preview";
                return Result(200, missingProid == null ? "只读检查完成，未写入。" :
                    "当前账套未提供 CH_FA1002_PROID，已只读检查 OFPR，未写入。");
            }

            if (first.LockedMonths != 12 || first.Status is not ("created" or "resumed" or "existing"))
                return Result(409, "未确认 12 个月全部锁定，未提交年度设置。");

            if (missingProid != null)
            {
                missingProid = missingProid with { Status = "skipped" };
                stage = "complete";
                return Result(200, $"{target.Code} 年 OFPR 的 12 个月已锁定，当前账套未提供 CH_FA1002_PROID，已跳过。");
            }

            stage = "proid";
            // 锁定期间模板或目标都可能被其他 SAP 用户改动，提交前重新读取。
            var second = await proid.Run(true, ConfirmOnce);
            if (second.Status == "cancelled") return Result(409, "已取消，未新增年度设置。");
            stage = "complete";
            return Result(200, $"{target.Code} 年 12 个月已锁定，CH_FA1002_PROID 已核对。");
        }
        catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException)
        {
            return Result(502, "SAP 证书验证失败，请核对服务器和证书指纹。");
        }
        catch (HttpRequestException) { return Result(502, "SAP 连接失败。若已提交写入，请先只读检查。"); }
        catch (TaskCanceledException) { return Result(504, "SAP 请求超时，请先只读检查实际结果。"); }
        catch (InvalidOperationException ex)
        {
            return Result(stage == "login" ? 401 : 409, ex.Message);
        }
        catch (Exception) { return Result(500, "执行未完成，请核对 SAP 返回格式和本地状态文件后只读检查。"); }
        finally { Active.TryRemove(target.CompanyDB, out _); }
    }
}
