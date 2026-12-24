namespace ChatApp.Models;

public class UserAvatar
{
    public const int MaxBytes = 5 * 1024 * 1024;

    public Guid UserId { get; set; }
    public byte[] Content { get; set; } = [];
    public string ContentType { get; set; } = "";
    public Guid Version { get; set; } = Guid.NewGuid();
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
