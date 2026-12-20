// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.Operations.Matching;
using XMAT.Operations.Replay;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed class BreakpointEditOperationTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

        [Theory]
        [InlineData("capture")]
        [InlineData("run")]
        [InlineData("epoch")]
        [InlineData("generation")]
        [InlineData("pause")]
        [InlineData("revision")]
        public async Task EditIdentityMustMatchRunEpochGenerationAndRevision(string mismatch)
        {
            await using var harness = EditHarness.ForRequest();
            BreakpointPauseIdentity identity = mismatch switch
            {
                "capture" => harness.Identity with { CaptureId = Guid.NewGuid() },
                "run" => harness.Identity with { RunId = Guid.NewGuid() },
                "epoch" => harness.Identity with { CaptureEpoch = harness.Identity.CaptureEpoch + 1 },
                "generation" => harness.Identity with
                {
                    OperatorGeneration = harness.Identity.OperatorGeneration + 1,
                },
                "pause" => harness.Identity with { PauseId = Guid.NewGuid() },
                _ => harness.Identity with { Revision = harness.Identity.Revision + 1 },
            };

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    identity,
                    RequestBody("changed"u8.ToArray()));

            Assert.Equal(OperationOutcome.Conflict, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.StaleIdentity, result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
            Assert.Single(harness.Operator.Snapshot().Pending);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ConcurrentEditAndDecisionResolveExactlyOnce(bool resume)
        {
            await using var harness = EditHarness.ForRequest();
            using var reached = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var operation = new BreakpointEditDecisionOperation
            {
                BeforeCommit = phase =>
                {
                    Assert.Equal(BreakpointEditCommitPhase.ValidatedBeforeCoordinatorLock, phase);
                    reached.Set();
                    if (!release.Wait(Wait))
                    {
                        throw new TimeoutException();
                    }
                },
            };
            Task<OperationResult<BreakpointEditDecisionResult>> editing = Task.Run(() =>
                operation.ExecuteAsync(
                    harness.Edit(RequestBody("changed"u8.ToArray())),
                    OperationContext.None,
                    CancellationToken.None));
            Assert.True(reached.Wait(Wait));

            BreakpointDecisionStatus decision =
                harness.Operator.TryDecide(
                    harness.Operator.Generation,
                    harness.Pause.Id,
                    resume);
            release.Set();
            OperationResult<BreakpointEditDecisionResult> editResult =
                await editing.WaitAsync(Wait);

            Assert.Equal(BreakpointDecisionStatus.Accepted, decision);
            Assert.Equal(OperationOutcome.Conflict, editResult.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.NotPending, editResult.Value.Status);
            Assert.Equal(
                resume ? BreakpointWaitStatus.Resumed : BreakpointWaitStatus.Aborted,
                await harness.Waiting.WaitAsync(Wait));
            Assert.Equal("original", Text(harness.Request.BodyBytes));
        }

        [Fact]
        public async Task EditWinsBeforeLaterDecision()
        {
            await using var harness = EditHarness.ForRequest();

            OperationResult<BreakpointEditDecisionResult> edited =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    RequestBody("changed"u8.ToArray()));
            BreakpointDecisionStatus later = harness.Operator.TryDecide(
                harness.Operator.Generation,
                harness.Pause.Id,
                resume: false);

            Assert.True(edited.Succeeded);
            Assert.Equal(BreakpointEditDecisionStatus.Accepted, edited.Value.Status);
            Assert.Equal(BreakpointDecisionStatus.NotPending, later);
            Assert.Equal(BreakpointWaitStatus.Resumed, await harness.Waiting.WaitAsync(Wait));
            Assert.Equal("changed", Text(harness.Request.BodyBytes));
        }

        [Fact]
        public async Task CompetingEditsResolveExactlyOnce()
        {
            await using var harness = EditHarness.ForRequest();
            var operation = new BreakpointEditDecisionOperation();
            using var start = new ManualResetEventSlim();
            Task<OperationResult<BreakpointEditDecisionResult>> first = Task.Run(() =>
            {
                Assert.True(start.Wait(Wait));
                return operation.ExecuteAsync(
                    harness.Edit(RequestBody("first"u8.ToArray())),
                    OperationContext.None,
                    CancellationToken.None);
            });
            Task<OperationResult<BreakpointEditDecisionResult>> second = Task.Run(() =>
            {
                Assert.True(start.Wait(Wait));
                return operation.ExecuteAsync(
                    harness.Edit(RequestBody("second"u8.ToArray())),
                    OperationContext.None,
                    CancellationToken.None);
            });
            start.Set();

            OperationResult<BreakpointEditDecisionResult>[] results =
                await Task.WhenAll(first, second).WaitAsync(Wait);

            OperationResult<BreakpointEditDecisionResult> winner = Assert.Single(
                results,
                result => result.Value.Status == BreakpointEditDecisionStatus.Accepted);
            Assert.Single(results, result => result.Value.Status == BreakpointEditDecisionStatus.NotPending);
            Assert.Equal(BreakpointWaitStatus.Resumed, await harness.Waiting.WaitAsync(Wait));
            Assert.Equal(
                Text(winner.Value.Effective.Request.Body.AsSpan()),
                Text(harness.Request.BodyBytes));
        }

        [Fact]
        public async Task CancellationWhileHeldBeforeCommitChangesNothing()
        {
            await using var harness = EditHarness.ForRequest();
            using var reached = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var cancellation = new CancellationTokenSource();
            var operation = new BreakpointEditDecisionOperation
            {
                BeforeCommit = phase =>
                {
                    Assert.Equal(BreakpointEditCommitPhase.ValidatedBeforeCoordinatorLock, phase);
                    reached.Set();
                    if (!release.Wait(Wait))
                    {
                        throw new TimeoutException();
                    }
                },
            };
            Task<OperationResult<BreakpointEditDecisionResult>> editing = Task.Run(() =>
                operation.ExecuteAsync(
                    harness.Edit(RequestBody("changed"u8.ToArray())),
                    OperationContext.None,
                    cancellation.Token));
            Assert.True(reached.Wait(Wait));

            cancellation.Cancel();
            release.Set();
            OperationResult<BreakpointEditDecisionResult> result =
                await editing.WaitAsync(Wait);

            Assert.Equal(OperationOutcome.Cancelled, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.NotMade, result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
            Assert.Equal("original", Text(harness.Request.BodyBytes));
        }

        [Fact]
        public async Task TimeoutWinsHeldEditWithoutApplyingPatch()
        {
            var clock = new BreakpointCoordinatorTests.ManualClock();
            await using var harness = EditHarness.ForRequest(clock: clock);
            using var reached = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var operation = new BreakpointEditDecisionOperation
            {
                BeforeCommit = phase =>
                {
                    Assert.Equal(BreakpointEditCommitPhase.ValidatedBeforeCoordinatorLock, phase);
                    reached.Set();
                    if (!release.Wait(Wait))
                    {
                        throw new TimeoutException();
                    }
                },
            };
            Task<OperationResult<BreakpointEditDecisionResult>> editing = Task.Run(() =>
                operation.ExecuteAsync(
                    harness.Edit(RequestBody("changed"u8.ToArray())),
                    OperationContext.None,
                    CancellationToken.None));
            Assert.True(reached.Wait(Wait));

            clock.Advance(BreakpointCoordinator.MaximumPauseDuration);
            Assert.Equal(1, clock.FireDueTimers());
            Assert.Equal(BreakpointWaitStatus.TimedOut, await harness.Waiting.WaitAsync(Wait));
            release.Set();
            OperationResult<BreakpointEditDecisionResult> result =
                await editing.WaitAsync(Wait);

            Assert.Equal(OperationOutcome.Conflict, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.NotPending, result.Value.Status);
            Assert.Equal("original", Text(harness.Request.BodyBytes));
        }

        [Fact]
        public async Task CancellationBeforeCommitChangesNothing()
        {
            await using var harness = EditHarness.ForRequest();
            var operation = new BreakpointEditDecisionOperation();
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();

            OperationResult<BreakpointEditDecisionResult> result =
                await operation.ExecuteAsync(
                    harness.Edit(RequestBody("changed"u8.ToArray())),
                    OperationContext.None,
                    cancelled.Token);

            Assert.Equal(OperationOutcome.Cancelled, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.NotMade, result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
            Assert.Equal("original", Text(harness.Request.BodyBytes));
            Assert.Single(harness.Operator.Snapshot().Pending);
        }

        [Fact]
        public async Task TemporaryCopyAloneTipsReplacementOverBudget()
        {
            await using var harness = EditHarness.ForRequest(
                requestBody: new byte[8 * 1024 * 1024]);
            var replacement = new byte[8 * 1024 * 1024 + 1];

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(harness, harness.Identity, RequestBody(replacement));

            Assert.Equal(OperationOutcome.Conflict, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.BudgetExceeded, result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
            Assert.Equal(8 * 1024 * 1024, harness.Request.BodyBytes.Length);
            Assert.Equal(0, harness.Request.BodyBytes[0]);
            Assert.Equal(0, harness.Request.BodyBytes[^1]);
            Assert.Single(harness.Operator.Snapshot().Pending);
        }

        [Fact]
        public async Task AdvertisedReplacementBudgetCanBeCommitted()
        {
            await using var harness = EditHarness.ForRequest(
                byteLimit: 64 * 1024);
            BreakpointPauseSnapshot snapshot =
                (await SnapshotAsync(harness)).Value;
            long available = snapshot.AvailableReplacementBytes;
            Assert.InRange(available, 1, int.MaxValue);

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    RequestBody(new byte[checked((int)available)]));

            Assert.True(result.Succeeded);
            Assert.Equal(
                BreakpointEditDecisionStatus.Accepted,
                result.Value.Status);
            Assert.Equal(
                BreakpointWaitStatus.Resumed,
                await harness.Waiting.WaitAsync(Wait));
            Assert.Equal(
                available,
                harness.Request.BodyBytes.LongLength);
        }

        [Fact]
        public async Task HeaderOnlyEditChargesCopiesOfTheRetainedBody()
        {
            await using var harness = EditHarness.ForRequest(
                requestBody: new byte[8 * 1024 * 1024]);

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    new BreakpointPatch(Request: new(
                        Headers: SetHeader("X-Edited", "yes"))));

            Assert.Equal(OperationOutcome.Conflict, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.BudgetExceeded, result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
            Assert.Single(harness.Operator.Snapshot().Pending);
        }

        [Fact]
        public void ChargingFormulaShowsOnlyTemporaryDataCrossingTheLimit()
        {
            const int quarter = 8 * 1024 * 1024;

            Assert.True(BreakpointEditBudget.Fits(
                original: quarter,
                snapshot: quarter,
                replacement: quarter,
                temporary: 0));
            Assert.False(BreakpointEditBudget.Fits(
                original: quarter,
                snapshot: quarter,
                replacement: quarter,
                temporary: quarter + 1));
        }

        [Fact]
        public async Task EditBudgetChargesOnlyTheEditedPausesLazySnapshot()
        {
            const int OriginalBytes = 256;
            const int ReplacementBytes = 512;
            long entryCharge;
            long replacementCharge;
            await using (var probe = EditHarness.ForRequest(
                requestBody: new byte[OriginalBytes]))
            {
                BreakpointPauseSnapshot snapshot = (await SnapshotAsync(probe)).Value;
                entryCharge = snapshot.RetainedBytes;
                BreakpointMessageSnapshot effective = snapshot.Request with
                {
                    Headers = ImmutableArray.Create(Header("Content-Type", "text/plain")),
                    Body = ImmutableArray.CreateRange(new byte[ReplacementBytes]),
                };
                replacementCharge = BreakpointEditBudget.Charge(effective);
            }
            long limit = checked(3 * entryCharge + 2 * replacementCharge);
            Assert.InRange(limit, 1, BreakpointCoordinator.MaximumRetainedBytes);

            await VerifyAsync(extraReplacementByte: false, accepted: true);
            await VerifyAsync(extraReplacementByte: true, accepted: false);

            async Task VerifyAsync(bool extraReplacementByte, bool accepted)
            {
                await using var harness = EditHarness.ForRequest(
                    byteLimit: limit,
                    requestBody: new byte[OriginalBytes]);
                Task<BreakpointWaitStatus> other =
                    harness.AddRequest(2, new byte[OriginalBytes]);

                OperationResult<BreakpointEditDecisionResult> result =
                    await ExecuteAsync(
                        harness,
                        harness.Identity,
                        RequestBody(new byte[
                            ReplacementBytes + (extraReplacementByte ? 1 : 0)]));

                Assert.Equal(accepted, result.Succeeded);
                Assert.Equal(
                    accepted
                        ? BreakpointEditDecisionStatus.Accepted
                        : BreakpointEditDecisionStatus.BudgetExceeded,
                    result.Value.Status);
                Assert.False(other.IsCompleted);
                if (accepted)
                {
                    Assert.Equal(
                        BreakpointWaitStatus.Resumed,
                        await harness.Waiting.WaitAsync(Wait));
                    Assert.Equal(ReplacementBytes, harness.Request.BodyBytes.Length);
                }
                else
                {
                    Assert.False(harness.Waiting.IsCompleted);
                    Assert.Equal(OriginalBytes, harness.Request.BodyBytes.Length);
                    Assert.Equal(0, harness.Request.BodyBytes[0]);
                    Assert.Equal(0, harness.Request.BodyBytes[^1]);
                    Assert.Equal(2, harness.Operator.Snapshot().Pending.Count);
                }
            }
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public async Task OnlyAnotherPendingPauseTipsTheSharedEditBudget(
            bool addOtherPause,
            bool accepted)
        {
            await using var harness = EditHarness.ForRequest(
                requestBody: new byte[4 * 1024 * 1024]);
            Task<BreakpointWaitStatus> other = addOtherPause
                ? harness.AddRequest(2, new byte[13 * 1024 * 1024])
                : null;

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    RequestBody(new byte[6 * 1024 * 1024]));

            Assert.Equal(accepted, result.Succeeded);
            Assert.Equal(
                accepted
                    ? BreakpointEditDecisionStatus.Accepted
                    : BreakpointEditDecisionStatus.BudgetExceeded,
                result.Value.Status);
            if (other != null)
            {
                Assert.False(other.IsCompleted);
                Assert.Equal(2, harness.Operator.Snapshot().Pending.Count);
            }
        }

        [Fact]
        public async Task PreAutoRequestEditAcceptsTypedFieldsWithExplicitConsents()
        {
            await using var harness = EditHarness.ForRequest();
            var patch = new BreakpointPatch(Request: new(
                Method: "PUT",
                Target: "http://127.0.0.1:8001/changed?mode=full",
                Headers: SetHeader("X-Changed", "yes"),
                Body: new(
                    "changed"u8.ToArray(),
                    BreakpointBodyRepresentation.Identity,
                    "text/plain")));

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    patch,
                    BreakpointEditConsent.MethodChange | BreakpointEditConsent.OriginChange);

            Assert.True(result.Succeeded);
            Assert.Equal("PUT", result.Value.Effective.Request.Method);
            Assert.Equal("http://127.0.0.1:8001/changed?mode=full", result.Value.Effective.Request.Target);
            Assert.Equal("yes", HeaderValue(result.Value.Effective.Request, "X-Changed"));
            Assert.Equal(
                "127.0.0.1:8001",
                HeaderValue(result.Value.Effective.Request, "Host"));
            Assert.Equal("changed", Text(result.Value.Effective.Request.Body.AsSpan()));
            Assert.Equal(BreakpointEditActor.Desktop, result.Value.Evidence.Actor);
            Assert.Equal("not-forwarded", result.Value.Evidence.Provenance);
            Assert.Equal("GET", result.Value.Evidence.Original.Request.Method);
            Assert.Equal("PUT", result.Value.Evidence.Effective.Request.Method);
            Assert.Equal("http://127.0.0.1:8000/items", result.Value.Evidence.Original.Request.Target);
            Assert.Equal(
                "http://127.0.0.1:8001/changed?mode=full",
                result.Value.Evidence.Effective.Request.Target);
            Assert.Empty(result.Value.Evidence.Original.Request.Headers);
            Assert.Equal(
                "yes",
                HeaderValue(result.Value.Evidence.Effective.Request, "X-Changed"));
            Assert.Equal("original", Text(result.Value.Evidence.Original.Request.Body.AsSpan()));
            Assert.Equal("changed", Text(result.Value.Evidence.Effective.Request.Body.AsSpan()));
            Assert.Equal(
                BreakpointWaitStatus.Resumed,
                await harness.Waiting.WaitAsync(Wait));
            Assert.Equal(("PUT", "127.0.0.1", 8001, "/changed?mode=full"), (
                harness.Request.Method,
                harness.Request.Host,
                harness.Request.Port,
                harness.Request.Path));
            Assert.Equal(
                "yes",
                Assert.Single(harness.Request.Headers.GetHeaderValuesAsList("X-Changed")));
            Assert.Equal("changed", Text(harness.Request.BodyBytes));
        }

        [Theory]
        [InlineData(
            "http://bücher.example:8080/changed",
            "xn--bcher-kva.example:8080",
            true)]
        [InlineData(
            "http://[::1]:8001/changed",
            "[::1]:8001",
            false)]
        public async Task EditedTargetWritesASendableHost(
            string target,
            string expectedHost,
            bool anyOrigin)
        {
            await using var harness = EditHarness.ForRequest(
                scope: anyOrigin
                    ? BreakpointTargetScope.AnyHttpOrigin
                    : BreakpointTargetScope.LoopbackOnly);

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    new(Request: new(Target: target)),
                    BreakpointEditConsent.OriginChange);

            Assert.True(result.Succeeded);
            Assert.Equal(
                expectedHost,
                HeaderValue(result.Value.Evidence.Effective.Request, "Host"));
            Assert.Equal(
                expectedHost,
                Assert.Single(
                    harness.Request.Headers
                        .GetHeaderValuesAsList("Host")));
            Assert.Contains(
                $"Host: {expectedHost}",
                BreakpointEditCaptureProjection
                    .RequestFields(result.Value.Evidence)[
                        WebServiceCaptureMethod
                            .FieldKey_RequestLineAndHeaders],
                StringComparison.OrdinalIgnoreCase);
            Assert.Equal(
                BreakpointWaitStatus.Resumed,
                await harness.Waiting.WaitAsync(Wait));
        }

        [Theory]
        [InlineData(
            "http://[2001:db8::1]:8000/items",
            "http://[2001:db8::1%2512]:8000/items",
            true,
            true)]
        [InlineData(
            "http://[::1]:8000/items",
            "http://[::1%25eth0]:8000/items",
            false,
            false)]
        public async Task EditedTargetRefusesScopedIpv6EvenWhenUriEquals(
            string url,
            string editedTarget,
            bool anyOrigin,
            bool requestBeforeAutoResponder)
        {
            await using var harness = EditHarness.ForRequest(
                requestBeforeAutoResponder:
                    requestBeforeAutoResponder,
                scope: anyOrigin
                    ? BreakpointTargetScope.AnyHttpOrigin
                    : BreakpointTargetScope.LoopbackOnly,
                url: url);

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    new(Request: new(Target: editedTarget)),
                    BreakpointEditConsent.OriginChange);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(
                BreakpointEditDecisionStatus.TargetRefused,
                result.Value.Status);
            Assert.Equal(
                ReplayDestination.ScopedIpv6Code,
                Assert.Single(result.Diagnostics).Code);
            Assert.Equal(
                ReplayDestination.ScopedIpv6Message,
                Assert.Single(result.Diagnostics).Message);
            BreakpointPause pause =
                Assert.Single(harness.Operator.Snapshot().Pending);
            Assert.Equal(harness.Pause.Id, pause.Id);
            Assert.False(harness.Waiting.IsCompleted);
            var original = new Uri(url);
            Assert.Equal(
                (
                    "GET",
                    original.IdnHost,
                    original.Port,
                    original.PathAndQuery),
                (
                    harness.Request.Method,
                    harness.Request.Host,
                    harness.Request.Port,
                    harness.Request.Path));
            Assert.Equal("original", Text(harness.Request.BodyBytes));
        }

        [Fact]
        public async Task RequestEditRefusesALiveScopedIpv6Destination()
        {
            const string Url = "http://[fe80::1]:8000/items";
            await using var harness = EditHarness.ForRequest(
                scope: BreakpointTargetScope.AnyHttpOrigin,
                url: Url);
            harness.Request.Host = "fe80::1%12";

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    new(Request: new(
                        Headers: SetHeader("X-Edited", "yes"))));

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(
                BreakpointEditDecisionStatus.TargetRefused,
                result.Value.Status);
            Assert.Equal(
                ReplayDestination.ScopedIpv6Code,
                Assert.Single(result.Diagnostics).Code);
            Assert.Equal(
                BreakpointEditDecisionOperation.ScopedDestinationMessage,
                Assert.Single(result.Diagnostics).Message);
            Assert.Equal(
                harness.Pause.Id,
                Assert.Single(
                    harness.Operator.Snapshot().Pending).Id);
            Assert.False(harness.Waiting.IsCompleted);
            Assert.Equal("fe80::1%12", harness.Request.Host);
            Assert.Null(
                harness.Request.Headers
                    .GetHeaderValuesAsList("X-Edited"));
        }

        [Fact]
        public async Task RequestEditDoesNotTreatPercentEncodedNameAsScopedIpv6()
        {
            await using var harness = EditHarness.ForRequest();
            harness.Request.Host = "ex%61mple.test";

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    new(Request: new(
                        Headers: SetHeader("X-Edited", "yes"))));

            Assert.True(result.Succeeded);
            Assert.Equal(
                BreakpointEditDecisionStatus.Accepted,
                result.Value.Status);
            Assert.DoesNotContain(
                result.Diagnostics,
                diagnostic =>
                    diagnostic.Code ==
                        ReplayDestination.ScopedIpv6Code);
            Assert.Equal(
                BreakpointWaitStatus.Resumed,
                await harness.Waiting.WaitAsync(Wait));
        }

        [Fact]
        public async Task ResponseEditAcceptsStatusReasonHeadersBodyAndTrailers()
        {
            await using var harness = EditHarness.ForResponse();
            var patch = new BreakpointPatch(Response: new(
                StatusCode: 201,
                Reason: "Edited",
                Headers: SetHeader("X-Changed", "yes"),
                Trailers: SetHeader("X-Finished", "yes"),
                Body: new(
                    "changed"u8.ToArray(),
                    BreakpointBodyRepresentation.Identity,
                    "text/plain")));

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(harness, harness.Identity, patch);

            Assert.True(result.Succeeded);
            Assert.Equal(201, result.Value.Effective.Response.StatusCode);
            Assert.Equal("Edited", result.Value.Effective.Response.Reason);
            Assert.Equal("yes", HeaderValue(result.Value.Effective.Response, "X-Changed"));
            Assert.Equal(
                "yes",
                result.Value.Effective.Response.Trailers
                    .Single(header => header.Name == "X-Finished")
                    .Values.Single());
            Assert.Equal("changed", Text(result.Value.Effective.Response.Body.AsSpan()));
            Assert.Equal(200, result.Value.Evidence.Original.Response.StatusCode);
            Assert.Equal(201, result.Value.Evidence.Effective.Response.StatusCode);
            Assert.Equal("OK", result.Value.Evidence.Original.Response.Reason);
            Assert.Equal("Edited", result.Value.Evidence.Effective.Response.Reason);
            Assert.Empty(result.Value.Evidence.Original.Response.Headers);
            Assert.Equal(
                "yes",
                HeaderValue(result.Value.Evidence.Effective.Response, "X-Changed"));
            Assert.Empty(result.Value.Evidence.Original.Response.Trailers);
            Assert.Equal(
                "yes",
                result.Value.Evidence.Effective.Response.Trailers
                    .Single(header => header.Name == "X-Finished")
                    .Values.Single());
            Assert.Equal("response", Text(result.Value.Evidence.Original.Response.Body.AsSpan()));
            Assert.Equal("changed", Text(result.Value.Evidence.Effective.Response.Body.AsSpan()));
            Assert.Equal(
                BreakpointWaitStatus.Resumed,
                await harness.Waiting.WaitAsync(Wait));
            Assert.Equal(("201", "Edited"), (
                harness.Response.Status,
                harness.Response.StatusDescription));
            Assert.Equal(
                "yes",
                Assert.Single(harness.Response.Headers.GetHeaderValuesAsList("X-Changed")));
            Assert.Equal(
                "yes",
                Assert.Single(harness.Response.Trailers.GetHeaderValuesAsList("X-Finished")));
            Assert.Equal("changed", Text(harness.Response.BodyBytes));
        }

        [Fact]
        public async Task ResponseEditEvidenceKeepsTheEarlierRequestOriginal()
        {
            await using var harness = EditHarness.ForResponse();
            BreakpointPauseSnapshot responsePause =
                (await SnapshotAsync(harness)).Value;
            BreakpointMessageSnapshot trueOriginalRequest = responsePause.Request with
            {
                Method = "POST",
                Target = "http://127.0.0.1:8000/original",
                Body = ImmutableArray.CreateRange("before"u8.ToArray()),
            };
            var requestEdit = new BreakpointEditEvidence(
                BreakpointStage.Request,
                BreakpointEditActor.Desktop,
                responsePause with
                {
                    Stage = BreakpointStage.Request,
                    Request = trueOriginalRequest,
                    Response = null,
                },
                responsePause with
                {
                    Stage = BreakpointStage.Request,
                    Response = null,
                });
            harness.Request.BreakpointEditEvidence = requestEdit;
            BreakpointEditEvidence notified = null;
            harness.Request.BreakpointEditCommitted = evidence => notified = evidence;

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    new BreakpointPatch(Response: new(
                        StatusCode: 201,
                        Reason: "Edited")));

            Assert.True(result.Succeeded);
            Assert.Equal("GET", result.Value.Original.Request.Method);
            Assert.Equal("POST", result.Value.Evidence.Original.Request.Method);
            Assert.Equal(
                "http://127.0.0.1:8000/original",
                result.Value.Evidence.Original.Request.Target);
            Assert.Equal(
                "before",
                Text(result.Value.Evidence.Original.Request.Body.AsSpan()));
            Assert.Equal("GET", result.Value.Evidence.Effective.Request.Method);
            Assert.Equal(200, result.Value.Evidence.Original.Response.StatusCode);
            Assert.Equal(201, result.Value.Evidence.Effective.Response.StatusCode);
            Assert.Equal(BreakpointStage.OriginResponse, result.Value.Evidence.Stage);
            Assert.Same(
                result.Value.Evidence,
                harness.Request.BreakpointEditEvidence);
            Assert.Same(result.Value.Evidence, notified);
        }

        [Fact]
        public async Task Http2ClientProhibitsReasonPhraseEvenFromAnHttp11Origin()
        {
            await using var harness = EditHarness.ForResponse(
                requestVersion: "HTTP/2",
                responseVersion: "HTTP/1.1");

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    new BreakpointPatch(Response: new(Reason: "Edited")));

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.Prohibited, result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
        }

        [Theory]
        [InlineData("HTTP/1.1", 200, 204)]
        [InlineData("HTTP/2", 200, 204)]
        [InlineData("HTTP/1.1", 200, 205)]
        [InlineData("HTTP/2", 200, 205)]
        [InlineData("HTTP/1.1", 200, 304)]
        [InlineData("HTTP/2", 200, 304)]
        [InlineData("HTTP/1.1", 204, 200)]
        [InlineData("HTTP/2", 204, 200)]
        [InlineData("HTTP/1.1", 304, 200)]
        [InlineData("HTTP/2", 304, 200)]
        [InlineData("HTTP/1.1", 204, 205)]
        [InlineData("HTTP/2", 204, 205)]
        public async Task ResponseStatusCannotCrossBodylessSemantics(
            string clientVersion,
            int originalStatus,
            int editedStatus)
        {
            await using var harness = EditHarness.ForResponse(
                responseStatus: originalStatus,
                requestVersion: clientVersion);

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    new BreakpointPatch(Response: new(
                        StatusCode: editedStatus,
                        Body: originalStatus == 204 && editedStatus == 200
                            ? new(
                                "changed"u8.ToArray(),
                                BreakpointBodyRepresentation.Identity,
                                "text/plain")
                            : null)));

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.InvalidPatch, result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
            Assert.Equal(originalStatus.ToString(), harness.Response.Status);
        }

        [Theory]
        [InlineData("HTTP/1.0", "HTTP/1.1")]
        [InlineData("HTTP/1.1", "HTTP/1.0")]
        public async Task TrailerEditRequiresChunkedCapableHttp11Hop(
            string clientVersion,
            string responseVersion)
        {
            await using var harness = EditHarness.ForResponse(
                requestVersion: clientVersion,
                responseVersion: responseVersion);

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    new BreakpointPatch(Response: new(
                        Trailers: SetHeader("X-Finished", "yes"))));

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.HeaderRefused, result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
        }

        [Theory]
        [InlineData("HEAD", 200)]
        [InlineData("GET", 199)]
        [InlineData("GET", 204)]
        [InlineData("GET", 205)]
        [InlineData("GET", 304)]
        public async Task TrailerEditRequiresAResponseBody(string method, int status)
        {
            await using var harness = EditHarness.ForResponse(responseStatus: status, method: method);

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    new(Response: new(Trailers: SetHeader("X-Finished", "yes"))));

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.HeaderRefused, result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
        }

        [Theory]
        [InlineData("post-auto-target")]
        [InlineData("post-auto-method")]
        [InlineData("method-without-consent")]
        [InlineData("origin-without-consent")]
        [InlineData("get-to-head")]
        [InlineData("head-to-get")]
        [InlineData("connect")]
        [InlineData("method-newline")]
        [InlineData("unsupported-scheme")]
        [InlineData("websocket-scheme")]
        [InlineData("secure-websocket-scheme")]
        [InlineData("userinfo")]
        [InlineData("fragment")]
        [InlineData("target-newline")]
        [InlineData("host")]
        [InlineData("content-length")]
        [InlineData("transfer-encoding")]
        [InlineData("connection")]
        [InlineData("connection-nominated")]
        [InlineData("upgrade")]
        [InlineData("te")]
        [InlineData("keep-alive")]
        [InlineData("proxy-connection")]
        [InlineData("trailer")]
        [InlineData("remove-upgrade")]
        [InlineData("remove-te")]
        [InlineData("remove-keep-alive")]
        [InlineData("remove-proxy-connection")]
        [InlineData("remove-trailer")]
        [InlineData("via")]
        [InlineData("proxy-authorization")]
        [InlineData("header-name-newline")]
        [InlineData("header-value-newline")]
        [InlineData("header-value-nonascii")]
        [InlineData("header-value-nul")]
        [InlineData("header-value-del")]
        [InlineData("header-value-control")]
        public async Task ProhibitedRequestChangesAreRefused(string scenario)
        {
            bool preAuto = !scenario.StartsWith("post-auto", StringComparison.Ordinal);
            await using var harness = EditHarness.ForRequest(
                requestBeforeAutoResponder: preAuto,
                method: scenario == "head-to-get" ? "HEAD" : "GET");
            (BreakpointPatch Patch, BreakpointEditConsent Consent) edit =
                RequestRefusal(scenario);

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(harness, harness.Identity, edit.Patch, edit.Consent);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(ExpectedRequestRefusal(scenario), result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
        }

        [Fact]
        public async Task PostAutoEqualMethodAndTargetAllowHeaderEdit()
        {
            await using var harness = EditHarness.ForRequest(
                requestBeforeAutoResponder: false);

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    new BreakpointPatch(Request: new(
                        Method: "GET",
                        Target: "http://127.0.0.1:8000/items",
                        Headers: SetHeader("X-Edited", "yes"))));

            Assert.True(result.Succeeded);
            Assert.Equal(
                "yes",
                HeaderValue(result.Value.Effective.Request, "X-Edited"));
        }

        [Theory]
        [InlineData("status-low")]
        [InlineData("status-high")]
        [InlineData("switching-protocols")]
        [InlineData("content-length")]
        [InlineData("transfer-encoding")]
        [InlineData("connection")]
        [InlineData("connection-nominated")]
        [InlineData("upgrade")]
        [InlineData("te")]
        [InlineData("keep-alive")]
        [InlineData("proxy-connection")]
        [InlineData("trailer")]
        [InlineData("via")]
        [InlineData("proxy-authorization")]
        [InlineData("forbidden-trailer")]
        [InlineData("response-header-newline")]
        [InlineData("response-header-value-newline")]
        [InlineData("response-header-value-nonascii")]
        [InlineData("response-header-value-control")]
        [InlineData("trailer-newline")]
        [InlineData("trailer-value-newline")]
        [InlineData("reason-newline")]
        [InlineData("reason-nonascii")]
        [InlineData("reason-nul")]
        [InlineData("reason-del")]
        [InlineData("reason-control")]
        [InlineData("trailer-value-nonascii")]
        [InlineData("trailer-value-control")]
        [InlineData("remove-upgrade")]
        [InlineData("remove-te")]
        [InlineData("remove-keep-alive")]
        [InlineData("remove-proxy-connection")]
        [InlineData("remove-trailer")]
        [InlineData("body-1xx")]
        [InlineData("body-204")]
        [InlineData("body-205")]
        [InlineData("body-304")]
        public async Task ProhibitedResponseChangesAreRefused(string scenario)
        {
            await using var harness = EditHarness.ForResponse(
                responseStatus: scenario == "body-1xx" ? 103 : 200);

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    ResponseRefusal(scenario));

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(ExpectedResponseRefusal(scenario), result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
        }

        [Theory]
        [InlineData(nameof(BreakpointStage.Request))]
        [InlineData(nameof(BreakpointStage.OriginResponse))]
        public async Task CrossStageEditsAreRefused(string stageName)
        {
            BreakpointStage stage = Enum.Parse<BreakpointStage>(stageName);
            await using var harness = stage == BreakpointStage.Request
                ? EditHarness.ForRequest()
                : EditHarness.ForResponse();
            BreakpointPatch patch = stage == BreakpointStage.Request
                ? new(Response: new(StatusCode: 201))
                : new(Request: new(Method: "PUT"));

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(harness, harness.Identity, patch);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.InvalidPatch, result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
        }

        [Theory]
        [InlineData("missing-media")]
        [InlineData("identity-with-encoding")]
        [InlineData("raw-without-encoding")]
        [InlineData("content-range")]
        public async Task BodyReplacementRequiresAnUnambiguousRepresentation(string scenario)
        {
            await using var harness = EditHarness.ForResponse();
            BreakpointPatch patch = RepresentationRefusal(scenario);

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(harness, harness.Identity, patch);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.RepresentationRefused, result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
        }

        [Theory]
        [InlineData("missing-media")]
        [InlineData("identity-with-encoding")]
        [InlineData("raw-without-encoding")]
        [InlineData("content-range")]
        public async Task RequestBodyReplacementRequiresAnUnambiguousRepresentation(string scenario)
        {
            await using var harness = EditHarness.ForRequest();

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    RequestRepresentationRefusal(scenario));

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.RepresentationRefused, result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
        }

        [Fact]
        public async Task OriginChangeStripsCredentialsAndKeepsConfiguredEgress()
        {
            await using var harness = EditHarness.ForRequest(
                headers:
                [
                    Header("Authorization", "Bearer secret"),
                    Header("Cookie", "a=1"),
                    Header("Cookie2", "b=2"),
                    Header("X-Keep", "yes"),
                ]);
            var patch = new BreakpointPatch(
                Request: new(Target: "http://127.0.0.1:8001/changed"));

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    patch,
                    BreakpointEditConsent.OriginChange);

            Assert.True(result.Succeeded);
            Assert.Equal(BreakpointEditDecisionStatus.Accepted, result.Value.Status);
            Assert.DoesNotContain(result.Value.Effective.Request.Headers, header =>
                header.Name is "Authorization" or "Cookie" or "Cookie2" or "Proxy-Authorization");
            Assert.Contains(result.Value.Effective.Request.Headers, header => header.Name == "X-Keep");
            Assert.Equal("Bearer secret", HeaderValue(result.Value.Original.Request, "Authorization"));
        }

        [Fact]
        public async Task OriginChangeCannotAddAuthorization()
        {
            await using var harness = EditHarness.ForRequest();
            var patch = new BreakpointPatch(Request: new(
                Target: "http://127.0.0.1:8001/changed",
                Headers: SetHeader("Authorization", "Bearer replacement")));

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    patch,
                    BreakpointEditConsent.OriginChange);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.HeaderRefused, result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
        }

        [Fact]
        public async Task SameOriginPathChangeKeepsCredentials()
        {
            await using var harness = EditHarness.ForRequest(
                headers:
                [
                    Header("Authorization", "Bearer secret"),
                    Header("Cookie", "a=1"),
                ]);
            var patch = new BreakpointPatch(Request: new(
                Target: "http://127.0.0.1:8000/changed"));

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(harness, harness.Identity, patch);

            Assert.True(result.Succeeded);
            Assert.Equal("Bearer secret", HeaderValue(result.Value.Effective.Request, "Authorization"));
            Assert.Equal("a=1", HeaderValue(result.Value.Effective.Request, "Cookie"));
        }

        [Theory]
        [InlineData(nameof(BreakpointStage.Request))]
        [InlineData(nameof(BreakpointStage.OriginResponse))]
        public async Task RawBodyWithDeclaredContentEncodingIsAccepted(string stageName)
        {
            BreakpointStage stage = Enum.Parse<BreakpointStage>(stageName);
            await using var harness = stage == BreakpointStage.Request
                ? EditHarness.ForRequest()
                : EditHarness.ForResponse();
            var body = new BreakpointBodyPatch(
                new byte[] { 1, 2, 3, 4 },
                BreakpointBodyRepresentation.Raw,
                "application/octet-stream",
                "gzip");
            BreakpointPatch patch = stage == BreakpointStage.Request
                ? new(Request: new(Headers: SetHeader("Content-Encoding", "gzip"), Body: body))
                : new(Response: new(Headers: SetHeader("Content-Encoding", "gzip"), Body: body));

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(harness, harness.Identity, patch);

            Assert.True(result.Succeeded);
            BreakpointMessageSnapshot effective = stage == BreakpointStage.Request
                ? result.Value.Effective.Request
                : result.Value.Effective.Response;
            Assert.Equal("gzip", HeaderValue(effective, "Content-Encoding"));
            Assert.True(effective.Body.AsSpan().SequenceEqual(new byte[] { 1, 2, 3, 4 }));
        }

        [Theory]
        [InlineData(nameof(BreakpointStage.Request))]
        [InlineData(nameof(BreakpointStage.OriginResponse))]
        public async Task GzipOriginalCanBeReplacedByDeclaredIdentityBody(string stageName)
        {
            BreakpointStage stage = Enum.Parse<BreakpointStage>(stageName);
            await using var harness = stage == BreakpointStage.Request
                ? EditHarness.ForRequest(headers: [Header("Content-Encoding", "gzip")])
                : EditHarness.ForResponse(responseHeaders: [Header("Content-Encoding", "gzip")]);
            var body = new BreakpointBodyPatch(
                "identity"u8.ToArray(),
                BreakpointBodyRepresentation.Identity,
                "text/plain");
            BreakpointHeaderPatch headers = RemoveHeader("Content-Encoding");
            BreakpointPatch patch = stage == BreakpointStage.Request
                ? new(Request: new(Headers: headers, Body: body))
                : new(Response: new(Headers: headers, Body: body));

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(harness, harness.Identity, patch);

            Assert.True(result.Succeeded);
            BreakpointMessageSnapshot effective = stage == BreakpointStage.Request
                ? result.Value.Effective.Request
                : result.Value.Effective.Response;
            Assert.DoesNotContain(effective.Headers, header =>
                header.Name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("identity", Text(effective.Body.AsSpan()));
        }

        [Fact]
        public async Task EditedTargetRevalidatesLoopbackOnlyPlanScope()
        {
            await using var harness = EditHarness.ForRequest();

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    new BreakpointPatch(Request: new(Target: "http://api.example.test/changed")),
                    BreakpointEditConsent.OriginChange);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.TargetRefused, result.Value.Status);
            Assert.False(harness.Waiting.IsCompleted);
        }

        [Fact]
        public async Task AcceptedEditKeepsTheImmutableOriginal()
        {
            await using var harness = EditHarness.ForRequest();
            OperationResult<BreakpointPauseSnapshot> before =
                await SnapshotAsync(harness);
            byte[] replacement = "changed"u8.ToArray();

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    RequestBody(replacement));
            replacement[0] = (byte)'X';

            Assert.True(result.Succeeded);
            AssertSnapshotEqual(before.Value, result.Value.Original);
            Assert.Equal("original", Text(result.Value.Original.Request.Body.AsSpan()));
            Assert.Equal("changed", Text(result.Value.Effective.Request.Body.AsSpan()));
        }

        [Fact]
        public async Task RefusedEditKeepsTheImmutableOriginalAndPause()
        {
            await using var harness = EditHarness.ForRequest();
            OperationResult<BreakpointPauseSnapshot> before =
                await SnapshotAsync(harness);

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    new BreakpointPatch(Request: new(Headers: SetHeader("Host", "other.test"))));
            OperationResult<BreakpointPauseSnapshot> after =
                await SnapshotAsync(harness);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            AssertSnapshotEqual(before.Value, after.Value);
            Assert.False(harness.Waiting.IsCompleted);
        }

        [Fact]
        public async Task PendingSnapshotMatchesTheMessageAndEndsWithTheDecision()
        {
            await using var harness = EditHarness.ForRequest(
                headers: [Header("X-Original", "yes")],
                requestBody: "original"u8.ToArray());

            OperationResult<BreakpointPauseSnapshot> pending =
                await SnapshotAsync(harness);

            Assert.True(pending.Succeeded);
            Assert.Equal(harness.Request.Method, pending.Value.Request.Method);
            Assert.Equal("http://127.0.0.1:8000/items", pending.Value.Request.Target);
            Assert.Equal("yes", HeaderValue(pending.Value.Request, "X-Original"));
            Assert.Equal(
                Text(harness.Request.BodyBytes),
                Text(pending.Value.Request.Body.AsSpan()));

            OperationResult<BreakpointEditDecisionResult> committed =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    RequestBody("changed"u8.ToArray()));
            OperationResult<BreakpointPauseSnapshot> lateSnapshot =
                await SnapshotAsync(harness);
            OperationResult<BreakpointEditDecisionResult> lateEdit =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    RequestBody("later"u8.ToArray()));

            Assert.True(committed.Succeeded);
            Assert.Equal(OperationOutcome.Conflict, lateSnapshot.Outcome);
            Assert.Null(lateSnapshot.Value);
            Assert.Equal(OperationOutcome.Conflict, lateEdit.Outcome);
            Assert.Equal(BreakpointEditDecisionStatus.NotPending, lateEdit.Value.Status);
            Assert.Null(lateEdit.Value.Original);
            Assert.Equal(
                BreakpointWaitStatus.Resumed,
                await harness.Waiting.WaitAsync(Wait));
        }

        [Fact]
        public async Task ResponseHeaderEditKeepsCanonicalContentHeaderPlacement()
        {
            await using var harness = EditHarness.ForResponse();
            harness.Response.ContentHeaders.Add("Content-Length", "8");
            harness.Response.ContentHeaders.Add("Allow", "GET, HEAD");
            harness.Response.ContentHeaders.Add("Content-Disposition", "attachment; filename=test.txt");

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness, harness.Identity, new(Response: new(Headers: SetHeader("X-Edited", "yes"))));

            Assert.True(result.Succeeded);
            Assert.Equal("8", Assert.Single(harness.Response.ContentHeaders.GetHeaderValuesAsList("Content-Length")));
            Assert.Equal("GET, HEAD", Assert.Single(harness.Response.ContentHeaders.GetHeaderValuesAsList("Allow")));
            Assert.Equal(
                "attachment; filename=test.txt",
                Assert.Single(harness.Response.ContentHeaders.GetHeaderValuesAsList("Content-Disposition")));
            Assert.Null(harness.Response.Headers.GetHeaderValuesAsList("Content-Length"));
            Assert.Null(harness.Response.Headers.GetHeaderValuesAsList("Allow"));
            Assert.Null(harness.Response.Headers.GetHeaderValuesAsList("Content-Disposition"));
            Assert.Equal(BreakpointWaitStatus.Resumed, await harness.Waiting.WaitAsync(Wait));
        }

        [Fact]
        public async Task ResponseEditEvidenceKeepsScopedIpv6RequestTarget()
        {
            const string Url =
                "http://[fe80::1%2512]:8000/items";
            await using var harness = EditHarness.ForResponse(
                scope: BreakpointTargetScope.AnyHttpOrigin,
                url: Url);

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    new(Response: new(
                        Headers: SetHeader("X-Edited", "yes"))));

            Assert.True(result.Succeeded);
            string expected =
                ReplayDestination.AbsoluteUriKeepingZone(
                    new Uri(Url));
            Assert.Contains("%25", expected, StringComparison.Ordinal);
            Assert.Equal(
                expected,
                result.Value.Evidence.Original.Request.Target);
            Assert.Equal(
                expected,
                result.Value.Evidence.Effective.Request.Target);
            IReadOnlyDictionary<string, string> fields =
                BreakpointEditCaptureProjection.EvidenceFields(
                    result.Value.Evidence);
            Assert.Equal(
                expected,
                fields[
                    WebProxyCaptureSchema
                        .BreakpointOriginalRequestTarget]);
            Assert.Equal(
                expected,
                fields[
                    WebProxyCaptureSchema
                        .BreakpointEffectiveRequestTarget]);
            Assert.Equal(
                BreakpointWaitStatus.Resumed,
                await harness.Waiting.WaitAsync(Wait));
        }

        [Fact]
        public async Task TimeoutDoesNotMutateTheImmutableSnapshot()
        {
            var clock = new BreakpointCoordinatorTests.ManualClock();
            await using var harness = EditHarness.ForRequest(clock: clock);
            OperationResult<BreakpointPauseSnapshot> before =
                await SnapshotAsync(harness);
            harness.Request.BodyBytes[0] = (byte)'X';

            clock.Advance(BreakpointCoordinator.MaximumPauseDuration);
            Assert.Equal(1, clock.FireDueTimers());
            Assert.Equal(BreakpointWaitStatus.TimedOut, await harness.Waiting.WaitAsync(Wait));

            Assert.Equal("original", Text(before.Value.Request.Body.AsSpan()));
            Assert.Equal(harness.Identity, before.Value.Identity);
        }

        [Fact]
        public async Task CliActorIsRecordedInEditEvidence()
        {
            await using var harness = EditHarness.ForRequest();

            OperationResult<BreakpointEditDecisionResult> result =
                await new BreakpointEditDecisionOperation().ExecuteAsync(
                    harness.Edit(
                        RequestBody("changed"u8.ToArray()),
                        actor: BreakpointEditActor.Cli),
                    OperationContext.None,
                    CancellationToken.None);

            Assert.True(result.Succeeded);
            Assert.Equal(BreakpointEditActor.Cli, result.Value.Evidence.Actor);
            Assert.Equal("not-forwarded", result.Value.Evidence.Provenance);
        }

        [Fact]
        public async Task RecordingFailureAfterCommitDoesNotChangeAcceptedEdit()
        {
            await using var harness = EditHarness.ForRequest();
            harness.Request.BreakpointEditCommitted = _ =>
                throw new InvalidOperationException("Synthetic recording failure.");

            OperationResult<BreakpointEditDecisionResult> result =
                await ExecuteAsync(
                    harness,
                    harness.Identity,
                    RequestBody("changed"u8.ToArray()));

            Assert.True(result.Succeeded);
            Assert.Equal(BreakpointEditDecisionStatus.Accepted, result.Value.Status);
            Assert.Equal(
                BreakpointWaitStatus.Resumed,
                await harness.Waiting.WaitAsync(Wait));
            Assert.Equal("changed", Text(harness.Request.BodyBytes));
        }

        private static Task<OperationResult<BreakpointEditDecisionResult>> ExecuteAsync(
            EditHarness harness,
            BreakpointPauseIdentity identity,
            BreakpointPatch patch,
            BreakpointEditConsent consent = BreakpointEditConsent.None) =>
            new BreakpointEditDecisionOperation().ExecuteAsync(
                harness.Edit(patch, identity, consent),
                OperationContext.None,
                CancellationToken.None);

        private static Task<OperationResult<BreakpointPauseSnapshot>> SnapshotAsync(EditHarness harness) =>
            new BreakpointPauseSnapshotOperation().ExecuteAsync(
                new(harness.Target, harness.Identity),
                OperationContext.None,
                CancellationToken.None);

        private static BreakpointPatch RequestBody(byte[] body) =>
            new(Request: new(Body: new(
                body,
                BreakpointBodyRepresentation.Identity,
                "text/plain")));

        private static (BreakpointPatch Patch, BreakpointEditConsent Consent) RequestRefusal(string scenario) =>
            scenario switch
            {
                "post-auto-target" => (
                    new(Request: new(Target: "http://127.0.0.1:8000/changed")),
                    BreakpointEditConsent.OriginChange),
                "post-auto-method" => (
                    new(Request: new(Method: "PUT")),
                    BreakpointEditConsent.MethodChange),
                "method-without-consent" => (new(Request: new(Method: "PUT")), BreakpointEditConsent.None),
                "origin-without-consent" => (
                    new(Request: new(Target: "http://127.0.0.1:8001/changed")),
                    BreakpointEditConsent.None),
                "get-to-head" => (
                    new(Request: new(Method: "HEAD")),
                    BreakpointEditConsent.MethodChange),
                "head-to-get" => (
                    new(Request: new(Method: "GET")),
                    BreakpointEditConsent.MethodChange),
                "connect" => (
                    new(Request: new(Method: "CONNECT")),
                    BreakpointEditConsent.MethodChange),
                "method-newline" => (
                    new(Request: new(Method: "PU\r\nT")),
                    BreakpointEditConsent.MethodChange),
                "unsupported-scheme" => (
                    new(Request: new(Target: "ftp://127.0.0.1/file")),
                    BreakpointEditConsent.OriginChange),
                "websocket-scheme" => (
                    new(Request: new(Target: "ws://127.0.0.1/file")),
                    BreakpointEditConsent.OriginChange),
                "secure-websocket-scheme" => (
                    new(Request: new(Target: "wss://127.0.0.1/file")),
                    BreakpointEditConsent.OriginChange),
                "userinfo" => (
                    new(Request: new(Target: "http://user@127.0.0.1/file")),
                    BreakpointEditConsent.OriginChange),
                "fragment" => (
                    new(Request: new(Target: "http://127.0.0.1/file#fragment")),
                    BreakpointEditConsent.OriginChange),
                "target-newline" => (
                    new(Request: new(Target: "http://127.0.0.1/\r\nbad")),
                    BreakpointEditConsent.OriginChange),
                "host" => (new(Request: new(Headers: SetHeader("Host", "other.test"))), BreakpointEditConsent.None),
                "content-length" => (
                    new(Request: new(Headers: SetHeader("Content-Length", "7"))),
                    BreakpointEditConsent.None),
                "transfer-encoding" => (
                    new(Request: new(Headers: SetHeader("Transfer-Encoding", "chunked"))),
                    BreakpointEditConsent.None),
                "connection" => (
                    new(Request: new(Headers: SetHeader("Connection", "close"))),
                    BreakpointEditConsent.None),
                "connection-nominated" => (
                    new(Request: new(Headers: SetHeaders(
                        Header("Connection", "X-Hop"),
                        Header("X-Hop", "secret")))),
                    BreakpointEditConsent.None),
                "upgrade" => (
                    new(Request: new(Headers: SetHeader("Upgrade", "websocket"))),
                    BreakpointEditConsent.None),
                "te" => (new(Request: new(Headers: SetHeader("TE", "trailers"))), BreakpointEditConsent.None),
                "keep-alive" => (
                    new(Request: new(Headers: SetHeader("Keep-Alive", "timeout=5"))),
                    BreakpointEditConsent.None),
                "proxy-connection" => (
                    new(Request: new(Headers: SetHeader("Proxy-Connection", "keep-alive"))),
                    BreakpointEditConsent.None),
                "trailer" => (
                    new(Request: new(Headers: SetHeader("Trailer", "X-Finished"))),
                    BreakpointEditConsent.None),
                "remove-upgrade" => (
                    new(Request: new(Headers: RemoveHeader("Upgrade"))),
                    BreakpointEditConsent.None),
                "remove-te" => (new(Request: new(Headers: RemoveHeader("TE"))), BreakpointEditConsent.None),
                "remove-keep-alive" => (
                    new(Request: new(Headers: RemoveHeader("Keep-Alive"))),
                    BreakpointEditConsent.None),
                "remove-proxy-connection" => (
                    new(Request: new(Headers: RemoveHeader("Proxy-Connection"))),
                    BreakpointEditConsent.None),
                "remove-trailer" => (
                    new(Request: new(Headers: RemoveHeader("Trailer"))),
                    BreakpointEditConsent.None),
                "via" => (new(Request: new(Headers: SetHeader("Via", "1.1 other"))), BreakpointEditConsent.None),
                "proxy-authorization" => (
                    new(Request: new(Headers: SetHeader("Proxy-Authorization", "Basic secret"))),
                    BreakpointEditConsent.None),
                "header-name-newline" => (
                    new(Request: new(Headers: SetHeader("X-Test\r\nInjected", "yes"))),
                    BreakpointEditConsent.None),
                "header-value-newline" => (
                    new(Request: new(Headers: SetHeader("X-Test", "yes\r\nInjected"))),
                    BreakpointEditConsent.None),
                "header-value-nonascii" => (
                    new(Request: new(Headers: SetHeader("X-Test", "café"))),
                    BreakpointEditConsent.None),
                "header-value-nul" => (
                    new(Request: new(Headers: SetHeader("X-Test", "a\0b"))),
                    BreakpointEditConsent.None),
                "header-value-del" => (
                    new(Request: new(Headers: SetHeader("X-Test", "a\u007fb"))),
                    BreakpointEditConsent.None),
                _ => (
                    new(Request: new(Headers: SetHeader("X-Test", "a\u0001b"))),
                    BreakpointEditConsent.None),
            };

        private static BreakpointPatch ResponseRefusal(string scenario) =>
            scenario switch
            {
                "status-low" => new(Response: new(StatusCode: 199)),
                "status-high" => new(Response: new(StatusCode: 600)),
                "switching-protocols" => new(Response: new(StatusCode: 101)),
                "content-length" => new(Response: new(Headers: SetHeader("Content-Length", "7"))),
                "transfer-encoding" => new(Response: new(Headers: SetHeader("Transfer-Encoding", "chunked"))),
                "connection" => new(Response: new(Headers: SetHeader("Connection", "close"))),
                "connection-nominated" => new(Response: new(Headers: SetHeaders(
                    Header("Connection", "X-Hop"),
                    Header("X-Hop", "secret")))),
                "upgrade" => new(Response: new(Headers: SetHeader("Upgrade", "websocket"))),
                "te" => new(Response: new(Headers: SetHeader("TE", "trailers"))),
                "keep-alive" => new(Response: new(Headers: SetHeader("Keep-Alive", "timeout=5"))),
                "proxy-connection" => new(Response: new(
                    Headers: SetHeader("Proxy-Connection", "keep-alive"))),
                "trailer" => new(Response: new(Headers: SetHeader("Trailer", "X-Finished"))),
                "via" => new(Response: new(Headers: SetHeader("Via", "1.1 other"))),
                "proxy-authorization" => new(Response: new(
                    Headers: SetHeader("Proxy-Authorization", "Basic secret"))),
                "forbidden-trailer" => new(Response: new(Trailers: SetHeader("Content-Length", "7"))),
                "response-header-newline" => new(Response: new(
                    Headers: SetHeader("X-Test\r\nInjected", "yes"))),
                "response-header-value-newline" => new(Response: new(
                    Headers: SetHeader("X-Test", "yes\r\nInjected"))),
                "response-header-value-nonascii" => new(Response: new(
                    Headers: SetHeader("X-Test", "café"))),
                "response-header-value-control" => new(Response: new(
                    Headers: SetHeader("X-Test", "a\u0001b"))),
                "trailer-newline" => new(Response: new(
                    Trailers: SetHeader("X-Test\r\nInjected", "yes"))),
                "trailer-value-newline" => new(Response: new(
                    Trailers: SetHeader("X-Test", "yes\r\nInjected"))),
                "reason-newline" => new(Response: new(Reason: "OK\r\nInjected")),
                "reason-nonascii" => new(Response: new(Reason: "café")),
                "reason-nul" => new(Response: new(Reason: "a\0b")),
                "reason-del" => new(Response: new(Reason: "a\u007fb")),
                "reason-control" => new(Response: new(Reason: "a\u0001b")),
                "trailer-value-nonascii" => new(Response: new(
                    Trailers: SetHeader("X-Test", "café"))),
                "trailer-value-control" => new(Response: new(
                    Trailers: SetHeader("X-Test", "a\u0001b"))),
                "remove-upgrade" => new(Response: new(Headers: RemoveHeader("Upgrade"))),
                "remove-te" => new(Response: new(Headers: RemoveHeader("TE"))),
                "remove-keep-alive" => new(Response: new(Headers: RemoveHeader("Keep-Alive"))),
                "remove-proxy-connection" => new(Response: new(Headers: RemoveHeader("Proxy-Connection"))),
                "remove-trailer" => new(Response: new(Headers: RemoveHeader("Trailer"))),
                "body-1xx" => ResponseBodyAtStatus(null),
                "body-204" => ResponseBodyAtStatus(204),
                "body-205" => ResponseBodyAtStatus(205),
                _ => ResponseBodyAtStatus(304),
            };

        private static BreakpointPatch ResponseBodyAtStatus(int? status) =>
            new(Response: new(
                StatusCode: status,
                Body: new(
                    "changed"u8.ToArray(),
                    BreakpointBodyRepresentation.Identity,
                    "text/plain")));

        private static BreakpointEditDecisionStatus ExpectedRequestRefusal(string scenario) =>
            scenario switch
            {
                "method-without-consent" or "origin-without-consent" =>
                    BreakpointEditDecisionStatus.ConsentRequired,
                "host" or "content-length" or "transfer-encoding" or "connection" or
                "connection-nominated" or "upgrade" or "te" or "keep-alive" or
                "proxy-connection" or "trailer" or "remove-upgrade" or "remove-te" or
                "remove-keep-alive" or "remove-proxy-connection" or "remove-trailer" or "via" or
                "proxy-authorization" or "header-name-newline" or "header-value-newline" =>
                    BreakpointEditDecisionStatus.HeaderRefused,
                "header-value-nonascii" or "header-value-nul" or
                "header-value-del" or "header-value-control" =>
                    BreakpointEditDecisionStatus.HeaderRefused,
                _ => BreakpointEditDecisionStatus.TargetRefused,
            };

        private static BreakpointPatch RequestRepresentationRefusal(string scenario)
        {
            BreakpointPatch response = RepresentationRefusal(scenario);
            BreakpointResponsePatch patch = response.Response;
            return new(Request: new(
                Headers: patch.Headers,
                Body: patch.Body));
        }

        private static BreakpointEditDecisionStatus ExpectedResponseRefusal(string scenario) =>
            scenario switch
            {
                "content-length" or "transfer-encoding" or "connection" or "connection-nominated" or
                "upgrade" or "te" or "keep-alive" or "proxy-connection" or "trailer" or "via" or
                "proxy-authorization" or "forbidden-trailer" or "response-header-newline" or
                "response-header-value-newline" or "response-header-value-nonascii" or
                "response-header-value-control" or "trailer-newline" or "trailer-value-newline" or
                "trailer-value-nonascii" or "trailer-value-control" or
                "remove-upgrade" or "remove-te" or "remove-keep-alive" or
                "remove-proxy-connection" or "remove-trailer" =>
                    BreakpointEditDecisionStatus.HeaderRefused,
                _ => BreakpointEditDecisionStatus.InvalidPatch,
            };

        private static BreakpointHeaderPatch RemoveHeader(string name) =>
            new([name], []);

        private static BreakpointPatch RepresentationRefusal(string scenario) =>
            scenario switch
            {
                "missing-media" => new(Response: new(Body: new(
                    "changed"u8.ToArray(),
                    BreakpointBodyRepresentation.Identity,
                    null))),
                "identity-with-encoding" => new(Response: new(
                    Headers: SetHeader("Content-Encoding", "gzip"),
                    Body: new(
                        "changed"u8.ToArray(),
                        BreakpointBodyRepresentation.Identity,
                        "text/plain"))),
                "raw-without-encoding" => new(Response: new(Body: new(
                    "changed"u8.ToArray(),
                    BreakpointBodyRepresentation.Raw,
                    "application/octet-stream"))),
                _ => new(Response: new(
                    Headers: SetHeader("Content-Range", "bytes 0-6/7"),
                    Body: new(
                        "changed"u8.ToArray(),
                        BreakpointBodyRepresentation.Identity,
                        "text/plain"))),
            };

        private static BreakpointHeaderPatch SetHeader(string name, string value) =>
            new([], [Header(name, value)]);

        private static BreakpointHeaderPatch SetHeaders(params BreakpointHeaderValue[] headers) =>
            new([], headers);

        private static BreakpointHeaderValue Header(string name, params string[] values) =>
            new(name, ImmutableArray.Create(values));

        private static string HeaderValue(BreakpointMessageSnapshot message, string name) =>
            message.Headers.Single(header => header.Name == name).Values.Single();

        private static string Text(byte[] value) => System.Text.Encoding.UTF8.GetString(value);

        private static string Text(ReadOnlySpan<byte> value) => System.Text.Encoding.UTF8.GetString(value);

        private static void AssertSnapshotEqual(
            BreakpointPauseSnapshot expected,
            BreakpointPauseSnapshot actual)
        {
            Assert.Equal(expected.Identity, actual.Identity);
            Assert.Equal(expected.Stage, actual.Stage);
            Assert.Equal(expected.Provenance, actual.Provenance);
            AssertMessageEqual(expected.Request, actual.Request);
            AssertMessageEqual(expected.Response, actual.Response);
            Assert.Equal(expected.RetainedBytes, actual.RetainedBytes);
            Assert.Equal(
                expected.AvailableReplacementBytes,
                actual.AvailableReplacementBytes);
        }

        private static void AssertMessageEqual(
            BreakpointMessageSnapshot expected,
            BreakpointMessageSnapshot actual)
        {
            if (expected == null || actual == null)
            {
                Assert.Equal(expected, actual);
                return;
            }
            Assert.Equal(expected.Version, actual.Version);
            Assert.Equal(expected.Method, actual.Method);
            Assert.Equal(expected.Target, actual.Target);
            Assert.Equal(expected.StatusCode, actual.StatusCode);
            Assert.Equal(expected.Reason, actual.Reason);
            AssertHeadersEqual(expected.Headers, actual.Headers);
            AssertHeadersEqual(expected.Trailers, actual.Trailers);
            Assert.True(expected.Body.AsSpan().SequenceEqual(actual.Body.AsSpan()));
        }

        private static void AssertHeadersEqual(
            ImmutableArray<BreakpointHeaderValue> expected,
            ImmutableArray<BreakpointHeaderValue> actual)
        {
            Assert.Equal(expected.Length, actual.Length);
            for (int index = 0; index < expected.Length; index++)
            {
                Assert.Equal(expected[index].Name, actual[index].Name);
                Assert.Equal(
                    expected[index].Values.ToArray(),
                    actual[index].Values.ToArray());
            }
        }

        private sealed class EditHarness : IAsyncDisposable
        {
            private EditHarness(
                BreakpointStage stage,
                bool requestBeforeAutoResponder,
                long byteLimit,
                TimeProvider clock,
                IReadOnlyList<BreakpointHeaderValue> headers,
                byte[] requestBody,
                IReadOnlyList<BreakpointHeaderValue> responseHeaders,
                int responseStatus,
                string requestVersion,
                string responseVersion,
                string method,
                BreakpointTargetScope scope,
                string url)
            {
                var targetUri = new Uri(url);
                BreakpointCheckpointFlags stages = stage switch
                {
                    BreakpointStage.Request => BreakpointCheckpointFlags.Request,
                    BreakpointStage.MockResponse => BreakpointCheckpointFlags.MockResponse,
                    _ => BreakpointCheckpointFlags.ForwardedResponse,
                };
                BreakpointPlan plan = requestBeforeAutoResponder
                    ? CompileBreakpointPlanOperation.Compile(new(
                        1,
                        scope,
                        new(
                            new(
                                url,
                                method,
                                HttpRequestMatchMode.Exact,
                                HttpRequestMatchComparison.Native),
                            stages)))
                    : BreakpointPlan.Legacy(BreakpointTarget.Create(url, stage, nameof(url)));
                Queue = new(plan, byteLimit: byteLimit, clock: clock);
                Operator = new(Queue, Guid.NewGuid());
                Request = new()
                {
                    RequestNumber = 1,
                    Method = method,
                    Scheme = targetUri.Scheme,
                    Host = targetUri.IdnHost,
                    Port = targetUri.Port,
                    Path = targetUri.PathAndQuery,
                    Version = requestVersion,
                    BodyBytes = requestBody ?? "original"u8.ToArray(),
                };
                foreach (BreakpointHeaderValue header in headers ?? [])
                {
                    foreach (string value in header.Values)
                    {
                        Request.Headers.Add(header.Name, value);
                    }
                }
                Response = stage == BreakpointStage.Request
                    ? null
                    : new()
                    {
                        RequestNumber = 1,
                        Version = responseVersion,
                        Status = responseStatus.ToString(
                            System.Globalization.CultureInfo.InvariantCulture),
                        StatusDescription = "OK",
                        BodyBytes = "response"u8.ToArray(),
                    };
                if (Response != null)
                {
                    foreach (BreakpointHeaderValue header in responseHeaders ?? [])
                    {
                        foreach (string value in header.Values)
                        {
                            Response.Headers.Add(header.Name, value);
                        }
                    }
                }
                BreakpointFlight flight = Queue.BeginFlight(Request.Method, targetUri);
                if (stage != BreakpointStage.Request)
                {
                    _ = flight.TryPause(BreakpointStage.Request, status: null);
                }
                Waiting = Queue.PauseAsync(
                    flight,
                    stage,
                    Request,
                    targetUri,
                    CancellationToken.None,
                    Response,
                    stage == BreakpointStage.OriginResponse
                        ? EgressProvenance.Direct
                        : EgressProvenance.NotForwarded);
                Pause = Assert.Single(Operator.Snapshot().Pending);
                Target = Operator.PublishCaptureIdentity(
                    new BreakpointCaptureIdentity(Guid.NewGuid(), 7));
                Identity = new(
                    Target.CaptureId,
                    Target.CaptureEpoch,
                    Target.Operator.RunId,
                    Operator.Generation,
                    Pause.Id,
                    Pause.Revision);
            }

            internal BreakpointCoordinator Queue { get; }
            internal BreakpointOperator Operator { get; }
            internal ClientRequest Request { get; }
            internal ServerResponse Response { get; }
            internal Task<BreakpointWaitStatus> Waiting { get; }
            internal BreakpointPause Pause { get; }
            internal BreakpointEditTarget Target { get; }
            internal BreakpointPauseIdentity Identity { get; }

            internal static EditHarness ForRequest(
                bool requestBeforeAutoResponder = true,
                long byteLimit = BreakpointCoordinator.MaximumRetainedBytes,
                TimeProvider clock = null,
                IReadOnlyList<BreakpointHeaderValue> headers = null,
                byte[] requestBody = null,
                string method = "GET",
                BreakpointTargetScope scope =
                    BreakpointTargetScope.LoopbackOnly,
                string url = "http://127.0.0.1:8000/items") =>
                new(
                    BreakpointStage.Request,
                    requestBeforeAutoResponder,
                    byteLimit,
                    clock,
                    headers,
                    requestBody,
                    responseHeaders: null,
                    responseStatus: 200,
                    requestVersion: "HTTP/1.1",
                    responseVersion: "HTTP/1.1",
                    method: method,
                    scope: scope,
                    url: url);

            internal static EditHarness ForResponse(
                IReadOnlyList<BreakpointHeaderValue> responseHeaders = null,
                int responseStatus = 200,
                string requestVersion = "HTTP/1.1",
                string responseVersion = "HTTP/1.1",
                string method = "GET",
                BreakpointTargetScope scope =
                    BreakpointTargetScope.LoopbackOnly,
                string url = "http://127.0.0.1:8000/items") =>
                new(
                    BreakpointStage.OriginResponse,
                    requestBeforeAutoResponder: true,
                    byteLimit: BreakpointCoordinator.MaximumRetainedBytes,
                    clock: null,
                    headers: null,
                    requestBody: null,
                    responseHeaders: responseHeaders,
                    responseStatus: responseStatus,
                    requestVersion: requestVersion,
                    responseVersion: responseVersion,
                    method: method,
                    scope: scope,
                    url: url);

            internal BreakpointEditDecisionRequest Edit(
                BreakpointPatch patch,
                BreakpointPauseIdentity identity = null,
                BreakpointEditConsent consent = BreakpointEditConsent.None,
                BreakpointEditActor actor = BreakpointEditActor.Desktop) =>
                new(
                    Target,
                    identity ?? Identity,
                    patch,
                    consent,
                    actor);

            internal Task<BreakpointWaitStatus> AddRequest(int number, byte[] body)
            {
                var target = new Uri("http://127.0.0.1:8000/items");
                BreakpointFlight flight = Queue.BeginFlight("GET", target);
                return Queue.PauseAsync(
                    flight,
                    BreakpointStage.Request,
                    new ClientRequest
                    {
                        RequestNumber = number,
                        Method = "GET",
                        Scheme = "http",
                        Host = "127.0.0.1",
                        Port = 8000,
                        Path = "/items",
                        Version = "HTTP/1.1",
                        BodyBytes = body,
                    },
                    target,
                    CancellationToken.None);
            }

            public async ValueTask DisposeAsync()
            {
                await Queue.StopAcceptingAndDrainAsync();
                await Operator.DisposeAsync();
                await Queue.DisposeAsync();
            }
        }
    }
}
