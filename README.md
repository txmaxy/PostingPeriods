# SAP Business One 年度开账接口

默认先创建 12 个自然月账期并锁定，回读全部通过后，再按同一账套的上一年模板创建 `CH_FA1002_PROID`。没有此对象的站点可以确认仅同步 SAP 原生账期（OFPR）。所有操作通过 SAP Service Layer 完成，桌面窗口和 HTTP 接口共用 [AnnualOpening.cs](AnnualOpening.cs)。

## 首次使用

示例配置可用于编译和模拟测试。连接真实 SAP 时，先在项目根目录复制一份本机配置。

```powershell
if (-not (Test-Path -LiteralPath .\SapServer.local.cs)) {
    Copy-Item -LiteralPath .\SapServer.example.cs -Destination .\SapServer.local.cs
}
```

在 `SapServer.local.cs` 里把 `Root` 设置为实际 Service Layer 的 HTTPS 地址，保留末尾的 `/b1s/v1/`。默认使用系统证书验证，`Pin` 留空。若需使用已核实的指定证书指纹，可填写该证书的 SHA-256 十六进制值并更新窗口说明。修改后重新编译。账号密码在登录窗口或请求中提供。

本机配置、实测报告、日志、凭据和编译产物已排除在版本库之外。不要将实际配置写进示例文件。

## 启动与切换账套

- 双击 [Start.cmd](Start.cmd) 编译并打开窗口，或启动已有的 `bin\Release\net8.0-windows\MyWebApi.exe`。窗口底部显示本机接口地址及启动状态，关闭窗口也会停止本窗口启动的服务。
- 账套框可直接输入 SAP 的 **CompanyDB 数据库名**，也可从本机已保存凭据的账套中选择。年份默认为本机当前年份的下一年，可修改。
- 每次切换账套都会清空用户名、密码和上一次结果。输入该账套的 SAP 用户名和密码，或主动点击“载入此账套凭据”。选择保存后，登录成功才会用 Windows DPAPI 加密写入 `%LOCALAPPDATA%\MyWebApi\<CompanyDB>\login.dpapi`。同一个 Windows 用户可以解密。清除凭据只影响当前账套。
- “登录并只读检查”只预览，不弹出写入确认。“创建并锁定账期…”仅在需要写入时弹出一次确认。已完成的步骤会跳过。
- 如果当前账套的 SAP 接口列表不含 `CHFA1002PROID`，窗口会显示账套、目标年度并询问“是否继续仅同步 OFPR？”。默认选“否”，取消后不写入。选择“是”才会创建或补锁月度账期并核实 12 个月的锁定状态，不请求自定义对象。选择只对本次操作有效。
- 窗口和 API 使用同一个 Service Layer 地址。配置了指纹时，窗口需勾选确认才会启用该例外，API 会核对配置中的指纹。不会修改 Windows 信任设置。

只运行接口时，在项目目录执行下列命令。与窗口方式二选一，默认使用同一端口。运行依赖 Windows、.NET 8 Desktop Runtime 和 ASP.NET Core 8 Runtime。编译使用兼容 .NET SDK。

```powershell
dotnet build .\MyWebApi.csproj -c Release --source . -p:NuGetAudit=false
dotnet .\bin\Release\net8.0-windows\MyWebApi.dll --api
```

## 一个 POST 接口

`POST http://127.0.0.1:5188/api/annual-periods`，请求头为 `Content-Type: application/json`。仅监听本机回环地址，供本机程序或 Postman 等客户端调用。没有开放外网或局域网访问。请求体每次都必须提供当前账套的账号密码，接口不会调用桌面已保存的凭据。请勿通过 URL 传密码。请求不接受查询参数、浏览器 Origin 和未定义的 JSON 字段。

以下示例为只读预览。**将 DryRun 设为 false 或省略该字段会请求真实写入，HTTP 模式没有二次弹窗。**

```json
{
  "CompanyDB": "DEMO_TEST",
  "Year": 2028,
  "UserName": "<当前账套 SAP 用户名>",
  "Password": "<当前账套 SAP 密码>",
  "DryRun": true,
  "AllowOfprOnly": false
}
```

`CompanyDB` 和 `Year` 决定整个流程的账套、过账日期、期间编码、模板年份和补锁文件。每次请求独立登录和注销 SAP，不共用 Cookie。接口不接受外部传入的服务器地址。

### 未部署 CH_FA1002_PROID 的站点

