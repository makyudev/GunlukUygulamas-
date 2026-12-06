using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using GunlukUygulamasi.Models;
using Supabase.Postgrest;
using Supabase.Postgrest.Exceptions;
using static Supabase.Postgrest.Constants;

namespace GunlukUygulamasi.Services;

public sealed class FriendService
{
    private const int MaximumAvatarFileSize = 5 * 1024 * 1024;
    private const int MaximumAvatarDimension = 512;
    private static readonly HttpClient AvatarStorageClient = new()
    {
        Timeout = TimeSpan.FromSeconds(60)
    };
    private static readonly SemaphoreSlim AvatarUploadLogLock = new(1, 1);
    private readonly AuthService _authService;

    public FriendService(AuthService authService)
    {
        _authService = authService;
    }

    public async Task<ProfileModel?> GetCurrentProfileAsync()
    {
        try
        {
            var (client, userId, username) = await _authService.GetAuthenticatedContextAsync();
            var profile = await GetProfileByIdAsync(client, userId);
            if (profile is not null)
            {
                return profile;
            }

            const int maxAttempts = 32;
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                var friendCode = RandomNumberGenerator.GetInt32(0, 10_000)
                    .ToString("D4", CultureInfo.InvariantCulture);
                var existingCode = await client.From<ProfileModel>()
                    .Filter("friend_code", Operator.Equals, friendCode)
                    .Limit(1)
                    .Get();
                var existingPrefixedCode = await client.From<ProfileModel>()
                    .Filter("friend_code", Operator.Equals, $"#{friendCode}")
                    .Limit(1)
                    .Get();
                if (existingCode.Models.Count > 0 || existingPrefixedCode.Models.Count > 0)
                {
                    continue;
                }

                try
                {
                    await client.From<ProfileModel>().Insert(new ProfileModel
                    {
                        Id = userId,
                        Username = username,
                        FriendCode = friendCode,
                        CreatedAt = DateTimeOffset.UtcNow
                    });
                }
                catch (Exception exception) when (IsUniqueViolation(exception))
                {
                    profile = await GetProfileByIdAsync(client, userId);
                    if (profile is not null)
                    {
                        return profile;
                    }

                    if (attempt == maxAttempts - 1)
                    {
                        throw;
                    }

                    continue;
                }

                profile = await GetProfileByIdAsync(client, userId);
                return profile ?? throw new InvalidOperationException(
                    "Profil kaydı eklendi ancak tekrar okunamadı.");
            }

            throw new InvalidOperationException(
                "Benzersiz arkadaşlık kodu üretilemedi. profiles.friend_code sütunundaki benzersiz kısıtı kontrol edin.");
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Profil bilgileri alınamadı veya oluşturulamadı: {exception.Message}",
                exception);
        }
    }

    public async Task<ProfileModel> UploadProfileAvatarAsync(string imagePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);
        var fileInfo = new FileInfo(imagePath);
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException("Seçilen görsel bulunamadı.", imagePath);
        }

        if (fileInfo.Length is <= 0 or > MaximumAvatarFileSize)
        {
            throw new InvalidDataException("Profil resmi 5 MB boyut sınırını aşmamalıdır.");
        }

        var extension = Path.GetExtension(imagePath);
        if (!new[] { ".png", ".jpg", ".jpeg", ".webp" }
                .Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Profil resmi PNG, JPG veya WebP biçiminde olmalıdır.");
        }

        byte[] sourceBytes;
        try
        {
            sourceBytes = await File.ReadAllBytesAsync(imagePath);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new InvalidOperationException("Seçilen profil resmi okunamadı.", exception);
        }

        var avatarBytes = await Task.Run(() =>
            AvatarImageProcessor.NormalizeToPng(sourceBytes, MaximumAvatarDimension));

        var (client, userId, _) = await _authService.GetAuthenticatedContextAsync();
        var accessToken = client.Auth.CurrentSession?.AccessToken;
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException(
                "Oturum doğrulanamadı. Lütfen hesabınızdan çıkış yapıp yeniden giriş yapın.");
        }

        var objectPath = $"{userId:N}/{Guid.NewGuid():N}.png";
        await UploadAvatarObjectAsync(objectPath, avatarBytes, accessToken);

        var publicUrl = GetPublicAvatarUrl(objectPath);
        var avatarUrl = $"{publicUrl}?v={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        try
        {
            await client.From<ProfileModel>()
                .Filter("id", Operator.Equals, userId.ToString())
                .Set(profile => profile.AvatarUrl!, avatarUrl)
                .Update();

            return await GetProfileByIdAsync(client, userId)
                ?? throw new InvalidOperationException("Profil resmi güncellendi ancak profil tekrar okunamadı.");
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "Görsel yüklendi ancak profil kaydı güncellenemedi. profiles.avatar_url alanı için güncelleme izinlerini kontrol edip yeniden deneyin.",
                exception);
        }
    }

    private async Task UploadAvatarObjectAsync(
        string objectPath,
        byte[] avatarBytes,
        string accessToken)
    {
        var encodedPath = string.Join("/", objectPath.Split('/').Select(Uri.EscapeDataString));
        var requestUri = $"{AuthService.SupabaseUrl.TrimEnd('/')}/storage/v1/object/avatars/{encodedPath}";
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
        request.Headers.Add("apikey", AuthService.SupabaseKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new ByteArrayContent(avatarBytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");

        try
        {
            using var response = await AvatarStorageClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
            {
                var responseBody = await ReadResponseBodyForDiagnosticsAsync(response);
                await LogAvatarUploadFailureAsync(request, response, responseBody, null);
                var userResponseBody = responseBody.Length > 1200
                    ? $"{responseBody[..1200]} [yanıt ayrıntısı kısaltıldı]"
                    : responseBody;
                var responseDetails = string.IsNullOrWhiteSpace(responseBody)
                    ? "Supabase yanıt gövdesi boş."
                    : $"Supabase yanıtı: {userResponseBody}";
                throw new InvalidOperationException(
                    $"Profil resmi depolama alanına yüklenemedi (HTTP {(int)response.StatusCode}). {responseDetails}");
            }
        }
        catch (TaskCanceledException exception)
        {
            await LogAvatarUploadFailureAsync(request, null, string.Empty, exception);
            throw new InvalidOperationException(
                "Profil resmi yükleme isteği zaman aşımına uğradı. İnternet bağlantınızı kontrol edip yeniden deneyin.",
                exception);
        }
        catch (HttpRequestException exception)
        {
            await LogAvatarUploadFailureAsync(request, null, string.Empty, exception);
            throw new InvalidOperationException(
                "Supabase Storage'a bağlanılamadı. İnternet bağlantınızı ve 'avatars' bucket ayarlarını kontrol edin.",
                exception);
        }
    }

    private async Task LogAvatarUploadFailureAsync(
        HttpRequestMessage request,
        HttpResponseMessage? response,
        string responseBody,
        Exception? exception)
    {
        var upsert = request.Headers.TryGetValues("x-upsert", out var upsertValues)
            ? string.Join(",", upsertValues)
            : "(gönderilmedi)";
        var logEntry = JsonSerializer.Serialize(new
        {
            Timestamp = DateTimeOffset.UtcNow,
            Method = request.Method.Method,
            Url = request.RequestUri?.ToString(),
            RequestHeaders = new
            {
                Apikey = "[REDACTED]",
                Authorization = "Bearer [REDACTED]",
                ContentType = request.Content?.Headers.ContentType?.ToString(),
                XUpsert = upsert
            },
            StatusCode = response is null ? (int?)null : (int)response.StatusCode,
            ResponseBody = responseBody,
            Exception = exception?.ToString()
        }) + Environment.NewLine;
        var logPath = Path.Combine(_authService.DataDirectory, "avatar-upload.log");

        await AvatarUploadLogLock.WaitAsync();
        try
        {
            await File.AppendAllTextAsync(logPath, logEntry);
        }
        catch (Exception logException) when (
            logException is IOException or UnauthorizedAccessException)
        {
            Trace.TraceError("Profil resmi yükleme tanılama kaydı yazılamadı: {0}", logException);
        }
        finally
        {
            AvatarUploadLogLock.Release();
        }
    }

    private static async Task<string> ReadResponseBodyForDiagnosticsAsync(HttpResponseMessage response)
    {
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);
        var buffer = new char[8192];
        var count = await reader.ReadAsync(buffer.AsMemory());
        var body = new string(buffer, 0, count).Trim();
        return count == buffer.Length ? $"{body} [yanıt gövdesi kesildi]" : body;
    }

    private static string GetPublicAvatarUrl(string objectPath)
    {
        var encodedPath = string.Join("/", objectPath.Split('/').Select(Uri.EscapeDataString));
        return $"{AuthService.SupabaseUrl.TrimEnd('/')}/storage/v1/object/public/avatars/{encodedPath}";
    }

    public async Task<IReadOnlyList<ProfileModel>> SearchUsersAsync(string query)
    {
        try
        {
            var (client, userId, _) = await _authService.GetAuthenticatedContextAsync();
            var normalizedQuery = query.Trim();
            if (normalizedQuery.Length == 0)
            {
                return Array.Empty<ProfileModel>();
            }

            var results = new Dictionary<Guid, ProfileModel>();
            var usernameQuery = normalizedQuery.StartsWith('#')
                ? string.Empty
                : normalizedQuery;

            if (usernameQuery.Length > 0)
            {
                var nameMatches = await client.From<ProfileModel>()
                    .Filter("username", Operator.ILike, $"%{usernameQuery}%")
                    .Limit(20)
                    .Get();
                AddProfiles(results, nameMatches.Models, userId);
            }

            var friendCode = normalizedQuery.TrimStart('#');
            if (friendCode.Length == 4 && friendCode.All(char.IsDigit))
            {
                var codeMatches = await client.From<ProfileModel>()
                    .Filter("friend_code", Operator.Equals, friendCode)
                    .Limit(20)
                    .Get();
                AddProfiles(results, codeMatches.Models, userId);

                var prefixedCodeMatches = await client.From<ProfileModel>()
                    .Filter("friend_code", Operator.Equals, $"#{friendCode}")
                    .Limit(20)
                    .Get();
                AddProfiles(results, prefixedCodeMatches.Models, userId);
            }

            return results.Values.ToArray();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Kullanıcılar aranamadı: {exception.Message}",
                exception);
        }
    }

    public async Task<string> SendFriendRequestAsync(Guid targetUserId)
    {
        try
        {
            var (client, userId, _) = await _authService.GetAuthenticatedContextAsync();
            if (targetUserId == userId)
            {
                return "Kendinize arkadaşlık isteği gönderemezsiniz.";
            }

            var targetProfileTask = client.From<ProfileModel>()
                .Filter("id", Operator.Equals, targetUserId.ToString())
                .Get();
            var outgoingTask = client.From<FriendshipModel>()
                .Filter("requester_id", Operator.Equals, userId.ToString())
                .Filter("addressee_id", Operator.Equals, targetUserId.ToString())
                .Get();
            var incomingTask = client.From<FriendshipModel>()
                .Filter("requester_id", Operator.Equals, targetUserId.ToString())
                .Filter("addressee_id", Operator.Equals, userId.ToString())
                .Get();
            await Task.WhenAll(targetProfileTask, outgoingTask, incomingTask);
            if (targetProfileTask.Result.Models.Count == 0)
            {
                return "Bu kullanıcı bulunamadı.";
            }

            var existing = outgoingTask.Result.Models.Concat(incomingTask.Result.Models)
                .FirstOrDefault(friendship =>
                    friendship.Status is "pending" or "accepted");

            if (existing?.Status == "accepted")
            {
                return "Bu kullanıcı zaten arkadaş listenizde.";
            }

            if (existing?.Status == "pending")
            {
                return existing.RequesterId == userId
                    ? "Bu kullanıcıya zaten bekleyen bir arkadaşlık isteği gönderdiniz."
                    : "Bu kullanıcıdan bekleyen bir isteğiniz var; gelen isteklerden yanıtlayabilirsiniz.";
            }

            await client.From<FriendshipModel>().Insert(new FriendshipModel
            {
                RequesterId = userId,
                AddresseeId = targetUserId,
                Status = "pending",
                CreatedAt = DateTimeOffset.UtcNow
            });
            return "Arkadaşlık isteği gönderildi.";
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Arkadaşlık isteği gönderilemedi: {exception.Message}",
                exception);
        }
    }

    public async Task<IReadOnlyList<IncomingFriendRequest>> GetIncomingRequestsAsync()
    {
        try
        {
            var (client, userId, _) = await _authService.GetAuthenticatedContextAsync();
            var friendships = await client.From<FriendshipModel>()
                .Filter("addressee_id", Operator.Equals, userId.ToString())
                .Filter("status", Operator.Equals, "pending")
                .Get();
            var profiles = await GetProfilesByIdsAsync(
                client,
                friendships.Models.Select(friendship => friendship.RequesterId));
            return friendships.Models
                .Select(friendship => new IncomingFriendRequest(
                    friendship,
                    GetRequiredProfile(profiles, friendship.RequesterId)))
                .ToArray();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Gelen arkadaşlık istekleri alınamadı: {exception.Message}",
                exception);
        }
    }

    public async Task<string> RespondToRequestAsync(Guid friendshipId, bool accept)
    {
        try
        {
            var (client, userId, _) = await _authService.GetAuthenticatedContextAsync();
            var pendingRequest = await client.From<FriendshipModel>()
                .Filter("id", Operator.Equals, friendshipId.ToString())
                .Filter("addressee_id", Operator.Equals, userId.ToString())
                .Filter("status", Operator.Equals, "pending")
                .Get();
            if (pendingRequest.Models.Count == 0)
            {
                return "Bu istek artık beklemede değil veya size ait değil.";
            }

            var status = accept ? "accepted" : "rejected";
            await client.From<FriendshipModel>()
                .Filter("id", Operator.Equals, friendshipId.ToString())
                .Filter("addressee_id", Operator.Equals, userId.ToString())
                .Filter("status", Operator.Equals, "pending")
                .Set(friendship => friendship.Status, status)
                .Update();

            return accept ? "Arkadaşlık isteği kabul edildi." : "Arkadaşlık isteği reddedildi.";
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Arkadaşlık isteği yanıtlanamadı: {exception.Message}",
                exception);
        }
    }

    public async Task<IReadOnlyList<FriendListItem>> GetFriendsAsync()
    {
        try
        {
            var (client, userId, _) = await _authService.GetAuthenticatedContextAsync();
            var sentRequestsTask = client.From<FriendshipModel>()
                .Filter("requester_id", Operator.Equals, userId.ToString())
                .Filter("status", Operator.Equals, "accepted")
                .Get();
            var receivedRequestsTask = client.From<FriendshipModel>()
                .Filter("addressee_id", Operator.Equals, userId.ToString())
                .Filter("status", Operator.Equals, "accepted")
                .Get();
            await Task.WhenAll(sentRequestsTask, receivedRequestsTask);
            var seenUserIds = new HashSet<Guid>();
            var relationships = new List<(FriendshipModel Friendship, Guid FriendId)>();

            foreach (var friendship in sentRequestsTask.Result.Models)
            {
                if (seenUserIds.Add(friendship.AddresseeId))
                {
                    relationships.Add((friendship, friendship.AddresseeId));
                }
            }

            foreach (var friendship in receivedRequestsTask.Result.Models)
            {
                if (seenUserIds.Add(friendship.RequesterId))
                {
                    relationships.Add((friendship, friendship.RequesterId));
                }
            }

            var profiles = await GetProfilesByIdsAsync(
                client,
                relationships.Select(relationship => relationship.FriendId));
            return relationships
                .Select(relationship => new FriendListItem(
                    relationship.Friendship,
                    GetRequiredProfile(profiles, relationship.FriendId)))
                .ToArray();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Arkadaş listesi alınamadı: {exception.Message}",
                exception);
        }
    }

    private static async Task<ProfileModel?> GetProfileByIdAsync(Supabase.Client client, Guid userId)
    {
        var response = await client.From<ProfileModel>()
            .Filter("id", Operator.Equals, userId.ToString())
            .Get();
        return response.Models.FirstOrDefault();
    }

    private static async Task<ProfileModel> GetProfileAsync(Supabase.Client client, Guid userId)
    {
        var response = await client.From<ProfileModel>()
            .Filter("id", Operator.Equals, userId.ToString())
            .Get();

        return response.Models.FirstOrDefault()
            ?? throw new InvalidOperationException("Bir arkadaşın profil bilgisi bulunamadı.");
    }

    private static async Task<IReadOnlyDictionary<Guid, ProfileModel>> GetProfilesByIdsAsync(
        Supabase.Client client,
        IEnumerable<Guid> userIds)
    {
        var ids = userIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return new Dictionary<Guid, ProfileModel>();
        }

        var response = await client.From<ProfileModel>()
            .Filter("id", Operator.In, ids.Select(id => (object)id.ToString()).ToList())
            .Get();
        return response.Models.ToDictionary(profile => profile.Id);
    }

    private static ProfileModel GetRequiredProfile(
        IReadOnlyDictionary<Guid, ProfileModel> profiles,
        Guid userId)
    {
        return profiles.TryGetValue(userId, out var profile)
            ? profile
            : throw new InvalidOperationException("Bir arkadaşın profil bilgisi bulunamadı.");
    }

    private static bool IsUniqueViolation(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            var errorText = current.Message;
            if (current is PostgrestException postgrestException)
            {
                errorText += $" {postgrestException.Content}";
            }

            if (errorText.Contains("23505", StringComparison.OrdinalIgnoreCase) ||
                errorText.Contains("duplicate key", StringComparison.OrdinalIgnoreCase) ||
                errorText.Contains("unique constraint", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddProfiles(
        IDictionary<Guid, ProfileModel> results,
        IEnumerable<ProfileModel> profiles,
        Guid currentUserId)
    {
        foreach (var profile in profiles)
        {
            if (profile.Id != currentUserId)
            {
                results.TryAdd(profile.Id, profile);
            }
        }
    }
}
