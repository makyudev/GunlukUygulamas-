using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Supabase.Postgrest;
using GunlukUygulamasi.Models;

namespace GunlukUygulamasi.Services;

public static partial class CrashReportService
{
    private const int MaxErrorMessageLength = 1000;
    private const int MaxStackTraceLength = 8000;
    private static readonly TimeSpan ReportTimeout = TimeSpan.FromSeconds(3);
    private static readonly object ClientLock = new();
    private static readonly object LogLock = new();
    private static AuthService? _authService;
    private static Supabase.Client? _fallbackClient;

    internal static void RegisterAuthService(AuthService authService)
    {
        lock (ClientLock)
        {
            _authService = authService;
        }
    }

    public static void WriteLocalLog(Exception ex, string source)
    {
        try
        {
            if (ex is null)
            {
                return;
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                localAppData = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AppData",
                    "Local");
            }

            var logDirectory = Path.Combine(localAppData, "GunlukUygulamasi");
            Directory.CreateDirectory(logDirectory);
            var appVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
            var normalizedSource = string.IsNullOrWhiteSpace(source) ? "Unknown" : source.Trim();
            var logEntry = $"[{DateTimeOffset.Now:O}] Source: {normalizedSource}; " +
                           $"Version: {appVersion}{Environment.NewLine}" +
                           $"{ex}{Environment.NewLine}{Environment.NewLine}";

            lock (LogLock)
            {
                File.AppendAllText(Path.Combine(logDirectory, "crash.log"), logEntry);
            }
        }
        catch (Exception logException)
        {
            System.Diagnostics.Trace.TraceError(
                "Crash günlüğüne yazılamadı: {0}",
                logException.Message);
        }
    }

    public static async Task ReportCrashAsync(Exception ex, string source)
    {
        try
        {
            if (ex is null)
            {
                return;
            }

            WriteLocalLog(ex, source);
            var (client, userId) = GetClientAndUserId();
            var appVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
            var osInfo = Environment.OSVersion.ToString();
            var normalizedSource = string.IsNullOrWhiteSpace(source) ? "Unknown" : source.Trim();
            var errorMessage = Truncate(SanitizeSensitiveText(ex.Message), MaxErrorMessageLength);
            var stackTrace = Truncate(SanitizeSensitiveText(ex.ToString()), MaxStackTraceLength);

            var payload = new CrashLogModel
            {
                UserId = userId,
                AppVersion = appVersion,
                OsInfo = osInfo,
                Source = normalizedSource,
                ErrorMessage = errorMessage,
                StackTrace = stackTrace
            };

            using var timeoutCts = new CancellationTokenSource(ReportTimeout);
            await client.From<CrashLogModel>()
                .Insert(
                    payload,
                    new QueryOptions { Returning = QueryOptions.ReturnType.Minimal },
                    timeoutCts.Token)
                .WaitAsync(ReportTimeout)
                .ConfigureAwait(false);
        }
        catch (Exception reportException)
        {
            System.Diagnostics.Trace.TraceError(
                "Crash raporu Supabase'e gönderilemedi: {0}",
                reportException.Message);
        }
    }

    private static (Supabase.Client Client, Guid? UserId) GetClientAndUserId()
    {
        AuthService? authService;
        lock (ClientLock)
        {
            authService = _authService;
        }

        if (authService is not null)
        {
            var context = authService.GetCrashReportContext();
            if (context.Client is not null)
            {
                return (context.Client, context.UserId);
            }
        }

        lock (ClientLock)
        {
            _fallbackClient ??= new Supabase.Client(
                AuthService.SupabaseUrl,
                AuthService.SupabaseKey,
                new Supabase.SupabaseOptions
                {
                    AutoConnectRealtime = false
                });
            return (_fallbackClient, null);
        }
    }

    private static string SanitizeSensitiveText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return EmailRegex().Replace(value, "[redacted-email]");
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }

    [GeneratedRegex(@"[a-zA-Z0-9._%+\-]+@[a-zA-Z0-9.\-]+\.[a-zA-Z]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();
}
