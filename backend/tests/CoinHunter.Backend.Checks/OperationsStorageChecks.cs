using System.Text;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure.Storage;
using CoinHunter.Operations.Api.Services;
using Microsoft.Extensions.Configuration;

internal static class OperationsStorageChecks
{
    public static async Task Run(string root, string mode)
    {
        var data = Directory.CreateTempSubdirectory("coinhunter-storage-contract-");
        try
        {
            var connectionString = mode == "postgresql" ? Environment.GetEnvironmentVariable("COINHUNTER_TEST_POSTGRESQL") : null;
            if (mode == "postgresql")
            {
                if (string.IsNullOrWhiteSpace(connectionString) ||
                    (await PostgreSqlAccountStore.GetSchemaStatus(connectionString)).CurrentVersion != 0)
                    throw new InvalidOperationException("Set COINHUNTER_TEST_POSTGRESQL to an empty disposable database.");
                await PostgreSqlAccountStore.Migrate(connectionString);
            }
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Backend:Root"] = root,
                ["Backend:DataRoot"] = Path.Combine(data.FullName, "operations"),
                ["Backend:OperationsStore"] = mode,
                ["ConnectionStrings:Operations"] = connectionString
            }).Build();
            var settings = new StorageSettings(config);
            var store = OperationsStorage.Create(config, settings);
            using var storeLease = (IDisposable)store;
            await CheckMaps(settings, store);
            var sources = OperationsStorage.Sources(config, settings);
            var accounts = new AccountService(store, sources);
            var owner = (await accounts.Login("owner@company.test")).Text("id");
            var other = (await accounts.Login("other@company.test")).Text("id");

            var original = await StoreCode(sources, "// revision 1");
            var saved = await store.SaveAlgorithm(new(owner, null, "test", 0, original.SourceKey, original.Sha256, "javascript"));
            var algorithmId = saved.Text("id");
            var inspection = new AlgorithmValidationWrite(owner, algorithmId, 1, original.SourceKey,
                new JsonObject { ["state"] = "pending" }, "javascript", original.Sha256, Guid.NewGuid(), true);
            Require(await store.SaveAlgorithmValidation(inspection), "Initial inspection was not attached to revision 1.");
            var replacements = new[] { await StoreCode(sources, "// revision 2a"), await StoreCode(sources, "// revision 2b") };
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writers = replacements.Select(async replacement =>
            {
                await start.Task;
                try
                {
                    return await store.SaveAlgorithm(new(owner, algorithmId, "test", 1, replacement.SourceKey, replacement.Sha256, "javascript"));
                }
                catch (ServiceFault fault) when (fault.Status == 409) { return null; }
            }).ToArray();
            start.SetResult();
            var outcomes = await Task.WhenAll(writers);
            Require(outcomes.Count(item => item is not null) == 1, "Concurrent writes must choose exactly one revision 2.");
            var winner = outcomes.Single(item => item is not null)!;
            var latest = await accounts.Algorithm(owner, algorithmId);
            Require(latest.Int("revision") == 2 && latest.Text("sourceKey") == winner.Text("sourceKey")
                && latest.Text("sourceHash") == winner.Text("sourceHash"), "Saved row does not reference the winning revision.");
            Require((await sources.Describe(Guid.Parse(latest.Text("sourceKey")))).Sha256 == latest.Text("sourceHash"),
                "The winning row does not reference the correct source bytes.");
            Require((await sources.Describe(original.SourceKey)).Sha256 == original.Sha256, "The original was modified during overwrite.");
            Require(!await store.SaveAlgorithmValidation(inspection with { Begin = false, Validation = new JsonObject { ["state"] = "passed" } }),
                "An inspection of the original revision changed the winning revision.");
            Require((await accounts.Algorithm(owner, algorithmId))["validation"]?.Text("state") == "unverified",
                "Stale validation changed the replacement.");
            Console.WriteLine("PASS concurrent overwrite and validation revision binding.");

