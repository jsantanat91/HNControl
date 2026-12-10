using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace HNControl.Web.Services;

/// <summary>Dedicated service credential; an interactive Control session is never sufficient.</summary>
public sealed class CheckInIntegrationAuth(IConfiguration configuration) : IAsyncAuthorizationFilter
{
    public static bool Matches(string? configured, string? supplied) =>
        configured is { Length: >= 32 and <= 512 } && !string.IsNullOrWhiteSpace(configured)
        && supplied is { Length: >= 32 and <= 512 }
        && CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(configured)),
            SHA256.HashData(Encoding.UTF8.GetBytes(supplied)));

    public Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        var key = configuration["CheckInIntegration:ApiKey"];
        if (!configuration.GetValue<bool>("CheckInIntegration:Enabled")
            || key is not { Length: >= 32 and <= 512 } || string.IsNullOrWhiteSpace(key))
        {
            context.Result = new ObjectResult(new { message = "Integración Check-In no disponible." }) { StatusCode = 503 };
            return Task.CompletedTask;
        }

        var headers = context.HttpContext.Request.Headers.Authorization;
        if (headers.Count != 1 || !AuthenticationHeaderValue.TryParse(headers[0], out var authorization)
            || !string.Equals(authorization.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || !Matches(key, authorization.Parameter))
        {
            context.HttpContext.Response.Headers.WWWAuthenticate = "Bearer";
            context.Result = new UnauthorizedObjectResult(new { message = "Credencial de integración inválida." });
        }
        return Task.CompletedTask;
    }
}
