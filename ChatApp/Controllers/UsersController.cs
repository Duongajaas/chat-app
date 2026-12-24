using System.Security.Claims;
using ChatApp.Common;
using ChatApp.Data;
using ChatApp.DTOs;
using ChatApp.Media;
using ChatApp.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace ChatApp.Controllers;

[ApiController]
[Route("api/users")]
[Authorize]
public class UsersController : ControllerBase
{
    private readonly AppDbContext _db;

    public UsersController(AppDbContext db)
    {
        _db = db;
    }

    [HttpGet("me")]
    public async Task<ActionResult<UserResponse>> GetMe()
    {
        var user = await _db.Users.FindAsync(CurrentUserId);
        if (user is null) return NotFound();

        return Ok(new UserResponse(user.Id, user.Username, user.Email, user.Phone, user.FullName, user.AvatarUrl, user.Bio, user.IsVerified, user.Role, user.IsFlagged));
    }

    [HttpPut("me"), EnableRateLimiting("chat-write")]
    public async Task<ActionResult<UserResponse>> UpdateMe(UpdateProfileRequest request)
    {
        var user = await _db.Users.FindAsync(CurrentUserId);
        if (user is null) return NotFound();

        user.FullName = request.FullName.Trim();
        user.Bio = string.IsNullOrWhiteSpace(request.Bio) ? null : request.Bio.Trim();
        if (!string.IsNullOrWhiteSpace(request.AvatarUrl))
            user.AvatarUrl = request.AvatarUrl.Trim();
        user.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();

        return Ok(new UserResponse(user.Id, user.Username, user.Email, user.Phone, user.FullName, user.AvatarUrl, user.Bio, user.IsVerified, user.Role, user.IsFlagged));
    }

    [HttpPost("me/avatar")]
    [EnableRateLimiting("media-upload")]
    [RequestSizeLimit(UserAvatar.MaxBytes + 65536)]
    [RequestFormLimits(MultipartBodyLengthLimit = UserAvatar.MaxBytes + 65536)]
    public async Task<ActionResult<UserResponse>> UploadAvatar([FromForm] IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            throw AppException.BadRequest("Chọn ảnh JPEG, PNG hoặc WebP để làm ảnh đại diện.");
        if (file.Length > UserAvatar.MaxBytes)
            throw new AppException("Ảnh đại diện phải nhỏ hơn hoặc bằng 5 MB.", 413);

        using var output = new MemoryStream((int)file.Length);
        await file.CopyToAsync(output, ct);
        if (output.Length == 0 || output.Length > UserAvatar.MaxBytes)
            throw AppException.BadRequest("Ảnh đại diện không hợp lệ hoặc vượt quá 5 MB.");
        var content = output.ToArray();
        var contentType = MediaValidation.Detect(content);
        if (contentType is not ("image/jpeg" or "image/png" or "image/webp"))
            throw AppException.BadRequest("Ảnh đại diện chỉ hỗ trợ JPEG, PNG hoặc WebP.");

        var userId = CurrentUserId;
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        await ConversationLock.AcquireKeyAsync(_db, $"user-avatar:{userId:N}", ct);
        var user = await _db.Users.SingleOrDefaultAsync(u => u.Id == userId && u.IsActive && u.DeletedAt == null, ct);
        if (user is null) return NotFound();

        var avatar = await _db.UserAvatars.SingleOrDefaultAsync(a => a.UserId == userId, ct);
        if (avatar is null)
        {
            avatar = new UserAvatar { UserId = userId };
            _db.UserAvatars.Add(avatar);
        }
        avatar.Content = content;
        avatar.ContentType = contentType;
        avatar.Version = Guid.NewGuid();
        avatar.UpdatedAt = DateTime.UtcNow;
        user.AvatarUrl = $"/api/users/{userId:D}/avatar?v={avatar.Version:N}";
        user.UpdatedAt = avatar.UpdatedAt;
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return Ok(new UserResponse(user.Id, user.Username, user.Email, user.Phone, user.FullName, user.AvatarUrl, user.Bio, user.IsVerified));
    }

    [HttpPost("me/avatar")]
    [EnableRateLimiting("media-upload")]
    [RequestSizeLimit(UserAvatar.MaxBytes + 65536)]
    [RequestFormLimits(MultipartBodyLengthLimit = UserAvatar.MaxBytes + 65536)]
    public async Task<ActionResult<UserResponse>> UploadAvatar([FromForm] IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            throw AppException.BadRequest("Chọn ảnh JPEG, PNG hoặc WebP để làm ảnh đại diện.");
        if (file.Length > UserAvatar.MaxBytes)
            throw new AppException("Ảnh đại diện phải nhỏ hơn hoặc bằng 5 MB.", 413);

        using var output = new MemoryStream((int)file.Length);
        await file.CopyToAsync(output, ct);
        if (output.Length == 0 || output.Length > UserAvatar.MaxBytes)
            throw AppException.BadRequest("Ảnh đại diện không hợp lệ hoặc vượt quá 5 MB.");
        var content = output.ToArray();
        var contentType = MediaValidation.Detect(content);
        if (contentType is not ("image/jpeg" or "image/png" or "image/webp"))
            throw AppException.BadRequest("Ảnh đại diện chỉ hỗ trợ JPEG, PNG hoặc WebP.");

        var userId = CurrentUserId;
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        await ConversationLock.AcquireKeyAsync(_db, $"user-avatar:{userId:N}", ct);
        var user = await _db.Users.SingleOrDefaultAsync(u => u.Id == userId && u.IsActive && u.DeletedAt == null, ct);
        if (user is null) return NotFound();

        var avatar = await _db.UserAvatars.SingleOrDefaultAsync(a => a.UserId == userId, ct);
        if (avatar is null)
        {
            avatar = new UserAvatar { UserId = userId };
            _db.UserAvatars.Add(avatar);
        }
        avatar.Content = content;
        avatar.ContentType = contentType;
        avatar.Version = Guid.NewGuid();
        avatar.UpdatedAt = DateTime.UtcNow;
        user.AvatarUrl = $"/api/users/{userId:D}/avatar?v={avatar.Version:N}";
        user.UpdatedAt = avatar.UpdatedAt;
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return Ok(new UserResponse(user.Id, user.Username, user.Email, user.Phone, user.FullName, user.AvatarUrl, user.Bio, user.IsVerified));
    }

    [HttpGet("{userId:guid}/avatar")]
    [AllowAnonymous]
    [EnableRateLimiting("media-read")]
    public async Task<IActionResult> GetAvatar(Guid userId, CancellationToken ct)
    {
        var avatar = await _db.UserAvatars.AsNoTracking()
            .Where(a => a.UserId == userId && _db.Users.Any(u => u.Id == userId && u.IsActive && u.DeletedAt == null))
            .SingleOrDefaultAsync(ct);
        if (avatar is null) return NotFound();

        Response.Headers.CacheControl = "public,max-age=300";
        return File(avatar.Content, avatar.ContentType, lastModified: avatar.UpdatedAt,
            entityTag: new EntityTagHeaderValue($"\"{avatar.Version:N}\""));
    }

    private Guid CurrentUserId
    {
        get
        {
            var raw = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
            return Guid.Parse(raw!);
        }
    }
}
