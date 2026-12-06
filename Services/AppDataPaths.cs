using System;
using System.IO;

namespace GunlukUygulamasi.Services;

internal static class AppDataPaths
{
    private const string ApplicationFolderName = "GunlukUygulamasi";

    public static string ApplicationDataDirectory =>
        EnsureDirectory(Path.Combine(GetLocalApplicationDataRoot(), ApplicationFolderName));

    public static string CacheDirectory =>
        EnsureDirectory(Path.Combine(ApplicationDataDirectory, "Cache"));

    private static string GetLocalApplicationDataRoot()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(userProfile))
            {
                throw new InvalidOperationException(
                    "Windows kullanıcı profili bulunamadı; uygulama verilerinin kaydedileceği klasör belirlenemedi.");
            }

            localAppData = Path.Combine(userProfile, "AppData", "Local");
        }

        return EnsureDirectory(Path.GetFullPath(localAppData));
    }

    private static string EnsureDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            return path;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new InvalidOperationException(
                $"Uygulama veri klasörü oluşturulamadı: {path}",
                exception);
        }
    }
}
