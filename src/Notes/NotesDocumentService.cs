using System.Text.Json;

namespace framework_backend;

public enum NotesSaveStatus
{
    Saved,
    Conflict,
    UnsupportedSchema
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
        CancellationToken cancellationToken,
        NotesDocumentSaveIdentity? saveIdentity = null);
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
        CancellationToken cancellationToken,
        NotesDocumentSaveIdentity? saveIdentity = null)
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
                cancellationToken,
                saveIdentity);
            if (created is not null)
            {
                return new NotesSaveResult(NotesSaveStatus.Saved, created);
            }

            var latestAfterRace = await _repository.GetAsync(userId, workspaceId, cancellationToken);
            return ResolveReplayOrConflict(latestAfterRace, baseVersion, saveIdentity);
        }

        if (current.Version != baseVersion)
        {
            return ResolveReplayOrConflict(current, baseVersion, saveIdentity);
        }

        using var incoming = JsonDocument.Parse(documentJson);
        if (NotesDocumentContracts.ReadSchemaVersion(incoming.RootElement) < 2)
        {
            using var stored = JsonDocument.Parse(current.DocumentJson);
            if (NotesDocumentContracts.IsAssetSchemaDowngrade(stored.RootElement, incoming.RootElement))
                return new NotesSaveResult(NotesSaveStatus.UnsupportedSchema, current);
        }

        var updated = await _repository.UpdateIfVersionMatchesAsync(
            userId,
            workspaceId,
            baseVersion,
            documentJson,
            cancellationToken,
            saveIdentity);
        if (updated is not null)
        {
            return new NotesSaveResult(NotesSaveStatus.Saved, updated);
        }

        var latest = await _repository.GetAsync(userId, workspaceId, cancellationToken);
        return ResolveReplayOrConflict(latest ?? current, baseVersion, saveIdentity);
    }

    private static NotesSaveResult ResolveReplayOrConflict(
        NotesDocumentSnapshot? current,
        long baseVersion,
        NotesDocumentSaveIdentity? identity) =>
        new(identity is not null && current is not null &&
            baseVersion < long.MaxValue && current.Version == baseVersion + 1 &&
            current.SaveIdentity == identity ? NotesSaveStatus.Saved : NotesSaveStatus.Conflict, current);
}
