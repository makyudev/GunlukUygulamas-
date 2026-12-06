using System.Text.Json;
using System.Windows.Threading;
using GunlukUygulamasi.Models;
using Supabase.Postgrest;
using Supabase.Realtime.Interfaces;
using Supabase.Realtime.Models;
using Supabase.Realtime.PostgresChanges;
using static Supabase.Postgrest.Constants;

namespace GunlukUygulamasi.Services;

public sealed class ChatService
{
    private readonly AuthService _authService;
    private readonly Dispatcher _dispatcher;
    private readonly SemaphoreSlim _subscriptionLock = new(1, 1);
    private readonly SemaphoreSlim _typingSendLock = new(1, 1);
    private Supabase.Client? _client;
    private IRealtimeChannel? _messageChannel;
    private IRealtimeChannel? _typingChannel;
    private IRealtimeBroadcast? _typingBroadcast;
    private Supabase.Client? _inboxClient;
    private IRealtimeChannel? _inboxChannel;
    private Supabase.Client? _friendRequestClient;
    private IRealtimeChannel? _friendRequestChannel;
    private Guid _activeUserId;
    private Guid _activeFriendId;

    public ChatService(AuthService authService)
    {
        _authService = authService;
        _dispatcher = Dispatcher.CurrentDispatcher;
    }

    public event Action<string>? RealtimeError;

