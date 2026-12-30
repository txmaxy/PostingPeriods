using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace MyWebApi;

internal sealed class AnnualTarget
{
    internal string CompanyDB { get; }
    internal int Year { get; }
    internal string Code => Year.ToString(System.Globalization.CultureInfo.InvariantCulture);
    internal string Previous => (Year - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
    internal string Folder => Path.Combine(BaseFolder, CompanyDB);
    internal static readonly string BaseFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyWebApi");

    internal AnnualTarget(string companyDB, int year)
    {
        // CompanyDB is both the login target and the local per-company directory.
        if (string.IsNullOrWhiteSpace(companyDB) || companyDB.Length > 128 ||
            companyDB != companyDB.Trim() || companyDB.EndsWith('.') ||
            companyDB.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            System.Text.RegularExpressions.Regex.IsMatch(companyDB, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new ArgumentException("请填写有效的 SAP 账套数据库名 CompanyDB。");
        if (year is < 1001 or > 9998)
            throw new ArgumentException("请填写有效的四位年份，上一年和下一年也必须是有效年份。");
        CompanyDB = companyDB;
        Year = year;
    }
}

internal static partial class SapServer
{
    // The exception is limited to this endpoint and its previously confirmed fingerprint.
    internal static bool ValidateCertificate(Uri? uri, X509Certificate2? cert, SslPolicyErrors errors, bool allowPin)
    {
        if (uri == null || cert == null || !Root.IsBaseOf(uri)) return false;
        if (errors == SslPolicyErrors.None) return true;
        return allowPin && cert.GetCertHashString(HashAlgorithmName.SHA256) == Pin;
    }
}

internal sealed class Credentials
{
    public required string UserName { get; init; }
    public required string Password { get; init; }

    private static string FileName(AnnualTarget target) => Path.Combine(target.Folder, "login.dpapi");

    internal static Credentials? Load(AnnualTarget target)
    {
        var path = FileName(target);
        if (!File.Exists(path)) return null;
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<Credentials>(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void Save(AnnualTarget target)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this);
        try
        {
            var encrypted = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(target.Folder);
            File.WriteAllBytes(FileName(target), encrypted);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static void Forget(AnnualTarget target)
    {
        var path = FileName(target);
        if (File.Exists(path)) File.Delete(path);
    }
}
