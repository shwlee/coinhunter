using System.Text.Json.Nodes;

namespace CoinHunter.Infrastructure.Storage;

public sealed record AlgorithmPublication(string Id, int Revision, string Name, string Language, Guid SourceKey, string SourceHash)
{
    internal static AlgorithmPublication? From(JsonObject? algorithm)
    {
        if (algorithm is null || !OperationsRecords.IsActiveAlgorithm(algorithm) ||
            algorithm["publication"] is not JsonObject publication) return null;
        return new(publication.Text("id"), publication.Int("revision"), publication.Text("name"),
            publication.Text("language"), Guid.Parse(publication.Text("sourceKey")), publication.Text("sourceHash"));
    }

    internal static JsonObject Set(JsonObject? algorithm, int revision)
    {
        if (algorithm is null || !OperationsRecords.IsActiveAlgorithm(algorithm))
            throw new ServiceFault(404, "알고리즘을 찾을 수 없습니다.");
        if (revision < 1 || algorithm.Int("revision") != revision)
            throw new ServiceFault(409, "코드 목록을 새로 불러온 뒤 등록하세요.");
        var validation = algorithm["validation"];
        if ((validation.Text("state") is not ("passed" or "warning")) ||
            !validation.Bool("executionAllowed", validation.Text("state") == "passed") ||
            !Guid.TryParse(algorithm.Text("sourceKey"), out _) || algorithm.Text("sourceHash").Length != 64 ||
            validation.Text("sourceHash") != algorithm.Text("sourceHash"))
            throw new ServiceFault(409, "코드 검사를 통과한 저장 버전만 등록할 수 있습니다.");
        if (From(algorithm) is not { Revision: var current } || current != revision)
            algorithm["publication"] = new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString(),
                ["revision"] = revision,
                ["name"] = algorithm.Text("name"),
                ["language"] = algorithm.Text("language", "javascript"),
                ["sourceKey"] = algorithm.Text("sourceKey"),
                ["sourceHash"] = algorithm.Text("sourceHash")
            };
        return From(algorithm)!.Metadata();
    }

    public JsonObject Metadata() => new()
    {
        ["id"] = Id, ["revision"] = Revision, ["name"] = Name, ["language"] = Language
    };

    internal static ServiceFault Unavailable() =>
        new(409, "대결 상대의 등록이 변경되었습니다. 목록에서 상대를 다시 선택하세요.", "opponent_unavailable");
}
