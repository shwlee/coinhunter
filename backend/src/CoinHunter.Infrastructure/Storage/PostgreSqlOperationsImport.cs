using System.Text.Json.Nodes;
using Npgsql;

namespace CoinHunter.Infrastructure.Storage;

public sealed partial class PostgreSqlAccountStore
{
    public Task<bool> HasOperationsData() => ReadTransaction(async (connection, transaction) =>
    {
        var query = string.Join(" OR ", Collections.Select(collection => $"EXISTS (SELECT 1 FROM {Schema}.{collection})"));
        await using var command = new NpgsqlCommand("SELECT " + query, connection, transaction);
        return await command.ExecuteScalarAsync() is true;
    });

    public async Task<(bool RecordsPresent, int Maps, int MapRevisions, bool MapsPresent)> ImportFileOperations(
        JsonObject records, FileMapStore fileMaps, PostgreSqlMapStore postgresMaps, bool apply,
        Func<bool, bool, Task> verifySources)
    {
        var (maps, order) = await fileMaps.ReadForImport();
        foreach (var collection in Collections)
            foreach (var row in OperationsRecords.Rows(records, collection))
                ValidateImportText(row, collection);
        async Task<(bool, int, int, bool)> Import(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            var existing = await Load(connection, transaction, Collections);
            var recordsPresent = Collections.Any(collection => existing[collection]!.AsArray().Count > 0);
            if (recordsPresent && Collections.FirstOrDefault(collection =>
                !JsonNode.DeepEquals(existing[collection], records[collection])) is { } conflict)
                throw new ServiceFault(409, $"PostgreSQL의 운영 데이터가 파일과 다릅니다. ({conflict})", "operations_import_conflict");

            var catalog = maps.Count != 0 || order is not null
                ? await postgresMaps.ImportCatalog(connection, transaction, maps, order, apply)
                : (Maps: 0, Revisions: 0, AlreadyPresent: true);
            await verifySources(apply && !recordsPresent, recordsPresent);
            if (apply && !recordsPresent) await WriteChanges(connection, transaction, existing, records, Collections);
            return (recordsPresent, catalog.Maps, catalog.Revisions, catalog.AlreadyPresent);
        }
        return apply ? await WriteTransaction(Import) : await ReadTransaction(Import);
    }

    internal static void ValidateImportText(JsonObject row, string collection)
    {
        if (ContainsNullCharacter(row))
            throw new ServiceFault(400, $"PostgreSQL에 저장할 수 없는 NUL 문자가 있습니다. ({collection}/{row.Text("id")})",
                "operations_import_invalid");
    }

    private static bool ContainsNullCharacter(JsonNode? value) => value switch
    {
        JsonObject obj => obj.Any(field => field.Key.Contains('\0') || ContainsNullCharacter(field.Value)),
        JsonArray items => items.Any(ContainsNullCharacter),
        JsonValue scalar => scalar.TryGetValue<string>(out var text) && text.Contains('\0'),
        _ => false
    };
}
