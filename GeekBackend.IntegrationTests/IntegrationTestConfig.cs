using Npgsql;

namespace GeekBackend.IntegrationTests;

internal static class IntegrationTestConfig
{
    /// <summary>
    /// TEST_DATABASE_URL as an Npgsql connection string. CI sets it as a URL (postgresql://user:pass@host:port/db), which Npgsql does
    /// not read, so a URL is converted the way GeekRepository's Program.cs converts DATABASE_URL; a key=value string passes through.
    /// </summary>
    public static string? DatabaseUrl => ToConnectionString(Environment.GetEnvironmentVariable("TEST_DATABASE_URL"));

    public static bool IsDatabaseConfigured => !string.IsNullOrWhiteSpace(DatabaseUrl);

    internal static string? ToConnectionString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = raw.Trim().Trim('"', '\'');
        if (!value.Contains("://", StringComparison.Ordinal)) return value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("postgres" or "postgresql")) return value;

        var userInfo = uri.UserInfo.Split(':', 2);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 5432,
            Username = Uri.UnescapeDataString(userInfo[0]),
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty,
            Database = uri.AbsolutePath.Trim('/').Split('/', 2)[0],
        };
        var sslMode = System.Web.HttpUtility.ParseQueryString(uri.Query)["sslmode"];
        if (!string.IsNullOrWhiteSpace(sslMode) && Enum.TryParse<SslMode>(sslMode, true, out var mode)) builder.SslMode = mode;
        return builder.ConnectionString;
    }
}
