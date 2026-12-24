using System.Security.Claims;
using System.Text;
using ChatApp.Common;
using ChatApp.Data;
using ChatApp.DTOs;
using ChatApp.Media;
using ChatApp.Models;
using ChatApp.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace ChatApp.Controllers;

[ApiController, Authorize]
public class FilesController(AppDbContext db, IPrivateMediaStorage storage) : ControllerBase
{
    private Guid UserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpPost("api/files/upload"), EnableRateLimiting("media-upload")]
    [RequestSizeLimit(MediaValidation.MaxBytes + 65536)]
    [RequestFormLimits(MultipartBodyLengthLimit = MediaValidation.MaxBytes)]
    public async Task<IActionResult> Upload(IFormFile file, CancellationToken ct)
    {
        var asset = await StoreAsync(file, false, ct);
        return Ok(new { assetId = asset.Id, url = "/api/media/assets/" + asset.Id, fileName = asset.FileName, contentType = asset.ContentType });
    }

    [HttpPost("api/expressions/custom-stickers"), EnableRateLimiting("media-upload")]
    [RequestSizeLimit(MediaValidation.MaxBytes + 65536)]
    [RequestFormLimits(MultipartBodyLengthLimit = MediaValidation.MaxBytes)]
    public async Task<ActionResult<ExpressionMedia>> CreateSticker(IFormFile file, CancellationToken ct) =>
        Ok(ExpressionCatalog.CustomSticker(await StoreAsync(file, true, ct)));

    [HttpGet("api/expressions/custom-stickers"), EnableRateLimiting("media-read")]
    public async Task<ActionResult<ExpressionMedia[]>> ListStickers(CancellationToken ct)
    {
        var assets = await db.PrivateMediaAssets.AsNoTracking()
            .Where(a => a.OwnerId == UserId && a.Uploaded && a.StickerName != null)
            .OrderByDescending(a => a.CreatedAt).ThenBy(a => a.Id).ToListAsync(ct);
        Response.Headers.CacheControl = "private, no-store";
        return Ok(assets.Select(ExpressionCatalog.CustomSticker).ToArray());
    }

    [HttpGet("api/expressions/custom-stickers/{assetId:guid}/image"), EnableRateLimiting("media-read")]
    public async Task<IActionResult> PreviewSticker(Guid assetId, CancellationToken ct)
    {
        var asset = await db.PrivateMediaAssets.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == assetId && a.OwnerId == UserId && a.Uploaded && a.StickerName != null, ct)
            ?? throw AppException.NotFound("Sticker không khả dụng.");
        var bytes = await storage.DownloadAsync(asset.StorageKey, asset.Length, ct);
        if (!await SessionAccess.IsActiveAsync(db, User, ct)) throw AppException.NotFound("Sticker không khả dụng.");
        SetPrivateDownloadHeaders();
        return File(bytes, asset.ContentType);
    }

    private async Task<PrivateMediaAsset> StoreAsync(IFormFile file, bool asSticker, CancellationToken ct)
    {
        if (file == null || file.Length is <= 0 or > MediaValidation.MaxBytes) throw AppException.BadRequest("File phải có dung lượng từ 1 byte đến 8 MB.");
        using var output = new MemoryStream();
        await file.CopyToAsync(output, ct);
        var bytes = output.ToArray();
        if (bytes.LongLength != file.Length || bytes.Length > MediaValidation.MaxBytes) throw AppException.BadRequest("Dung lượng file không hợp lệ.");
        var name = Path.GetFileName(file.FileName.Replace('\\', '/'));
        if (name.Length > 200) name = name[^200..];
        name = new string(name.Where(c => !char.IsControl(c)).ToArray());
        // The sanitized name only disambiguates container formats (docx vs zip); content is still verified.
        var type = asSticker ? MediaValidation.Detect(bytes) : MediaValidation.Detect(bytes, name);
        if (asSticker && type is not ("image/jpeg" or "image/png" or "image/webp"))
            throw AppException.BadRequest("Sticker phải là ảnh JPEG, PNG hoặc WebP.");
        var asset = new PrivateMediaAsset { OwnerId = UserId, FileName = name, ContentType = type, Length = bytes.Length };
        if (asSticker)
        {
            var stickerName = Path.GetFileNameWithoutExtension(name).Trim();
            asset.StickerName = string.IsNullOrEmpty(stickerName) ? "Sticker của tôi" : string.Concat(stickerName.EnumerateRunes().Take(40));
        }
        asset.StorageKey = "chatapp_private/" + asset.Id.ToString("N");
        // Reserve quota before contacting storage, shared across API instances.
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await ConversationLock.AcquireKeyAsync(db, "media-upload:" + UserId, ct);
            var since = DateTime.UtcNow.AddDays(-1);
            var used = await db.PrivateMediaAssets.Where(a => a.OwnerId == UserId && a.CreatedAt > since).SumAsync(a => (long?)a.Length, ct) ?? 0;
            if (used + asset.Length > 100L * 1024 * 1024) throw AppException.TooManyRequests("Đã đạt giới hạn upload 100 MB trong 24 giờ.");
            db.PrivateMediaAssets.Add(asset);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        await storage.UploadAsync(asset.StorageKey, bytes, ct);
        asset.Uploaded = true;
        await db.SaveChangesAsync(ct);
        Response.Headers.CacheControl = "no-store";
        return asset;
    }

    [HttpGet("api/messages/{messageId:guid}/attachments/{attachmentId:guid}"), EnableRateLimiting("media-read")]
    public async Task<IActionResult> Download(Guid messageId, Guid attachmentId, CancellationToken ct)
    {
        var conversation = await db.Messages.Where(m => m.Id == messageId).Select(m => (Guid?)m.ConversationId).SingleOrDefaultAsync(ct)
            ?? throw AppException.NotFound("Media không khả dụng.");
        var reader = new MessageReader(db);
        await reader.EnsureMembershipAsync(UserId, conversation, ct);
        if (!await reader.Visible(UserId, conversation).AnyAsync(m => m.Id == messageId && m.DeletedAt == null, ct))
            throw AppException.NotFound("Media không khả dụng.");
        var key = await db.MessageAttachments.Where(a => a.Id == attachmentId && a.MessageId == messageId).Select(a => a.StorageKey).SingleOrDefaultAsync(ct);
        var asset = await db.PrivateMediaAssets.SingleOrDefaultAsync(a => a.StorageKey == key && a.Uploaded, ct)
            ?? throw AppException.NotFound("Media không khả dụng.");
        var bytes = await storage.DownloadAsync(asset.StorageKey, asset.Length, ct);
        // A recall, hide or session revocation may have happened during the storage request.
        if (!await SessionAccess.IsActiveAsync(db, User, ct) ||
            !await reader.Visible(UserId, conversation).AnyAsync(m => m.Id == messageId && m.DeletedAt == null, ct))
            throw AppException.NotFound("Media không khả dụng.");
        SetPrivateDownloadHeaders();
        return File(bytes, asset.ContentType, asset.FileName);
    }

    private void SetPrivateDownloadHeaders()
    {
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
    }
}
