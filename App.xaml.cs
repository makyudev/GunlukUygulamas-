using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Application = System.Windows.Application;
using GunlukUygulamasi.Services;

namespace GunlukUygulamasi;

public partial class App : Application
{
    private static int _isShowingCrashDialog;

    public App()
    {
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        var trCulture = new CultureInfo("tr-TR");
        Thread.CurrentThread.CurrentCulture = trCulture;
        Thread.CurrentThread.CurrentUICulture = trCulture;
        CultureInfo.DefaultThreadCurrentCulture = trCulture;
        CultureInfo.DefaultThreadCurrentUICulture = trCulture;

        FrameworkElement.LanguageProperty.OverrideMetadata(
            typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(trCulture.IetfLanguageTag)));

        base.OnStartup(e);

        try
        {
            var settings = new DiaryStorageService().LoadSettings();
            var themeName = ThemeService.IsKnownTheme(settings.ThemeName)
                ? settings.ThemeName
                : ThemeService.NightBlue;
            new ThemeService(this).ApplyTheme(themeName, weather: null, DateTime.Now);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceError("Başlangıç teması yüklenemedi: {0}", exception);
        }

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        const string source = "DispatcherUnhandledException";

        var canContinue = CanContinueAfterDispatcherException(e.Exception);
        e.Handled = canContinue;

        if (canContinue)
        {
            _ = CrashReportService.ReportCrashAsync(e.Exception, source);
        }
        else
        {
            SendCrashReportAndWait(e.Exception, source);
        }

        if (Interlocked.Exchange(ref _isShowingCrashDialog, 1) != 0)
        {
            return;
        }

        try
        {
            var warningText = canContinue
                ? "Beklenmeyen bir sorun oluştu. Uygulama çalışmaya devam etmeyi deneyecek. " +
                  "Sorun tekrarlanırsa Günlük Uygulaması klasöründeki crash.log dosyasını destek ekibiyle paylaşın."
                : "Beklenmeyen kritik bir sorun oluştu ve uygulamanın kapatılması gerekiyor. " +
                  "Ayrıntılar Günlük Uygulaması klasöründeki crash.log dosyasına kaydedildi.";

            var owner = MainWindow is { IsVisible: true } ? MainWindow : null;
            if (owner is not null)
            {
                MessageBox.Show(
                    owner,
                    warningText,
                    "Günlük Uygulaması",
                    MessageBoxButton.OK,
                    canContinue ? MessageBoxImage.Warning : MessageBoxImage.Error);
            }
            else
            {
                MessageBox.Show(
                    warningText,
                    "Günlük Uygulaması",
                    MessageBoxButton.OK,
                    canContinue ? MessageBoxImage.Warning : MessageBoxImage.Error);
            }
        }
        catch (Exception dialogException)
        {
            CrashReportService.WriteLocalLog(dialogException, "DispatcherUnhandledException kullanıcı uyarısı");
        }
        finally
        {
            Interlocked.Exchange(ref _isShowingCrashDialog, 0);
        }
    }

    private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception
            ?? new InvalidOperationException($"İşlenmeyen hata nesnesi: {e.ExceptionObject}");
        var source = $"AppDomain.CurrentDomain.UnhandledException (IsTerminating={e.IsTerminating})";
        SendCrashReportAndWait(exception, source);
    }

    private static void TaskScheduler_UnobservedTaskException(
        object? sender,
        UnobservedTaskExceptionEventArgs e)
    {
        const string source = "TaskScheduler.UnobservedTaskException";
        e.SetObserved();
        _ = CrashReportService.ReportCrashAsync(e.Exception, source);
    }

    private bool CanContinueAfterDispatcherException(Exception exception) =>
        MainWindow is not null &&
        exception is not OutOfMemoryException
            and not AccessViolationException
            and not AppDomainUnloadedException
            and not BadImageFormatException
            and not InvalidProgramException;

    private static void SendCrashReportAndWait(Exception exception, string source)
    {
        try
        {
            CrashReportService.ReportCrashAsync(exception, source)
                .Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception reportWaitException)
        {
            System.Diagnostics.Trace.TraceError(
                "Kritik hata raporu beklenirken sorun oluştu: {0}",
                reportWaitException.Message);
        }
    }
}


