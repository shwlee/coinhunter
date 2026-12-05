using System.Text.Json.Nodes;
using CoinHunter.Infrastructure.Execution;
using CoinHunter.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;

namespace CoinHunter.Infrastructure;

// Trusted server configuration only. A stored validation receipt never enables a language.
public sealed class AlgorithmLanguages(IConfiguration configuration)
{
    public const string CSharpPolicy = "csharp-windows-beta-v1";
    public const string CSharpProfile = "csharp-restricted-c1-v5";
    public bool PolicySelected => configuration.GetValue("Backend:Languages:CSharpPolicyEnabled",false);
    public bool PolicyEnabled => CSharpEnabled && PolicySelected;
    public string ActiveCSharpProfile => PolicySelected ? CoinHunter.Contracts.CSharpProfiles.Policy : CSharpProfile;
    public string ActiveCSharpPolicy => PolicySelected ? "csharp-windows-reset-beta-v2" : CSharpPolicy;
    public string ActivePreflight => PolicySelected ? CSharpArtifactPreflight.ResetProfile : CSharpArtifactPreflight.Profile;
    public bool JavaScriptEnabled => configuration.GetValue("Backend:Languages:JavaScriptEnabled", true);
    public bool CSharpRequested => configuration.GetValue("Backend:Languages:CSharpBetaEnabled", false);
    public bool CSharpEnabled => CSharpRequested && OperatingSystem.IsWindows();
    public void Require(string language, bool authenticated)
    {
        if (language == "javascript")
        {
            if (!JavaScriptEnabled) throw new ServiceFault(503, "JavaScript 지원이 서버 설정에서 비활성화되었습니다.");
            return;
        }
        if (language != "csharp") throw new ServiceFault(400, "지원하지 않는 알고리즘 언어입니다.");
        if (!authenticated) throw new ServiceFault(401, "C# 베타는 로그인 후 사용할 수 있습니다.");
        if (!CSharpEnabled) throw new ServiceFault(503, "C# 베타 지원이 활성화되지 않았습니다.");
    }
    public JsonObject Describe(bool? executionReady = null, bool? javascriptReady = null) => new()
    {
        ["contractVersion"] = 1,
        ["languages"] = new JsonArray
        {
            new JsonObject { ["id"] = "javascript", ["name"] = "JavaScript", ["extension"] = ".js", ["enabled"] = JavaScriptEnabled && javascriptReady != false, ["requiresLogin"] = false, ["status"] = "supported", ["profile"] = "javascript-preflight-v2", ["reason"] = !JavaScriptEnabled ? "JavaScript 지원이 서버 설정에서 비활성화되었습니다." : javascriptReady == false ? "JavaScript 실행 서비스가 준비되지 않았습니다." : "" },
            new JsonObject { ["id"] = "csharp", ["name"] = "C#", ["extension"] = ".cs", ["enabled"] = CSharpEnabled && executionReady != false, ["requiresLogin"] = true, ["status"] = "beta", ["profile"] = ActiveCSharpProfile, ["validationProfile"] = ActivePreflight, ["policy"] = ActiveCSharpPolicy,["resetSupported"]=PolicyEnabled,
                ["reason"] = CSharpRequested && !OperatingSystem.IsWindows() ? "C# 베타는 Windows 실행 환경에서만 지원합니다." : !CSharpEnabled ? "C# 베타는 아직 활성화되지 않았습니다." : executionReady == false ? "C# 실행 서비스가 준비되지 않았습니다." : "로그인 사용자 대상 Windows 베타" }
        }
    };
}
