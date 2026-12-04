// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Threading.Tasks;
using XMAT.SharedInterfaces;

namespace XMAT.Models
{
    internal partial class CaptureAppModel
    {
        private SqlQueryWorkspaceModel _sqlQueryWorkspace;

        internal bool HasSqlQueryWorkspace => _sqlQueryWorkspace != null;

        public SqlQueryWorkspaceModel SqlQueryWorkspace
        {
            get
            {
                ApplicationDispatch.VerifyUiAccess(_dispatcher);
                if (_sqlQueryWorkspace == null)
                {
                    _sqlQueryWorkspace = new(CaptureQueries, _dispatcher,
                        () => CanModifyCaptureData && !IsCaptureFileLoadRunning,
                        source => source.Kind == QuerySourceKind.Loaded ? LoadedCaptureFilePath : null,
                        () => [LoadedCaptureFilePath],
                        () => !IsAnyCaptureRunning);
                    PropertyChanged += SqlWorkspace_CapturePropertyChanged;
                }
                return _sqlQueryWorkspace;
            }
        }

        private void SqlWorkspace_CapturePropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (!ApplicationDispatch.HasUiAccess(_dispatcher))
            {
                if (!ApplicationDispatch.IsUiShuttingDown(_dispatcher))
                {
                    ApplicationDispatch.PostToUi(_dispatcher, () => SqlWorkspace_CapturePropertyChanged(sender, e));
                }
                return;
            }
            _sqlQueryWorkspace.NotifySnapshotAvailability();
            if (e.PropertyName is nameof(ActiveDatabase) or nameof(LoadedDatabase) or
                nameof(LoadedCaptureFilePath) or nameof(LoadedCaptureDisplayName))
            {
                _ = _sqlQueryWorkspace.RefreshSourcesAsync();
            }
        }

        internal Task PauseAndDrainSqlWorkspaceAsync() =>
            _sqlQueryWorkspace?.PauseAndDrainAsync() ?? Task.CompletedTask;

        internal void CancelSqlWorkspaceClosing() => _sqlQueryWorkspace?.CancelClosing();

        internal Task DisposeSqlWorkspaceAsync()
        {
            if (!ApplicationDispatch.HasUiAccess(_dispatcher))
            {
                return ApplicationDispatch.QueueOnUi(_dispatcher, DisposeSqlWorkspaceAsync).Task.Unwrap();
            }
            PropertyChanged -= SqlWorkspace_CapturePropertyChanged;
            return _sqlQueryWorkspace?.DisposeAsync().AsTask() ?? Task.CompletedTask;
        }
    }
}
