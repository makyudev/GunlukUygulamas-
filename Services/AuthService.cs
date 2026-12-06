using System.Net;
using System.Net.Http;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using GunlukUygulamasi.Models;
using Supabase.Gotrue;
using Supabase.Gotrue.Exceptions;
using Supabase.Gotrue.Interfaces;

namespace GunlukUygulamasi.Services;

public sealed class AuthService
{
    private const string ProjectUrl = "https://uhkyzbmflehbqmwhrtqh.supabase.co";
    private const string PublishableKey = "sb_publishable_NrvYcTMLsARsuR4v_wGdJQ_7AF0HTgU";
    private const string LegacyAnonKey = "";
    internal static string SupabaseUrl => ProjectUrl;
    internal static string SupabaseKey => string.IsNullOrWhiteSpace(LegacyAnonKey) ? PublishableKey : LegacyAnonKey;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("GunlukUygulamasi.SupabaseSession.v1");
    private readonly DiaryStorageService _storage;
    private readonly Dispatcher _dispatcher;
    private Supabase.Client _client;
    private Task? _initializationTask;
    private readonly object _initializationLock = new();
    private readonly object _logLock = new();
    private AuthUser? _currentUser;

    public AuthService(DiaryStorageService storage)
    {
        _storage = storage;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _client = CreateClient();
        CrashReportService.RegisterAuthService(this);
    }

    internal string DataDirectory => _storage.DataDirectory;

    public event Action<AuthStateChangedEventArgs>? AuthStateChanged;

    internal (Supabase.Client? Client, Guid? UserId) GetCrashReportContext()
    {
        try
        {
            var authUser = _client.Auth.CurrentUser;
            Guid? userId = authUser?.Id is not null && Guid.TryParse(authUser.Id, out var parsedId)
                ? parsedId
                : null;
            return (_client, userId);
        }
        catch
        {
            return (null, null);
        }
    }

    internal async Task<(Supabase.Client Client, Guid UserId, string Username)> GetAuthenticatedContextAsync()
    {
        await EnsureInitializedAsync();
        var authUser = _client.Auth.CurrentUser;
        var userId = authUser?.Id;
        if (userId is null || !Guid.TryParse(userId.ToString(), out var parsedUserId))
        {
            throw new InvalidOperationException("Arkadaşlık özelliklerini kullanmak için giriş yapın.");
        }

        var username = GetUsername(authUser);
        if (string.IsNullOrWhiteSpace(username))
        {
            username = _storage.LoadSettings().SupabaseUsername;
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            username = authUser?.Email?.Split('@')[0];
        }

        return (_client, parsedUserId, string.IsNullOrWhiteSpace(username) ? "Kullanıcı" : username);
    }

    public async Task InitializeAsync()
    {
        try
        {
            await EnsureInitializedAsync();
        }
        catch (Exception exception)
        {
            await ReportFailureAsync(nameof(InitializeAsync), exception);
            throw;
        }
    }

    public async Task<AuthUser?> SignUpAsync(string email, string password, string username)
    {
        try
        {
            await EnsureInitializedAsync();
            var result = await _client.Auth.SignUpAsync(
                Supabase.Gotrue.Constants.SignUpType.Email, email, password, new SignUpOptions
                {
                    Data = new Dictionary<string, object> { ["username"] = username }
                });
            var session = result.Session;
            if (session?.AccessToken is null || session.RefreshToken is null)
            {
                return null;
            }

            SaveSession(session, username);
            _currentUser = new AuthUser(username, email);
            await RaiseAuthStateChangedAsync(_currentUser);
            return _currentUser;
        }
        catch (Exception exception)
        {
            await ReportFailureAsync(nameof(SignUpAsync), exception);
            throw;
        }
    }

    public async Task<AuthUser> SignInAsync(string email, string password)
    {
        try
        {
            await EnsureInitializedAsync();
            var session = await _client.Auth.SignIn(email, password);
            var username = GetUsername(session?.User) ?? email.Split('@')[0];
            SaveSession(session, username);
            _currentUser = new AuthUser(username, email);
            await RaiseAuthStateChangedAsync(_currentUser);
            return _currentUser;
        }
        catch (Exception exception)
        {
            await ReportFailureAsync(nameof(SignInAsync), exception);
            throw;
        }
    }

    public async Task SignOutAsync()
    {
        try
        {
            await EnsureInitializedAsync();
            await _client.Auth.SignOut();
            SaveSession(null, null);
            _currentUser = null;
            await RaiseAuthStateChangedAsync(null);
        }
        catch (Exception exception)
        {
            await ReportFailureAsync(nameof(SignOutAsync), exception);
            throw;
        }
    }