            var otherSource = await StoreCode(sources, "// other owner's code");
            var otherAlgorithm = await store.SaveAlgorithm(new(other, null, "other", 0, otherSource.SourceKey, otherSource.Sha256, "javascript"));
            await ExpectFault(() => accounts.Algorithm(other, algorithmId), 404);
            await ExpectFault(() => store.SaveAlgorithm(new(other, algorithmId, "forbidden", 2, otherSource.SourceKey, otherSource.Sha256, "javascript")), 404);
            Require((await store.ListAlgorithms(owner, new(0, 1))).Items.Single()?.Text("id") == algorithmId &&
                (await store.ListAlgorithms(other, new(0, 1))).Items.Single()?.Text("id") == otherAlgorithm.Text("id"),
                "Algorithm pages crossed an owner boundary.");
            Console.WriteLine("PASS owner-only algorithm lookup, overwrite and list.");

            await accounts.UpdateUser(other, new JsonObject { ["active"] = false, ["role"] = "user" }, owner);
            await ExpectFault(() => store.SaveAlgorithm(new(other, null, "suspended", 0, original.SourceKey, original.Sha256, "javascript")), 403);
            await ExpectFault(() => store.SaveAlgorithm(new(other, otherAlgorithm.Text("id"), "suspended", 1,
                original.SourceKey, original.Sha256, "javascript")), 403);
            Require(JsonNode.DeepEquals((await store.ListAlgorithms(other)).Items.Single(), otherAlgorithm),
                "The suspended owner's algorithm was saved or replaced.");
            Console.WriteLine("PASS algorithm writes check active account state at commit.");

