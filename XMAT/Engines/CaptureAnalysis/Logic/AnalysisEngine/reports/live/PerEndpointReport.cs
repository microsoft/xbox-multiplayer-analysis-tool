// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using XMAT;

namespace CaptureAnalysisEngine
{
    public interface IEndpointReportData
    {
        int Warnings { get; }
        int Errors { get; }
        string Result { get; }
    }

    public class ReportMetadata : IEndpointReportData
    {
        public int Warnings { get; internal set; }
        public int Errors { get; internal set; }
        public string Result { get; internal set; }
    }

    public class ViolationCallData
    {
        public uint Id { get; set; }
        public string UriMethod { get; set; }
        public string EndpointFunctionCall { get; set; }
        public string Intervention { get; set; }
    }

    public class RuleViolationData
    {
        internal RuleViolationData()
        {
            CallData = new();
        }

        public string Level { get; set; }
        public string Summary { get; set; }
        public List<ViolationCallData> CallData { get; }
    }

    public class RuleReportData : IEndpointReportData
    {
        public int Warnings { get { return Metadata.Warnings; } }
        public int Errors { get { return Metadata.Errors; } }
        public string Result { get { return Metadata.Result; } }

        internal RuleReportData()
        {
            ResultData = new();
            Violations = new();
        }

        public string Name;
        public string Description;
        public ReportMetadata Metadata = new();
        public Dictionary<string, string> ResultData { get; }
        public List<RuleViolationData> Violations { get; }

        // The call frequency rule's counted calls, for the call rate charts; internal, so the report JSON leaves it out.
        internal CallRateTimeline CallRates { get; set; }
    }

    public class EndpointReportData : IEndpointReportData
    {
        public int Warnings { get { return Metadata.Warnings; } }
        public int Errors { get { return Metadata.Errors; } }
        public string Result { get { return Metadata.Result; } }

        internal EndpointReportData()
        {
            RuleReportData = new();
        }

        public string UriService;
        public string EndpointFunctionCall;
        // Kind distinguishes a captured endpoint from synthesized telemetry with the same name;
        // Unknown (the default) is never actionable.
        public EndpointKind Kind;
        // Physical host for host-list actions, or null when not actionable.
        public string ActionableHost;
        public ReportMetadata Metadata = new();
        public List<RuleReportData> RuleReportData { get; }

        [JsonIgnore]
        public EndpointKey Key => new(Kind, UriService);
    }

    public class PerEndpointReportDocument : ReportDocument, IEndpointReportData
    {
        private static readonly JsonSerializerOptions
            SerializerOptions = new()
            {
                IncludeFields = true,
            };

        public int Warnings { get { return Metadata.Warnings; } }
        public int Errors { get { return Metadata.Errors; } }
        public string Result { get { return Metadata.Result; } }

        internal PerEndpointReportDocument()
        {
            EndpointReportData = new();
        }

        public override string ToJson()
        {
            return JsonSerializer.Serialize(
                this,
                this.GetType(),
                SerializerOptions);
        }

        public override void WriteJson(
            Stream output)
        {
            ArgumentNullException.ThrowIfNull(output);
            JsonSerializer.Serialize(
                output,
                this,
                this.GetType(),
                SerializerOptions);
        }

        public ReportMetadata Metadata = new();
        public List<EndpointReportData> EndpointReportData { get; }
    }

    [Report]
    public class PerEndpointReport : Report
    {
        private static String[] SupportedRules = new String[] {
            BatchFrequencyRule.DisplayName,
            BurstDetectionRule.DisplayName,
            CallFrequencyRule.DisplayName,
            PollingDetectionRule.DisplayName,
            RepeatedCallsRule.DisplayName,
            SmallBatchDetectionRule.DisplayName,
            ThrottledCallsRule.DisplayName
        };

        public PerEndpointReport()
        {
        }

        public override ReportDocument RunReport(
            IEnumerable<RuleResult> result,
            Dictionary<String, Tuple<String, String, String>> endpoints)
        {
            var document = new PerEndpointReportDocument();

            // Grouped by endpoint identity, so a captured endpoint and synthesized telemetry
            // sharing a logical name are reported as separate endpoints.
            ILookup<string, IGrouping<EndpointKey, RuleResult>>
                endpointRules = result
                    .GroupBy(rule => rule.Identity)
                    .ToLookup(
                        group => group.Key.LogicalName,
                        StringComparer.Ordinal);

            foreach (var endpoint in endpoints)
            {
                foreach (var endpointResults in
                    endpointRules[endpoint.Key]
                        .OrderBy(group => group.Key.Kind))
                {
                    var endpointReportData = ReportEndpoint(endpointResults, endpoint);
                    if (endpointReportData != null)
                    {
                        document.EndpointReportData.Add(endpointReportData);
                    }
                }
            }

            GenerateMetaData(ref document.Metadata, document.EndpointReportData);

            return document;
        }

