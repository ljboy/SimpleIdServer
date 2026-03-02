// Copyright (c) SimpleIdServer. All rights reserved.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root for license information.

namespace SimpleIdServer.IdServer.Website;

public class IdServerWebsiteOptions
{
    public string DefaultLanguage { get; set; } = "en";
    public string ScimUrl { get; set; } = "https://localhost:5003";
    public IdServerWebsiteFeatures Features { get; set; } = new IdServerWebsiteFeatures();
    internal bool IsReamEnabled { get; set; } = false;
    internal string InternalIssuer { get; set; }
    private string _issuer = "https://localhost:5001";
    internal string Issuer
    {
        get => InternalIssuer ?? _issuer;
        set => _issuer = value;
    }
    internal bool ForceHttps { get; set; } = false;
    internal string ClientId { get; set; }
    internal string ClientSecret { get; set; }
    internal bool IgnoreCertificateError { get; set; }
}

public class IdServerWebsiteFeatures
{
    public bool IsFederationEntitiesEnabled
    {
        get; set;
    } = true;

    public bool IsMigrationsEnabled
    {
        get; set;
    } = true;
}