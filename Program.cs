using Microsoft.Extensions.Hosting;

namespace MyWebApi;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--api"])
        {
            AnnualApi.Build().RunAsync().GetAwaiter().GetResult();
            return 0;
        }
        if (args.Length != 0) return 2;
        ApplicationConfiguration.Initialize();
        using var mutex = new Mutex(true, @"Local\MyWebApi.AnnualPeriods", out bool first);
        if (!first)
        {
            MessageBox.Show("开账期窗口已打开，请切换到原窗口。", "SAP Business One");
            return 0;
        }

        var api = AnnualApi.Build();
        bool listening = false;
        try
        {
            try { api.StartAsync().GetAwaiter().GetResult(); listening = true; }
            catch (IOException) { /* 窗口仍可直接使用同一个业务流程。 */ }
            Application.Run(new PeriodWindow(listening));
        }
        finally
        {
            if (listening) api.StopAsync().GetAwaiter().GetResult();
            api.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        return 0;
    }
}

internal sealed class PeriodWindow : Form
{
    private readonly ComboBox company = new() { DropDownStyle = ComboBoxStyle.DropDown, MaxLength = 128 };
    private readonly NumericUpDown year = new() { Minimum = 1001, Maximum = 9998, Value = DateTime.Today.Year + 1 };
    private readonly TextBox user = new() { PlaceholderText = "当前账套的 SAP 用户名" };
    private readonly TextBox password = new() { PlaceholderText = "SAP 密码", UseSystemPasswordChar = true };
    private readonly CheckBox remember = new() { Text = "登录成功后加密保存此账套凭据" };
    private readonly CheckBox pin = new() { Text = "已核对服务器证书，允许本次使用上述指纹" };
    private readonly Button load = new() { Text = "载入此账套凭据" };
    private readonly Button forget = new() { Text = "清除此账套凭据" };
    private readonly Button check = new() { Text = "登录并只读检查" };
    private readonly Button create = new() { Text = "创建并锁定账期…" };
    private readonly TextBox output = new()
    {
        ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, TabStop = false,
        BackColor = Color.FromArgb(245, 248, 252), BorderStyle = BorderStyle.FixedSingle
    };
    private bool busy;
    private string? log;

