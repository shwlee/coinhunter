using System.Text;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure.Storage;
using CoinHunter.Operations.Api.Services;
using Microsoft.Extensions.Configuration;
using Npgsql;

internal static class OperationsImportChecks
{
    public static async Task Run(string root, string connectionString)
    {
        var fixture = Directory.CreateTempSubdirectory("coinhunter-operations-import-");
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Backend:Root"] = root,
                ["Backend:DataRoot"] = fixture.FullName,
                ["Backend:OperationsStore"] = "postgresql",
                ["ConnectionStrings:Operations"] = connectionString
            }).Build();
            var settings = new StorageSettings(config);
            var content = new GameContent(settings);
            var original = new FileSourceStore(Path.Combine(fixture.FullName, "accounts", "sources"));
            var target = OperationsStorage.Sources(config, settings);
            var metadataPath = Path.Combine(fixture.FullName, "accounts", "store.json");
            var completedId = Guid.NewGuid().ToString();
            var pendingId = Guid.NewGuid().ToString();
            var legacyId = Guid.NewGuid().ToString();
            const string mapId = "import-operations-map";
            string owner, algorithmId;
            SourceReference code, archived;
            string[] mapOrder;

            using (var fileLease = new FileAccountStore(settings))
            {
                IAccountStore file = fileLease;
                var accounts = new AccountService(file, original);
                owner = (await accounts.Login("admin-import@example.test", "fake-google-subject")).Text("id");
                await accounts.UpdateUser(owner, new JsonObject { ["active"] = true, ["role"] = "admin" }, owner);
                var blocked = (await accounts.Login("blocked-import@example.test")).Text("id");
                await accounts.UpdateUser(blocked, new JsonObject { ["active"] = false, ["role"] = "user" }, owner);
                code = await original.Put(new MemoryStream("// original C# file\n"u8.ToArray()));
                archived = await original.Put(new MemoryStream("// archived JavaScript\n"u8.ToArray()));
                var first = await file.SaveAlgorithm(new(owner, null, "Original", 0, code.SourceKey, code.Sha256, "csharp"));
                algorithmId = first.Text("id");
                await file.SaveAlgorithm(new(owner, algorithmId, "Revision two", 1, code.SourceKey, code.Sha256, "csharp"));

                var maps = new FileMapStore(settings, content, file);
                var sample = (await maps.Registry()).First().Text("id");
                var draft = await maps.Get(sample);
                draft["id"] = mapId;
                draft["name"] = "Published during file mode";
                await maps.Save(draft, 0);
                var entry = (await maps.Registry()).OfType<JsonObject>().Single(value => value.Text("id") == mapId);
                await maps.SetState(mapId, entry, 1, null);
                draft["name"] = "Newer unpublished draft";
                await maps.Save(draft, 1);
                var order = (await maps.Registry()).Select(value => value.Text("id")).ToArray();
                mapOrder = order.Reverse().ToArray();
                await maps.Reorder(mapOrder, order);

                await file.Change(data =>
                {
                    foreach (var id in new[] { completedId, pendingId })
                        JsonData.Array(data, "matches").Add(new JsonObject
                        {
                            ["id"] = id, ["owner"] = "user:" + owner, ["requestKey"] = Guid.NewGuid().ToString(),
                            ["scope"] = new JsonObject { ["kind"] = "user", ["subjectId"] = owner },
                            ["request"] = new JsonObject
                            {
                                ["matchId"] = id, ["map"] = new JsonObject { ["id"] = mapId, ["revision"] = 1 },
                                ["participants"] = new JsonArray(new JsonObject
                                {
                                    ["language"] = "javascript",
                                    ["source"] = new JsonObject { ["sha256"] = archived.Sha256, ["byteLength"] = archived.ByteLength }
                                })
                            }
                        });
                    JsonData.Array(data, "history").Add(new JsonObject
                    {
                        ["id"] = legacyId, ["matchId"] = Guid.NewGuid().ToString(), ["ownerId"] = owner,
                        ["playedAt"] = "2025-01-01T01:00:00.001Z", ["source"] = "// legacy inline"
                    });
                    return Task.FromResult(true);
                }, "matches", "history");
                await file.FinalizeMatch(new(completedId, new string('A', 64), new JsonObject { ["sequence"] = 5 },
                    new JsonObject { ["key"] = completedId, ["status"] = "complete", ["durableThroughSeq"] = 5 },
                    new JsonObject
                    {
                        ["id"] = completedId, ["matchId"] = completedId, ["ownerId"] = owner, ["mapId"] = mapId,
                        ["playedAt"] = "2026-01-01T02:00:00.0000000+00:00", ["sourceKey"] = archived.SourceKey.ToString(),
                        ["sourceHash"] = archived.Sha256
                    }));
                await file.MarkMatchAcknowledged(completedId);
            }

            Task Import(bool apply) => Maintenance.Run(apply ? ["migrate-operations", "--apply"] : ["migrate-operations"], settings, config);
            await Import(false);
            await ExpectFault(() => Import(true), "operations_import_pending_matches");

            using (var file = new FileAccountStore(settings))
            {
                await ((IAccountStore)file).FinalizeMatch(new(pendingId, new string('B', 64), null, null, null));
            }
            await ExpectFault(() => Import(true), "operations_import_pending_matches");
            using (var file = new FileAccountStore(settings)) await ((IAccountStore)file).MarkMatchAcknowledged(pendingId);

            var savedMetadata = await File.ReadAllBytesAsync(metadataPath);
            await File.WriteAllTextAsync(original.PathFor(archived.SourceKey), "inconsistent archive");
            await ExpectFault(() => Import(false), "operations_import_invalid");
            await File.WriteAllTextAsync(original.PathFor(archived.SourceKey), "// archived JavaScript\n", new UTF8Encoding(false));
            await Import(false);
            Require(!Directory.Exists(target.Root), "Dry run created PostgreSQL source files.");

            Directory.CreateDirectory(target.Root);
            var conflictingFile = target.PathFor(archived.SourceKey);
            await File.WriteAllTextAsync(conflictingFile, "conflicting destination");
            await ExpectFault(() => Import(true), "operations_import_source_conflict");
            using (var database = (PostgreSqlAccountStore)OperationsStorage.Create(config, settings))
            {
                Require(!await database.HasOperationsData(), "A failed import wrote operational metadata.");
                var maps = OperationsStorage.Maps(settings, content, database);
                Require(!(await maps.Registry()).Any(value => value.Text("id") == mapId),
                    "A failed operational import committed a map.");
            }
            Require(await File.ReadAllTextAsync(conflictingFile) == "conflicting destination", "A conflicting destination was overwritten.");
            File.Delete(conflictingFile);

            await Execute("ALTER TABLE coinhunter_operations.history ADD CONSTRAINT import_test_reject_history CHECK (false)");
            try
            {
                await ExpectFault(() => Import(true), "operations_database_unavailable");
                using var database = (PostgreSqlAccountStore)OperationsStorage.Create(config, settings);
                Require(!await database.HasOperationsData() && await target.Describe(archived.SourceKey) == archived,
                    "A database failure committed data or removed a verified copy needed for retry.");
            }
            finally { await Execute("ALTER TABLE coinhunter_operations.history DROP CONSTRAINT import_test_reject_history"); }
            var stagedFiles = Directory.GetFiles(target.Root).ToDictionary(path => path, File.GetLastWriteTimeUtc);
            await Import(true);
            Require(Directory.GetFiles(target.Root).Length == 3 &&
                stagedFiles.All(file => File.GetLastWriteTimeUtc(file.Key) == file.Value),
                "Retry did not reuse the verified copies left by the rolled-back transaction.");
            await Import(true);
            var currentMetadata = await File.ReadAllBytesAsync(metadataPath);
            Require(savedMetadata.AsSpan().SequenceEqual(currentMetadata), "The input metadata changed.");
            using (var database = (PostgreSqlAccountStore)OperationsStorage.Create(config, settings))
            {
                var identityUser = await new AccountService(database, target).Login("admin-import@example.test", "fake-google-subject");
                Require(identityUser.Text("id") == owner && identityUser.Text("role") == "admin", "The OAuth account or administrator role changed.");
                var algorithm = await database.FindAlgorithm(owner, algorithmId);
                Require(algorithm.Int("revision") == 2 && algorithm.Text("sourceHash") == code.Sha256 &&
                    await target.Describe(code.SourceKey, "csharp") == code && File.Exists(target.PathFor(code.SourceKey, "csharp")),
                    "The original algorithm version or bytes changed.");
                var history = (await database.ListHistory(owner)).Items;
                Require(history.Count == 2 && history[0].Text("id") == completedId && history[1].Text("id") == legacyId &&
                    history[1]!["source"] is null && await target.Describe(archived.SourceKey) == archived,
                    "The history IDs, archive bytes or legacy metadata changed.");
                using var reader = new StreamReader(target.Open(Guid.Parse(history[1].Text("sourceKey"))));
                Require(await reader.ReadToEndAsync() == "// legacy inline", "The legacy inline source was not externalized.");
                var match = await database.FindMatch(completedId, "user:" + owner);
                Require(match.Bool("completed") && match.Bool("acknowledged") && match?["recording"].Text("key") == completedId &&
                    (await database.PendingMatches()).Length == 0, "The completed result or recording reference changed.");
                var maps = OperationsStorage.Maps(settings, content, database);
                Require((await maps.Registry()).Select(value => value.Text("id")).SequenceEqual(mapOrder) &&
                    (await maps.Get(mapId, published: true)).Int("revision") == 1 && (await maps.Get(mapId)).Int("revision") == 2,
                    "Map registry order, publication or draft revision changed.");
                await new AccountService(database, target).UpdateUser(owner, new JsonObject { ["active"] = true, ["role"] = "admin" }, owner);
            }
            await Import(true);
            using (var database = (PostgreSqlAccountStore)OperationsStorage.Create(config, settings))
            {
                await new AccountService(database, target).Login("new-db-user@example.test");
            }
            await ExpectFault(() => Import(true), "operations_import_conflict");
            Console.WriteLine("PASS PostgreSQL operations dry run, pending-match guard, rollback, completed results, original files, map state and safe rerun.");

            async Task Execute(string sql)
            {
                await using var database = new NpgsqlConnection(connectionString);
                await database.OpenAsync();
                await using var command = new NpgsqlCommand(sql, database);
                await command.ExecuteNonQueryAsync();
            }
        }
        finally { fixture.Delete(recursive: true); }
    }

    private static async Task ExpectFault(Func<Task> action, string code)
    {
        try { await action(); }
        catch (ServiceFault error) when (error.Code == code) { return; }
        throw new InvalidOperationException("Expected import fault " + code);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
