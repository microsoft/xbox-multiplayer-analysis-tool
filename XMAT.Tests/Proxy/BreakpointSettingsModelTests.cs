// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.Operations.Captures;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    public sealed class BreakpointSettingsModelTests
    {
        private static readonly BreakpointTarget Target =
            BreakpointTarget.Create("http://127.0.0.1:8080/pause", BreakpointStage.Request, "url");

        [Fact]
        public async Task ConfigurationCommitsOnceAndNeverDuringAnArmedRun()
        {
            var model = new BreakpointSettingsModel();
            var changes = new List<string>();
            model.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
            var pausing = new BreakpointConfiguration(true, true, Target);

            Assert.Throws<ArgumentNullException>(() => model.SetConfiguration(null));
            Assert.Throws<ArgumentException>(() => model.SetConfiguration(new(false, true, Target)));
            Assert.Throws<ArgumentException>(() => model.SetConfiguration(new(true, true, null)));
            Assert.Same(BreakpointConfiguration.None, model.Configuration);
            Assert.Empty(changes);

            Assert.True(model.SetConfiguration(pausing));
            Assert.False(model.SetConfiguration(new(true, true, Target)));
            Assert.Equal([nameof(BreakpointSettingsModel.Configuration)], changes);

            await using var run = new BreakpointOperator(
                new BreakpointCoordinator(Target),
                Guid.NewGuid());
            model.BeginRun(run, "127.0.0.1:8888");
            Assert.Throws<InvalidOperationException>(() => model.SetConfiguration(new(true, false, null)));
            Assert.Throws<InvalidOperationException>(() => model.BeginRun(run, "127.0.0.1:8888"));
            Assert.Same(pausing, model.Configuration);

            model.EndRun(run.Generation);
            Assert.True(model.SetConfiguration(new(true, false, null)));
            Assert.False(model.Configuration.CanArm);
        }

        [Fact]
        public void ConfigurationCannotArmBothALegacyTargetAndAPlan()
        {
            var model = new BreakpointSettingsModel();
            var configuration = new BreakpointConfiguration(
                LocalTestCapture: true,
                PauseEnabled: true,
                Target,
                BreakpointPlan.Legacy(Target));

            Assert.False(configuration.CanArm);
            Assert.Throws<ArgumentException>(() => model.SetConfiguration(configuration));
        }

        [Fact]
        public async Task OnlyNewerViewsOfTheArmedRunAreShownUntilItIsRevoked()
        {
            var model = new BreakpointSettingsModel();
            await using var run = new BreakpointOperator(
                new BreakpointCoordinator(Target),
                Guid.NewGuid());
            await using var other = new BreakpointOperator(
                new BreakpointCoordinator(Target),
                Guid.NewGuid());
            Assert.False(model.ApplyView(new(run.Generation, 1, [])));

            model.BeginRun(run, "127.0.0.1:8888");
            Assert.True(model.IsArmed);
            Assert.True(model.ApplyView(new(run.Generation, 5, [])));
            Assert.False(model.ApplyView(new(run.Generation, 5, [])));
            Assert.False(model.ApplyView(new(run.Generation, 4, [])));
            Assert.False(model.ApplyView(new(other.Generation, 9, [])));
            Assert.Equal(5, model.View.Version);
            Assert.True(model.ApplyView(new(run.Generation, 6, [])));
            Assert.Equal(6, model.View.Version);

            var changes = new List<string>();
            model.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
            model.MarkRevoked(other.Generation);
            Assert.False(model.IsRevoked);
            Assert.Empty(changes);

            model.MarkRevoked(run.Generation);
            BreakpointSettingsSnapshot revoked = model.Snapshot();
            Assert.True(revoked.IsRevoked);
            Assert.False(revoked.IsArmed);
            Assert.Same(run, revoked.Operator);
            Assert.Equal("127.0.0.1:8888", revoked.ListeningEndpoint);
            Assert.Null(model.View);
            Assert.False(model.ApplyView(new(run.Generation, 7, [])));
            Assert.Contains(nameof(BreakpointSettingsModel.IsRevoked), changes);

            model.EndRun(other.Generation);
            Assert.Same(run, model.Operator);
            model.EndRun(run.Generation);
            Assert.Null(model.Operator);
            Assert.Null(model.ListeningEndpoint);
            Assert.False(model.IsRevoked);
            Assert.False(model.ApplyView(new(run.Generation, 8, [])));
        }
    }
}
