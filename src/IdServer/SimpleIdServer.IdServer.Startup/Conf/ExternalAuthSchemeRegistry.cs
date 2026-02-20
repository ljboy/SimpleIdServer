using System.Collections.Generic;
using Microsoft.AspNetCore.Authentication.Facebook;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using SimpleIdServer.IdServer.Builders;
using SimpleIdServer.IdServer.Domains;
using SimpleIdServer.IdServer.Startup.Converters;

namespace SimpleIdServer.IdServer.Startup.Conf;

public static class ExternalAuthSchemeRegistry
{
    public static AuthenticationSchemeProviderDefinition Facebook =
        AuthenticationSchemeProviderDefinitionBuilder.Create(
            "facebook", "Facebook", typeof(FacebookHandler), typeof(FacebookOptionsLite)).Build();

    public static AuthenticationSchemeProviderDefinition Google =
        AuthenticationSchemeProviderDefinitionBuilder.Create(
            "google", "Google", typeof(GoogleHandler), typeof(GoogleOptionsLite)).Build();

    public static AuthenticationSchemeProviderDefinition EntraId =
        AuthenticationSchemeProviderDefinitionBuilder.Create(
            "entraid", "EntraId", typeof(OpenIdConnectHandler), typeof(EntraOptionsLite)).Build();

    public static List<AuthenticationSchemeProviderDefinition> Definitions =>
        [Facebook, Google, EntraId];

    public static List<AuthenticationSchemeProvider> Providers =>
    [
        AuthenticationSchemeProviderBuilder.Create(Facebook, "Facebook", "Facebook", "Facebook").Build(),
        AuthenticationSchemeProviderBuilder.Create(Google, "Google", "Google", "Google").Build(),
        AuthenticationSchemeProviderBuilder.Create(EntraId, "EntraId", "EntraId", "EntraId").Build()
    ];
}
