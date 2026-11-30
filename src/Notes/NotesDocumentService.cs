namespace framework_backend;

public enum NotesSaveStatus
{
    Saved,
    Conflict
}

public sealed record NotesSaveResult(NotesSaveStatus Status, NotesDocumentSnapshot? Current);

public interface INotesDocumentService
{
    Task<NotesDocumentSnapshot?> GetCurrentAsync(
        long userId,
        string workspaceId,
        CancellationToken cancellationToken);
    Task<NotesSaveResult> SaveAsync(
        long userId,
        string workspaceId,
        long baseVersion,
        string documentJson,
        CancellationToken cancellationToken);
}

public sealed class NotesDocumentService : INotesDocumentService
{
    private readonly INotesDocumentRepository _repository;

    public NotesDocumentService(INotesDocumentRepository repository)
    {
        _repository = repository;
    }

    public Task<NotesDocumentSnapshot?> GetCurrentAsync(
        long userId,
        string workspaceId,
        CancellationToken cancellationToken) =>
        _repository.GetAsync(userId, workspaceId, cancellationToken);

    public async Task<NotesSaveResult> SaveAsync(
        long userId,
        string workspaceId,
        long baseVersion,
        string documentJson,
        CancellationToken cancellationToken)
    {
        var current = await _repository.GetAsync(userId, workspaceId, cancellationToken);
        if (current is null)
        {
            if (baseVersion != 0)
            {
                return new NotesSaveResult(NotesSaveStatus.Conflict, null);
            }

            var created = await _repository.InsertInitialAsync(
                userId,
                workspaceId,
                documentJson,
                cancellationToken);
            if (created is not null)
            {
                return new NotesSaveResult(NotesSaveStatus.Saved, created);
            }

            var latestAfterRace = await _repository.GetAsync(userId, workspaceId, cancellationToken);
            return new NotesSaveResult(NotesSaveStatus.Conflict, latestAfterRace);
        }

        if (current.Version != baseVersion)
        {
            return new NotesSaveResult(NotesSaveStatus.Conflict, current);
        }

        var updated = await _repository.UpdateIfVersionMatchesAsync(
            userId,
            workspaceId,
            baseVersion,
            documentJson,
            cancellationToken);
        if (updated is not null)
        {
            return new NotesSaveResult(NotesSaveStatus.Saved, updated);
        }

        var latest = await _repository.GetAsync(userId, workspaceId, cancellationToken);
        return new NotesSaveResult(NotesSaveStatus.Conflict, latest ?? current);
    }
}
