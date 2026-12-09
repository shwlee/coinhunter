using System.Text.Json.Nodes;
using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Operations.Api.Services;

public sealed class AccountService(IAccountStore store, ISourceStore sources)
{
    public Task<JsonObject?> User(string id) => store.FindActiveUser(id);
    public Task<JsonObject> SaveProfile(string id, JsonObject profile)
    {
        var nickname = profile.Text("nickname").Trim();
        var avatarId = profile.Text("avatarId");
        if (nickname.Length is < 1 or > 24 || nickname.Any(char.IsControl))
            throw new ServiceFault(400, "닉네임을 1~24자로 입력하세요.");
        if (avatarId is not ("kobi" or "pengko" or "nyangtami" or "dino" or "lumi"))
            throw new ServiceFault(400, "대표 캐릭터를 선택하세요.");
        return store.Change(data =>
        {
            var user = JsonData.Find(data, "users", id);
            if (!user.Bool("active")) throw new ServiceFault(403, "이용이 중지된 계정입니다.");
            user["nickname"] = nickname;
            user["avatarId"] = avatarId;
            return Task.FromResult(new JsonObject { ["nickname"] = nickname, ["avatarId"] = avatarId });
        }, "users");
    }

    public Task<JsonArray> Users() => store.Read(data => new JsonArray(JsonData.Array(data, "users").OfType<JsonObject>().Select(user =>
    {
        var result = user.CloneObject();
        var providers = JsonData.Array(data, "identities").OfType<JsonObject>().Where(link => link.Text("userId") == user.Text("id")).Select(link => link.Text("provider")).Distinct().ToArray();
        result["authProviders"] = new JsonArray((providers.Length == 0 ? ["mock"] : providers).Select(value => (JsonNode)JsonValue.Create(value)!).ToArray());
        return (JsonNode)result;
    }).ToArray()), "users", "identities");
    public Task<JsonObject> Login(string email, string? subject = null) => store.Change(data =>
    {
        email = email.Trim().ToLowerInvariant();
        if (email.Length > 320 || !System.Net.Mail.MailAddress.TryCreate(email, out var address) || address.Address != email)
            throw new ServiceFault(400, "이메일을 확인하세요.");
        var users = JsonData.Array(data, "users"); var identities = JsonData.Array(data, "identities");
        JsonObject? user;
        if (subject is null)
            user = users.OfType<JsonObject>().SingleOrDefault(user => user.Text("email") == email && !identities.OfType<JsonObject>().Any(link => link.Text("userId") == user.Text("id")));
        else
        {
            var links = identities.OfType<JsonObject>().Where(link => link.Text("provider") == "google" && link.Text("subject") == subject).ToArray();
            if (links.Length > 1) throw new ServiceFault(503, "중복된 인증 신원을 확인하세요.");
            user = links.Length == 0 ? null : users.OfType<JsonObject>().SingleOrDefault(user => user.Text("id") == links[0].Text("userId")) ?? throw new ServiceFault(503, "연결된 계정이 없습니다.");
        }
        if (user is null)
        {
            user = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["email"] = email, ["role"] = "user", ["active"] = true };
            users.Add(user);
            if (subject is not null) identities.Add(new JsonObject { ["provider"] = "google", ["subject"] = subject, ["userId"] = user.Text("id"), ["createdAt"] = DateTimeOffset.UtcNow.ToString("O") });
        }
        if (!user.Bool("active")) throw new ServiceFault(403, "이용이 중지된 계정입니다.");
        user["email"] = email;
        return Task.FromResult(user.CloneObject());
    }, "users", "identities");
    public Task<JsonObject> UpdateUser(string id, JsonObject input, string actor) => store.Change(data =>
    {
        var user = JsonData.Find(data, "users", id); var active = input.Bool("active"); var role = input.Text("role");
        if (input["active"] is null || role is not ("user" or "admin")) throw new ServiceFault(400, "사용자 설정을 확인하세요.");
        if (input.ContainsKey("expectedActive") || input.ContainsKey("expectedRole"))
            if (input["expectedActive"] is null || input.Text("expectedRole") != user.Text("role") || input.Bool("expectedActive") != user.Bool("active"))
                throw new ServiceFault(409, "사용자 설정이 변경되었습니다.");
        if (user.Bool("active") && user.Text("role") == "admin" && (!active || role != "admin") &&
            (id == actor || JsonData.Array(data, "users").OfType<JsonObject>().Count(item => item.Bool("active") && item.Text("role") == "admin") <= 1))
            throw new ServiceFault(409, "본인 또는 마지막 활성 관리자는 중지·강등할 수 없습니다.");
        user["active"] = active; user["role"] = role;
        return Task.FromResult(user.CloneObject());
    }, "users");
    public async Task<OperationsList> Algorithms(string owner, OperationsPage? page)
    {
        var list = await store.ListAlgorithms(owner, page);
        return list with { Items = PublicItems(list.Items) };
    }

    public async Task<JsonObject> Algorithm(string owner, string id, bool history = false) =>
        await store.FindAlgorithm(owner, id, history) ?? throw new ServiceFault(404, "알고리즘을 찾을 수 없습니다.");

    public async Task<JsonObject> Save(string owner, string? id, string name, int revision, Guid sourceKey, string? sourceHash = null, string? language = null, JsonObject? validation = null) =>
        JsonData.Metadata(await store.SaveAlgorithm(new(owner, id, name, revision, sourceKey, sourceHash, language, validation)));

    public Task SoftDeleteAlgorithm(string owner, string id, int revision) =>
        store.SoftDeleteAlgorithm(owner, id, revision);
    public Task<JsonObject[]> ValidationTargets(string owner, string hash, string language = "javascript") =>
        store.FindValidationTargets(owner, hash, language);
    public Task<bool> BeginValidation(string owner, string id, int revision, Guid sourceKey, JsonObject validation, string language, string? hash, Guid attempt)
        => ChangeValidation(owner, id, revision, sourceKey, validation, language, hash, attempt, true);
    public Task<bool> SetValidation(string owner, string id, int revision, Guid sourceKey, JsonObject validation, string? expectedLanguage = null, string? expectedHash = null, Guid? expectedAttempt = null)
        => ChangeValidation(owner, id, revision, sourceKey, validation, expectedLanguage, expectedHash, expectedAttempt, false);
    private Task<bool> ChangeValidation(string owner, string id, int revision, Guid sourceKey, JsonObject validation, string? expectedLanguage, string? expectedHash, Guid? attempt, bool begin) =>
        store.SaveAlgorithmValidation(new(owner, id, revision, sourceKey, validation, expectedLanguage, expectedHash, attempt, begin));
    public Task<bool> RecoverValidations(string version, string? csharpVersion = null, bool csharpEnabled = false) => store.Change(data =>
    {
        foreach (var item in JsonData.Array(data, "algorithms").OfType<JsonObject>().Where(item => item["deletedAt"] is null))
        {
            var validation = item["validation"] as JsonObject;
            if (validation?.Text("state") == "pending") { item["validation"] = new JsonObject { ["state"] = "unverified", ["message"] = "검사가 중단됐습니다. 다시 검사하세요." }; item.Remove("validationAttempt"); }
            else if (validation is null || validation.Text("version") != (item.Text("language", "javascript") == "javascript" ? version : csharpVersion ?? "")) { item["validation"] = new JsonObject { ["state"] = "stale", ["message"] = "현재 규약으로 다시 검사해야 합니다." }; item.Remove("validationAttempt"); }
            if (item.Text("language") == "csharp") item["validation"]!["executionAllowed"] = csharpEnabled && item["validation"]!.Text("state") is "passed" or "warning";
        }
        return Task.FromResult(true);
    }, "algorithms");
    public async Task<JsonArray> History(string owner) => (await History(owner, null)).Items;

    public async Task<HistoryList> History(string owner, HistoryPage? page)
    {
        var list = await store.ListHistory(owner, page);
        return list with { Items = PublicItems(list.Items, removeOwner: true) };
    }

    private static JsonArray PublicItems(JsonArray rows, bool removeOwner = false)
    {
        var items = new JsonArray();
        foreach (var item in rows.OfType<JsonObject>())
        {
            var value = JsonData.Metadata(item);
            if (removeOwner) value.Remove("ownerId");
            items.Add(value);
        }
        return items;
    }
    public ISourceStore Sources => sources;
}
