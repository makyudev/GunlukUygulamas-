using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace GunlukUygulamasi.Controls;

public partial class CampfireAnimationControl : UserControl
{
    private const int FrameWidth = 32;
    private const int FrameHeight = 32;
    private readonly BitmapSource[] _frames;
    private readonly DispatcherTimer _animationTimer;
    private int _frameIndex;

    public CampfireAnimationControl()
    {
        InitializeComponent();
        _frames = LoadFrames();
        CampfireImage.Source = _frames[0];

        _animationTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _animationTimer.Tick += AnimationTimer_Tick;
        Loaded += (_, _) => UpdateTimerState();
        Unloaded += (_, _) => _animationTimer.Stop();
        IsVisibleChanged += (_, _) => UpdateTimerState();
    }

    private static BitmapSource[] LoadFrames()
    {
        var spriteSheet = new BitmapImage();
        spriteSheet.BeginInit();
        spriteSheet.CacheOption = BitmapCacheOption.OnLoad;
        spriteSheet.UriSource = new Uri(
            "pack://application:,,,/GunlukUygulamasi;component/Assets/Small_sheet%20Outline.png",
            UriKind.Absolute);
        spriteSheet.EndInit();
        spriteSheet.Freeze();

        if (spriteSheet.PixelHeight != FrameHeight || spriteSheet.PixelWidth % FrameWidth != 0)
        {
            throw new InvalidDataException("Campfire sprite sheet must contain 32-pixel square frames.");
        }

        var frames = new BitmapSource[spriteSheet.PixelWidth / FrameWidth];
        for (var index = 0; index < frames.Length; index++)
        {
            var frame = new CroppedBitmap(
                spriteSheet,
                new Int32Rect(index * FrameWidth, 0, FrameWidth, FrameHeight));
            frame.Freeze();
            frames[index] = frame;
        }

        return frames;
    }

    private void UpdateTimerState()
    {
        if (IsLoaded && IsVisible)
        {
            _animationTimer.Start();
        }
        else
        {
            _animationTimer.Stop();
        }
    }

    private void AnimationTimer_Tick(object? sender, EventArgs e)
    {
        _frameIndex = (_frameIndex + 1) % _frames.Length;
        CampfireImage.Source = _frames[_frameIndex];
    }
}
