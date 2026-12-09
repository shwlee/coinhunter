using System.Text.Json.Nodes;
using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Operations.Api.Services;

public static class Maintenance
{
    public static async Task Run(string[] args, StorageSettings settings, IConfiguration configuration)
    {
        if (args.Length == 0) throw new InvalidOperationException("Use maintenance postgres-status, migrate-postgres, migrate-operations [--apply], migrate-maps [--apply], bootstrap <email> [mock|google], grant <user-id>, inspect, reconcile [--apply].");
        if (args is ["postgres-status"])
        {
            var status = await PostgreSqlAccountStore.GetSchemaStatus(OperationsStorage.ConnectionString(configuration));
            Console.WriteLine($"PostgreSQL schema: v{status.CurrentVersion} of v{status.TargetVersion} ({(status.IsCurrent ? "current" : "migration pending")}).");
            return;
        }
        if (args is ["migrate-postgres"] or ["initialize-postgres"])
        {
            var status = await PostgreSqlAccountStore.Migrate(OperationsStorage.ConnectionString(configuration));
            Console.WriteLine($"Operations PostgreSQL schema v{status.CurrentVersion} is current.");
            return;
        }
        if (args[0] == "migrate")
        {
            if (OperationsStorage.UsesPostgreSql(configuration))
                throw new ServiceFault(400, "기존 데이터 가져오기는 파일 저장소에서 실행하세요.");
            await LegacyMigration.Run(args, settings);
            return;
        }
        var store = OperationsStorage.Create(configuration, settings);
        using var storeLease = (IDisposable)store;
        if (store is PostgreSqlAccountStore database) await database.VerifySchema();
        if (args is ["migrate-maps"] or ["migrate-maps", "--apply"])
        {
            if (store is not PostgreSqlAccountStore target)
                throw new ServiceFault(400, "파일 맵 이전을 실행하려면 PostgreSQL 모드를 설정하세요.");
            var content = new GameContent(settings);
            var source = new FileMapStore(settings, content, store);
            var maps = new PostgreSqlMapStore(target, content);
            var apply = args.Length == 2;
            var result = await maps.ImportFileMaps(source, apply);
            var status = result.AlreadyPresent ? "Already present" : apply ? "Import committed" : "Dry run";
            Console.WriteLine($"{status}: {result.Maps} custom maps, {result.Revisions} revisions. File maps were left intact.");
            return;
        }
        var sources = OperationsStorage.Sources(configuration, settings);
        if (args is ["migrate-operations"] or ["migrate-operations", "--apply"])
        {
            if (store is not PostgreSqlAccountStore target)
                throw new ServiceFault(400, "운영 파일 이전을 실행하려면 PostgreSQL 모드를 설정하세요.");
            await OperationsFileMigration.Run(settings, target, sources, args.Length == 2);
            return;
        }
        if (args[0] == "bootstrap" && args.Length is 2 or 3)
        {
            var email = args[1].Trim().ToLowerInvariant(); var provider = args.Length == 3 ? args[2] : "google";
            if (provider is not ("mock" or "google") || !System.Net.Mail.MailAddress.TryCreate(email, out _)) throw new ServiceFault(400, "이메일·인증 방식을 확인하세요.");
            await store.Change(data =>
            {
                var users = JsonData.Array(data, "users"); var links = JsonData.Array(data, "identities");
                var matching = users.OfType<JsonObject>().Where(user => user.Text("email") == email &&
                    (provider == "mock" ? !links.OfType<JsonObject>().Any(link => link.Text("userId") == user.Text("id")) : links.OfType<JsonObject>().Any(link => link.Text("userId") == user.Text("id") && link.Text("provider") == "google"))).ToArray();
                if (matching.Length > 1) throw new ServiceFault(409, "계정 ID를 선택하여 grant를 사용하세요.");
                var user = matching.SingleOrDefault();
                if (users.OfType<JsonObject>().Any(value => value.Bool("active") && value.Text("role") == "admin" && value != user)) throw new ServiceFault(409, "활성 관리자가 이미 있습니다. grant를 사용하세요.");
                if (user is null)
                {
                    if (provider == "google") throw new ServiceFault(404, "먼저 Google 로그인하여 신원을 등록하세요. 이메일 자동 연결은 하지 않습니다.");
                    user = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["email"] = email }; users.Add(user);
                }
                user["role"] = "admin"; user["active"] = true;
                return Task.FromResult(true);
            }, "users", "identities");
            Console.WriteLine("Administrator bootstrap completed. Identity/email was not written to source configuration."); return;
        }
        if (args[0] == "grant" && args.Length == 2 && Guid.TryParseExact(args[1], "D", out var id))
        {
            await store.Change(data => { var user = JsonData.Find(data, "users", id.ToString()); if (!user.Bool("active")) throw new ServiceFault(409, "이용 중지 계정입니다."); user["role"] = "admin"; return Task.FromResult(true); }, "users");
            Console.WriteLine("Administrator role granted."); return;
        }
        if (args[0] is "inspect" or "reconcile")
        {
            var referenced = await store.Read(data =>
            {
                var paths = JsonData.Array(data, "algorithms").Concat(JsonData.Array(data, "history")).OfType<JsonObject>()
                    .SelectMany(item => item["publication"] is JsonObject publication ? new[] { item, publication } : [item])
                    .Select(item => sources.ResolvePath(Guid.Parse(item.Text("sourceKey")), item.Text("language", "javascript")))
                    .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                foreach (var match in JsonData.Array(data, "matches").OfType<JsonObject>().Where(item => !item.Bool("applied") && !item.Bool("completed")))
                {
                    var primary = (match["request"]?["participants"] as JsonArray)?.FirstOrDefault();
                    var staged = sources.PathFor(MatchService.HistorySourceKey(match.Text("id")), primary.Text("language", "javascript"));
                    if (File.Exists(staged)) paths.Add(staged);
                }
                return paths;
            }, "algorithms", "history", "matches");
            var missing = referenced.Where(path => !File.Exists(path)).ToArray();
            var orphans = Directory.Exists(sources.Root)
                ? Directory.EnumerateFiles(sources.Root)
                    .Where(path => IsHistoryTemporary(path) ||
                        Path.GetExtension(path).ToLowerInvariant() is ".js" or ".cs"
                        && Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out _) && !referenced.Contains(path)).ToArray()
                : [];
            Console.WriteLine($"Referenced sources: {referenced.Count}; missing: {missing.Length}; unreferenced: {orphans.Length}.");
            if (missing.Length > 0) throw new InvalidDataException("Missing referenced source files. Restore the coordinated backup before serving.");
            if (args[0] == "reconcile" && args.Length == 2 && args[1] == "--apply") foreach (var path in orphans) File.Delete(path);
            else if (args.Length != 1) throw new ArgumentException("Unknown maintenance options.");
            return;
        }
        throw new ArgumentException("Unknown maintenance command or arguments.");
    }

    private static bool IsHistoryTemporary(string path)
    {
        const string prefix = ".history-";
        const string suffix = ".tmp";
        const int keyLength = 36;
        const int nonceLength = 32;
        var name = Path.GetFileName(path);
        var separator = prefix.Length + keyLength;
        return name.Length == separator + 1 + nonceLength + suffix.Length
            && name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(suffix, StringComparison.Ordinal)
            && name[separator] == '-' && Guid.TryParseExact(name.AsSpan(prefix.Length, keyLength), "D", out _)
            && Guid.TryParseExact(name.AsSpan(separator + 1, nonceLength), "N", out _);
    }
}