            var matchId = await RegisterMatch(store, owner);
            var originalKey = Guid.Parse(latest.Text("sourceKey"));
            var sourceReference = await sources.Describe(originalKey);
            await ExpectFault(() => RegisterMatch(store, owner, MatchAlgorithmSource.FromSaved(saved, 1)), 409);
            var archiveKey = Guid.NewGuid();
            var archived = await sources.EnsureSnapshot(archiveKey, sourceReference, () => sources.Open(originalKey), "javascript");
            var reused = await sources.EnsureSnapshot(archiveKey, sourceReference, () => throw new IOException("Source was already exchanged"), "javascript");
            Require(reused.SourceKey == archived.SourceKey && reused.Sha256 == archived.Sha256, "History retry did not reuse the existing source.");
            var invalidArchive = Guid.NewGuid();
            await ExpectFault(() => sources.EnsureSnapshot(invalidArchive, sourceReference, () => new MemoryStream("corrupt"u8.ToArray()), "javascript"), 503);
            Require(!File.Exists(sources.PathFor(invalidArchive)), "A source that differed from the executed code was published.");
            var archivePath = sources.PathFor(archiveKey);
            await File.WriteAllTextAsync(archivePath, "damaged");
            await ExpectFault(() => sources.EnsureSnapshot(archiveKey, sourceReference, () => sources.Open(originalKey), "javascript"), 503);
            await ExpectFault(() => sources.EnsureSnapshot(archiveKey, sourceReference, () => sources.Open(originalKey), "javascript",
                () => Task.FromResult(false)), 503);
            await ExpectFault(() => sources.EnsureSnapshot(archiveKey, sourceReference, () => new MemoryStream("unverified"u8.ToArray()),
                "javascript", () => Task.FromResult(true)), 503);
            Require(await File.ReadAllTextAsync(archivePath) == "damaged", "A rejected repair changed the damaged copy.");
            var repaired = await sources.EnsureSnapshot(archiveKey, sourceReference, () => sources.Open(originalKey), "javascript",
                () => Task.FromResult(true));
            Require(repaired.SourceKey == archived.SourceKey && (await sources.Describe(archiveKey)).Sha256 == archived.Sha256,
                "An authorized repair did not restore the executed bytes.");
            Console.WriteLine("PASS replay reuses verified sources and repairs only with authorization and matching bytes.");
            var sameTime = DateTimeOffset.UtcNow.ToString("O");
            var completion = Complete(matchId, owner, archived.SourceKey, sameTime);
            var retrySource = await sources.Copy(archived.SourceKey, sources);
            var retry = Complete(matchId, owner, retrySource.SourceKey, sameTime);
            var replay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var deliveries = new[] { completion, retry }.Select(async result =>
            {
                await replay.Task;
                await store.FinalizeMatch(result);
            }).ToArray();
            replay.SetResult();
            await Task.WhenAll(deliveries);
            var resultRow = await store.FindMatch(matchId, "user:" + owner);
            Require(resultRow.Bool("completed") && resultRow.Text("resultHash") == completion.ResultHash &&
                JsonNode.DeepEquals(resultRow?["finalSnapshot"], completion.Snapshot), "Match result is incomplete.");
            var history = (await store.ListHistory(owner)).Items;
            Require(history.Count == 1 && history[0].Text("id") == matchId, "Duplicate result delivery created extra history.");
            var firstHistory = history[0]!.CloneObject();
            var chosenSource = Guid.Parse(firstHistory.Text("sourceKey"));
            Require((chosenSource == archived.SourceKey || chosenSource == retrySource.SourceKey) &&
                (await sources.Describe(chosenSource)).Sha256 == archived.Sha256, "History does not identify either valid stored snapshot.");
            await store.FinalizeMatch(completion);
            await ExpectFault(() => store.FinalizeMatch(completion with { ResultHash = new string('B', 64) }), 409);
            Require(JsonNode.DeepEquals(firstHistory, (await store.ListHistory(owner)).Items.Single()), "A retry replaced the first history snapshot.");
            Require((await store.FindMatch(matchId))?.Text("resultHash") == completion.ResultHash, "A conflicting retry replaced the finalized result.");
            Require(await store.FindMatch(matchId, "user:" + other) is null && (await store.ListHistory(other)).Items.Count == 0,
                "Match or history is visible to another owner.");
            await ExpectFault(() => accounts.Algorithm(other, matchId, history: true), 404);
            Console.WriteLine("PASS concurrent result replay, conflicting result rejection and private history.");

            var secondMatch = await RegisterMatch(store, owner);
            await ExpectFault(() => store.FinalizeMatch(Complete(secondMatch, other, archived.SourceKey, sameTime)), 409);
            var mismatched = Complete(secondMatch, owner, archived.SourceKey, sameTime);
            mismatched.History!["matchId"] = matchId;
            await ExpectFault(() => store.FinalizeMatch(mismatched), 409);
            Require(!(await store.FindMatch(secondMatch)).Bool("completed") &&
                (await store.ListHistory(owner)).Items.Count == 1 && (await store.ListHistory(other)).Items.Count == 0,
                "Invalid history changed the match or leaked a snapshot.");
            Console.WriteLine("PASS mismatched match history is rejected atomically.");

