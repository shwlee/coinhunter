using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Operations.Api.Services;

internal static class OperationsFileMigration
{
    private static readonly string[] Collections = ["users", "identities", "algorithms", "matches", "history"];
    private sealed record SourceFile(SourceReference Reference, string Language, Func<Stream> Open);

    public static async Task VerifyCutover(StorageSettings settings, PostgreSqlAccountStore database)
    {
        var path = AccountPath(settings);
        if (!File.Exists(path) || await database.HasOperationsData()) return;
        var file = await AtomicFile.Read(path, new JsonObject());
        if (Collections.Any(collection => file[collection] is JsonArray { Count: > 0 }))
            throw new ServiceFault(503, "기존 운영 파일 데이터가 있습니다. 운영 API 시작 전에 maintenance migrate-operations --apply로 가져오세요.",
                "operations_import_pending");
    }

    public static async Task Run(StorageSettings settings, PostgreSqlAccountStore database, FileSourceStore target, bool apply)
    {
        var path = AccountPath(settings);
        if (!File.Exists(path)) throw Invalid("계정 저장 파일 accounts/store.json을 찾을 수 없습니다.");
        var records = await AtomicFile.Read(path, new JsonObject());
        foreach (var collection in Collections)
        {
            if (!records.ContainsKey(collection) && collection is "identities" or "matches" or "history")
                records[collection] = new JsonArray();
            if (records[collection] is not JsonArray list || list.Any(row => row is not JsonObject))
                throw Invalid($"목록 형식을 확인하세요. ({collection})");
        }
        // Import only the collections used by the Operations API.
        foreach (var key in records.Select(entry => entry.Key).Except(Collections).ToArray()) records.Remove(key);
        var owners = ValidateAccounts(records);
        var allMatches = ValidateMatches(records, owners);
        var pending = allMatches.Values.Count(match => !match.Bool("completed"));
        var unacknowledged = allMatches.Values.Count(match => match.Bool("completed") && !match.Bool("acknowledged"));
        ValidateOwnedRecords(records, owners, allMatches);
        if (apply && (pending > 0 || unacknowledged > 0))
            throw new ServiceFault(409, $"파일 모드에서 경기 정리를 완료한 뒤 다시 시도하세요. 진행 중 {pending}건, 종료 확인 대기 {unacknowledged}건.",
                "operations_import_pending_matches");
        records["matches"] = new JsonArray(allMatches.Values.Where(match => match.Bool("completed") && match.Bool("acknowledged"))
            .Select(match => match.DeepClone()).ToArray());

        var source = new FileSourceStore(Path.Combine(settings.DataRoot, "accounts", "sources"), preserveLanguageExtension: true);
        var files = await CollectSources(records, source, allMatches);
        var content = new GameContent(settings);
        var fileMaps = new FileMapStore(settings, content, database);
        var postgresMaps = new PostgreSqlMapStore(database, content);
        var result = await database.ImportFileOperations(records, fileMaps, postgresMaps, apply,
            (copyMissing, requireExisting) => VerifySources(target, files, copyMissing, requireExisting));

        var status = !apply ? "Dry run" : result.RecordsPresent && result.MapsPresent ? "Already present" : "Import committed";
        var counts = string.Join(", ", Collections.Select(collection => $"{Rows(records, collection).Count()} {collection}"));
        Console.WriteLine($"{status}: {counts}, {files.Count} source files, {result.Maps} custom maps, {result.MapRevisions} map revisions.");
        Console.WriteLine($"Pending matches: {pending}. Waiting for result acknowledgement: {unacknowledged}.");
        if (pending > 0 || unacknowledged > 0)
            Console.WriteLine("Finish and acknowledge these matches in file mode before applying.");
    }

    private static string AccountPath(StorageSettings settings) => Path.Combine(settings.DataRoot, "accounts", "store.json");
    private static IEnumerable<JsonObject> Rows(JsonObject records, string collection) => records[collection]!.AsArray().OfType<JsonObject>();

