using ChatApp.Common;
using ChatApp.Data;
using ChatApp.DTOs;
using ChatApp.Models;
using Microsoft.EntityFrameworkCore;

namespace ChatApp.Services;

public class MessageReader(AppDbContext db, IMessageEncryptionService? encryption = null)
{
    private readonly IMessageEncryptionService _encryption = encryption ?? AesGcmMessageEncryptionService.Default;
    public async Task EnsureMembershipAsync(Guid user, Guid conversation, CancellationToken ct = default)
    {
        if (!await db.ConversationMembers.AnyAsync(m => m.UserId == user && m.ConversationId == conversation, ct))
            throw AppException.Forbidden("Không có quyền đọc hội thoại.");
    }

    public IQueryable<Message> Visible(Guid user, Guid conversation) =>
        MessageVisibility.Readable(db, user, conversation).Where(m =>
            (m.ExpiresAt == null || m.ExpiresAt > DateTime.UtcNow) &&
            !db.MessageDeletions.Any(d => d.MessageId == m.Id && d.UserId == user));

    public async Task<MessageSearchPage> SearchAsync(Guid user, Guid conversation, string? query, long? before, CancellationToken ct)
    {
        query = query?.Trim();
        if (string.IsNullOrEmpty(query) || query.Length > 120 || query.Contains('\0') || before <= 0)
            throw AppException.BadRequest("Từ khóa phải có từ 1 đến 120 ký tự và vị trí tìm kiếm phải hợp lệ.");
        await EnsureMembershipAsync(user, conversation, ct);

        const int pageSize = 20;
        var pattern = "%" + query.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        var matches = Visible(user, conversation).AsNoTracking().Where(m => m.DeletedAt == null &&
            m.Type != MessageType.CallLog && m.Content != null && EF.Functions.ILike(m.Content, pattern, "\\"));
        if (before.HasValue) matches = matches.Where(m => m.Sequence < before.Value);
        var items = await matches.OrderByDescending(m => m.Sequence).Take(pageSize + 1)
            .Select(m => new MessageSearchResult(m.Id, m.SenderId,
                db.Users.Where(u => u.Id == m.SenderId).Select(u => u.FullName).FirstOrDefault(),
                m.Sequence, m.Content!, m.CreatedAt)).ToListAsync(ct);
        var hasMore = items.Count > pageSize;
        if (hasMore) items.RemoveAt(pageSize);
        return new(items, hasMore ? items[^1].Sequence : null);
    }

    public async Task<List<MessageResponse>> AroundAsync(Guid user, Guid conversation, Guid messageId, CancellationToken ct)
    {
        await EnsureMembershipAsync(user, conversation, ct);
        var visible = Visible(user, conversation).AsNoTracking();
        var target = await visible.SingleOrDefaultAsync(m => m.Id == messageId && m.DeletedAt == null, ct)
            ?? throw AppException.NotFound("Tin nhắn không khả dụng.");
        const int contextSize = 15;
        var earlier = await visible.Where(m => m.Sequence < target.Sequence)
            .OrderByDescending(m => m.Sequence).Take(contextSize).ToListAsync(ct);
        var later = await visible.Where(m => m.Sequence > target.Sequence)
            .OrderBy(m => m.Sequence).Take(contextSize).ToListAsync(ct);
        earlier.Reverse();
        earlier.Add(target);
        earlier.AddRange(later);
        return await BuildAsync(user, conversation, earlier, ct);
    }

    public async Task<List<MessageResponse>> ReadAsync(Guid user, Guid conversation, Guid[] ids, CancellationToken ct = default)
    {
        await EnsureMembershipAsync(user, conversation, ct);
        if (ids.Length > 100) throw AppException.BadRequest("Tối đa 100 tin nhắn.");
        var rows = await Visible(user, conversation).AsNoTracking().Where(m => ids.Contains(m.Id)).OrderBy(m => m.Sequence).ToListAsync(ct);
        return await BuildAsync(user, conversation, rows, ct);
    }

    // Fixed query count per page; quotes are evaluated for this reader, never for the sender only.
    public async Task<List<MessageResponse>> BuildAsync(Guid user, Guid conversation, List<Message> rows, CancellationToken ct = default)
    {
        var ids = rows.Where(m => m.DeletedAt == null).Select(m => m.Id).ToArray();
        var replyIds = rows.Where(m => m.DeletedAt == null && m.ReplyToMessageId != null).Select(m => m.ReplyToMessageId!.Value).Distinct().ToArray();
        var originals = await Visible(user, conversation).AsNoTracking()
            .Where(m => replyIds.Contains(m.Id) && m.DeletedAt == null).ToDictionaryAsync(m => m.Id, ct);
        var senderIds = originals.Values.Concat(rows).Where(m => m.SenderId != null).Select(m => m.SenderId!.Value).Distinct().ToArray();
        var senders = await db.Users.Where(u => senderIds.Contains(u.Id)).Select(u => new { u.Id, u.FullName, u.Username }).ToDictionaryAsync(u => u.Id, ct);
        var mentions = await db.MessageMentions.Where(m => ids.Contains(m.MessageId)).ToListAsync(ct);
        var attachments = await db.MessageAttachments.Where(a => ids.Contains(a.MessageId) &&
            db.PrivateMediaAssets.Any(asset => asset.StorageKey == a.StorageKey && asset.Uploaded)).ToListAsync(ct);
        return rows.Select(m => {
            ReplyPreviewResponse? reply = null;
            if (m.DeletedAt == null && m.ReplyToMessageId is Guid replyId)
            {
                var original = originals.GetValueOrDefault(replyId);
                var isExpired = original?.ExpiresAt != null && original.ExpiresAt <= DateTime.UtcNow;
                var decOriginalContent = original != null ? _encryption.Decrypt(original.Content) : null;
                reply = original == null ? new(replyId, null, null, false) :
                    isExpired ? new(replyId, null, "Tin nhắn gốc đã hết hạn", false) :
                    new(replyId, original.SenderId is Guid sender ? senders.GetValueOrDefault(sender)?.FullName : null,
                        original.Type == MessageType.CallLog ? "Cuộc gọi" : original.Type == MessageType.Sticker ? "Sticker" : decOriginalContent is { Length: > 80 } text ? text[..80] + "…" : decOriginalContent, true, original.Sequence) :
                        original.Type == MessageType.Gif ? "GIF từ GIPHY" : original.Content is { Length: > 80 } text ? text[..80] + "…" : original.Content, true, original.Sequence);
            }
            return MessageService.ToResponse(m, _encryption) with {
                SenderName = m.SenderId is Guid author ? senders.GetValueOrDefault(author)?.FullName : null,
                SenderUsername = m.SenderId is Guid authorId ? senders.GetValueOrDefault(authorId)?.Username : null,
                ReplyToMessageId = m.DeletedAt == null ? m.ReplyToMessageId : null,
                ReplyPreview = reply, IsForwarded = m.DeletedAt == null && m.IsForwarded,
                Mentions = mentions.Where(x => x.MessageId == m.Id).OrderBy(x => x.Start)
                    .Select(x => new MentionResponse(x.MentionedUserId, x.Username, x.Start, x.Length)).ToArray(),
                Attachments = attachments.Where(x => x.MessageId == m.Id)
                    .Select(x => new AttachmentResponse(x.Id, x.FileName, x.FileType, x.FileSize)).ToArray()
            };
        }).ToList();
    }
}

