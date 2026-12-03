using System.Globalization;
using System.Security.Cryptography;
using GunlukUygulamasi.Models;
using Supabase.Postgrest;
using Supabase.Postgrest.Exceptions;
using static Supabase.Postgrest.Constants;

namespace GunlukUygulamasi.Services;

public sealed class FriendService
{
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

            var targetProfile = await client.From<ProfileModel>()
                .Filter("id", Operator.Equals, targetUserId.ToString())
                .Get();
            if (targetProfile.Models.Count == 0)
            {
                return "Bu kullanıcı bulunamadı.";
            }

            var outgoing = await client.From<FriendshipModel>()
                .Filter("requester_id", Operator.Equals, userId.ToString())
                .Filter("addressee_id", Operator.Equals, targetUserId.ToString())
                .Get();
            var incoming = await client.From<FriendshipModel>()
                .Filter("requester_id", Operator.Equals, targetUserId.ToString())
                .Filter("addressee_id", Operator.Equals, userId.ToString())
                .Get();
            var existing = outgoing.Models.Concat(incoming.Models)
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
            var requests = new List<IncomingFriendRequest>();

            foreach (var friendship in friendships.Models)
            {
                var profile = await GetProfileAsync(client, friendship.RequesterId);
                requests.Add(new IncomingFriendRequest(friendship, profile));
            }

            return requests;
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
            var sentRequests = await client.From<FriendshipModel>()
                .Filter("requester_id", Operator.Equals, userId.ToString())
                .Filter("status", Operator.Equals, "accepted")
                .Get();
            var receivedRequests = await client.From<FriendshipModel>()
                .Filter("addressee_id", Operator.Equals, userId.ToString())
                .Filter("status", Operator.Equals, "accepted")
                .Get();
            var friends = new List<FriendListItem>();
            var seenUserIds = new HashSet<Guid>();

            foreach (var friendship in sentRequests.Models)
            {
                if (seenUserIds.Add(friendship.AddresseeId))
                {
                    var profile = await GetProfileAsync(client, friendship.AddresseeId);
                    friends.Add(new FriendListItem(friendship, profile));
                }
            }

            foreach (var friendship in receivedRequests.Models)
            {
                if (seenUserIds.Add(friendship.RequesterId))
                {
                    var profile = await GetProfileAsync(client, friendship.RequesterId);
                    friends.Add(new FriendListItem(friendship, profile));
                }
            }

            return friends;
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
