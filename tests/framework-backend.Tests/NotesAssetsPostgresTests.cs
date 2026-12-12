using System.Net;
using Npgsql;
using Xunit;

namespace framework_backend.Tests;

public sealed partial class NotesShareGrantsApiTests
{
    [Fact]
    public async Task Asset_RealS3Sdk_ReplaysLostResponseAndRejectsMissingObjects()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"notes-assets-s3-{Guid.NewGuid():N}");
        try
        {
            await using var provider = await NotesAssetS3Fixture.StartAsync(directory);
            provider.LoseNextPutResponse = true;
            using var storage = provider.CreateStore();
            var bytes = NotesAssetTestImages.Raster();
            var asset = NotesAssetTestImages.Asset(bytes);
            await storage.PutAsync(asset, bytes, default);
            Assert.True(provider.Puts >= 2);
            Assert.Contains("AWS4-HMAC-SHA256 Credential=synthetic-asset-fixture-key", provider.LastAuthorization);
            Assert.Equal(asset.Sha256, provider.LastPayloadHash);
            Assert.Equal(bytes, await storage.ReadAsync(asset, default));
            Assert.Single(Directory.GetFiles(directory, "*.type"));
            var missing = await Assert.ThrowsAsync<NotesAssetException>(() =>
                storage.ReadAsync(asset with { Id = Guid.NewGuid() }, default));
            Assert.Equal("asset_object_missing", missing.Code);
            Assert.Equal(503, missing.Status);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [LocalPostgresFact]
    public async Task Asset_Postgres_AtomicallyReservesQuotaAndRetainsExpiredAndRollbackData()
    {
        await using var database = await OpenSharingTestDatabaseAsync();
        var repository = new PostgresNotesAssetRepository();
        var bytes = NotesAssetTestImages.Raster();
        var asset = NotesAssetTestImages.Asset(bytes, owner: 9123451, actor: 9123451);
        try
        {
            var repeated = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
                repository.ReserveAsync(asset, bytes.Length * 2, 1, default)));
            Assert.All(repeated, row => Assert.True(NotesAssetContracts.SameIdentity(asset, row)));
            var second = asset with { Id = Guid.NewGuid() };
            Assert.Equal("asset_quota_exceeded", (await Assert.ThrowsAsync<NotesAssetException>(() =>
                repository.ReserveAsync(second, bytes.Length * 2, 1, default))).Code);
            var conflict = asset with { WorkspaceId = "other" };
            Assert.Equal("asset_identity_conflict", (await Assert.ThrowsAsync<NotesAssetException>(() =>
                repository.ReserveAsync(conflict, bytes.Length * 2, 1, default))).Code);
            await repository.SetUploadedAsync(asset.Id, 2, 2, default);
            await repository.FinalizeAsync(asset.Id, default);
            await repository.SetUploadedAsync(asset.Id, 3, 3, default);
            Assert.Equal("finalized", (await repository.GetAsync(asset.Id, default))!.State);
            Assert.Equal(2, (await repository.GetAsync(asset.Id, default))!.Width);
            await repository.ReserveAsync(second, bytes.Length * 2, 1, default);
            await using (var expire = new NpgsqlCommand("UPDATE notes_assets SET expires_at = NOW() - INTERVAL '1 day' WHERE asset_id = @id", database))
            {
                expire.Parameters.AddWithValue("id", second.Id);
                await expire.ExecuteNonQueryAsync();
            }
            Assert.Equal("asset_quota_exceeded", (await Assert.ThrowsAsync<NotesAssetException>(() =>
                repository.ReserveAsync(asset with { Id = Guid.NewGuid() }, bytes.Length * 2, 1, default))).Code);
            var rollback = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "src", "Database", "Migrations", "20261212_notes_assets.rollback.sql");
            await ExecuteSharingSqlAsync(database, await File.ReadAllTextAsync(rollback));
            Assert.Equal("finalized", (await new PostgresNotesAssetRepository().GetAsync(asset.Id, default))!.State);
            await using var invalid = new NpgsqlCommand("UPDATE notes_assets SET width = NULL WHERE asset_id = @id", database);
            invalid.Parameters.AddWithValue("id", asset.Id);
            Assert.Equal(PostgresErrorCodes.CheckViolation,
                (await Assert.ThrowsAsync<PostgresException>(() => invalid.ExecuteNonQueryAsync())).SqlState);
        }
        finally
        {
            await ExecuteSharingSqlAsync(database, "DELETE FROM notes_assets WHERE owner_user_id = 9123451");
        }
    }

    [LocalPostgresFact]
    public async Task Asset_RealPostgresAndS3Sdk_RestartPreservesFinalizedAuthorizedBytes()
    {
        await using var database = await OpenSharingTestDatabaseAsync();
        var directory = Path.Combine(Path.GetTempPath(), $"notes-assets-restart-{Guid.NewGuid():N}");
        var bytes = NotesAssetTestImages.Raster();
        var asset = NotesAssetTestImages.Asset(bytes);
        try
        {
            await new PostgresNotesDocumentRepository().GetAsync(8101, "default", default);
            await ExecuteSharingSqlAsync(database, "DELETE FROM notes_documents WHERE user_id = 8101 AND workspace_id = 'default'");
            {
                await using var provider = await NotesAssetS3Fixture.StartAsync(directory);
                await using var fixture = await CreateFixtureAsync(documentRepository: new PostgresNotesDocumentRepository(),
                    assetOptions: new() { Enabled = true }, assetRepository: new PostgresNotesAssetRepository(),
                    assetStore: provider.CreateStore());
                Assert.Equal(HttpStatusCode.OK, (await AssetCreateAsync(fixture, asset)).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await AssetUploadAsync(fixture, asset, bytes)).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await AssetFinalizeAsync(fixture, asset)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await AssetReadAsync(fixture, asset, 8101, "company")).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await AssetSaveAsync(fixture, AssetDocument(asset.Id), 0)).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await AssetReadAsync(fixture, asset, 8101, "company")).StatusCode);
            }
            {
                await using var provider = await NotesAssetS3Fixture.StartAsync(directory);
                var repository = new PostgresNotesAssetRepository();
                await using var fixture = await CreateFixtureAsync(documentRepository: new PostgresNotesDocumentRepository(),
                    assetOptions: new() { Enabled = true }, assetRepository: repository, assetStore: provider.CreateStore());
                Assert.Equal("finalized", (await repository.GetAsync(asset.Id, default))!.State);
                Assert.Equal(HttpStatusCode.OK, (await AssetCreateAsync(fixture, asset)).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await AssetFinalizeAsync(fixture, asset)).StatusCode);
                var read = await AssetReadAsync(fixture, asset, 8101, "company");
                Assert.Equal(HttpStatusCode.OK, read.StatusCode);
                Assert.Equal(bytes, await read.Content.ReadAsByteArrayAsync());
                Assert.Equal(HttpStatusCode.Forbidden, (await AssetReadAsync(fixture, asset, 8102, "company")).StatusCode);
                Assert.Equal(0, provider.Puts);
                Assert.Equal(HttpStatusCode.OK, (await AssetSaveAsync(fixture, AssetDocument(null), 1)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await AssetReadAsync(fixture, asset, 8101, "company")).StatusCode);
                using var privilegedStorageProbe = provider.CreateStore();
                Assert.Equal(bytes, await privilegedStorageProbe.ReadAsync(asset, default));
            }
        }
        finally
        {
            await ExecuteSharingSqlAsync(database, "DELETE FROM notes_assets WHERE owner_user_id = 8101; DELETE FROM notes_documents WHERE user_id = 8101 AND workspace_id = 'default'");
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
