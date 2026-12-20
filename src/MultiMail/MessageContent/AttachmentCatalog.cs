using MailKit;

namespace MultiMail.MessageContent;

public sealed record AttachmentInfo(string PartSpecifier, string FileName, string MimeType, uint EncodedOctets);

public static class AttachmentCatalog
{
    /// <summary>Lists attachment and named leaf parts in an already fetched BODYSTRUCTURE. No folder, transport
    /// or message body is opened. EncodedOctets is a server hint, never a decoded-size limit.</summary>
    public static IEnumerable<AttachmentInfo> FromSummary(IMessageSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        foreach (var item in summary.BodyParts)
        {
            if (item.IsAttachment || item.FileName is not null)
                yield return new AttachmentInfo(item.PartSpecifier, SafeContent.SafeFileName(item.FileName),
                    item.ContentType.MimeType, item.Octets);
        }
    }
}
