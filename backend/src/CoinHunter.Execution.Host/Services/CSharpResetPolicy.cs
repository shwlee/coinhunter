using CoinHunter.Infrastructure.Resources;

namespace CoinHunter.Execution.Host.Services;

// Private development policy, snapshotted at admission. No browser option.
internal sealed record CSharpResetPolicy(int MaxResets,int MaxConsecutiveFailures,int MaxWindowResets,int WindowMs,int PreparationMs,
    ResourceProfile Game,ResourceProfile Engine,ResourceProfile Member)
{
    internal string CompilationProfile {get;init;}=CoinHunter.Contracts.CSharpProfiles.Foundations;
    internal static CSharpResetPolicy Public(IConfiguration config)
    {
        var values=new ConfigurationBuilder().AddConfiguration(config).AddInMemoryCollection(new Dictionary<string,string?>{["Backend:CSharpResetCandidate:Enabled"]="true"}).Build();
        var policy=Read(values)!;
        return policy with{CompilationProfile=CoinHunter.Contracts.CSharpProfiles.Policy,Game=policy.Game with{MemoryBytes=checked(config.GetValue("Backend:Languages:CSharpGameMemoryMiB",2304)*1024L*1024),CpuRate=config.GetValue("Backend:Languages:CSharpGameCpuRate",10000)}};
    }
    internal int FirstHostProbe {get;init;}
    internal static CSharpResetPolicy? Read(IConfiguration config)
    {
        if(!config.GetValue("Backend:CSharpResetCandidate:Enabled",false))return null;
        int Value(string name,int fallback,int minimum,int maximum)
        {int value=config.GetValue("Backend:CSharpResetCandidate:"+name,fallback);if(value<minimum||value>maximum)throw new InvalidOperationException("Invalid reset candidate setting: "+name);return value;}
        return new(Value("MaxResets",3,1,20),Value("MaxConsecutiveFailures",2,1,20),Value("MaxWindowResets",3,1,20),Value("WindowMs",60000,1000,3600000),Value("PreparationMs",15000,500,30000),
            new("csharp-reset-game-v1",Value("GameMemoryMiB",2304,1024,8192)*1024L*1024,OperatingSystem.IsWindows()?5:640,10000),
            new("csharp-reset-engine-v1",Value("EngineMemoryMiB",512,128,2048)*1024L*1024,OperatingSystem.IsWindows()?1:128,10000),
            new("csharp-reset-member-v1",Value("MemberMemoryMiB",768,256,2048)*1024L*1024,OperatingSystem.IsWindows()?1:128,10000));
    }
    internal CSharpResetPolicy ForGame(int csharpPlayers,int javascriptPlayers)
    {
        var actual=this with{Engine=Engine with{ProcessCount=checked(Engine.ProcessCount*(1+javascriptPlayers))}};
        actual.ValidateGame(csharpPlayers);return actual;
    }
    private void ValidateGame(int csharpPlayers)
    {
        Game.Validate();Engine.Validate();Member.Validate();
        if(csharpPlayers is <1 or >4||Engine.MemoryBytes+csharpPlayers*Member.MemoryBytes>Game.MemoryBytes||Engine.ProcessCount+csharpPlayers*Member.ProcessCount>Game.ProcessCount)
            throw new CoinHunter.Infrastructure.Storage.ServiceFault(429,"리셋 후보의 엔진·플레이어 합산 자원 예산이 부족합니다.");
    }
}
