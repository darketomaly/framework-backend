using System.Net.Mail;

namespace framework_backend;

public interface INotesShareEmailNotifier
{
    Task<NotesShareGrantNotificationDto> NotifyAsync(
        NotesShareGrantRecord grant, string boardTitle, string inviterLogin, CancellationToken cancellationToken);
}

public sealed class NotesShareEmailNotifier(
    NotesShareEmailOptions options,
    NotesShareEmailRecipients recipients,
    Smtp2GoEmailClient emailClient,
    ILogger<NotesShareEmailNotifier> logger) : INotesShareEmailNotifier
{
    public async Task<NotesShareGrantNotificationDto> NotifyAsync(
        NotesShareGrantRecord grant, string boardTitle, string inviterLogin, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Notification was not attempted for committed grant {GrantId}: request cancelled.", grant.GrantId);
            return new("not_requested", "request_cancelled");
        }
        if (!options.TryCreateBoardLink(grant.ScopeRootBoardId, boardTitle, out var link))
        {
            logger.LogWarning("Notes share email configuration is incomplete or invalid for grant {GrantId}.", grant.GrantId);
            return new("failed", "not_configured");
        }

        var recipient = await recipients.ResolveAsync(grant.PrincipalUserId, cancellationToken);
        if (recipient.Email is null)
            return new("unavailable", recipient.UnavailableReason);

        if (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Notification was not attempted for committed grant {GrantId}: request cancelled.", grant.GrantId);
            return new("not_requested", "request_cancelled");
        }
        var content = NotesShareEmailTemplate.Render(inviterLogin, boardTitle, grant.Role, link);
        var sender = new MailAddress(new MailAddress(options.From).Address, NotesShareEmailOptions.SenderDisplayName);
        var outcome = await emailClient.SendAsync(new Smtp2GoEmail(
            sender.ToString(), [recipient.Email], content.Subject, content.Html, content.Text, [], false),
            options.ApiKey, options.SendTimeout, cancellationToken);
        logger.LogInformation("Notes share notification for grant {GrantId}: {Outcome}.", grant.GrantId, outcome);
        return outcome switch
        {
            Smtp2GoEmailOutcome.Accepted => new("accepted"),
            Smtp2GoEmailOutcome.Rejected => new("failed", "provider_rejected"),
            _ => new("unknown", "delivery_unconfirmed")
        };
    }
}
