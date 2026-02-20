// Copyright (c) SimpleIdServer. All rights reserved.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root for license information.

using System;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using SimpleIdServer.DPoP;
using SimpleIdServer.IdServer.DTOs;
using SimpleIdServer.IdServer.Helpers;
using SimpleIdServer.IdServer.Options;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace SimpleIdServer.IdServer.Api.Token.TokenBuilders
{
    public class RefreshTokenBuilder : ITokenBuilder
    {
        private readonly IGrantedTokenHelper _grantedTokenHelper;
        private readonly IdServerHostOptions _options;

        private readonly ILogger<RefreshTokenBuilder> _logger;

        public RefreshTokenBuilder(
            IGrantedTokenHelper grantedTokenHelper,
            IOptions<IdServerHostOptions> options,
            ILogger<RefreshTokenBuilder> logger)
        {
            _grantedTokenHelper = grantedTokenHelper;
            _options = options.Value;
            _logger = logger;
        }

        protected IGrantedTokenHelper GrantedTokenHelper => _grantedTokenHelper;
        public string Name => TokenResponseParameters.RefreshToken;

        public virtual async Task Build(BuildTokenParameter parameter, HandlerContext handlerContext, CancellationToken cancellationToken, bool useOriginalRequest = false)
        {
            using (var activity = Tracing.BasicActivitySource.StartActivity("BuildRefreshToken"))
            {
                var dic = new JsonObject();
                if (handlerContext.Request.RequestData != null)
                {
                    foreach (var record in handlerContext.Request.RequestData)
                    {
                        try
                        {
                            if (record.Value is JsonValue jv)
                            {
                                var valueText = GetJsonValueAsString(jv);
                                dic.Add(record.Key, QueryCollectionExtensions.GetValue(valueText));
                            }
                            else
                            {
                                dic.Add(record.Key, QueryCollectionExtensions.GetValue(record.Value.ToJsonString()));
                            }
                        }
                        catch (Exception ex)
                        {
                            string raw = null;
                            string kind = null;

                            try
                            {
                                raw = record.Value?.ToJsonString();
                            }
                            catch { /* ignore */ }

                            try
                            {
                                if (record.Value is JsonValue jvv)
                                    kind = jvv.TryGetValue<System.Text.Json.JsonElement>(out var el) ? el.ValueKind.ToString() : "Unknown";
                                else
                                    kind = record.Value?.GetType().FullName;
                            }
                            catch { /* ignore */ }

                            _logger.LogError(ex,
                                "RefreshTokenBuilder failed to serialize RequestData key '{Key}'. JsonKind='{Kind}', Raw='{Raw}'.",
                                record.Key, kind, raw);

                            throw;
                        }
                    }
                }

                if (handlerContext.User != null)
                    dic.Add(JwtRegisteredClaimNames.Sub, handlerContext.User.Name);

                var authorizationCode = string.Empty;
                handlerContext.Response.TryGet(AuthorizationResponseParameters.Code, out authorizationCode);
                string jkt = null;
                if (handlerContext.DPOPProof != null)
                    jkt = handlerContext.DPOPProof.PublicKey().CreateThumbprint();

                var sessionId = handlerContext.Session?.SessionId;
                var refreshToken = await GrantedTokenHelper.AddRefreshToken(
                    handlerContext.Client.ClientId,
                    authorizationCode,
                    parameter.GrantId,
                    dic,
                    handlerContext.OriginalRequest,
                    handlerContext.Client.RefreshTokenExpirationTimeInSeconds ?? _options.DefaultRefreshTokenExpirationTimeInSeconds,
                    jkt,
                    sessionId,
                    cancellationToken);
                handlerContext.Response.Add(TokenResponseParameters.RefreshToken, refreshToken);
            }
        }
        
        private static string GetJsonValueAsString(JsonValue jv)
        {
            // Try JsonElement first so we can format numbers/bools consistently
            if (jv.TryGetValue<System.Text.Json.JsonElement>(out var el))
            {
                return el.ValueKind switch
                {
                    System.Text.Json.JsonValueKind.String => el.GetString(),
                    System.Text.Json.JsonValueKind.Number => el.GetRawText(),   // keeps 123 / 12.34
                    System.Text.Json.JsonValueKind.True   => "true",
                    System.Text.Json.JsonValueKind.False  => "false",
                    System.Text.Json.JsonValueKind.Null   => null,
                    _ => el.GetRawText()
                };
            }

            // Fallback: whatever JsonNode thinks is best
            return jv.ToJsonString();
        }
    }
}