| 调用方式 | 处理方式 |
|---|---|
| `DryRun=true` | 只读预览 OFPR，`proid.status=missing` |
| 需要写入且未传 `AllowOfprOnly` 或设为 `false` | HTTP 409，`stage=confirmationRequired`，未写入。调用方应向用户显示账套和年度，询问是否仅同步 OFPR |
| 用户确认后原请求改为 `DryRun=false`、`AllowOfprOnly=true` | 重新检查当前账套，创建或补锁并回读，成功后 `proid.status=skipped` |
| 原生账期已经完整且锁定 | 无需再次写入或确认，直接返回核对结果 |

`AllowOfprOnly` 仅在 SAP 元数据确认没有该对象时有效。已部署的站点始终按两步执行。上一年模板缺失、权限不足、接口请求出错、实体列表不可用或对象定义冲突均会停止，不能用这个参数绕过。

### 只读返回示例

```json
{
  "companyDB": "DEMO_TEST",
  "year": 2027,
  "dryRun": true,
  "stage": "preview",
  "periods": { "status": "existing", "categoryId": 6, "lockedMonths": 12 },
  "proid": { "status": "existing", "docEntry": 6, "rows": 12, "verifiedFlags": 96 },
  "message": "只读检查完成，未写入。",
  "success": true
}
```

- `stage` 标识当前阶段。只读成功为 `preview`，写入并回读确认成功为 `complete`。失败时查看 `login`、`metadata`、`template`、`periods` 或 `proid` 和对应的 `message`。
- `planned` 表示待创建，`existing` 表示已存在，`created` 表示本次已创建，`pending` 表示有待补锁的月份，`resumed` 表示补锁成功，`blocked` 表示已有未锁定账期且无法确认由本工具创建。只读预览的数量字段表示已核实的数据。
- HTTP 400 对应输入不合规，401 对应 SAP 登录失败，409 对应当前账套正忙、数据冲突或 SAP 业务校验失败，502 和 504 对应连接或超时错误。收到部分完成或连接中断的结果时，先用同一账套和年度只读检查。

## 业务规则与恢复

1. 登录后先读取该账套的 `$metadata`，仅在本次会话中复用。若提供自定义对象，则只读检查上一年模板和目标年度。模板缺失、日期或明细不完整、开关格式异常、目标记录与规则冲突时停止，不覆盖原记录。
2. [PostingPeriods.cs](PostingPeriods.cs) 根据当前 SAP 的 `$metadata` 检查接口定义和已有年度。按自然月创建，除指定的年份、月度拆分和锁定外使用 SAP 默认设置。核对 12 个期间的编号、起止日期、期间编码和 `ltLocked` 状态。
3. [Proid.cs](Proid.cs) 通过 `CHFA1002PROID` 服务重新读取模板并确认无冲突。表头 `Code` 和 `Name` 为目标年份。按行号复制 `CH_FA1002_PROID_1Collection` 中的业务字段，`U_PridCod` 为目标年 01–12 月，所有原值为 `Y` 或 `N` 的开关都设为 `Y`，其他业务值保留，系统字段交由 SAP 生成。创建后回读核对目标记录及上一年模板。
4. 同一进程内同一账套的并发请求会被拒绝。SAP 调用由多次请求组成，没有跨步骤的整体回滚。若需要分步锁定，创建到锁定之间可能短暂允许过账。若第 2 步失败，不提交第 3 步。若只剩年度设置未创建，重试时会复核已锁定月份后补做年度设置。
5. 收到新年度编号后，程序在账套目录保存 `<Year>.pending`。只有本机恢复记录与年度编号匹配时才补锁此前未完成的月份。若创建响应丢失，程序不会自动重发或修改来源不明的已有未锁定月份。请先在 SAP 中核对。窗口日志位于程序目录下 `runs\`。

## 验证

在项目目录运行模拟测试。使用临时的本机 HTTP 端口和模拟 SAP 服务，没有真实 SAP 写入。

```powershell
dotnet build .\tests\MyWebApi.Tests.csproj -c Release --source . -p:NuGetAudit=false
.\tests\bin\Release\net8.0-windows\MyWebApi.Tests.exe
```

以下为可选的真实只读核验。该测试程序使用指定账套已保存的凭据，启动临时本机接口并强制 `DryRun=true`。

```powershell
.\tests\bin\Release\net8.0-windows\MyWebApi.Tests.exe --live-check DEMO_TEST 2027
.\tests\bin\Release\net8.0-windows\MyWebApi.Tests.exe --live-check DEMO_TEST 2028
```

请将 `DEMO_TEST` 和年份换成你要检查的账套与年度。
