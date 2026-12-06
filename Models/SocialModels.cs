using Supabase.Postgrest.Attributes;
using Supabase.Postgrest.Models;

namespace GunlukUygulamasi.Models;

[Table("profiles")]
public sealed class ProfileModel : BaseModel
{
    [PrimaryKey("id", true)]
    public Guid Id { get; set; }

    [Column("username")]
    public string Username { get; set; } = string.Empty;

    [Column("friend_code")]
    public string FriendCode { get; set; } = string.Empty;

    [Column("avatar_url")]
    public string? AvatarUrl { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }
}

[Table("friendships")]
public sealed class FriendshipModel : BaseModel
{
    [PrimaryKey("id", false)]
    public Guid Id { get; set; }

    [Column("requester_id")]
    public Guid RequesterId { get; set; }

    [Column("addressee_id")]
    public Guid AddresseeId { get; set; }

    [Column("status")]
    public string Status { get; set; } = string.Empty;

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }
}

[Table("messages")]
public sealed class ChatMessage : BaseModel
{
    [PrimaryKey("id", false)]
    public Guid Id { get; set; }

    [Column("sender_id")]
    public Guid SenderId { get; set; }

    [Column("receiver_id")]
    public Guid ReceiverId { get; set; }

    [Column("content")]
    public string Content { get; set; } = string.Empty;

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("read_at")]
    public DateTime? ReadAt { get; set; }
}

public sealed record IncomingFriendRequest(FriendshipModel Friendship, ProfileModel Profile);

public sealed record FriendListItem(FriendshipModel Friendship, ProfileModel Profile);

public sealed record SocialNotification(string Key, string Title, string Message);
