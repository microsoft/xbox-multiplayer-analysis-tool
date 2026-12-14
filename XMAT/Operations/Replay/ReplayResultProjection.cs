// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Operations.Replay
{
    // Shared fixed-vocabulary normalization for GUI memory, summaries, and Agent projection.
    internal static class ReplayResultProjection
    {
        internal const string LiveMemoryEvidence = "liveMemory";
        internal const string CliSummaryEvidence = "cliSummary";

        internal const string UnknownName = "unknown";

        internal const string CompletedName = "completed";
        internal const string TimedOutName = "timedOut";
        internal const string TooLargeName = "tooLarge";
        internal const string FailedName = "failed";

        internal const string DetailNotRequestedName = "notRequested";
        internal const string DetailCompleteName = "complete";
        internal const string DetailLimitedName = "limited";
        internal const string DetailUnavailableName = "unavailable";
        internal const string DetailNotRetainedName = "notRetained";

        private static readonly HashSet<string> ItemCodes = new(StringComparer.Ordinal)
        {
            ReplaySender.RedirectOriginChangeCode,
            ReplaySender.RedirectInsecureCode,
            ReplaySender.RedirectUnsupportedCode,
            ReplaySender.RedirectLimitCode,
            ReplaySender.SendFailedCode,
            ReplaySender.TimeoutCode,
            ReplaySender.TooLargeCode,
            ReplaySender.ProxyAuthRequiredCode,
            ReplaySender.ProxyTunnelFailedCode,
            ReplaySender.ProxyUnreachableCode,
            ReplayOperation.ManagedRouteRefusedCode,
            ReplayOperation.ManagedRouteClosedCode,
            ReplayOperation.ManagedRouteBusyCode,
            ManagedReplayRouteClient.UnavailableCode,
            ManagedReplayRouteClient.DisconnectedCode,
            ManagedReplayRouteClient.IncompatibleCode,
            ManagedReplayRouteClient.InvalidRequestCode,
            ManagedReplayRouteClient.InvalidResponseCode,
            ManagedReplayRouteClient.IdentityInvalidCode,
            ManagedReplayRouteClient.FailedCode,
            RawCodes.SendCancelled,
            RawCodes.TargetDenied,
            RawCodes.Alpn,
            RawCodes.ResponseInvalid,
            RawCodes.ResponseIncomplete,
            RawCodes.ResponseCoding,
        };

        private static readonly string[] Transports =
        [
            ReplayTransportOptions.DirectName,
            ReplayTransportOptions.ConnectToName,
            ReplayTransportOptions.ProxyName,
            ReplayTransportOptions.ManagedName,
        ];

        internal static IReadOnlyCollection<string> KnownItemCodes => ItemCodes;

        internal static IReadOnlyList<string> KnownTransports => Transports;

        internal static string StateName(ReplayVerificationState state) => state switch
        {
            ReplayVerificationState.NotRequested => "notRequested",
            ReplayVerificationState.Match => "match",
            ReplayVerificationState.Mismatch => "mismatch",
            ReplayVerificationState.NotVerified => "notVerified",
            ReplayVerificationState.Unavailable => "unavailable",
            _ => UnknownName,
        };

        internal static string ReasonName(ReplayVerificationReason reason) => reason switch
        {
            ReplayVerificationReason.None => "none",
            ReplayVerificationReason.NoBaseline => "noBaseline",
            ReplayVerificationReason.CapturedResponseMissing => "capturedResponseMissing",
            ReplayVerificationReason.CapturedBodyNotKept => "capturedBodyNotKept",
            ReplayVerificationReason.SendIncomplete => "sendIncomplete",
            ReplayVerificationReason.MetadataUnavailable => "metadataUnavailable",
            _ => UnknownName,
        };

        internal static string OutcomeName(ReplayOutcome outcome) => outcome switch
        {
            ReplayOutcome.Completed => CompletedName,
            ReplayOutcome.TimedOut => TimedOutName,
            ReplayOutcome.TooLarge => TooLargeName,
            ReplayOutcome.Failed => FailedName,
            _ => UnknownName,
        };

        internal static string CodeName(string code) =>
            code == null ? null : ItemCodes.Contains(code) ? code : UnknownName;

        internal static string TransportName(string transport) =>
            transport != null && Array.IndexOf(Transports, transport) >= 0 ? transport : UnknownName;

        internal static string RefusalName(string refusal) =>
            refusal == null ? null : ManagedReplayRefusals.TryParse(refusal, out _) ? refusal : UnknownName;

        internal static string DetailName(VerifyDiffState state) => state switch
        {
            VerifyDiffState.Complete => DetailCompleteName,
            VerifyDiffState.Limited => DetailLimitedName,
            VerifyDiffState.Unavailable => DetailUnavailableName,
            _ => UnknownName,
        };

        // Infer only provable disposition; a missing verdict never implies verification was not requested.
        internal static ReplayVerificationDisposition DispositionOf(ReplayItemResult item, bool? verifyRequested)
        {
            ArgumentNullException.ThrowIfNull(item);
            if (item.VerificationDisposition != null)
            {
                return item.VerificationDisposition;
            }

            if (item.Verification != null)
            {
                return item.Verification.Matches
                    ? ReplayVerificationDisposition.Matched
                    : ReplayVerificationDisposition.Mismatched;
            }

            return verifyRequested switch
            {
                false => ReplayVerificationDisposition.NotRequested,
                true => ReplayVerificationDisposition.NotVerified(
                    item.Outcome == ReplayOutcome.Completed
                        ? ReplayVerificationReason.Unknown
                        : ReplayVerificationReason.SendIncomplete),
                _ => new ReplayVerificationDisposition(
                    ReplayVerificationState.Unknown, ReplayVerificationReason.MetadataUnavailable),
            };
        }

        // Difference detail state remains unknown when request/retention cannot be proved.
        internal static string DetailStateOf(bool? requested, VerifyDiffState? retained, bool notRetained)
        {
            if (retained is VerifyDiffState state)
            {
                return DetailName(state);
            }

            if (notRetained)
            {
                return DetailNotRetainedName;
            }

            return requested switch
            {
                false => DetailNotRequestedName,
                true => DetailUnavailableName,
                _ => UnknownName,
            };
        }

        internal static IReadOnlyList<string> DifferencesOf(ReplayVerification verification)
        {
            var differences = new List<string>(2);
            if (verification != null)
            {
                foreach (string name in new[] { ReplayVerifier.StatusDifference, ReplayVerifier.BodyDifference })
                {
                    if (verification.Differences.Contains(name))
                    {
                        differences.Add(name);
                    }
                }
            }

            return differences.AsReadOnly();
        }

        internal static ReplayResultRow FromItem(
            ReplayItemResult item, bool? verifyRequested, string detailState, string evidence)
        {
            ArgumentNullException.ThrowIfNull(item);
            ReplayVerificationDisposition disposition = DispositionOf(item, verifyRequested);
            string transport = TransportName(item.Transport);
            return new ReplayResultRow
            {
                Ordinal = item.Id,
                RequestNumber = item.RequestNumber,
                Sequence = item.Sequence,
                Iteration = item.Iteration,
                Outcome = OutcomeName(item.Outcome),
                StatusCode = item.StatusCode == 0 ? null : item.StatusCode,
                Code = CodeName(item.Code),
                Verification = new ReplayResultVerification
                {
                    State = StateName(disposition.State),
                    Reason = ReasonName(disposition.Reason),
                    Differences = DifferencesOf(item.Verification),
                    DetailState = detailState ?? UnknownName,
                },
                Transport = transport,
                LogicalSendId = transport == ReplayTransportOptions.ManagedName ? item.ManagedSendId?.ToString("N") : null,
                ManagedRefusal = RefusalName(item.ManagedRefusal),
                Evidence = evidence,
            };
        }
    }
}
