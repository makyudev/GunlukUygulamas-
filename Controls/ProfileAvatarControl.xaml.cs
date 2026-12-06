using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using GunlukUygulamasi.Services;

namespace GunlukUygulamasi.Controls;

public partial class ProfileAvatarControl : UserControl
{
    private const int MaximumDownloadedImageSize = 5 * 1024 * 1024;
    private static readonly HttpClient ImageClient = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };
    private static readonly ConcurrentDictionary<string, Task<BitmapSource?>> ImageCache = new(StringComparer.Ordinal);
    private int _loadGeneration;

    public static readonly DependencyProperty UserNameProperty = DependencyProperty.Register(
        nameof(UserName),
        typeof(string),
        typeof(ProfileAvatarControl),
        new PropertyMetadata(string.Empty, OnAvatarPropertyChanged));

    public static readonly DependencyProperty AvatarUrlProperty = DependencyProperty.Register(
        nameof(AvatarUrl),
        typeof(string),
        typeof(ProfileAvatarControl),
        new PropertyMetadata(null, OnAvatarPropertyChanged));

    public string UserName
    {
        get => (string)GetValue(UserNameProperty);
        set => SetValue(UserNameProperty, value);
    }

    public string? AvatarUrl
    {
        get => (string?)GetValue(AvatarUrlProperty);
        set => SetValue(AvatarUrlProperty, value);
    }

    public ProfileAvatarControl()
    {
        InitializeComponent();
        Loaded += ProfileAvatarControl_Loaded;
    }

    private static void OnAvatarPropertyChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        if (e.Property == AvatarUrlProperty &&
            e.OldValue is string oldUrl &&
            !string.Equals(oldUrl, e.NewValue as string, StringComparison.Ordinal))
        {
            ImageCache.TryRemove(oldUrl, out _);
        }

        if (dependencyObject is ProfileAvatarControl control && control.IsLoaded)
        {
            control.LoadAvatar();
        }
    }

    private void ProfileAvatarControl_Loaded(object sender, RoutedEventArgs e) => LoadAvatar();

    private async void LoadAvatar()
    {
        var generation = ++_loadGeneration;
        var name = UserName?.Trim() ?? string.Empty;
        AvatarInitialText.Text = name.Length == 0 ? "?" : name[..1].ToUpperInvariant();
        AvatarInitialText.FontSize = Math.Max(12, ActualWidth * 0.42);
        AvatarEllipse.SetResourceReference(Shape.FillProperty, "AccentSoftBrush");

        var url = AvatarUrl?.Trim();
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            return;
        }

        Task<BitmapSource?>? imageTask = null;
        try
        {
            imageTask = ImageCache.GetOrAdd(url, _ => DownloadAvatarAsync(uri));
            var bitmap = await imageTask;
            if (bitmap is null)
            {
                RemoveCachedAvatar(url, imageTask);
                return;
            }

            if (generation != _loadGeneration || !IsLoaded)
            {
                return;
            }

            AvatarEllipse.Fill = new ImageBrush(bitmap)
            {
                Stretch = Stretch.UniformToFill
            };
            AvatarInitialText.Text = string.Empty;
        }
        catch (Exception)
        {
            if (imageTask is not null)
            {
                RemoveCachedAvatar(url, imageTask);
            }

            if (generation == _loadGeneration)
            {
                ShowInitialAvatar(name);
            }
        }
    }

    private static void RemoveCachedAvatar(string url, Task<BitmapSource?> imageTask)
    {
        ((ICollection<KeyValuePair<string, Task<BitmapSource?>>>)ImageCache)
            .Remove(new KeyValuePair<string, Task<BitmapSource?>>(url, imageTask));
    }

    private static async Task<BitmapSource?> DownloadAvatarAsync(Uri uri)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue
            {
                NoCache = true
            };
            using var response = await ImageClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaximumDownloadedImageSize)
            {
                return null;
            }

            await using var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var imageBytes = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (imageBytes.Length + read > MaximumDownloadedImageSize)
                {
                    return null;
                }

                await imageBytes.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
            }

            return await Task.Run(() => DecodeAvatar(imageBytes.ToArray())).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static BitmapSource DecodeAvatar(byte[] imageBytes)
    {
        var pngBytes = AvatarImageProcessor.NormalizeToPng(imageBytes, 128);
        var bitmap = new BitmapImage();
        using var pngStream = new MemoryStream(pngBytes);
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = pngStream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void ShowInitialAvatar(string name)
    {
        AvatarInitialText.Text = name.Length == 0 ? "?" : name[..1].ToUpperInvariant();
        AvatarEllipse.SetResourceReference(Shape.FillProperty, "AccentSoftBrush");
    }
}
