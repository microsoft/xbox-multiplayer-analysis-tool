// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using XMAT.DataAbstractionLayer;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Operations.Analysis
{
    // Builds the descriptive composition of the selected stored sessions once, before conversion. It changes no selection,
    // conversion, rule or timing value.
    internal sealed class CaptureAnalysisInterpretationBuilder
    {
        internal const string CapturedElapsedTime = "capturedElapsedTime";
        internal const string NoInterventionExclusion = "none";
        internal const string ReportScriptName = "analysis-interpretation.js";

        private static readonly ResponseInterventionKind[] Kinds =
        [
            ResponseInterventionKind.None,
            ResponseInterventionKind.AutoResponder,
            ResponseInterventionKind.ProxyGenerated,
            ResponseInterventionKind.AutoResponderMiss,
            ResponseInterventionKind.AutoResponderDrop,
            ResponseInterventionKind.AutoResponderReset,
            ResponseInterventionKind.BreakpointAborted,
            ResponseInterventionKind.BreakpointExpired,
            ResponseInterventionKind.BreakpointLimit,
            ResponseInterventionKind.BreakpointRevoked,
            ResponseInterventionKind.ManagedReplayRefused,
            ResponseInterventionKind.BreakpointEdited,
            ResponseInterventionKind.Unknown,
        ];

        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        private readonly Dictionary<ResponseInterventionKind, long> _selected = EmptyCounts();
        private readonly Dictionary<ResponseInterventionKind, long> _measured = EmptyCounts();
        private readonly Dictionary<ResponseInterventionKind, long> _missing = EmptyCounts();
        private readonly HashSet<Guid> _managedSends = new();
        private long _converted;
        private long _managedObservations;
        private long _selectedSessions;
        private long _skipped;

        internal Observation Observe(IDataRecord record)
        {
            Observation observed = Describe(record);
            ManagedReplayProvenance? managed = WebProxyCaptureSchema.ReadManagedReplay(record);
            _selectedSessions++;
            _selected[observed.Intervention]++;
            (observed.HasDuration ? _measured : _missing)[observed.Intervention]++;
            if (managed is ManagedReplayProvenance observation)
            {
                _managedObservations++;
                _managedSends.Add(observation.SendId);
            }
            return observed;
        }

        internal void RecordConversion(Observation observation, bool converted)
        {
            if (!_selected.ContainsKey(observation.Intervention))
                throw new ArgumentOutOfRangeException(nameof(observation));
            if (converted)
                _converted++;
            else
                _skipped++;
        }

        internal CaptureAnalysisInterpretation Build()
        {
            if (_converted + _skipped != _selectedSessions)
                throw new InvalidOperationException("Every selected session needs its actual conversion outcome.");
            return new(
                _selectedSessions,
                Counts(_selected),
                _converted,
                _skipped,
                new(
                    CapturedElapsedTime,
                    _measured.Values.Sum(),
                    _missing.Values.Sum(),
                    Counts(_measured),
                    Counts(_missing)),
                _managedObservations,
                _managedSends.Count,
                NoInterventionExclusion);
        }

        internal static string InterventionName(ResponseInterventionKind kind) => kind switch
        {
            ResponseInterventionKind.None => nameof(ResponseInterventionKind.None),
            ResponseInterventionKind.AutoResponder => nameof(ResponseInterventionKind.AutoResponder),
            ResponseInterventionKind.ProxyGenerated => nameof(ResponseInterventionKind.ProxyGenerated),
            ResponseInterventionKind.AutoResponderMiss => nameof(ResponseInterventionKind.AutoResponderMiss),
            ResponseInterventionKind.AutoResponderDrop => nameof(ResponseInterventionKind.AutoResponderDrop),
            ResponseInterventionKind.AutoResponderReset => nameof(ResponseInterventionKind.AutoResponderReset),
            ResponseInterventionKind.BreakpointAborted => nameof(ResponseInterventionKind.BreakpointAborted),
            ResponseInterventionKind.BreakpointExpired => nameof(ResponseInterventionKind.BreakpointExpired),
            ResponseInterventionKind.BreakpointLimit => nameof(ResponseInterventionKind.BreakpointLimit),
            ResponseInterventionKind.BreakpointRevoked => nameof(ResponseInterventionKind.BreakpointRevoked),
            ResponseInterventionKind.ManagedReplayRefused => nameof(ResponseInterventionKind.ManagedReplayRefused),
            ResponseInterventionKind.BreakpointEdited => nameof(ResponseInterventionKind.BreakpointEdited),
            _ => nameof(ResponseInterventionKind.Unknown),
        };

        internal static Observation Describe(IDataRecord record)
        {
            ArgumentNullException.ThrowIfNull(record);
            ResponseInterventionKind kind = WebProxyCaptureSchema.ReadResponseIntervention(record).Kind;
            if (!Kinds.Contains(kind))
                kind = ResponseInterventionKind.Unknown;
            return new(kind, CapturedElapsedTimeMs(record));
        }

        internal static byte[] ReportScript(CaptureAnalysisInterpretation interpretation)
        {
            ArgumentNullException.ThrowIfNull(interpretation);
            string json = JsonSerializer.Serialize(interpretation, JsonOptions);
            return Encoding.UTF8.GetBytes("var analysisInterpretation = " + json + ";\n");
        }

        private static IReadOnlyList<CaptureAnalysisInterventionCount> Counts(
            IReadOnlyDictionary<ResponseInterventionKind, long> counts) =>
            Array.AsReadOnly(Kinds.Select(kind => new CaptureAnalysisInterventionCount(
                InterventionName(kind), counts.GetValueOrDefault(kind))).ToArray());

        private static Dictionary<ResponseInterventionKind, long> EmptyCounts() =>
            Kinds.ToDictionary(kind => kind, _ => 0L);

        private static ulong? CapturedElapsedTimeMs(IDataRecord record)
        {
            string requestText = record.Str(WebServiceCaptureMethod.FieldKey_RequestTimestamp);
            string responseText = record.Str(WebServiceCaptureMethod.FieldKey_ResponseTimestamp);
            if (string.IsNullOrEmpty(requestText) || string.IsNullOrEmpty(responseText) ||
                !DateTime.TryParse(requestText, out DateTime request) ||
                !DateTime.TryParse(responseText, out DateTime response) ||
                !ProxyConnectionModel.IsPlaced(request))
            {
                return null;
            }
            double milliseconds = ProxyConnectionModel.Elapsed(request, response).TotalMilliseconds;
            return double.IsFinite(milliseconds) && milliseconds >= 0 && milliseconds <= ulong.MaxValue
                ? (ulong)milliseconds
                : null;
        }

        internal readonly record struct Observation(
            ResponseInterventionKind Intervention,
            ulong? CapturedElapsedTimeMs)
        {
            internal bool HasDuration => CapturedElapsedTimeMs.HasValue;
        }
    }
}
