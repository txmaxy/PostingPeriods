namespace MyWebApi;

// 真实环境请复制为 SapServer.local.cs，再修改副本并重新编译。不要在这里填写用户名或密码。
internal static partial class SapServer
{
    internal static readonly Uri Root = new("https://sap.example.invalid:50000/b1s/v1/");
    internal const string Pin = "";
    internal const string CertificateNotice = "默认使用 Windows 系统证书验证。";
}
