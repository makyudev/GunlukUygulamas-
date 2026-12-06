using System.Net.Mail;
using System.Windows;
using System.Windows.Controls;
using GunlukUygulamasi.Models;
using GunlukUygulamasi.Services;

namespace GunlukUygulamasi;

public partial class AuthView : UserControl
{
    private bool _isSignUp;
    private bool _isPasswordVisible;
    private bool _isBusy;
    private AuthService? _authService;

    public AuthService? AuthService
    {
        get => _authService;
        set
        {
            if (ReferenceEquals(_authService, value))
            {
                return;
            }

            if (_authService is not null)
            {
                _authService.AuthStateChanged -= AuthService_AuthStateChanged;
            }

            _authService = value;
            SocialContent.AuthService = value;
            if (_authService is not null)
            {
                _authService.AuthStateChanged += AuthService_AuthStateChanged;
            }
        }
    }

    public event Action<AuthUser?>? AuthenticationChanged;
    public event Action<int>? BadgeCountChanged;
    public event Action<SocialNotification>? NotificationRequested;

    public AuthView()
    {
        InitializeComponent();
        SocialContent.BadgeCountChanged += SocialContent_BadgeCountChanged;
        SocialContent.NotificationRequested += SocialContent_NotificationRequested;
    }

    public void ShowUser(AuthUser? user)
    {
        SignedOutPanel.Visibility = user is null ? Visibility.Visible : Visibility.Collapsed;
        SignedInPanel.Visibility = user is null ? Visibility.Collapsed : Visibility.Visible;
        SocialContent.ShowUser(user);
        if (user is null)
        {
            AuthCard.MaxWidth = 480;
            AuthCard.Padding = new Thickness(38);
            AuthCard.Margin = new Thickness(0);
            AuthCard.VerticalAlignment = VerticalAlignment.Center;
        }
        else
        {
            AuthCard.MaxWidth = 1120;
            AuthCard.Padding = new Thickness(16);
            AuthCard.Margin = new Thickness(18);
            AuthCard.VerticalAlignment = VerticalAlignment.Stretch;
        }
    }

    public void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void SignInModeButton_Click(object sender, RoutedEventArgs e) => SetMode(isSignUp: false);

    private void SignUpModeButton_Click(object sender, RoutedEventArgs e) => SetMode(isSignUp: true);

    private async void SubmitButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        var email = EmailTextBox.Text.Trim();
        var password = _isPasswordVisible ? VisiblePasswordTextBox.Text : PasswordBox.Password;
        var username = UsernameTextBox.Text.Trim();
        if (!MailAddress.TryCreate(email, out _))
        {
            ShowError("Geçerli bir e-posta adresi girin.");
            EmailTextBox.Focus();
            return;
        }

        if (password.Length < 6)
        {
            ShowError("Şifre en az 6 karakter olmalıdır.");
            PasswordBox.Focus();
            return;
        }

        if (_isSignUp && string.IsNullOrWhiteSpace(username))
        {
            ShowError("Kullanıcı adı alanı boş bırakılamaz.");
            UsernameTextBox.Focus();
            return;
        }

        if (AuthService is null)
        {
            ShowError("Kimlik doğrulama hizmeti başlatılamadı.");
            return;
        }

        SetBusy(true);
        ErrorText.Visibility = Visibility.Collapsed;
        try
        {
            var user = _isSignUp
                ? await AuthService.SignUpAsync(email, password, username)
                : await AuthService.SignInAsync(email, password);
            if (user is null)
            {
                SetMode(isSignUp: false);
                ShowError("Hesabınız oluşturuldu. Giriş yapabilmek için e-posta adresinizi doğrulayın.");
                return;
            }

        }
        catch (Exception exception)
        {
            await Dispatcher.InvokeAsync(() => ShowAuthError(AuthService.GetDetailedError(exception)));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void PasswordVisibilityButton_Click(object sender, RoutedEventArgs e)
    {
        _isPasswordVisible = !_isPasswordVisible;
        if (_isPasswordVisible)
        {
            VisiblePasswordTextBox.Text = PasswordBox.Password;
            PasswordBox.Visibility = Visibility.Collapsed;
            VisiblePasswordTextBox.Visibility = Visibility.Visible;
            VisiblePasswordTextBox.Focus();
            VisiblePasswordTextBox.CaretIndex = VisiblePasswordTextBox.Text.Length;
        }
        else
        {
            PasswordBox.Password = VisiblePasswordTextBox.Text;
            VisiblePasswordTextBox.Visibility = Visibility.Collapsed;
            PasswordBox.Visibility = Visibility.Visible;
            PasswordBox.Focus();
        }
    }

    private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_isPasswordVisible)
        {
            VisiblePasswordTextBox.Text = PasswordBox.Password;
        }
    }

    private void VisiblePasswordTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isPasswordVisible)
        {
            PasswordBox.Password = VisiblePasswordTextBox.Text;
        }
    }

    private void SetMode(bool isSignUp)
    {
        _isSignUp = isSignUp;
        UsernameField.Visibility = isSignUp ? Visibility.Visible : Visibility.Collapsed;
        SubmitButtonText.Text = isSignUp ? "Kayıt Ol" : "Giriş Yap";
        SetModeButtonStyle(SignInModeButton, isActive: !isSignUp);
        SetModeButtonStyle(SignUpModeButton, isActive: isSignUp);
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void AuthService_AuthStateChanged(AuthStateChangedEventArgs state)
    {
        void ApplyState()
        {
            if (state.Error is not null)
            {
                ShowUser(state.User);
                ShowAuthError(state.Error);
                return;
            }

            ShowUser(state.User);
            AuthenticationChanged?.Invoke(state.User);
        }

        if (Dispatcher.CheckAccess())
        {
            ApplyState();
        }
        else
        {
            _ = Dispatcher.InvokeAsync(ApplyState);
        }
    }

    private void SocialContent_BadgeCountChanged(int count) => BadgeCountChanged?.Invoke(count);

    private void SocialContent_NotificationRequested(SocialNotification notification) =>
        NotificationRequested?.Invoke(notification);

    private void ShowAuthError(string message)
    {
        if (SignedInPanel.Visibility == Visibility.Visible)
        {
            SocialContent.ShowError(message);
        }
        else
        {
            ShowError(message);
        }
    }

    private static void SetModeButtonStyle(Button button, bool isActive)
    {
        button.SetResourceReference(Control.BackgroundProperty,
            isActive ? "AccentSoftBrush" : "BgSurfaceBrush");
        button.SetResourceReference(Control.ForegroundProperty,
            isActive ? "TextPrimaryBrush" : "TextSecondaryBrush");
    }

    private void SetBusy(bool isBusy)
    {
        _isBusy = isBusy;
        SubmitButton.IsEnabled = !isBusy;
        SignInModeButton.IsEnabled = !isBusy;
        SignUpModeButton.IsEnabled = !isBusy;
        EmailTextBox.IsEnabled = !isBusy;
        UsernameTextBox.IsEnabled = !isBusy;
        PasswordBox.IsEnabled = !isBusy;
        VisiblePasswordTextBox.IsEnabled = !isBusy;
        PasswordVisibilityButton.IsEnabled = !isBusy;
    }
}