        public EndpointReportData ReportEndpoint(
            IGrouping<EndpointKey, RuleResult> endpointResults,
            KeyValuePair<String, Tuple<String, String, String>> endpoint)
        {
            if (!endpointResults.Any())
            {
                return null;
            }

            var endpointReportData = new EndpointReportData();

            endpointReportData.UriService = endpoint.Key;
            endpointReportData.EndpointFunctionCall = endpoint.Value.Item3;
            endpointReportData.Kind = endpointResults.Key.Kind;
            endpointReportData.ActionableHost = endpointResults.Key.Kind == EndpointKind.Captured
                ? endpointResults.First().ActionableHost
                : null;

            foreach (var rule in endpointResults)
            {
                var ruleReportData = ReportRule(rule);
                if (ruleReportData != null)
                {
                    endpointReportData.RuleReportData.Add(ruleReportData);
                }
            }

            GenerateMetaData(ref endpointReportData.Metadata, endpointReportData.RuleReportData);

            return endpointReportData;
        }

        public RuleReportData ReportRule(RuleResult rule)
        {
            if (rule == null)
            {
                return null;
            }

            if (!SupportedRules.Contains(rule.RuleName))
            {
                return null;
            }

            var ruleReportData = new RuleReportData();

            ruleReportData.Name = rule.RuleName;
            ruleReportData.Description = rule.RuleDescription;
            ruleReportData.CallRates = rule.CallRates;

            ruleReportData.Metadata.Errors = rule.Violations.Count(v => v.m_level == ViolationLevel.Error);
            ruleReportData.Metadata.Warnings = rule.Violations.Count(v => v.m_level == ViolationLevel.Warning);

            DetermineMetadaResult(ref ruleReportData.Metadata);

            // rule result data
            foreach (var data in rule.Results)
            {
                ruleReportData.ResultData.Add(data.Key, data.Value.ToString());
            }

            // rule violation data
            foreach (var violation in rule.Violations)
            {
                RuleViolationData ruleViolationData = new();

                switch (violation.m_level)
                {
                    case ViolationLevel.Error:
                        ruleViolationData.Level = Localization.GetLocalizedString("LTA_VIOLATION_LEVEL_ERROR");
                        break;
                    case ViolationLevel.Warning:
                        ruleViolationData.Level = Localization.GetLocalizedString("LTA_VIOLATION_LEVEL_WARNING");
                        break;
                    case ViolationLevel.Info:
                        ruleViolationData.Level = Localization.GetLocalizedString("LTA_VIOLATION_LEVEL_INFO");
                        break;
                    default:
                        ruleViolationData.Level = Localization.GetLocalizedString("LTA_VIOLATION_LEVEL_UNKNOWN");
                        break;
                }

                ruleViolationData.Summary = violation.m_summary;

                // rule violation call data
                foreach (var call in violation.m_violatingCalls)
                {
                    ViolationCallData violationCallData = new();

                    violationCallData.Id = call.Id;
                    violationCallData.UriMethod = call.Uri;
                    violationCallData.Intervention =
                        call.EndpointKind == EndpointKind.Captured ? call.Intervention : null;

                    if (call.m_xsapiMethods != null)
                    {
                        violationCallData.EndpointFunctionCall = call.m_xsapiMethods.Item3;
                    }
                    else
                    {
                        violationCallData.EndpointFunctionCall = @"[UNMAPPED]";
                    }

                    ruleViolationData.CallData.Add(violationCallData);
                }

                ruleReportData.Violations.Add(ruleViolationData);
            }

            return ruleReportData;
        }

        private void DetermineMetadaResult(ref ReportMetadata reportMetadata)
        {
            if (reportMetadata.Errors > 0)
            {
                reportMetadata.Result = "Error";
            }
            else if (reportMetadata.Warnings > 0)
            {
                reportMetadata.Result = "Warning";
            }
            else
            {
                reportMetadata.Result = "Pass";
            }
        }

        private void GenerateMetaData(
            ref ReportMetadata reportMetadata,
            IEnumerable<IEndpointReportData> endpointResults)
        {
            int warningCounts = 0;
            int errorCounts = 0;

            foreach (var result in endpointResults)
            {
                warningCounts += result.Warnings;
                errorCounts += result.Errors;
            }

            reportMetadata.Warnings = warningCounts;
            reportMetadata.Errors = errorCounts;

            DetermineMetadaResult(ref reportMetadata);
        }
    }
}