            await store.FinalizeMatch(Complete(secondMatch, owner, archived.SourceKey, sameTime));
            var expectedOrder = new[] { matchId, secondMatch }.OrderByDescending(id => id, StringComparer.Ordinal).ToArray();
            var firstPage = await store.ListHistory(owner, new(1, null));
            var cursor = firstPage.NextCursor ?? throw new InvalidOperationException("Expected another history page.");
            foreach (var timestamp in new[] { sameTime, "2026-01-01T00:00:00.123Z", "" })
            {
                var compatible = cursor with { PlayedAt = timestamp };
                Require(HistoryCursor.Decode(compatible.Encode()) == compatible, "A valid or legacy history cursor was rejected.");
            }
            foreach (var timestamp in new[] { "unexpected", sameTime.Insert(11, "\0"), "2026-02-31T00:00:00.000Z" })
                await ExpectFault(() => Task.FromResult(HistoryCursor.Decode((cursor with { PlayedAt = timestamp }).Encode())), 400);
            var newer = await RegisterMatch(store, owner);
            await store.FinalizeMatch(Complete(newer, owner, archived.SourceKey, DateTimeOffset.Parse(sameTime).AddSeconds(1).ToString("O")));
            var secondPage = await store.ListHistory(owner, new(1, cursor));
            Require(firstPage.Items.Single()?.Text("id") == expectedOrder[0] && secondPage.Items.Single()?.Text("id") == expectedOrder[1] &&
                secondPage.NextCursor is null, "History cursor duplicated or skipped a record after an insertion.");
            Require((await store.ListHistory(owner, new(1, null))).Items.Single()?.Text("id") == newer,
                "A refreshed history page did not include the newer game.");
            Console.WriteLine("PASS stable owner-scoped history paging.");

            var remaining = await store.SaveAlgorithm(new(owner, null, "remaining", 0, original.SourceKey, original.Sha256, "javascript"));
            await ExpectFault(() => store.SoftDeleteAlgorithm(other, otherAlgorithm.Text("id"), 1), 403);
            await ExpectFault(() => store.SoftDeleteAlgorithm(owner, otherAlgorithm.Text("id"), 1), 404);
            await ExpectFault(() => store.SoftDeleteAlgorithm(owner, algorithmId, 1), 409);
            Require(await store.FindAlgorithm(owner, algorithmId) is not null, "A stale delete hid an active algorithm.");

            var currentInspection = inspection with { Revision = 2, SourceKey = originalKey, SourceHash = sourceReference.Sha256 };
            Require(await store.SaveAlgorithmValidation(currentInspection), "The current validation could not begin.");
            var beforeDelete = await accounts.Algorithm(owner, algorithmId);
            var selectedForMatch = MatchAlgorithmSource.FromSaved(beforeDelete, 2);
            await store.SoftDeleteAlgorithm(owner, algorithmId, 2);
            await ExpectFault(() => RegisterMatch(store, owner, selectedForMatch), 404);
            Require((await store.ActiveMatchIds(owner)).Length == 0, "A deleted algorithm registered a new match.");
            Require(await store.FindAlgorithm(owner, algorithmId) is null && (await store.ListAlgorithms(owner)).Items.Count == 1,
                "The deleted algorithm is still visible.");
            var remainingPage = await store.ListAlgorithms(owner, new(0, 1));
            Require(remainingPage.Items.Single()?.Text("id") == remaining.Text("id") && remainingPage.NextOffset is null,
                "A deleted algorithm changed active list paging.");
            Require((await store.FindValidationTargets(owner, sourceReference.Sha256, "javascript")).Length == 0 &&
                !await store.SaveAlgorithmValidation(currentInspection with { Begin = false, Validation = new JsonObject { ["state"] = "passed" } }),
                "A deleted algorithm is still a validation target.");
            await ExpectFault(() => store.SaveAlgorithm(new(owner, algorithmId, "deleted", 2,
                original.SourceKey, original.Sha256, "javascript")), 404);

