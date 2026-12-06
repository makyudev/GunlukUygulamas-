using System.Text.Json.Serialization;

namespace GunlukUygulamasi.Models;

public class AppSettings
{
    public string DiaryName { get; set; } = "Kişisel Günlüğüm";
    public string PasswordHint { get; set; } = string.Empty;
    public double EditorFontSize { get; set; } = 15.0;
    public string EditorFontFamily { get; set; } = "Segoe UI";
    public bool SortNewestFirst { get; set; } = true;
    public bool ConfirmDelete { get; set; } = true;
    public string? ManualCity { get; set; } = string.Empty;
    public bool AutoWeatherBadge { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public bool DailyReminderEnabled { get; set; }
    public bool NotificationSoundEnabled { get; set; } = true;
    public bool GuideDismissed { get; set; }
    public string ReminderTime { get; set; } = "21:00";
    public string ThemeName { get; set; } = "Gece Mavisi";
    [JsonPropertyName("ShowMiniAquarium")]
    public bool ShowSidebarWidget { get; set; } = true;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public SidebarWidgetKind SidebarWidget { get; set; } = SidebarWidgetKind.Campfire;
    public string AquariumFishName { get; set; } = "Maviş";
    public int AquariumFeedCount { get; set; }
    public string? SupabaseSession { get; set; }
    public string? SupabaseUsername { get; set; }
    public List<string> NotifiedSocialItems { get; set; } = [];
}

public enum SidebarWidgetKind
{
    Campfire,
    Aquarium
}
