// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace XMAT.SharedInterfaces
{
    // Fixed-vocabulary Agent projection; unproved values stay unknown/absent.
    // Unknown values never default to Direct or match.
    // No request, response, endpoint, or free text is retained.
    public sealed record ReplayResultRow
    {
        public int Ordinal { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? RecordId { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? RequestNumber { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? Sequence { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Iteration { get; init; }

        public string Outcome { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? StatusCode { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string Code { get; init; }

        public ReplayResultVerification Verification { get; init; }

        public string Transport { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string LogicalSendId { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string ManagedRefusal { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string ResponseIntervention { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? ManagedHop { get; init; }

        public string Evidence { get; init; }
    }

    // Fixed verification metadata; difference detail content is never returned.
    public sealed record ReplayResultVerification
    {
        public string State { get; init; }

        public string Reason { get; init; }

        public IReadOnlyList<string> Differences { get; init; }

        public string DetailState { get; init; }
    }
}