    private static HashSet<string> ValidateAccounts(JsonObject records)
    {
        var users = Rows(records, "users").ToArray();
        var owners = UniqueIds(users, "users").ToHashSet(StringComparer.Ordinal);
        foreach (var user in users)
            if (string.IsNullOrWhiteSpace(user.Text("email")) || user.Text("role") is not ("admin" or "user") ||
                user["active"] is not JsonValue active || !active.TryGetValue<bool>(out _))
                throw Invalid($"계정 권한 또는 활성 상태를 확인하세요. ({user.Text("id")})");
        var subjects = new HashSet<string>(StringComparer.Ordinal);
        var linked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var identity in Rows(records, "identities"))
        {
            var owner = identity.Text("userId");
            var subject = identity.Text("subject");
            if (!owners.Contains(owner) || identity.Text("provider") != "google" ||
                string.IsNullOrWhiteSpace(subject) || !subjects.Add(subject) || !linked.Add(owner))
                throw Invalid("Google 신원에 연결된 계정 또는 신원 중복을 확인하세요.");
        }
        var mockEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (users.Any(user => !linked.Contains(user.Text("id")) && !mockEmails.Add(user.Text("email"))))
            throw Invalid("목업 계정의 중복 이메일을 확인하세요.");
        return owners;
    }

    private static Dictionary<string, JsonObject> ValidateMatches(JsonObject records, HashSet<string> owners)
    {
        var matches = Rows(records, "matches").ToArray();
        _ = UniqueIds(matches, "matches");
        var requests = new HashSet<(string Owner, string RequestKey)>();
        foreach (var match in matches)
        {
            var id = match.Text("id");
            var owner = match.Text("owner");
            var separator = owner.IndexOf(':');
            if (separator < 0) throw Invalid($"경기 소유자를 확인하세요. ({id})");
            var kind = owner[..separator];
            var subject = owner[(separator + 1)..];
            if (kind is not ("guest" or "user") || !IsId(subject) || kind == "user" && !owners.Contains(subject) ||
                match["requestKey"] is not null && (!IsId(match.Text("requestKey")) || !requests.Add((owner, match.Text("requestKey")))))
                throw Invalid($"경기 소유자 또는 요청 식별자를 확인하세요. ({id})");
            if (match["scope"] is JsonNode scope && (scope.Text("kind") != kind || scope.Text("subjectId") != subject) ||
                match["request"] is JsonNode request && request.Text("matchId") != id ||
                match["recording"] is JsonNode recording && recording.Text("key", id) != id)
                throw Invalid($"경기·실행 요청·로그 참조가 일치하지 않습니다. ({id})");
            if (match.Bool("completed") && (!match.Bool("applied") || !IsHash(match.Text("resultHash"))))
                throw Invalid($"완료 경기의 결과 반영 상태나 해시를 확인하세요. ({id})");
        }
        return matches.ToDictionary(row => row.Text("id"), StringComparer.Ordinal);
    }

    private static void ValidateOwnedRecords(JsonObject records, HashSet<string> owners, Dictionary<string, JsonObject> matches)
    {
        foreach (var collection in new[] { "algorithms", "history" })
        {
            var rows = Rows(records, collection).ToArray();
            _ = UniqueIds(rows, collection);
            foreach (var row in rows)
            {
                var id = row.Text("id");
                var owner = row.Text("ownerId");
                if (!owners.Contains(owner)) throw Invalid($"알고리즘 또는 경기 이력의 소유자가 없습니다. ({collection}/{id})");
                if (collection == "algorithms")
                {
                    if (row.Int("revision") < 1 || string.IsNullOrWhiteSpace(row.Text("name")))
                        throw Invalid($"알고리즘 이름 또는 리비전을 확인하세요. ({id})");
                    continue;
                }
                var historyTime = new HistoryCursor(row.Text("playedAt"), id);
                try { _ = HistoryCursor.Decode(historyTime.Encode()); }
                catch (ServiceFault) { throw Invalid($"경기 이력의 시각을 확인하세요. ({id})"); }
                var matchId = row.Text("matchId");
                if (matchId.Length > 0 && (!IsId(matchId) || matchId != id && matches.ContainsKey(id)))
                    throw Invalid($"경기 이력의 경기 ID를 확인하세요. ({id})");
                // Legacy Node history can have a separate ID without a persisted match row.
                if (matches.TryGetValue(matchId.Length == 0 ? id : matchId, out var match) &&
                    (match.Text("owner") != "user:" + owner || !match.Bool("completed") ||
                     row["mapId"] is not null && match["request"]?["map"] is JsonNode map && map.Text("id") != row.Text("mapId")))
                    throw Invalid($"경기 이력의 소유자·경기 상태·맵 참조가 일치하지 않습니다. ({id})");
            }
        }
    }

    private static async Task<List<SourceFile>> CollectSources(JsonObject records, FileSourceStore source,
        Dictionary<string, JsonObject> matches)
    {
        var files = new Dictionary<(Guid Key, string Language), SourceFile>();
        foreach (var collection in new[] { "algorithms", "history" })
        {
            foreach (var item in Rows(records, collection))
            {
                var id = item.Text("id");
                var language = item.Text("language", "javascript");
                if (language is not ("javascript" or "csharp")) throw Invalid($"코드 언어를 확인하세요. ({collection}/{id})");
                SourceFile file;
                if (item["source"] is not null)
                {
                    if (item["sourceKey"] is not null || item["source"] is not JsonValue value || !value.TryGetValue<string>(out var code))
                        throw Invalid($"인라인 코드의 원문 참조를 확인하세요. ({collection}/{id})");
                    var key = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"coinhunter-operations-import/{collection}/{id}")).AsSpan(0, 16));
                    var bytes = Encoding.UTF8.GetBytes(code);
                    file = new(new SourceReference { SourceKey = key, ByteLength = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) },
                        language, () => new MemoryStream(bytes, writable: false));
                    item.Remove("source");
                }
                else
                {
                    var keyText = item.Text("sourceKey");
                    if (!IsId(keyText)) throw Invalid($"코드 파일 식별자를 확인하세요. ({collection}/{id})");
                    var key = Guid.ParseExact(keyText, "D");
                    if (!files.TryGetValue((key, language), out file!))
                    {
                        if (!File.Exists(source.ResolvePath(key, language)))
                            throw Invalid($"참조된 코드 파일이 없습니다. ({collection}/{id}, {key:D})");
                        file = new(await source.Describe(key, language), language, () => source.Open(key, language));
                    }
                }
                var savedHash = item.Text("sourceHash");
                if (item["sourceHash"] is not null && !string.Equals(savedHash, file.Reference.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw Invalid($"코드 파일의 SHA-256이 저장된 값과 다릅니다. ({collection}/{id})");
                if (collection == "history" && matches.TryGetValue(item.Text("matchId", id), out var match) &&
                    match["request"]?["participants"] is JsonArray { Count: > 0 } players)
                {
                    var player = players[0];
                    var executed = player?["source"];
                    if (player.Text("language", "javascript") != language ||
                        !string.Equals(executed.Text("sha256"), file.Reference.Sha256, StringComparison.OrdinalIgnoreCase) ||
                        executed?["byteLength"] is not JsonValue length || !length.TryGetValue<long>(out var bytes) || bytes != file.Reference.ByteLength)
                        throw Invalid($"재대결용 코드가 실제 경기의 원문 정보와 일치하지 않습니다. ({id})");
                }
                var index = (file.Reference.SourceKey, language);
                if (files.TryGetValue(index, out var previous) && previous.Reference != file.Reference)
                    throw Invalid($"같은 코드 파일 키에 다른 원문이 있습니다. ({collection}/{id})");
                files.TryAdd(index, file);
                item["language"] = language;
                item["sourceKey"] = file.Reference.SourceKey.ToString("D");
                item["sourceHash"] = file.Reference.Sha256;
                if (collection == "algorithms" && item["publication"] is JsonObject publication)
                {
                    var publishedKey = Guid.Parse(publication.Text("sourceKey"));
                    var publishedLanguage = publication.Text("language");
                    var reference = await source.Describe(publishedKey, publishedLanguage);
                    if (!string.Equals(reference.Sha256, publication.Text("sourceHash"), StringComparison.OrdinalIgnoreCase))
                        throw Invalid($"등록 버전의 코드 파일 해시가 저장된 값과 다릅니다. ({id})");
                    files.TryAdd((publishedKey, publishedLanguage),
                        new(reference, publishedLanguage, () => source.Open(publishedKey, publishedLanguage)));
                }
            }
        }
        return files.Values.ToList();
    }

    private static async Task VerifySources(FileSourceStore target, List<SourceFile> files, bool copyMissing, bool requireExisting)
    {
        var missing = new List<SourceFile>();
        foreach (var file in files)
        {
            var key = file.Reference.SourceKey;
            var canonical = target.PathFor(key, file.Language);
            if (File.Exists(canonical) || requireExisting && File.Exists(target.ResolvePath(key, file.Language)))
            {
                if (await target.Describe(key, file.Language) != file.Reference)
                    throw new ServiceFault(409, $"PostgreSQL용 코드 파일의 크기 또는 해시가 원본과 다릅니다. ({key:D})", "operations_import_source_conflict");
            }
            else if (requireExisting)
                throw new ServiceFault(409, $"PostgreSQL에 이미 반영된 데이터의 코드 파일이 없습니다. ({key:D})", "operations_import_source_missing");
            else
                missing.Add(file);
        }
        if (!copyMissing) return;
        foreach (var file in missing)
        {
            try { await target.EnsureSnapshot(file.Reference.SourceKey, file.Reference, file.Open, file.Language); }
            catch (ServiceFault fault) when (fault.Code == "history_source_mismatch")
            {
                throw Invalid($"복사 중 코드 원문의 크기 또는 해시가 달라졌습니다. ({file.Reference.SourceKey:D})");
            }
        }
    }

    private static IEnumerable<string> UniqueIds(IEnumerable<JsonObject> rows, string collection)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var id = row.Text("id");
            if (!IsId(id) || !ids.Add(id)) throw Invalid($"중복되거나 올바르지 않은 식별자가 있습니다. ({collection})");
        }
        return ids;
    }

    private static bool IsId(string value) => value.Length == 36 && Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty;
    private static bool IsHash(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
    private static ServiceFault Invalid(string message) => new(400, message, "operations_import_invalid");
}