    internal PeriodWindow(bool listening)
    {
        Text = "SAP Business One   ·   年度账期与 CH_FA1002_PROID";
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        ClientSize = new Size(700, 660);
        BackColor = Color.White;
        ForeColor = Color.FromArgb(32, 50, 72);
        MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedSingle;

        void Add(Control control, int x, int y, int width, int height = 28)
        {
            control.SetBounds(x, y, width, height);
            Controls.Add(control);
        }

        Add(new Label { Text = "账套数据库名   ·   可输入或选择", Font = new Font(Font, FontStyle.Bold) }, 24, 18, 440);
        Add(new Label { Text = "目标年度", Font = new Font(Font, FontStyle.Bold) }, 492, 18, 180);
        Add(company, 24, 50, 448);
        Add(year, 492, 50, 184);
        Add(user, 24, 96, 316);
        Add(password, 360, 96, 316);
        Add(remember, 24, 136, 310, 35);
        Add(load, 345, 136, 158, 35);
        Add(forget, 517, 136, 159, 35);

        Add(new Label { Text = SapServer.Root + "Login" }, 24, 188, 652);
        Add(new Label { ForeColor = Color.FromArgb(156, 72, 5),
            Text = SapServer.CertificateNotice }, 24, 217, 652);
        Add(new Label { Font = new Font("Consolas", 10.5f), Text = SapServer.Pin }, 24, 247, 652);
        Add(pin, 24, 271, 652, 32);
        pin.Visible = !string.IsNullOrEmpty(SapServer.Pin);
        Add(check, 24, 317, 246, 42);
        Add(create, 284, 317, 392, 42);
        create.FlatStyle = FlatStyle.Flat;
        create.BackColor = Color.FromArgb(0, 94, 165);
        create.ForeColor = Color.White;
        Add(output, 24, 377, 652, 215);
        Add(new Label { Text = listening ? $"本机接口   POST  {AnnualApi.Address}" :
            $"本窗口未启动接口，请核对本机端口 {AnnualApi.Port} 是否已占用。", AutoEllipsis = true }, 24, 610, 652);
        AcceptButton = check;
        check.Click += async (_, _) => await Execute(false);
        create.Click += async (_, _) => await Execute(true);
        company.TextChanged += (_, _) =>
        {
            user.Clear();
            password.Clear();
            remember.Checked = false;
            output.Clear();
            Report("已切换账套，请输入当前账套的用户名、密码，或载入该账套已保存的凭据。");
        };
        year.ValueChanged += (_, _) => output.Clear();
        load.Click += (_, _) =>
        {
            try
            {
                var saved = Credentials.Load(Target()) ?? throw new InvalidOperationException("本机没有该账套的凭据。");
                user.Text = saved.UserName;
                password.Text = saved.Password;
                remember.Checked = true;
                Report("已载入当前账套的 SAP 凭据。");
            }
            catch (Exception e) { Report(e.Message); }
        };
        forget.Click += (_, _) =>
        {
            try
            {
                Credentials.Forget(Target());
                user.Clear();
                password.Clear();
                remember.Checked = false;
                Report("已清除此账套的本机凭据。");
            }
            catch (Exception e) { Report(e.Message); }
        };
        FormClosing += (_, e) => { if (busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
        if (Directory.Exists(AnnualTarget.BaseFolder))
            foreach (var folder in Directory.EnumerateDirectories(AnnualTarget.BaseFolder))
                if (File.Exists(Path.Combine(folder, "login.dpapi"))) company.Items.Add(Path.GetFileName(folder));
        Report("先创建并锁定全年 12 个月，再复制上一年的 CH_FA1002_PROID，所有 Y/N 开关均设为 Y。");
        Report("如果账套没有 CH_FA1002_PROID，会询问是否仅同步 OFPR，默认选择“否”。");
        Report("输入账套数据库名后可先只读检查。切换账套会清空当前输入的用户名和密码。");
    }

    private AnnualTarget Target() => new(company.Text.Trim(), (int)year.Value);

    private void Report(string message)
    {
        output.AppendText(message + Environment.NewLine);
        if (log == null) return;
        try { File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}"); }
        catch (Exception) { log = null; output.AppendText("无法记录日志。\r\n"); }
    }

    private bool Confirm(string message) =>
        MessageBox.Show(this, message, "确认年度操作", MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private async Task Execute(bool apply)
    {
        if (busy) return;
        busy = true;
        output.Clear();
        foreach (Control c in Controls) if (c != output) c.Enabled = false;
        try
        {
            var target = Target();
            var logs = Path.Combine(AppContext.BaseDirectory, "runs");
            Directory.CreateDirectory(logs);
            log = Path.Combine(logs, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}.log");
            Report($"{target.CompanyDB}  ·  {target.Year}  ·  {(apply ? "创建前检查" : "只读检查")}");
            var account = new Credentials { UserName = user.Text.Trim(), Password = password.Text };
            await using var sap = new ServiceLayer(target, pin.Checked);
            var result = await AnnualOpening.Run(sap, account, !apply, Report, Confirm, () =>
            {
                if (!remember.Checked) return;
                account.Save(target);
                if (!company.Items.Contains(target.CompanyDB)) company.Items.Add(target.CompanyDB);
            }, confirmOfprOnly: Confirm);
            Report(result.Message);
            if (!result.Success && apply && result.Stage != "cancelled")
                Report($"停止阶段为 {result.Stage}。如已提交写入，请先按此账套和年度只读核查。");
        }
        catch (Exception e) { Report("未完成。" + e.Message); }
        finally
        {
            log = null;
            busy = false;
            foreach (Control c in Controls) c.Enabled = true;
        }
    }
}
