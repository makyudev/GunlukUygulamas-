using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using GunlukUygulamasi.Models;
using GunlukUygulamasi.Services;
using Microsoft.Win32;

namespace GunlukUygulamasi;

public partial class SocialView : UserControl
{
    private readonly ObservableCollection<ProfileModel> _searchResults = new();
    private readonly ObservableCollection<IncomingFriendRequest> _incomingRequests = new();
    private readonly ObservableCollection<FriendListItem> _friends = new();
    private readonly ObservableCollection<ChatMessageItem> _chatMessages = new();
    private readonly DispatcherTimer _typingRepeatTimer;
    private readonly DispatcherTimer _typingStopTimer;
    private readonly DispatcherTimer _remoteTypingTimeoutTimer;
    private AuthService? _authService;
    private FriendService? _friendService;
    private ChatService? _chatService;
    private AuthUser? _currentUser;
    private Guid? _currentUserId;
    private Guid? _activeFriendId;
    private int _chatGeneration;
    private int _socialGeneration;
    private int _relationshipsRequestVersion;
    private int _unreadRefreshVersion;
    private int _unreadMessageCount;
    private bool _isBusy;
    private bool _isSendingChatMessage;
    private bool _isUploadingProfileAvatar;
    private bool _isTyping;
    private Task _realtimeCleanupTask = Task.CompletedTask;

    public AuthService? AuthService
    {
        get => _authService;
        set
        {
            _authService = value;
            _friendService = value is null ? null : new FriendService(value);
            _chatService = value is null ? null : new ChatService(value);
            if (_chatService is not null)
            {
                _chatService.RealtimeError += ChatService_RealtimeError;
            }
        }
    }

    public event Action<int>? BadgeCountChanged;
    public event Action<SocialNotification>? NotificationRequested;

    public SocialView()
    {
        InitializeComponent();
        _typingRepeatTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _typingRepeatTimer.Tick += TypingRepeatTimer_Tick;
        _typingStopTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        _typingStopTimer.Tick += TypingStopTimer_Tick;
        _remoteTypingTimeoutTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        _remoteTypingTimeoutTimer.Tick += (_, _) => SetRemoteTypingState(false);
        SearchResultsItemsControl.ItemsSource = _searchResults;
        IncomingRequestsItemsControl.ItemsSource = _incomingRequests;
        FriendsItemsControl.ItemsSource = _friends;
        ChatMessagesItemsControl.ItemsSource = _chatMessages;
    }

    public void ShowUser(AuthUser? user)
    {
        if (Equals(_currentUser, user))
        {
            return;
        }

        var generation = ++_socialGeneration;
        if (_currentUser is not null)
        {
            _realtimeCleanupTask = UnsubscribeAfterUserChangeAsync();
        }

        _isBusy = false;
        SetBusy(false);
        _chatGeneration++;
        _activeFriendId = null;
        _currentUserId = null;
        _unreadMessageCount = 0;
        _chatMessages.Clear();
        SetRemoteTypingState(false);
        ChatPanel.Visibility = Visibility.Collapsed;
        SocialScroll.Visibility = Visibility.Visible;
        _currentUser = user;
        _searchResults.Clear();
        _incomingRequests.Clear();
        _friends.Clear();
        SearchTextBox.Clear();
        SearchEmptyText.Text = "Arama sonuçları burada görünecek.";
        FriendCodeText.Text = "#----";
        StatusText.Visibility = Visibility.Collapsed;
        UpdateEmptyStates();
        UpdateBadgeCount();

        if (user is null)
        {
            UsernameText.Text = "Kullanıcı";
            return;
        }

        UsernameText.Text = user.Username;
        _ = LoadSocialDataAsync(generation);
    }

    public void ShowError(string message)
    {
        SetStatus(message, isError: true);
    }

