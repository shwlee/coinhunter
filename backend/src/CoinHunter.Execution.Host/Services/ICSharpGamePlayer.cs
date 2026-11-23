using System.Text.Json.Nodes;
using CoinHunter.Infrastructure.Execution;
namespace CoinHunter.Execution.Host.Services;

internal interface ICSharpGamePlayer
{
    JsonObject Descriptor {get;}
    CSharpHostReady? RuntimeIdentity {get;}
    Task Close();
}