    public async Task<AuthUser?> GetCurrentSessionAsync()
    {
        try
        {
            await EnsureInitializedAsync();
            var settings = _storage.LoadSettings();
            if (string.IsNullOrWhiteSpace(settings.SupabaseSession))
            {
                _currentUser = null;
                return null;
            }

            var tokenBytes = ProtectedData.Unprotect(
                Convert.FromBase64String(settings.SupabaseSession), Entropy, DataProtectionScope.CurrentUser);
            try
            {
                var tokens = JsonSerializer.Deserialize<StoredTokens>(tokenBytes)
                    ?? throw new CryptographicException("Oturum bilgisi okunamadı.");
                var session = await _client.Auth.SetSession(tokens.AccessToken, tokens.RefreshToken);
                if (session is null)
                {
                    SaveSession(null, null);
                    _currentUser = null;
                    return null;
                }

                var username = GetUsername(session.User) ?? settings.SupabaseUsername
                    ?? session.User?.Email?.Split('@')[0] ?? "Kullanıcı";
                SaveSession(session, username);
                _currentUser = new AuthUser(username, session.User?.Email ?? string.Empty);
                await RaiseAuthStateChangedAsync(_currentUser);
                return _currentUser;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(tokenBytes);
            }
        }
        catch (Exception exception)
        {
            await ReportFailureAsync(nameof(GetCurrentSessionAsync), exception);
            throw;
        }
    }

    public static string GetTurkishError(Exception exception)
    {
        var exceptionText = GetExceptionMessages(exception);
        if (exception is GotrueException gotrueException)
        {
            exceptionText = $"{exceptionText} {gotrueException.ErrorCode} {gotrueException.Content}";
        }

        var message = exceptionText.ToLowerInvariant();
        if (IsApiKeyError(exception, message))
        {
            return "Supabase API anahtarı reddedildi. Proje ayarlarındaki publishable/anon anahtarını doğrulayın.";
        }

        if (message.Contains("invalid login credentials", StringComparison.Ordinal) ||
            message.Contains("invalid_credentials", StringComparison.Ordinal))
        {
            return "E-posta veya şifre hatalı.";
        }

        if (message.Contains("already registered", StringComparison.Ordinal) ||
            message.Contains("user_already_exists", StringComparison.Ordinal))
        {
            return "Bu e-posta adresi zaten kayıtlı.";
        }

        if (message.Contains("email not confirmed", StringComparison.Ordinal))
        {
            return "Giriş yapmadan önce e-posta adresinizi doğrulayın.";
        }

        if (message.Contains("password", StringComparison.Ordinal) &&
            (message.Contains("at least", StringComparison.Ordinal) ||
             message.Contains("should be", StringComparison.Ordinal)))
        {
            return "Şifre en az 6 karakter olmalıdır.";
        }

        if (exception is WebException or HttpRequestException ||
            message.Contains("network", StringComparison.Ordinal) ||
            message.Contains("connection", StringComparison.Ordinal) ||
            message.Contains("offline", StringComparison.Ordinal))
        {
            return "Supabase'e bağlanılamadı. İnternet bağlantınızı kontrol edip yeniden deneyin.";
        }

        return "İşlem tamamlanamadı. Bilgilerinizi kontrol edip yeniden deneyin.";
    }

    public static string GetDetailedError(Exception exception)
    {
        var details = GetExceptionMessages(exception);
        if (exception is GotrueException gotrueException)
        {
            var responseInfo = new List<string>();
            if (gotrueException.StatusCode != 0)
            {
                responseInfo.Add($"HTTP {gotrueException.StatusCode}");
            }

            if (!string.IsNullOrWhiteSpace(gotrueException.ErrorCode))
            {
                responseInfo.Add($"kod: {gotrueException.ErrorCode}");
            }

            if (!string.IsNullOrWhiteSpace(gotrueException.Content))
            {
                responseInfo.Add($"yanıt: {gotrueException.Content}");
            }

            if (responseInfo.Count > 0)
            {
                details = $"{details}{Environment.NewLine}Supabase: {string.Join(" | ", responseInfo)}";
            }
        }

        return $"{GetTurkishError(exception)}{Environment.NewLine}{Environment.NewLine}Ayrıntı: {details}";
    }