            Task<JsonObject> ReadDeleted() => store.Read(rows => JsonData.Find(rows, "algorithms", algorithmId), "algorithms");
            var deleted = await ReadDeleted();
            Require(DateTimeOffset.TryParseExact(deleted.Text("deletedAt"), "O", null, System.Globalization.DateTimeStyles.None, out var deletedAt) &&
                deletedAt.Offset == TimeSpan.Zero, "The deletion timestamp was not stored in UTC.");
            await store.SoftDeleteAlgorithm(owner, algorithmId, 2);
            await accounts.RecoverValidations("regression-fixture");
            Require(JsonNode.DeepEquals(deleted, await ReadDeleted()), "A duplicate deletion or validation recovery changed the deleted row.");
            deleted.Remove("deletedAt");
            Require(JsonNode.DeepEquals(deleted, beforeDelete), "Deletion changed the existing algorithm metadata.");
            Require(await sources.Describe(originalKey) == sourceReference, "Deletion removed or changed the source file.");
            Require(JsonNode.DeepEquals(firstHistory, await accounts.Algorithm(owner, matchId, history: true)) &&
                (await sources.Describe(chosenSource)).Sha256 == archived.Sha256, "Deleting an algorithm changed the game history source.");
            Console.WriteLine("PASS source-preserving algorithm soft deletion, ownership, revision, paging and validation isolation.");
            Console.WriteLine($"Operations storage contract passed ({mode}).");
        }
        finally { data.Delete(recursive: true); }
    }

    private static async Task CheckMaps(StorageSettings settings, IAccountStore store)
    {
        var content = new GameContent(settings);
        var maps = OperationsStorage.Maps(settings, content, store);
        if (maps is PostgreSqlMapStore postgres)
        {
            var file = new FileMapStore(settings, content, store);
            var legacy = await file.Save(NewMap("imported-map"), 0);
            var legacyEntry = MapEntry(await file.Registry(), "imported-map");
            var published = await file.SetState("imported-map", legacyEntry, 1, null);
            await file.SetState("imported-map", published, null, false);
            legacy["name"] = "Unpublished imported draft";
            await file.Save(legacy, 1);
            var defaultOrder = MapIds(await file.Registry());
            await file.Reorder(defaultOrder.Reverse().ToArray(), defaultOrder);

            await ExpectFault(() => postgres.VerifyFileMapCutover(file), 503);
            Require(await postgres.ImportFileMaps(file, apply: false) == (1, 2, false) &&
                !(await maps.Registry()).Any(entry => entry.Text("id") == "imported-map"), "Map dry run changed PostgreSQL.");
            Require(await postgres.ImportFileMaps(file, apply: true) == (1, 2, false), "The file map was not imported.");
            await postgres.VerifyFileMapCutover(file);
            Require(await postgres.ImportFileMaps(file, apply: true) == (1, 2, true), "Identical map reimport was not idempotent.");
            Require(JsonNode.DeepEquals(await maps.Registry(), await file.Registry()), "The file map registry or order changed during import.");
            for (var version = 1; version <= 2; version++)
                Require(JsonNode.DeepEquals(await maps.Get("imported-map", version), await file.Get("imported-map", version)),
                    "An imported map revision changed.");
            await ExpectFault(() => maps.Get("imported-map", published: true), 404);
            var imported = MapEntry(await maps.Registry(), "imported-map");
            await maps.SetState("imported-map", imported, null, true);
            await ExpectFault(() => postgres.ImportFileMaps(file, apply: true), 409);
            Require(MapEntry(await maps.Registry(), "imported-map").Bool("enabled") &&
                !MapEntry(await file.Registry(), "imported-map").Bool("enabled"), "Conflicting reimport changed a registry.");
            Console.WriteLine("PASS file map dry run, versioned import, repeat, and conflict protection.");
        }

        var initial = await maps.Registry();
        var sample = initial.First(entry => entry.Text("source") == "sample").Text("id");
        var sampleMap = await maps.Get(sample, published: true);
        await ExpectFault(() => maps.Save(sampleMap, sampleMap.Int("revision")), 403);
        var first = await maps.Save(NewMap("contract-map"), 0);
        await ExpectFault(() => maps.Get("contract-map", published: true), 404);
        var firstState = MapEntry(await maps.Registry(), "contract-map");
        await maps.SetState("contract-map", firstState, 1, null);

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writers = new[] { "second a", "second b" }.Select(async name =>
        {
            var draft = first.CloneObject();
            draft["name"] = name;
            await start.Task;
            try { return await maps.Save(draft, 1); }
            catch (ServiceFault fault) when (fault.Status == 409) { return null; }
        }).ToArray();
        start.SetResult();
        var latest = (await Task.WhenAll(writers)).Single(item => item is not null)!;
        Require(JsonNode.DeepEquals(await maps.Get("contract-map"), latest) &&
            JsonNode.DeepEquals(await maps.Get("contract-map", published: true), first),
            "Saving a draft changed the published version or returned the wrong draft.");
        var state = MapEntry(await maps.Registry(), "contract-map");
        var hidden = await maps.SetState("contract-map", state, null, false);
        await ExpectFault(() => maps.SetState("contract-map", state, 2, null), 409);
        var republished = await maps.SetState("contract-map", hidden, 2, null);
        Require(republished.Int("publishedRevision") == 2 && !republished.Bool("enabled"), "Publishing a hidden map made it visible.");
        await maps.SetState("contract-map", republished, null, true);
        Require(JsonNode.DeepEquals(await maps.Get("contract-map", published: true), latest) &&
            JsonNode.DeepEquals(await maps.Get("contract-map", 1), first), "A map transition changed historical data.");

        var asymmetric = NewMap("asymmetric-map");
        asymmetric["tiles"]![5] = 30;
        await maps.Save(asymmetric, 0);
        var badState = MapEntry(await maps.Registry(), "asymmetric-map");
        await ExpectFault(() => maps.SetState("asymmetric-map", badState, 1, null), 400);
        Require(MapEntry(await maps.Registry(), "asymmetric-map")["publishedRevision"] is null,
            "Failed publication changed the published revision.");
        var order = MapIds(await maps.Registry());
        var reversed = order.Reverse().ToArray();
        await maps.Reorder(reversed, order);
        await ExpectFault(() => maps.Reorder(order, order), 409);
        Require(MapIds(await maps.Registry()).SequenceEqual(reversed), "The requested map order was not preserved.");
        Console.WriteLine("PASS map drafts, concurrent save, publication, visibility, history and ordering.");

        JsonObject NewMap(string id)
        {
            var tiles = Enumerable.Range(0, 16).Select(index => (JsonNode?)JsonValue.Create(
                index is 5 or 6 or 9 or 10 ? 10 : 0)).ToArray();
            return new JsonObject
            {
                ["id"] = id, ["name"] = id, ["description"] = "", ["columns"] = 4, ["rows"] = 4,
                ["tiles"] = new JsonArray(tiles), ["settings"] = content.Defaults
            };
        }
    }

    private static JsonObject MapEntry(JsonArray entries, string id) =>
        entries.OfType<JsonObject>().Single(entry => entry.Text("id") == id);

    private static string[] MapIds(JsonArray entries) => entries.Select(entry => entry.Text("id")).ToArray();

    private static async Task<SourceReference> StoreCode(ISourceStore store, string code)
    {
        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(code));
        return await store.Put(bytes);
    }

    private static async Task<string> RegisterMatch(IAccountStore store, string owner, MatchAlgorithmSource? source = null)
    {
        var id = Guid.NewGuid().ToString();
        await store.RegisterMatch(new JsonObject
        {
            ["id"] = id, ["owner"] = "user:" + owner, ["requestKey"] = Guid.NewGuid().ToString(), ["completed"] = false
        }, owner, source);
        return id;
    }

    private static MatchCompletion Complete(string id, string owner, Guid key, string playedAt) => new(
        id, new string('A', 64), new JsonObject { ["sequence"] = 41 }, null,
        new JsonObject { ["id"] = id, ["ownerId"] = owner, ["matchId"] = id, ["sourceKey"] = key.ToString(), ["playedAt"] = playedAt });

    private static async Task ExpectFault(Func<Task> operation, int status)
    {
        try { await operation(); }
        catch (ServiceFault fault) when (fault.Status == status) { return; }
        throw new InvalidOperationException($"Expected status {status}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
