using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IntegraTest;

/// <summary>Handler uwierzytelniania na potrzeby testów: tożsamość pochodzi z nagłówków ustawianych przez <see cref="FakeAuthExtensions.AsUser"/>.</summary>
public sealed class FakeAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "IntegraTest";
    public const string UserHeader = "X-Test-User";
    public const string NameHeader = "X-Test-Name";
    public const string RolesHeader = "X-Test-Roles";
    public const string ClaimsHeader = "X-Test-Claims";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(UserHeader, out var userId) || string.IsNullOrEmpty(userId))
            return Task.FromResult(AuthenticateResult.NoResult()); // anonim -> 401 na [Authorize]

        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId!), new("sub", userId!) };
        claims.Add(new Claim(ClaimTypes.Name, Request.Headers.TryGetValue(NameHeader, out var n) && n.Count > 0 ? n.ToString() : userId!));

        if (Request.Headers.TryGetValue(RolesHeader, out var roles))
            claims.AddRange(roles.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(r => new Claim(ClaimTypes.Role, r)));

        if (Request.Headers.TryGetValue(ClaimsHeader, out var raw) && raw.Count > 0)
        {
            var extra = JsonSerializer.Deserialize<Dictionary<string, string>>(
                Convert.FromBase64String(raw.ToString())) ?? new();
            claims.AddRange(extra.Select(kv => new Claim(kv.Key, kv.Value)));
        }

        var identity = new ClaimsIdentity(claims, SchemeName, ClaimTypes.Name, ClaimTypes.Role);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}

public static class FakeAuthExtensions
{
    /// <summary>
    /// Podmienia uwierzytelnianie aplikacji na testowe. Domyślnie przejmuje WSZYSTKIE istniejące schematy
    /// (np. JwtBearer, Cookies) – dzięki temu działa także <c>[Authorize(AuthenticationSchemes = "...")]</c>.
    /// Tożsamość ustawiasz na kliencie: <c>client.AsUser("42", roles: ["Admin"])</c>; bez tego żądanie jest anonimowe.
    /// </summary>
    public static TestAppBuilder<T> WithFakeAuth<T>(this TestAppBuilder<T> builder, bool replaceExistingSchemes = true)
        where T : class =>
        builder.ConfigureServices(s =>
        {
            s.AddAuthentication(o =>
            {
                o.DefaultScheme = FakeAuthHandler.SchemeName;
                o.DefaultAuthenticateScheme = FakeAuthHandler.SchemeName;
                o.DefaultChallengeScheme = FakeAuthHandler.SchemeName;
                o.DefaultForbidScheme = FakeAuthHandler.SchemeName;
            }).AddScheme<AuthenticationSchemeOptions, FakeAuthHandler>(FakeAuthHandler.SchemeName, _ => { });

            if (replaceExistingSchemes)
                s.Configure<AuthenticationOptions>(o =>
                {
                    foreach (var scheme in o.Schemes)
                        scheme.HandlerType = typeof(FakeAuthHandler);
                });
        });

    /// <summary>Ustawia tożsamość użytkownika dla wszystkich żądań tego klienta. Zwraca ten sam klient.</summary>
    public static HttpClient AsUser(this HttpClient client, string userId, string[]? roles = null,
        IReadOnlyDictionary<string, string>? claims = null, string? name = null)
    {
        client.AsAnonymous();
        client.DefaultRequestHeaders.Add(FakeAuthHandler.UserHeader, userId);
        if (name is not null) client.DefaultRequestHeaders.Add(FakeAuthHandler.NameHeader, name);
        if (roles is { Length: > 0 }) client.DefaultRequestHeaders.Add(FakeAuthHandler.RolesHeader, string.Join(',', roles));
        if (claims is { Count: > 0 })
            client.DefaultRequestHeaders.Add(FakeAuthHandler.ClaimsHeader,
                Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(claims)));
        return client;
    }

    /// <summary>Usuwa tożsamość – kolejne żądania są anonimowe.</summary>
    public static HttpClient AsAnonymous(this HttpClient client)
    {
        foreach (var h in new[] { FakeAuthHandler.UserHeader, FakeAuthHandler.NameHeader, FakeAuthHandler.RolesHeader, FakeAuthHandler.ClaimsHeader })
            client.DefaultRequestHeaders.Remove(h);
        return client;
    }
}
