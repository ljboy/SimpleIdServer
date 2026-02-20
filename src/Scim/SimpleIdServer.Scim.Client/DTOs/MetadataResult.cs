// Copyright (c) SimpleIdServer. All rights reserved.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root for license information.

using System;
using System.Text.Json.Serialization;
using SimpleIdServer.Scim.Client.Helpers;

namespace SimpleIdServer.Scim.Client.DTOs
{
    public class MetadataResult
    {
        [JsonPropertyName("created")]
        public DateTime Created { get; set; }

        [JsonPropertyName("lastModified")]
        public DateTime LastModified { get; set; }

        [JsonPropertyName("location")]
        public string Location { get; set; }

        [JsonPropertyName("resourceType")]
        public string ResourceType { get; set; }

        [JsonPropertyName("version")]
        [JsonConverter(typeof(StringOrNumberToStringConverter))]
        public string Version { get; set; }
    }
}