    private async Task LoadSocialDataAsync(int generation)
    {
        if (_friendService is null || _chatService is null)
        {
            SetStatus("Sosyal hizmet başlatılamadı. Yeniden giriş yapıp tekrar deneyin.", isError: true);
            return;
        }

        await RunBusyAsync(async () =>
        {
            ProfileModel? profile;
            try
            {
                profile = await _friendService.GetCurrentProfileAsync();
            }
            catch (Exception exception)
            {
                if (IsCurrentSocialGeneration(generation))
                {
                    await Dispatcher.InvokeAsync(() => SetStatus(exception.Message, isError: true));
                }

                return;
            }

            if (!IsCurrentSocialGeneration(generation))
            {
                return;
            }

            if (profile is null)
            {
                await Dispatcher.InvokeAsync(() =>
                    SetStatus("Profil kaydınız bulunamadı. Supabase profiles tablosunu kontrol edin.", isError: true));
                return;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                if (!IsCurrentSocialGeneration(generation))
                {
                    return;
                }

                UsernameText.Text = profile.Username;
                FriendCodeText.Text = FormatFriendCode(profile.FriendCode);
                CurrentProfileAvatar.UserName = profile.Username;
                CurrentProfileAvatar.AvatarUrl = profile.AvatarUrl;
                _currentUserId = profile.Id;
                StatusText.Visibility = Visibility.Collapsed;
            });

            await _realtimeCleanupTask;
            if (!IsCurrentSocialGeneration(generation))
            {
                return;
            }

            var inboxSubscriptionError = (string?)null;
            var requestSubscriptionError = (string?)null;
            try
            {
                var inboxSubscription = _chatService.SubscribeToInboxAsync(
                    message => HandleInboxMessage(message, generation));
                var requestSubscription = _chatService.SubscribeToFriendRequestsAsync(
                    request => HandleIncomingFriendRequest(request, generation));
                await Task.WhenAll(inboxSubscription, requestSubscription);
            }
            catch (Exception exception)
            {
                inboxSubscriptionError = exception.Message;
            }

            IReadOnlyList<IncomingFriendRequest>? incomingRequests = null;
            IReadOnlyList<FriendListItem>? friends = null;
            IReadOnlyList<ChatMessage>? unreadMessages = null;
            var relationshipsVersion = Interlocked.Increment(ref _relationshipsRequestVersion);
            string? socialDataError = null;
            try
            {
                var requestsTask = _friendService.GetIncomingRequestsAsync();
                var friendsTask = _friendService.GetFriendsAsync();
                var unreadMessagesTask = _chatService.GetUnreadMessagesAsync();
                await Task.WhenAll(requestsTask, friendsTask, unreadMessagesTask);
                incomingRequests = requestsTask.Result;
                friends = friendsTask.Result;
                unreadMessages = unreadMessagesTask.Result;
            }
            catch (Exception exception)
            {
                socialDataError = exception.Message;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                if (!IsCurrentSocialGeneration(generation))
                {
                    return;
                }

                if (relationshipsVersion == _relationshipsRequestVersion)
                {
                    if (incomingRequests is not null && friends is not null)
                    {
                        ReplaceItems(_incomingRequests, incomingRequests);
                        ReplaceItems(_friends, friends);
                    }

                    if (unreadMessages is not null)
                    {
                        _unreadMessageCount = unreadMessages.Count;
                    }

                    UpdateEmptyStates();
                    UpdateBadgeCount();
                    foreach (var request in incomingRequests ?? [])
                    {
                        NotificationRequested?.Invoke(new SocialNotification(
                            $"friend:{request.Friendship.Id:N}",
                            "Yeni arkadaşlık isteği",
                            $"{request.Profile.Username} size arkadaşlık isteği gönderdi."));
                    }

                    foreach (var message in unreadMessages ?? [])
                    {
                        NotificationRequested?.Invoke(new SocialNotification(
                            $"message:{message.Id:N}",
                            "Yeni mesaj",
                            "Okunmamış yeni bir mesajınız var."));
                    }
                }

                var errors = new[] { socialDataError, inboxSubscriptionError, requestSubscriptionError }
                    .Where(error => !string.IsNullOrWhiteSpace(error))
                    .ToArray();
                if (errors.Length == 0)
                {
                    StatusText.Visibility = Visibility.Collapsed;
                }
                else
                {
                    SetStatus(string.Join(Environment.NewLine, errors), isError: true);
                }
            });
        });
    }

    private async void SearchButton_Click(object sender, RoutedEventArgs e)
    {
        await SearchUsersAsync();
    }

    private async void SearchTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SearchUsersAsync();
        }
    }

    private async Task SearchUsersAsync()
    {
        var query = SearchTextBox.Text.Trim();
        if (query.Length == 0)
        {
            SetStatus("Aramak için bir kullanıcı adı veya #1234 kodu girin.", isError: false);
            return;
        }

        if (_friendService is null)
        {
            SetStatus("Sosyal hizmet başlatılamadı. Yeniden giriş yapıp tekrar deneyin.", isError: true);
            return;
        }

        var generation = _socialGeneration;
        await RunBusyAsync(async () =>
        {
            var results = await _friendService.SearchUsersAsync(query);
            if (!IsCurrentSocialGeneration(generation))
            {
                return;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                if (!IsCurrentSocialGeneration(generation))
                {
                    return;
                }

                ReplaceItems(_searchResults, results);
                SearchEmptyText.Text = results.Count == 0
                    ? "Bu aramayla eşleşen kullanıcı bulunamadı."
                    : string.Empty;
                SearchEmptyText.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                StatusText.Visibility = Visibility.Collapsed;
            });
        });
    }

    private async void SendRequestButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Guid targetUserId || _friendService is null)
        {
            SetStatus("Seçilen kullanıcı bilgisi okunamadı. Yeniden arama yapıp deneyin.", isError: true);
            return;
        }

        var generation = _socialGeneration;
        await RunBusyAsync(async () =>
        {
            var message = await _friendService.SendFriendRequestAsync(targetUserId);
            if (!IsCurrentSocialGeneration(generation))
            {
                return;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                if (IsCurrentSocialGeneration(generation))
                {
                    SetStatus(message, isError: false);
                }
            });
            await RefreshRelationshipsAsync(generation);
        });
    }

    private async void AcceptRequestButton_Click(object sender, RoutedEventArgs e)
    {
        await RespondToRequestAsync(sender, accept: true);
    }

    private async void RejectRequestButton_Click(object sender, RoutedEventArgs e)
    {
        await RespondToRequestAsync(sender, accept: false);
    }

    private async Task RespondToRequestAsync(object sender, bool accept)
    {
        if ((sender as FrameworkElement)?.Tag is not Guid friendshipId || _friendService is null)
        {
            SetStatus("Seçilen istek bilgisi okunamadı. Listeyi yenileyip deneyin.", isError: true);
            return;
        }

        var generation = _socialGeneration;
        await RunBusyAsync(async () =>
        {
            var message = await _friendService.RespondToRequestAsync(friendshipId, accept);
            if (!IsCurrentSocialGeneration(generation))
            {
                return;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                if (IsCurrentSocialGeneration(generation))
                {
                    SetStatus(message, isError: false);
                }
            });
            await RefreshRelationshipsAsync(generation);
        });
    }

    private async Task RefreshRelationshipsAsync(int? expectedGeneration = null)
    {
        if (_friendService is null || _chatService is null)
        {
            return;
        }

        var generation = expectedGeneration ?? _socialGeneration;
        if (!IsCurrentSocialGeneration(generation))
        {
            return;
        }

        var requestVersion = Interlocked.Increment(ref _relationshipsRequestVersion);
        try
        {
            var requestsTask = _friendService.GetIncomingRequestsAsync();
            var friendsTask = _friendService.GetFriendsAsync();
            var unreadMessagesTask = _chatService.GetUnreadMessagesAsync();
            await Task.WhenAll(requestsTask, friendsTask, unreadMessagesTask);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!IsCurrentSocialGeneration(generation) ||
                    requestVersion != _relationshipsRequestVersion)
                {
                    return;
                }

                ReplaceItems(_incomingRequests, requestsTask.Result);
                ReplaceItems(_friends, friendsTask.Result);
                _unreadMessageCount = unreadMessagesTask.Result.Count;
                UpdateEmptyStates();
                UpdateBadgeCount();
                foreach (var request in requestsTask.Result)
                {
                    NotificationRequested?.Invoke(new SocialNotification(
                        $"friend:{request.Friendship.Id:N}",
                        "Yeni arkadaşlık isteği",
                        $"{request.Profile.Username} size arkadaşlık isteği gönderdi."));
                }

                foreach (var message in unreadMessagesTask.Result)
                {
                    NotificationRequested?.Invoke(new SocialNotification(
                        $"message:{message.Id:N}",
                        "Yeni mesaj",
                        "Okunmamış yeni bir mesajınız var."));
                }
            });
        }
        catch (Exception exception)
        {
            if (IsCurrentSocialGeneration(generation) &&
                requestVersion == _relationshipsRequestVersion)
            {
                await Dispatcher.InvokeAsync(() => SetStatus(exception.Message, isError: true));
            }
        }
    }

    private async void SignOutButton_Click(object sender, RoutedEventArgs e)
    {
        if (_authService is null)
        {
            SetStatus("Çıkış yapılamadı; kimlik doğrulama hizmeti başlatılmadı.", isError: true);
            return;
        }

        await RunBusyAsync(async () =>
        {
            try
            {
                await CloseRealtimeSubscriptionsAsync();
                await _authService.SignOutAsync();
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException(
                    $"Çıkış yapılamadı. {AuthService.GetTurkishError(exception)}",
                    exception);
            }
        });
    }

    private async void OpenChatButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FriendListItem friend)
        {
            SetStatus("Arkadaş bilgisi okunamadı. Listeyi yenileyip tekrar deneyin.", isError: true);
            return;
        }

        await OpenChatAsync(friend.Profile);
    }

    private async Task OpenChatAsync(ProfileModel friend)
    {
        if (_chatService is null || _currentUserId is null)
        {
            SetStatus("Sohbet başlatılamadı. Kimlik doğrulama bilgilerinizi yenileyin.", isError: true);
            return;
        }

        var generation = ++_chatGeneration;
        _activeFriendId = friend.Id;
        ChatFriendNameText.Text = friend.Username;
        ChatFriendCodeText.Text = FormatFriendCode(friend.FriendCode);
        ChatFriendAvatar.UserName = friend.Username;
        ChatFriendAvatar.AvatarUrl = friend.AvatarUrl;
        _chatMessages.Clear();
        ChatStatusText.Visibility = Visibility.Collapsed;
        TypingIndicatorText.Visibility = Visibility.Collapsed;
        ChatPanel.Visibility = Visibility.Visible;
        SocialScroll.Visibility = Visibility.Collapsed;
        UpdateChatEmptyState();

        try
        {
            await _chatService.UnsubscribeFromMessagesAsync();
            if (generation != _chatGeneration)
            {
                return;
            }

            await _chatService.SubscribeToMessagesAsync(friend.Id, message =>
            {
                if (generation == _chatGeneration && _activeFriendId == friend.Id)
                {
                    HandleNewChatMessage(message);
                }
            },
            message =>
            {
                if (generation == _chatGeneration && _activeFriendId == friend.Id)
                {
                    UpdateChatMessage(message);
                }
            },
            messageId =>
            {
                if (generation == _chatGeneration)
                {
                    RemoveChatMessage(messageId);
                    _ = RefreshUnreadMessageCountAsync();
                }
            },
            isTyping =>
            {
                if (generation == _chatGeneration && _activeFriendId == friend.Id)
                {
                    SetRemoteTypingState(isTyping);
                }
            });

            var messages = await _chatService.GetMessagesAsync(friend.Id);
            if (generation != _chatGeneration)
            {
                return;
            }

            foreach (var message in messages)
            {
                AddChatMessage(message);
            }

            await _chatService.MarkMessagesAsReadAsync(friend.Id);
            await RefreshUnreadMessageCountAsync();
            ScrollChatToEnd();
        }
        catch (Exception exception)
        {
            if (generation == _chatGeneration)
            {
                SetChatStatus(exception.Message, isError: true);
            }
        }
    }

    private async void CloseChatButton_Click(object sender, RoutedEventArgs e)
    {
        await StopLocalTypingNotificationAsync();
        _chatGeneration++;
        _activeFriendId = null;
        SetRemoteTypingState(false);
        ChatPanel.Visibility = Visibility.Collapsed;
        SocialScroll.Visibility = Visibility.Visible;
        ChatMessageTextBox.Clear();
        try
        {
            await CloseChatSubscriptionAsync();
        }
        catch (Exception exception)
        {
            SetStatus(exception.Message, isError: true);
        }
    }

    private async void SendChatMessageButton_Click(object sender, RoutedEventArgs e)
    {
        await SendChatMessageAsync();
    }

    private async void ChatMessageTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SendChatMessageAsync();
        }
    }

    private async void ChatMessageTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_activeFriendId is not Guid friendId)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(ChatMessageTextBox.Text))
        {
            await StopLocalTypingNotificationAsync();
            return;
        }

        if (!_isTyping)
        {
            _isTyping = true;
            await PublishTypingStateAsync(friendId, isTyping: true);
        }

        _typingRepeatTimer.Stop();
        _typingRepeatTimer.Start();
        _typingStopTimer.Stop();
        _typingStopTimer.Start();
    }

    private async Task SendChatMessageAsync()
    {
        var content = ChatMessageTextBox.Text.Trim();
        if (content.Length == 0 || _isSendingChatMessage)
        {
            return;
        }

        if (_activeFriendId is not Guid friendId || _chatService is null || _currentUserId is null)
        {
            SetChatStatus("Etkin sohbet bulunamadı. Arkadaş listenizden yeniden açın.", isError: true);
            return;
        }

        _isSendingChatMessage = true;
        try
        {
            await StopLocalTypingNotificationAsync();
            var message = await _chatService.SendMessageAsync(friendId, content);
            if (_activeFriendId == friendId)
            {
                AddChatMessage(message);
                ChatMessageTextBox.Clear();
                ChatStatusText.Visibility = Visibility.Collapsed;
                ScrollChatToEnd();
            }
        }
        catch (Exception exception)
        {
            SetChatStatus(exception.Message, isError: true);
        }
        finally
        {
            _isSendingChatMessage = false;
        }
    }

    private async void DeleteChatMessageButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Guid messageId || _chatService is null)
        {
            SetChatStatus("Silinecek mesaj seçilemedi.", isError: true);
            return;
        }

        try
        {
            await _chatService.DeleteMessageAsync(messageId);
            RemoveChatMessage(messageId);
        }
        catch (Exception exception)
        {
            SetChatStatus(exception.Message, isError: true);
        }
    }

    private async void TypingRepeatTimer_Tick(object? sender, EventArgs e)
    {
        if (_isTyping && _activeFriendId is Guid friendId)
        {
            await PublishTypingStateAsync(friendId, isTyping: true);
        }
    }

    private async void TypingStopTimer_Tick(object? sender, EventArgs e)
    {
        await StopLocalTypingNotificationAsync();
    }

    private async Task StopLocalTypingNotificationAsync()
    {
        _typingRepeatTimer.Stop();
        _typingStopTimer.Stop();
        if (!_isTyping)
        {
            return;
        }

        _isTyping = false;
        if (_activeFriendId is Guid friendId)
        {
            await PublishTypingStateAsync(friendId, isTyping: false);
        }
    }

    private async Task PublishTypingStateAsync(Guid friendId, bool isTyping)
    {
        if (_chatService is null)
        {
            return;
        }

        try
        {
            await _chatService.SendTypingStateAsync(friendId, isTyping);
        }
        catch (Exception exception)
        {
            if (_activeFriendId == friendId)
            {
                SetChatStatus(exception.Message, isError: true);
            }
            else
            {
                SetStatus(exception.Message, isError: true);
            }
        }
    }

    private void SetRemoteTypingState(bool isTyping)
    {
        _remoteTypingTimeoutTimer.Stop();
        if (!isTyping)
        {
            TypingIndicatorText.Visibility = Visibility.Collapsed;
            return;
        }

        TypingIndicatorText.Text = $"{ChatFriendNameText.Text} yazıyor...";
        TypingIndicatorText.Visibility = Visibility.Visible;
        _remoteTypingTimeoutTimer.Start();
    }

    private async Task CloseChatSubscriptionAsync()
    {
        if (_chatService is not null)
        {
            await _chatService.UnsubscribeFromMessagesAsync();
        }
    }

    private async Task CloseRealtimeSubscriptionsAsync()
    {
        await StopLocalTypingNotificationAsync();
        await CloseChatSubscriptionAsync();
        if (_chatService is not null)
        {
            await _chatService.UnsubscribeFromInboxAsync();
            await _chatService.UnsubscribeFromFriendRequestsAsync();
        }
    }

    private async Task UnsubscribeAfterUserChangeAsync()
    {
        try
        {
            await CloseRealtimeSubscriptionsAsync();
        }
        catch (Exception exception)
        {
            await Dispatcher.InvokeAsync(() => SetStatus(exception.Message, isError: true));
        }
    }

    private void HandleInboxMessage(ChatMessage message, int generation)
    {
        if (!IsCurrentSocialGeneration(generation))
        {
            return;
        }

        if (_activeFriendId == message.SenderId && ChatPanel.Visibility == Visibility.Visible)
        {
            return;
        }

        NotificationRequested?.Invoke(new SocialNotification(
            $"message:{message.Id:N}",
            "Yeni mesaj",
            "Yeni bir mesajınız var."));
        _ = RefreshUnreadMessageCountAsync();
    }

    private void HandleIncomingFriendRequest(FriendshipModel request, int generation)
    {
        if (!IsCurrentSocialGeneration(generation))
        {
            return;
        }

        NotificationRequested?.Invoke(new SocialNotification(
            $"friend:{request.Id:N}",
            "Yeni arkadaşlık isteği",
            "Yeni bir arkadaşlık isteğiniz var."));
        _ = RefreshRelationshipsAsync(generation);
    }

    private void HandleNewChatMessage(ChatMessage message)
    {
        AddChatMessage(message);
        if (message.SenderId != _currentUserId &&
            message.ReceiverId == _currentUserId &&
            _activeFriendId == message.SenderId)
        {
            _ = MarkIncomingMessagesAsReadAsync(message.SenderId);
        }
    }

    private async Task MarkIncomingMessagesAsReadAsync(Guid friendId)
    {
        if (_chatService is null)
        {
            return;
        }

        try
        {
            await _chatService.MarkMessagesAsReadAsync(friendId);
            await RefreshUnreadMessageCountAsync();
        }
        catch (Exception exception)
        {
            if (_activeFriendId == friendId)
            {
                SetChatStatus(exception.Message, isError: true);
            }
            else
            {
                SetStatus(exception.Message, isError: true);
            }
        }
    }

    private async Task RefreshUnreadMessageCountAsync()
    {
        if (_chatService is null)
        {
            return;
        }

        var generation = _socialGeneration;
        var userId = _currentUserId;
        var requestVersion = Interlocked.Increment(ref _unreadRefreshVersion);
        try
        {
            var unreadMessages = await _chatService.GetUnreadMessagesAsync();
            await Dispatcher.InvokeAsync(() =>
            {
                if (!IsCurrentSocialGeneration(generation) ||
                    userId != _currentUserId ||
                    requestVersion != _unreadRefreshVersion)
                {
                    return;
                }

                _unreadMessageCount = unreadMessages.Count;
                UpdateBadgeCount();
            });
        }
        catch (Exception exception)
        {
            if (IsCurrentSocialGeneration(generation) &&
                userId == _currentUserId &&
                requestVersion == _unreadRefreshVersion)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_activeFriendId.HasValue)
                    {
                        SetChatStatus(exception.Message, isError: true);
                    }
                    else
                    {
                        SetStatus(exception.Message, isError: true);
                    }
                });
            }
        }
    }

    private void AddChatMessage(ChatMessage message)
    {
        if (_chatMessages.Any(item => item.Id == message.Id) || _currentUserId is null)
        {
            return;
        }

        var item = new ChatMessageItem(
            message.Id,
            message.Content,
            message.CreatedAt,
            message.SenderId == _currentUserId,
            message.ReadAt);
        var index = 0;
        while (index < _chatMessages.Count &&
               (_chatMessages[index].CreatedAt < item.CreatedAt ||
                (_chatMessages[index].CreatedAt == item.CreatedAt &&
                 _chatMessages[index].Id.CompareTo(item.Id) < 0)))
        {
            index++;
        }

        _chatMessages.Insert(index, item);
        UpdateChatEmptyState();
        ScrollChatToEnd();
    }

    private void UpdateChatMessage(ChatMessage message)
    {
        var index = -1;
        for (var itemIndex = 0; itemIndex < _chatMessages.Count; itemIndex++)
        {
            if (_chatMessages[itemIndex].Id == message.Id)
            {
                index = itemIndex;
                break;
            }
        }

        if (index >= 0)
        {
            _chatMessages[index] = _chatMessages[index] with { ReadAt = message.ReadAt };
        }
    }

    private void RemoveChatMessage(Guid messageId)
    {
        var item = _chatMessages.FirstOrDefault(message => message.Id == messageId);
        if (item is not null)
        {
            _chatMessages.Remove(item);
            UpdateChatEmptyState();
        }
    }

    private void UpdateChatEmptyState()
    {
        ChatEmptyText.Visibility = _chatMessages.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateBadgeCount()
    {
        BadgeCountChanged?.Invoke(_unreadMessageCount + _incomingRequests.Count);
    }

    private void ScrollChatToEnd()
    {
        _ = Dispatcher.InvokeAsync(
            ChatMessagesScroll.ScrollToEnd,
            DispatcherPriority.Background);
    }

    private void SetChatStatus(string message, bool isError)
    {
        ChatStatusText.Text = message;
        ChatStatusText.SetResourceReference(TextBlock.ForegroundProperty,
            isError ? "DangerHoverBrush" : "SuccessBrush");
        ChatStatusText.Visibility = Visibility.Visible;
    }

    private void ChatService_RealtimeError(string message)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_activeFriendId.HasValue)
            {
                SetChatStatus($"Gerçek zamanlı sohbet hatası: {message}", isError: true);
            }
            else
            {
                SetStatus($"Gerçek zamanlı sohbet hatası: {message}", isError: true);
            }
        });
    }

    private void CopyFriendCodeButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(FriendCodeText.Text);
            SetStatus("Arkadaşlık kodu panoya kopyalandı.", isError: false);
        }
        catch (Exception exception)
        {
            SetStatus($"Arkadaşlık kodu kopyalanamadı: {exception.Message}", isError: true);
        }
    }

    private async void ChooseProfileAvatarButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isUploadingProfileAvatar)
        {
            return;
        }

        if (_friendService is null || _currentUserId is null)
        {
            SetStatus("Profil resmi yüklemek için önce sosyal hesabınıza giriş yapın.", isError: true);
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Profil resmi seç",
            Filter = "Profil resimleri|*.png;*.jpg;*.jpeg;*.webp",
            Multiselect = false,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        try
        {
            var fileInfo = new FileInfo(dialog.FileName);
            if (fileInfo.Length is <= 0 or > 5 * 1024 * 1024)
            {
                SetStatus("Profil resmi 5 MB boyut sınırını aşmamalıdır.", isError: true);
                return;
            }

            _isUploadingProfileAvatar = true;
            SetBusy(true);
            ChooseProfileAvatarButton.Content = "Yükleniyor...";
            var profile = await _friendService.UploadProfileAvatarAsync(dialog.FileName);
            if (_currentUserId == profile.Id)
            {
                CurrentProfileAvatar.UserName = profile.Username;
                CurrentProfileAvatar.AvatarUrl = profile.AvatarUrl;
            }

            SetStatus("Profil resmi güncellendi.", isError: false);
        }
        catch (Exception exception)
        {
            SetStatus(exception.Message, isError: true);
        }
        finally
        {
            _isUploadingProfileAvatar = false;
            SetBusy(false);
            ChooseProfileAvatarButton.Content = "Profil Resmi Seç";
        }
    }

    private async Task RunBusyAsync(Func<Task> action)
    {
        if (_isBusy)
        {
            return;
        }

        var generation = _socialGeneration;
        await Dispatcher.InvokeAsync(() => SetBusy(true));
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            if (generation == _socialGeneration)
            {
                await Dispatcher.InvokeAsync(() => ShowError(exception.Message));
            }
        }
        finally
        {
            if (generation == _socialGeneration)
            {
                await Dispatcher.InvokeAsync(() => SetBusy(false));
            }
        }
    }

    private bool IsCurrentSocialGeneration(int generation) =>
        generation == _socialGeneration && _currentUser is not null;

    private void SetBusy(bool isBusy)
    {
        _isBusy = isBusy;
        SocialContent.IsEnabled = !isBusy;
    }

    private void SetStatus(string message, bool isError)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => SetStatus(message, isError));
            return;
        }

        StatusText.Text = message;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty,
            isError ? "DangerHoverBrush" : "SuccessBrush");
        StatusText.Visibility = Visibility.Visible;
    }

    private void UpdateEmptyStates()
    {
        SearchEmptyText.Visibility = _searchResults.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (_searchResults.Count == 0 && string.IsNullOrEmpty(SearchEmptyText.Text))
        {
            SearchEmptyText.Text = "Arama sonuçları burada görünecek.";
        }

        RequestsEmptyText.Visibility = _incomingRequests.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        FriendsEmptyText.Visibility = _friends.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private static string FormatFriendCode(string friendCode)
    {
        var digits = friendCode.Trim().TrimStart('#');
        return $"#{digits}";
    }

    private static void ReplaceItems<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    private sealed record ChatMessageItem(
        Guid Id,
        string Content,
        DateTimeOffset CreatedAt,
        bool IsMine,
        DateTime? ReadAt)
    {
        public string DisplayTime => CreatedAt.ToLocalTime().ToString("HH:mm");
        public string ReceiptMark => IsMine ? ReadAt.HasValue ? "✓✓" : "✓" : string.Empty;
    }
}
