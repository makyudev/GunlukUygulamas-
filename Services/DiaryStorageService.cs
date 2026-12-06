using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Security;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using GunlukUygulamasi.Models;

namespace GunlukUygulamasi.Services;

public class DiaryStorageService
{
    private static readonly byte[] FileMagic = "DIARY1"u8.ToArray();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        Converters = { new SafeDateTimeConverter() }
    };

    public string DataDirectory { get; }
    public string EntriesFilePath { get; }
    public string SettingsFilePath { get; }
    public string PhotosDirectory { get; }

    public DiaryStorageService(string? dataDirectory = null)
    {
        DataDirectory = dataDirectory is null
            ? AppDataPaths.ApplicationDataDirectory
            : Path.GetFullPath(dataDirectory);
        try
        {
            Directory.CreateDirectory(DataDirectory);
            EntriesFilePath = Path.Combine(DataDirectory, "gunlukler.json");
            SettingsFilePath = Path.Combine(DataDirectory, "ayarlar.json");
            PhotosDirectory = Path.Combine(DataDirectory, "Fotograflar");
            Directory.CreateDirectory(PhotosDirectory);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new InvalidOperationException(
                $"Uygulama veri klasörü hazırlanamadı: {DataDirectory}",
                exception);
        }
    }

    public List<DiaryEntry> LoadEntries(byte[] encryptionKey)
    {
        byte[] fileBytes;
        try
        {
            fileBytes = File.ReadAllBytes(EntriesFilePath);
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new InvalidOperationException("Günlük dosyası okunamadı.", exception);
        }

        if (fileBytes.Length == 0)
        {
            return [];
        }

        if (fileBytes.AsSpan().StartsWith(FileMagic))
        {
            var clearBytes = Decrypt(fileBytes, encryptionKey);
            try
            {
                return JsonSerializer.Deserialize<List<DiaryEntry>>(clearBytes, JsonOptions) ?? [];
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clearBytes);
            }
        }

        var entries = JsonSerializer.Deserialize<List<DiaryEntry>>(fileBytes, JsonOptions) ?? [];
        SaveEntries(entries, encryptionKey);
        return entries;
    }

    public void SaveEntries(IEnumerable<DiaryEntry> entries, byte[] encryptionKey)
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            var clearBytes = JsonSerializer.SerializeToUtf8Bytes(entries, JsonOptions);
            try
            {
                var encryptedBytes = Encrypt(clearBytes, encryptionKey);
                try
                {
                    WriteAtomically(EntriesFilePath, encryptedBytes);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(encryptedBytes);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clearBytes);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new InvalidOperationException("Şifreli günlük dosyası kaydedilemedi.", exception);
        }
    }

    public string CopyPhotoToStorage(string sourcePath)
    {
        try
        {
            Directory.CreateDirectory(PhotosDirectory);
            var extension = Path.GetExtension(sourcePath);
            var destinationPath = Path.Combine(PhotosDirectory, $"{Guid.NewGuid():N}{extension}");
            File.Copy(sourcePath, destinationPath);
            return destinationPath;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new InvalidOperationException("Fotoğraf günlük klasörüne kopyalanamadı.", exception);
        }
    }

    public AppSettings LoadSettings()
    {
        string json;
        try
        {
            json = File.ReadAllText(SettingsFilePath);
        }
        catch (FileNotFoundException)
        {
            return new AppSettings();
        }
        catch (DirectoryNotFoundException)
        {
            return new AppSettings();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new InvalidOperationException("Uygulama ayarları okunamadı.", exception);
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return new AppSettings();
        }

        return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
    }

    public void SaveSettings(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            WriteAtomically(SettingsFilePath, Encoding.UTF8.GetBytes(json));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new InvalidOperationException("Uygulama ayarları kaydedilemedi.", exception);
        }
    }

    private static byte[] Encrypt(byte[] clearBytes, byte[] key)
    {
        ValidateKey(key);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipherText = new byte[clearBytes.Length];
        using (var aes = new AesGcm(key, tag.Length))
        {
            aes.Encrypt(nonce, clearBytes, cipherText, tag, FileMagic);
        }

        var result = new byte[FileMagic.Length + nonce.Length + tag.Length + cipherText.Length];
        FileMagic.CopyTo(result, 0);
        nonce.CopyTo(result, FileMagic.Length);
        tag.CopyTo(result, FileMagic.Length + nonce.Length);
        cipherText.CopyTo(result, FileMagic.Length + nonce.Length + tag.Length);
        CryptographicOperations.ZeroMemory(cipherText);
        return result;
    }

    private static byte[] Decrypt(byte[] encryptedBytes, byte[] key)
    {
        ValidateKey(key);
        var headerLength = FileMagic.Length + 12 + 16;
        if (encryptedBytes.Length < headerLength)
        {
            throw new CryptographicException("Günlük dosyasının şifreli biçimi geçersiz.");
        }

        var nonce = encryptedBytes.AsSpan(FileMagic.Length, 12);
        var tag = encryptedBytes.AsSpan(FileMagic.Length + 12, 16);
        var cipherText = encryptedBytes.AsSpan(headerLength);
        var clearBytes = new byte[cipherText.Length];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Decrypt(nonce, cipherText, tag, clearBytes, FileMagic);
        }

        return clearBytes;
    }

    private static void ValidateKey(byte[] key)
    {
        if (key.Length != 32)
        {
            throw new CryptographicException("Günlük şifreleme anahtarı geçersiz.");
        }
    }

    private static void WriteAtomically(string path, byte[] bytes)
    {
        var tempPath = path + ".tmp";
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private sealed class SafeDateTimeConverter : JsonConverter<DateTime>
    {
        private static readonly CultureInfo TurkishCulture = CultureInfo.GetCultureInfo("tr-TR");

        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                var value = reader.GetString();
                if (DateTime.TryParse(
                        value,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out var parsedDate) ||
                    DateTime.TryParse(
                        value,
                        TurkishCulture,
                        DateTimeStyles.AllowWhiteSpaces,
                        out parsedDate))
                {
                    return parsedDate;
                }

                return DateTime.MinValue;
            }

            return DateTime.MinValue;
        }

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }
}
