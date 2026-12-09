using CoinHunter.Infrastructure;
using CoinHunter.Operations.Api.Services;
using CoinHunter.Infrastructure.Storage;
using Microsoft.AspNetCore.Mvc;

namespace CoinHunter.Operations.Api.Controllers;

[ApiController]
public sealed class LanguagesController(AlgorithmLanguages languages, ExecutionClient execution) : ControllerBase
{
    [HttpGet("/api/languages")]
    public async Task<IActionResult> Get()
    {
        bool ready = false, javascriptReady = false;
        if (languages.CSharpEnabled || languages.JavaScriptEnabled)
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                var status = await execution.Call(HttpMethod.Get, "/internal/v1/languages", token: deadline.Token);
                ready = status["languages"]!.AsArray().Any(item => item!.Text("id") == "csharp" && item.Bool("enabled")&&item.Text("profile")==languages.ActiveCSharpProfile&&item.Text("policy")==languages.ActiveCSharpPolicy&&item.Text("validationProfile")==languages.ActivePreflight);
                javascriptReady = status["languages"]!.AsArray().Any(item => item!.Text("id") == "javascript" && item.Bool("enabled"));
            }
            catch (Exception error) when (error is ServiceFault or IOException or InvalidOperationException or System.Text.Json.JsonException || error is OperationCanceledException && !HttpContext.RequestAborted.IsCancellationRequested) { /* Do not advertise a language without an execution capability. */ }
        var capabilities = languages.Describe(ready, javascriptReady);
        capabilities["registeredOpponents"] = true;
        return Ok(capabilities);
    }
}