    private Supabase.Client CreateClient()
    {
        var apiKey = string.IsNullOrWhiteSpace(LegacyAnonKey) ? PublishableKey : LegacyAnonKey;
        return new Supabase.Client(ProjectUrl, apiKey, new Supabase.SupabaseOptions
        {
            AutoConnectRealtime = false,
            SessionHandler = new AuthSessionPersistence(this)
        });
    }

    private async Task ReportFailureAsync(string operation, Exception exception)
    {
        var detailedError = GetDetailedError(exception);
        var logPath = Path.Combine(_storage.DataDirectory, "auth_error.log");
        try
        {
            lock (_logLock)
            {
                Directory.CreateDirectory(_storage.DataDirectory);
                File.AppendAllText(logPath,
                    $"[{DateTimeOffset.Now:O}] {operation}{Environment.NewLine}{detailedError}{Environment.NewLine}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch (Exception logException) when (logException is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceError("Auth hata günlüğüne yazılamadı: {0}", logException);
        }

        await RaiseAuthStateChangedAsync(_currentUser, detailedError);
    }

    private async Task RaiseAuthStateChangedAsync(AuthUser? user, string? error = null)
    {
        var eventArgs = new AuthStateChangedEventArgs(user, error);
        if (_dispatcher.CheckAccess())
        {
            AuthStateChanged?.Invoke(eventArgs);
            return;
        }

        await _dispatcher.InvokeAsync(() => AuthStateChanged?.Invoke(eventArgs));
    }

    private static bool IsApiKeyError(Exception exception, string lowerCaseMessage)
    {
        if (exception is GotrueException { StatusCode: 401 or 403 } ||
            exception is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
        {
            return true;
        }

        return lowerCaseMessage.Contains("invalid api key", StringComparison.Ordinal) ||
               lowerCaseMessage.Contains("invalid_api_key", StringComparison.Ordinal) ||
               lowerCaseMessage.Contains("invalid apikey", StringComparison.Ordinal) ||
               lowerCaseMessage.Contains("api key not found", StringComparison.Ordinal);
    }

    private static string GetExceptionMessages(Exception exception)
    {
        var messages = new List<string>();
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (!string.IsNullOrWhiteSpace(current.Message) &&
                !messages.Contains(current.Message, StringComparer.Ordinal))
            {
                messages.Add(current.Message);
            }
        }

        return string.Join(Environment.NewLine, messages);
    }

    private async Task EnsureInitializedAsync()
    {
        Task initializationTask;
        lock (_initializationLock)
        {
            _initializationTask ??= _client.InitializeAsync();
            initializationTask = _initializationTask;
        }

        try
        {
            await initializationTask;
        }
        catch
        {
            lock (_initializationLock)
            {
                if (ReferenceEquals(_initializationTask, initializationTask))
                {
                    _initializationTask = null;
                }
            }

            throw;
        }
    }

    private void SaveSession(Session? session, string? username)
    {
        var settings = _storage.LoadSettings();
        if (session?.AccessToken is not null && session.RefreshToken is not null)
        {
            var tokenBytes = JsonSerializer.SerializeToUtf8Bytes(
                new StoredTokens(session.AccessToken, session.RefreshToken));
            try
            {
                settings.SupabaseSession = Convert.ToBase64String(
                    ProtectedData.Protect(tokenBytes, Entropy, DataProtectionScope.CurrentUser));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(tokenBytes);
            }

            settings.SupabaseUsername = username;
        }
        else
        {
            settings.SupabaseSession = null;
            settings.SupabaseUsername = null;
        }

        _storage.SaveSettings(settings);
    }

    private sealed class AuthSessionPersistence : IGotrueSessionPersistence<Session>
    {
        private readonly AuthService _authService;

        public AuthSessionPersistence(AuthService authService)
        {
            _authService = authService;
        }

        public void SaveSession(Session session)
        {
            var username = GetUsername(session.User) ?? _authService._storage.LoadSettings().SupabaseUsername;
            _authService.SaveSession(session, username);
        }

        public void DestroySession() => _authService.SaveSession(null, null);

        public Session? LoadSession() => null;
    }

    private static string? GetUsername(User? user)
    {
        if (user?.UserMetadata is null ||
            !user.UserMetadata.TryGetValue("username", out var value))
        {
            return null;
        }

        return value switch
        {
            string name when !string.IsNullOrWhiteSpace(name) => name,
            JsonElement element when element.ValueKind == JsonValueKind.String => element.GetString(),
            _ => null
        };
    }

    private sealed record StoredTokens(string AccessToken, string RefreshToken);
}

public sealed record AuthUser(string Username, string Email);
public sealed record AuthStateChangedEventArgs(AuthUser? User, string? Error);
