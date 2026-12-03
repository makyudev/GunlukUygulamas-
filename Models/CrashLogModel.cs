using Supabase.Postgrest.Attributes;
using Supabase.Postgrest.Models;

namespace GunlukUygulamasi.Models;

[Table("crash_logs")]
public sealed class CrashLogModel : BaseModel
{
    [Column("user_id")]
    public Guid? UserId { get; set; }

    [Column("app_version")]
    public string AppVersion { get; set; } = string.Empty;

    [Column("os_info")]
    public string OsInfo { get; set; } = string.Empty;

    [Column("source")]
    public string Source { get; set; } = string.Empty;

    [Column("error_message")]
    public string ErrorMessage { get; set; } = string.Empty;

    [Column("stack_trace")]
    public string StackTrace { get; set; } = string.Empty;
}
