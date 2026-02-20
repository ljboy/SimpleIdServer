using System;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Tokens;
using SimpleIdServer.Configuration;
using SimpleIdServer.IdServer.UI.AuthProviders;

namespace SimpleIdServer.IdServer.Startup.Converters;

public sealed class EntraOptionsLite : IDynamicAuthenticationOptions<OpenIdConnectOptions>
{
    [ConfigurationRecord("TenantId", "Tenant ID (Directory ID)", 0, IsRequired = true)]
    public string TenantId { get; set; } = default!;

    [ConfigurationRecord("ClientId", "Client ID (Application ID)", 1, IsRequired = true)]
    public string ClientId { get; set; } = default!;

    [ConfigurationRecord("ClientSecret", "Client secret", 2, null, CustomConfigurationRecordType.PASSWORD, IsRequired = true)]
    public string ClientSecret { get; set; } = default!;

    [ConfigurationRecord("CallbackPath", "Callback path", 3, IsRequired = true)]
    public string CallbackPath { get; set; } = "/signin-oidc-entraid";

    [ConfigurationRecord("Scopes", "Scopes (space-separated)", 4, IsRequired = true)]
    public string Scopes { get; set; } = "openid profile email";

    [ConfigurationRecord("SaveTokens", "Save tokens", 5)]
    public bool SaveTokens { get; set; } = true;

    [ConfigurationRecord("ResponseType", "Response type", 6)]
    public string ResponseType { get; set; } = "id_token";

    public OpenIdConnectOptions Convert()
    {
        var opts = new OpenIdConnectOptions
        {
            Authority = $"https://login.microsoftonline.com/{TenantId}/v2.0",
            ClientId = ClientId,
            ClientSecret = ClientSecret,
            CallbackPath = CallbackPath, 
            ResponseType = ResponseType,
            SaveTokens = SaveTokens,
            GetClaimsFromUserInfoEndpoint = false,
            TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = "name"
            }
        };

        // IMPORTANT: ensure these are not null (prevents WriteNonceCookie NRE)
        opts.NonceCookie ??= new Microsoft.AspNetCore.Http.CookieBuilder();
        opts.CorrelationCookie ??= new Microsoft.AspNetCore.Http.CookieBuilder();

        // For modern browsers behind a proxy/SSL termination:
        opts.NonceCookie.SameSite = SameSiteMode.None;
        opts.CorrelationCookie.SameSite = SameSiteMode.None;
        opts.NonceCookie.SecurePolicy = CookieSecurePolicy.Always;
        opts.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;

        opts.Scope.Clear();
        foreach (var s in Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            opts.Scope.Add(s);

        return opts;
    }
}