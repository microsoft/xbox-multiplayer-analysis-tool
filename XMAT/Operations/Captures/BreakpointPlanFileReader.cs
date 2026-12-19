// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using XMAT.Operations.Matching;
using XMAT.Operations.Storage;

namespace XMAT.Operations.Captures
{
    internal static class BreakpointPlanFileReader
    {
        internal const int MaximumFileBytes = 256 * 1024;
        internal const string UnreadableCode = "capture.breakpoint.plan.unreadable";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
            MaxDepth = 16,
            Converters =
            {
                new JsonStringEnumConverter<BreakpointTargetScope>(
                    JsonNamingPolicy.CamelCase,
                    allowIntegerValues: false),
                new JsonStringEnumConverter<BreakpointCheckpointFlags>(
                    JsonNamingPolicy.CamelCase,
                    allowIntegerValues: false),
                new JsonStringEnumConverter<HttpRequestMatchMode>(
                    JsonNamingPolicy.CamelCase,
                    allowIntegerValues: false),
                new JsonStringEnumConverter<HttpRequestMatchComparison>(
                    JsonNamingPolicy.CamelCase,
                    allowIntegerValues: false),
            },
        };

        internal static OperationResult<BreakpointPlan> Read(string path, CancellationToken cancellationToken)
        {
            string json;
            try
            {
                json = LocalInputFile.ReadBoundedUtf8(path, MaximumFileBytes, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return Failure(
                    OperationOutcome.Cancelled,
                    CompileBreakpointPlanOperation.CancelledCode,
                    "Match rule loading was cancelled.");
            }
            catch (Exception exception) when (IsReadFailure(exception))
            {
                return Failure(
                    OperationOutcome.InvalidInput,
                    UnreadableCode,
                    "The Match rule file could not be read.");
            }
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                PlanDocument document = JsonSerializer.Deserialize<PlanDocument>(json, JsonOptions);
                var spec = new BreakpointPlanSpec(
                    document?.Version ?? 0,
                    document?.Scope ?? (BreakpointTargetScope)(-1),
                    document?.Checkpoint == null
                        ? null
                        : new(
                            document.Checkpoint.Matcher == null
                                ? null
                                : new(
                                    document.Checkpoint.Matcher.Pattern,
                                    document.Checkpoint.Matcher.Method,
                                    document.Checkpoint.Matcher.Mode ?? (HttpRequestMatchMode)(-1),
                                    document.Checkpoint.Matcher.Comparison ??
                                        (HttpRequestMatchComparison)(-1)),
                            document.Checkpoint.Stages ?? BreakpointCheckpointFlags.None,
                            document.Checkpoint.StatusCodes == null
                                ? null
                                : new HashSet<int>(document.Checkpoint.StatusCodes)));
                return OperationResult<BreakpointPlan>.Success(CompileBreakpointPlanOperation.Compile(spec));
            }
            catch (OperationCanceledException)
            {
                return Failure(
                    OperationOutcome.Cancelled,
                    CompileBreakpointPlanOperation.CancelledCode,
                    "Match rule loading was cancelled.");
            }
            catch (Exception exception) when (
                exception is ArgumentException or JsonException or NotSupportedException)
            {
                return Failure(
                    OperationOutcome.InvalidInput,
                    CompileBreakpointPlanOperation.InvalidCode,
                    "The Match rule file is invalid.");
            }
        }

        private static bool IsReadFailure(Exception exception) =>
            exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
                NotSupportedException or SecurityException or DecoderFallbackException;

        private static OperationResult<BreakpointPlan> Failure(
            OperationOutcome outcome,
            string code,
            string message) =>
            OperationResult<BreakpointPlan>.Failure(
                outcome,
                new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, message));

        private sealed record PlanDocument(
            int Version,
            BreakpointTargetScope? Scope,
            CheckpointDocument Checkpoint);

        private sealed record CheckpointDocument(
            MatcherDocument Matcher,
            BreakpointCheckpointFlags? Stages,
            int[] StatusCodes);

        private sealed record MatcherDocument(
            string Pattern,
            string Method,
            HttpRequestMatchMode? Mode,
            HttpRequestMatchComparison? Comparison);
    }
}