    public async Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(Guid friendId)
    {
        try
        {
            var (client, userId, _) = await _authService.GetAuthenticatedContextAsync();
            var sentTask = client.From<ChatMessage>()
                .Filter("sender_id", Operator.Equals, userId.ToString())
                .Filter("receiver_id", Operator.Equals, friendId.ToString())
                .Order("created_at", Ordering.Ascending)
                .Get();
            var receivedTask = client.From<ChatMessage>()
                .Filter("sender_id", Operator.Equals, friendId.ToString())
                .Filter("receiver_id", Operator.Equals, userId.ToString())
                .Order("created_at", Ordering.Ascending)
                .Get();
            await Task.WhenAll(sentTask, receivedTask);

            return sentTask.Result.Models.Concat(receivedTask.Result.Models)
                .OrderBy(message => message.CreatedAt)
                .ThenBy(message => message.Id)
                .ToArray();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Sohbet mesajları alınamadı: {exception.Message}",
                exception);
        }
    }

    public async Task<ChatMessage> SendMessageAsync(Guid receiverId, string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var trimmedContent = content.Trim();
        if (trimmedContent.Length == 0)
        {
            throw new ArgumentException("Mesaj boş olamaz.", nameof(content));
        }

        try
        {
            var (client, userId, _) = await _authService.GetAuthenticatedContextAsync();
            var response = await client.From<ChatMessage>().Insert(new ChatMessage
            {
                SenderId = userId,
                ReceiverId = receiverId,
                Content = trimmedContent,
                CreatedAt = DateTimeOffset.UtcNow
            });

            return response.Models.FirstOrDefault()
                ?? throw new InvalidOperationException("Gönderilen mesaj Supabase yanıtında bulunamadı.");
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Mesaj gönderilemedi: {exception.Message}",
                exception);
        }
    }

    public async Task MarkMessagesAsReadAsync(Guid friendId)
    {
        try
        {
            var (client, userId, _) = await _authService.GetAuthenticatedContextAsync();
            await client.From<ChatMessage>()
                .Filter("sender_id", Operator.Equals, friendId.ToString())
                .Filter("receiver_id", Operator.Equals, userId.ToString())
                .Filter("read_at", Operator.Is, "null")
                .Set(message => message.ReadAt!, DateTime.UtcNow)
                .Update();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Mesajlar okundu olarak işaretlenemedi: {exception.Message}",
                exception);
        }
    }

    public async Task DeleteMessageAsync(Guid messageId)
    {
        try
        {
            var (client, userId, _) = await _authService.GetAuthenticatedContextAsync();
            await client.From<ChatMessage>()
                .Filter("id", Operator.Equals, messageId.ToString())
                .Filter("sender_id", Operator.Equals, userId.ToString())
                .Delete();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Mesaj silinemedi: {exception.Message}",
                exception);
        }
    }

    public async Task<int> GetUnreadMessageCountAsync()
    {
        return (await GetUnreadMessagesAsync()).Count;
    }

    public async Task<IReadOnlyList<ChatMessage>> GetUnreadMessagesAsync()
    {
        try
        {
            var (client, userId, _) = await _authService.GetAuthenticatedContextAsync();
            var response = await client.From<ChatMessage>()
                .Filter("receiver_id", Operator.Equals, userId.ToString())
                .Filter("read_at", Operator.Is, "null")
                .Get();
            return response.Models;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Okunmamış mesaj sayısı alınamadı: {exception.Message}",
                exception);
        }
    }

    public async Task SubscribeToInboxAsync(Action<ChatMessage> onIncomingMessage)
    {
        ArgumentNullException.ThrowIfNull(onIncomingMessage);
        await _subscriptionLock.WaitAsync();
        try
        {
            UnsubscribeFromInboxCore();
            var (client, userId, _) = await _authService.GetAuthenticatedContextAsync();
            var channel = client.Realtime.Channel("public:messages-inbox");
            channel.OnPostgresChange(
                (_, change) =>
                {
                    var message = change.Model<ChatMessage>();
                    if (message is not null &&
                        message.ReceiverId == userId &&
                        message.ReadAt is null)
                    {
                        _dispatcher.InvokeAsync(() => onIncomingMessage(message));
                    }
                },
                PostgresChangesOptions.ListenType.Inserts,
                new PostgresChangesFilter
                {
                    Schema = "public",
                    Table = "messages",
                    Filter = $"receiver_id=eq.{userId}"
                });
            channel.AddErrorHandler((_, error) => RealtimeError?.Invoke(error.ToString()));

            _inboxClient = client;
            _inboxChannel = channel;
            await channel.Subscribe();
        }
        catch (Exception exception)
        {
            UnsubscribeFromInboxCore();
            throw new InvalidOperationException(
                $"Gelen mesaj bildirimi başlatılamadı: {exception.Message}",
                exception);
        }
        finally
        {
            _subscriptionLock.Release();
        }
    }

    public async Task SubscribeToFriendRequestsAsync(Action<FriendshipModel> onIncomingRequest)
    {
        ArgumentNullException.ThrowIfNull(onIncomingRequest);
        await _subscriptionLock.WaitAsync();
        try
        {
            UnsubscribeFromFriendRequestsCore();
            var (client, userId, _) = await _authService.GetAuthenticatedContextAsync();
            var channel = client.Realtime.Channel("public:friendship-inbox");
            channel.OnPostgresChange(
                (_, change) =>
                {
                    var request = change.Model<FriendshipModel>();
                    if (request is not null &&
                        request.AddresseeId == userId &&
                        string.Equals(request.Status, "pending", StringComparison.Ordinal))
                    {
                        _dispatcher.InvokeAsync(() => onIncomingRequest(request));
                    }
                },
                PostgresChangesOptions.ListenType.Inserts,
                new PostgresChangesFilter
                {
                    Schema = "public",
                    Table = "friendships",
                    Filter = $"addressee_id=eq.{userId}"
                });
            channel.AddErrorHandler((_, error) => RealtimeError?.Invoke(error.ToString()));

            _friendRequestClient = client;
            _friendRequestChannel = channel;
            await channel.Subscribe();
        }
        catch (Exception exception)
        {
            UnsubscribeFromFriendRequestsCore();
            throw new InvalidOperationException(
                $"Arkadaşlık isteği bildirimi başlatılamadı: {exception.Message}",
                exception);
        }
        finally
        {
            _subscriptionLock.Release();
        }
    }

    public async Task SubscribeToMessagesAsync(
        Guid friendId,
        Action<ChatMessage> onNewMessage,
        Action<ChatMessage>? onMessageUpdated = null,
        Action<Guid>? onMessageDeleted = null,
        Action<bool>? onTypingChanged = null)
    {
        ArgumentNullException.ThrowIfNull(onNewMessage);
        await _subscriptionLock.WaitAsync();
        try
        {
            UnsubscribeFromMessagesCore();

            var (client, userId, _) = await _authService.GetAuthenticatedContextAsync();
            var channel = client.Realtime.Channel("public:messages");
            var filter = new PostgresChangesFilter { Schema = "public", Table = "messages" };
            channel.OnPostgresChange(
                (_, change) =>
                {
                    var message = change.Model<ChatMessage>();
                    if (message is not null && IsConversationMessage(message, userId, friendId))
                    {
                        _dispatcher.InvokeAsync(() => onNewMessage(message));
                    }
                },
                PostgresChangesOptions.ListenType.Inserts,
                filter);
            channel.OnPostgresChange(
                (_, change) =>
                {
                    var message = change.Model<ChatMessage>();
                    if (message is not null &&
                        IsConversationMessage(message, userId, friendId) &&
                        onMessageUpdated is not null)
                    {
                        _dispatcher.InvokeAsync(() => onMessageUpdated(message));
                    }
                },
                PostgresChangesOptions.ListenType.Updates,
                filter);
            channel.OnPostgresChange(
                (_, change) =>
                {
                    var message = change.OldModel<ChatMessage>();
                    if (message is not null && message.Id != Guid.Empty)
                    {
                        _dispatcher.InvokeAsync(() => onMessageDeleted?.Invoke(message.Id));
                    }
                },
                PostgresChangesOptions.ListenType.Deletes,
                filter);
            channel.AddErrorHandler((_, error) => RealtimeError?.Invoke(error.ToString()));

            var typingChannel = client.Realtime.Channel($"chat-typing-{GetConversationKey(userId, friendId)}");
            var typingBroadcast = typingChannel.Register<BaseBroadcast>(
                broadcastSelf: false,
                broadcastAck: false);
            typingBroadcast.AddBroadcastEventHandler((_, response) =>
            {
                if (onTypingChanged is null || response is null || response.Event != "typing" ||
                    response.Payload is null)
                {
                    return;
                }

                try
                {
                    var payload = JsonSerializer.SerializeToElement(response.Payload);
                    if (payload.ValueKind == JsonValueKind.Object &&
                        payload.TryGetProperty("user_id", out var senderId) &&
                        senderId.ValueKind == JsonValueKind.String &&
                        Guid.TryParse(senderId.GetString(), out var parsedSenderId) &&
                        parsedSenderId == friendId &&
                        payload.TryGetProperty("is_typing", out var isTyping) &&
                        isTyping.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        var typing = isTyping.GetBoolean();
                        _dispatcher.InvokeAsync(() => onTypingChanged(typing));
                    }
                }
                catch (Exception exception)
                {
                    RealtimeError?.Invoke($"Yazıyor sinyali okunamadı: {exception.Message}");
                }
            });
            typingChannel.AddErrorHandler((_, error) => RealtimeError?.Invoke(error.ToString()));

            _client = client;
            _messageChannel = channel;
            _typingChannel = typingChannel;
            _typingBroadcast = typingBroadcast;
            _activeUserId = userId;
            _activeFriendId = friendId;

            await channel.Subscribe();
            await typingChannel.Subscribe();
        }
        catch (Exception exception)
        {
            UnsubscribeFromMessagesCore();
            throw new InvalidOperationException(
                $"Sohbet gerçek zamanlı başlatılamadı: {exception.Message}",
                exception);
        }
        finally
        {
            _subscriptionLock.Release();
        }
    }

    public async Task SendTypingStateAsync(Guid friendId, bool isTyping)
    {
        await _typingSendLock.WaitAsync();
        try
        {
            var broadcast = _typingBroadcast;
            if (broadcast is null || _activeFriendId != friendId)
            {
                throw new InvalidOperationException("Yazıyor sinyali için etkin sohbet kanalı bulunamadı.");
            }

            await broadcast.Send("typing", new Dictionary<string, object>
            {
                ["user_id"] = _activeUserId,
                ["is_typing"] = isTyping
            });
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Yazıyor sinyali gönderilemedi: {exception.Message}",
                exception);
        }
        finally
        {
            _typingSendLock.Release();
        }
    }

    public async Task UnsubscribeFromMessagesAsync()
    {
        await _subscriptionLock.WaitAsync();
        try
        {
            UnsubscribeFromMessagesCore();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Sohbet aboneliği kapatılamadı: {exception.Message}",
                exception);
        }
        finally
        {
            _subscriptionLock.Release();
        }
    }

    public async Task UnsubscribeFromInboxAsync()
    {
        await _subscriptionLock.WaitAsync();
        try
        {
            UnsubscribeFromInboxCore();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Gelen mesaj bildirimi kapatılamadı: {exception.Message}",
                exception);
        }
        finally
        {
            _subscriptionLock.Release();
        }
    }

    public async Task UnsubscribeFromFriendRequestsAsync()
    {
        await _subscriptionLock.WaitAsync();
        try
        {
            UnsubscribeFromFriendRequestsCore();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Arkadaşlık isteği bildirimi kapatılamadı: {exception.Message}",
                exception);
        }
        finally
        {
            _subscriptionLock.Release();
        }
    }

    private void UnsubscribeFromMessagesCore()
    {
        var channel = _messageChannel;
        var typingChannel = _typingChannel;
        var client = _client;
        _messageChannel = null;
        _typingChannel = null;
        _typingBroadcast = null;
        _client = null;
        _activeUserId = Guid.Empty;
        _activeFriendId = Guid.Empty;

        if (channel is not null)
        {
            RemoveChannel(client, channel);
        }

        if (typingChannel is not null)
        {
            RemoveChannel(client, typingChannel);
        }
    }

    private void UnsubscribeFromInboxCore()
    {
        var channel = _inboxChannel;
        var client = _inboxClient;
        _inboxChannel = null;
        _inboxClient = null;
        if (channel is not null)
        {
            RemoveChannel(client, channel);
        }
    }

    private void UnsubscribeFromFriendRequestsCore()
    {
        var channel = _friendRequestChannel;
        var client = _friendRequestClient;
        _friendRequestChannel = null;
        _friendRequestClient = null;
        if (channel is not null)
        {
            RemoveChannel(client, channel);
        }
    }

    private static void RemoveChannel(Supabase.Client? client, IRealtimeChannel channel)
    {
        if (client is not null)
        {
            client.Realtime.Remove((Supabase.Realtime.RealtimeChannel)channel);
        }
        else
        {
            channel.Unsubscribe();
        }
    }

    private static string GetConversationKey(Guid firstUserId, Guid secondUserId)
    {
        var first = firstUserId.ToString("N");
        var second = secondUserId.ToString("N");
        return string.CompareOrdinal(first, second) < 0
            ? $"{first}-{second}"
            : $"{second}-{first}";
    }

    private static bool IsConversationMessage(ChatMessage message, Guid userId, Guid friendId) =>
        (message.SenderId == userId && message.ReceiverId == friendId) ||
        (message.SenderId == friendId && message.ReceiverId == userId);
}
