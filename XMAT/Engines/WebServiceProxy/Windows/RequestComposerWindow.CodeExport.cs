// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using XMAT.Operations;
using XMAT.Operations.Replay;
using XMAT.Operations.Storage;

namespace XMAT.WebServiceCapture
{
    public partial class RequestComposerWindow
    {
        private const int MaxShownCodePathChars =
            PrivateFolderPublisher.MaxPathChars * UntrustedText.MaxShownCharsPerUnit;

        [TestSeam]
        internal Func<CodeExportRequest, CancellationToken, Task<OperationResult<CodeExport>>> PrepareCode { get; set; }

        [TestSeam]
        internal Action<CodeExport, CodeBodyFile, Stream, CancellationToken> WriteCode { get; set; }

        [TestSeam]
        internal Func<CodeLanguage, string> ChooseCodeFolder { get; set; }

        [TestSeam]
        internal Func<DateTimeOffset> CodeClock { get; set; }

        [TestSeam]
        internal Func<string, IReadOnlyList<PrivateFolderFile>, CancellationToken, PrivateFilePublication>
            PublishCodeBundle { get; set; }

        internal async Task CopyCodeAsync(CodeLanguage language)
        {
            if (_state != ComposerState.Idle || _closed)
                return;
            if (RefusesStoredText(_draft.CaptureTextSource, ReplayOperation.StoredTextAmbiguousExportCode))
                return;
            if (!TryFreezeForCode(language, copying: true, out CodeExportRequest request, out bool form))
                return;

            Func<bool, RequestReplayDraft, CancellationToken, bool> dropsContentType =
                CheckFormContentType ?? FormContentTypeDropped;
            Func<CodeExportRequest, CancellationToken, Task<OperationResult<CodeExport>>> prepare =
                PrepareCode ?? PrepareCodeWithOperation;
            Action<CodeExport, CodeBodyFile, Stream, CancellationToken> write = WriteCode ?? RequestCodeRenderer.Write;
            using var rendering = new CancellationTokenSource();
            CancellationToken token = rendering.Token;
            Func<Task<(string Code, string Refused)>> render = async () =>
            {
                RefuseDroppedFormContentType(form, request.Draft, dropsContentType, token);
                OperationResult<CodeExport> prepared = await prepare(request, token);
                token.ThrowIfCancellationRequested();
                if (!prepared.Succeeded)
                    return (null, CodeRefusalText(prepared, request));
                using var rendered = new MemoryStream();
                write(prepared.Value, null, rendered, token);
                string text = StrictUtf8.GetString(rendered.GetBuffer(), 0, checked((int)rendered.Length));
                return (text.TrimStart('\uFEFF'), null);
            };
            _checkingCancellation = rendering;
            _state = ComposerState.Checking;
            SetBusy(true);
            StatusText.Text = Localization.GetLocalizedString("COMPOSER_CODE_PREPARING");
            string code = null;
            string refused = null;
            bool stopped;
            try
            {
                (code, refused) = await Task.Run(render, token);
            }
            catch (OperationCanceledException) when (rendering.IsCancellationRequested)
            {
            }
            catch (MultipartFormException exception) when (exception.Code == MultipartCodes.ContentTypeDropped)
            {
                refused = Localization.GetLocalizedString("COMPOSER_FORM_CONTENT_TYPE_DROPPED");
            }
            finally
            {
                stopped = Stopped(rendering, _checkingCancellation);
                _checkingCancellation = null;
                EndState();
            }

            if (_closed)
                return;
            if (stopped || code == null)
            {
                StatusText.Text = stopped
                    ? Localization.GetLocalizedString("COMPOSER_COPY_CURL_CANCELLED")
                    : refused ?? Localization.GetLocalizedString("COMPOSER_CODE_LARGE_BODY");
                return;
            }

            bool allowed;
            _state = ComposerState.Preparing;
            try
            {
                allowed = AllowsCurlOrigin(request.Draft);
            }
            finally
            {
                EndState();
            }

            if (_closed)
                return;
            if (!allowed)
            {
                StatusText.Text = Localization.GetLocalizedString(
                    "COMPOSER_COPY_CURL_ORIGIN_REFUSED", ShownOrigin(request.Draft.Url));
                return;
            }

            try
            {
                (CopyText ?? Clipboard.SetText)(code);
                StatusText.Text = Localization.GetLocalizedString("COMPOSER_CODE_COPIED");
            }
            catch (ExternalException)
            {
                StatusText.Text = Localization.GetLocalizedString("COMPOSER_COPY_CURL_FAILED");
            }
        }

        internal async Task SaveCodeAsync(CodeLanguage language)
        {
            if (_state != ComposerState.Idle || _closed)
                return;
            if (RefusesStoredText(_draft.CaptureTextSource, ReplayOperation.StoredTextAmbiguousExportCode))
                return;
            if (!TryFreezeForCode(language, copying: false, out CodeExportRequest request, out bool form))
                return;

            Func<bool, RequestReplayDraft, CancellationToken, bool> dropsContentType =
                CheckFormContentType ?? FormContentTypeDropped;
            Func<CodeExportRequest, CancellationToken, Task<OperationResult<CodeExport>>> prepare =
                PrepareCode ?? PrepareCodeWithOperation;
            Action<CodeExport, CodeBodyFile, Stream, CancellationToken> write = WriteCode ?? RequestCodeRenderer.Write;
            using var preparing = new CancellationTokenSource();
            CancellationToken preparingToken = preparing.Token;
            Func<Task<OperationResult<CodeExport>>> prepareChecked = () =>
            {
                RefuseDroppedFormContentType(form, request.Draft, dropsContentType, preparingToken);
                return prepare(request, preparingToken);
            };
            _checkingCancellation = preparing;
            _state = ComposerState.Checking;
            SetBusy(true);
            StatusText.Text = Localization.GetLocalizedString("COMPOSER_CODE_PREPARING");
            CodeExport export = null;
            string refused = null;
            bool stopped;
            try
            {
                OperationResult<CodeExport> prepared = await Task.Run(prepareChecked, preparingToken);
                if (prepared.Succeeded)
                    export = prepared.Value;
                else if (prepared.Outcome != OperationOutcome.Cancelled)
                    refused = CodeRefusalText(prepared, request);
            }
            catch (OperationCanceledException) when (preparing.IsCancellationRequested)
            {
            }
            catch (MultipartFormException exception) when (exception.Code == MultipartCodes.ContentTypeDropped)
            {
                refused = Localization.GetLocalizedString("COMPOSER_FORM_CONTENT_TYPE_DROPPED");
            }
            finally
            {
                stopped = Stopped(preparing, _checkingCancellation);
                _checkingCancellation = null;
                EndState();
            }

            if (_closed)
                return;
            if (stopped || export == null)
            {
                StatusText.Text = stopped || refused == null
                    ? Localization.GetLocalizedString("COMPOSER_SAVE_CANCELLED")
                    : refused;
                return;
            }

            string parent;
            string path = null;
            string unsaved = null;
            bool allowed = false;
            bool consented = false;
            _state = ComposerState.Preparing;
            try
            {
                parent = (ChooseCodeFolder ?? ChooseCodeFolderInDialog)(language);
                if (!string.IsNullOrEmpty(parent) && !_closed)
                {
                    path = Path.Join(parent, NewCodeFolderName());
                    unsaved = CodeTargetRefusal(parent, path);
                    allowed = unsaved == null && AllowsCurlOrigin(request.Draft);
                    consented = allowed && !_closed &&
                        _confirm(
                            Localization.GetLocalizedString(
                                "COMPOSER_SAVE_CODE_CONSENT",
                                export.Body.Length,
                                UntrustedText.Show(path, MaxShownCodePathChars)),
                            new MessageLabels(Localization.GetLocalizedString("COMPOSER_SAVE_CODE_ACTION")));
                }
            }
            finally
            {
                EndState();
            }

            if (_closed)
                return;
            if (string.IsNullOrEmpty(parent) || !consented)
            {
                StatusText.Text = string.IsNullOrEmpty(parent) || allowed
                    ? Localization.GetLocalizedString("COMPOSER_SAVE_CANCELLED")
                    : unsaved ?? Localization.GetLocalizedString(
                        "COMPOSER_SAVE_CURL_ORIGIN_REFUSED", ShownOrigin(request.Draft.Url));
                return;
            }

            string shown = UntrustedText.Show(path, MaxShownCodePathChars);
            Func<string, IReadOnlyList<PrivateFolderFile>, CancellationToken, PrivateFilePublication> publish =
                PublishCodeBundle ?? PrivateFolderPublisher.Publish;
            using var publishing = new CancellationTokenSource();
            CancellationToken publishingToken = publishing.Token;
            CodeBodyFile bodyFile = export.Body.IsEmpty ? null : new CodeBodyFile(1);
            string extension = RequestCodeExportOperation.Features(language).Extension;
            var files = new List<PrivateFolderFile>
            {
                new("code", "00001" + extension, stream => write(export, bodyFile, stream, publishingToken)),
            };
            if (bodyFile != null)
                files.Add(new PrivateFolderFile("bodies", "00001.bin", stream => stream.Write(export.Body.Span)));

            Func<PrivateFilePublication> save = () => publish(path, files, publishingToken);
            PrivateFilePublication published = PrivateFilePublication.Cancelled;
            _writingCancellation = publishing;
            _state = ComposerState.WritingFile;
            SetBusy(true);
            StatusText.Text = Localization.GetLocalizedString("COMPOSER_SAVING", shown);
            try
            {
                published = await Task.Run(save, publishingToken);
            }
            catch (OperationCanceledException) when (publishing.IsCancellationRequested)
            {
            }
            finally
            {
                _writingCancellation = null;
                EndState();
            }

            if (_closed)
                return;
            StatusText.Text = CodeSaveResultText(published, shown);
        }

        public static string ExportCodeLabel => Localization.GetLocalizedString("COMPOSER_CODE_BUTTON");

        public static string ExportCodeHint => Localization.GetLocalizedString("COMPOSER_CODE_HINT");

        private void InitializeCodeExport()
        {
            string warning = Localization.GetLocalizedString("COMPOSER_CODE_WARNING");
            AutomationProperties.SetHelpText(ExportCodeButton, warning);
            AutomationProperties.SetName(ExportCodeMenu, ExportCodeLabel);
            ExportCodeButton.ContextMenuOpening += (_, _) => PrepareExportCodeMenu();

            CodeWarningNote.Text = warning;
            CodeWarningItemText.Text = warning;
            AutomationProperties.SetName(CodeWarningItem, warning);
            foreach ((CodeLanguage language, MenuItem copy, MenuItem save) in CodeItems)
            {
                string name = CodeLanguageName(language);
                copy.Tag = language;
                save.Tag = language;
                copy.Header = Localization.GetLocalizedString("COMPOSER_COPY_CODE", name);
                save.Header = Localization.GetLocalizedString("COMPOSER_SAVE_CODE", name);
                AutomationProperties.SetHelpText(copy, warning);
                AutomationProperties.SetHelpText(save, warning);
            }

            UpdateCodeAvailability();
        }

        private static string CodeLanguageName(CodeLanguage language) =>
            Localization.GetLocalizedString(language switch
            {
                CodeLanguage.PowerShell => "COMPOSER_CODE_LANGUAGE_POWERSHELL",
                CodeLanguage.CSharp => "COMPOSER_CODE_LANGUAGE_CSHARP",
                _ => "COMPOSER_CODE_LANGUAGE_PYTHON",
            });

        private (CodeLanguage Language, MenuItem Copy, MenuItem Save)[] CodeItems =>
        [
            (CodeLanguage.PowerShell, CopyPowerShellCodeItem, SavePowerShellCodeItem),
            (CodeLanguage.CSharp, CopyCSharpCodeItem, SaveCSharpCodeItem),
            (CodeLanguage.Python, CopyPythonCodeItem, SavePythonCodeItem),
        ];

        private void UpdateCodeAvailability()
        {
            bool idle = _state == ComposerState.Idle;
            foreach ((CodeLanguage language, MenuItem copy, MenuItem save) in CodeItems)
            {
                string notCopied = CodeUnavailableText(language, copying: true);
                string notSaved = CodeUnavailableText(language, copying: false);
                copy.IsEnabled = idle && notCopied == null;
                copy.ToolTip = notCopied;
                save.IsEnabled = idle && notSaved == null;
                save.ToolTip = notSaved;
            }
        }

        private string CodeUnavailableText(CodeLanguage language, bool copying)
        {
            if (_mode == ComposerMode.Raw)
                return UnsupportedCodeText(CodeUnsupported.Raw);
            if (_draft?.Omissions.Any == true)
                return Localization.GetLocalizedString("COMPOSER_CODE_INCOMPLETE", PendingParts(_draft.Omissions));
            if (UnsupportedCodeOption(language) is CodeUnsupported unsupported)
                return UnsupportedCodeText(unsupported);
            long held = _fileBody?.LongLength ?? 0;
            if (held > RequestCodeExportOperation.MaxBodyFileBytes)
                return Localization.GetLocalizedString(
                    copying ? "COMPOSER_CODE_LARGE_BODY" : "COMPOSER_CODE_BODY_TOO_LARGE");
            return copying && held > RequestCodeExportOperation.MaxInlineBodyBytes
                ? Localization.GetLocalizedString("COMPOSER_CODE_LARGE_BODY")
                : null;
        }

        private CodeUnsupported? UnsupportedCodeOption(CodeLanguage language)
        {
            ReplayHttpVersion version = SelectedHttpVersion;
            if (language == CodeLanguage.Python && version == ReplayHttpVersion.Http2)
                return CodeUnsupported.Http2Exact;
            if (language == CodeLanguage.Python && version == ReplayHttpVersion.Auto &&
                Uri.TryCreate(UrlBox.Text, UriKind.Absolute, out Uri url) && url.Scheme == Uri.UriSchemeHttps)
                return CodeUnsupported.Http2Negotiated;
            if (ConnectToBox.IsChecked == true)
                return CodeUnsupported.ConnectTo;
            if (_routeKind == ComposerRouteKind.ManagedCapture)
                return CodeUnsupported.ManagedRoute;
            if (_routeKind == ComposerRouteKind.ExplicitProxy)
                return CodeUnsupported.Proxy;
            if (ClientCertificateBox.IsChecked == true)
                return CodeUnsupported.ClientCertificate;
            if (WindowsAuthBox.IsChecked == true)
                return CodeUnsupported.WindowsAuth;
            if (FollowRedirectsBox.IsChecked == true)
                return CodeUnsupported.Redirects;
            return UrlBox.Text.Contains(ReplaySequence.Placeholder) ? CodeUnsupported.NumberedUrl : null;
        }

        private static string UnsupportedCodeText(CodeUnsupported unsupported) =>
            Localization.GetLocalizedString(unsupported switch
            {
                CodeUnsupported.Http2Exact => "COMPOSER_CODE_HTTP2",
                CodeUnsupported.Http2Negotiated => "COMPOSER_CODE_HTTP2_NEGOTIATED",
                CodeUnsupported.NumberedUrl => "COMPOSER_CODE_NUMBERED_URL",
                CodeUnsupported.Redirects => "COMPOSER_CODE_REDIRECTS",
                CodeUnsupported.ConnectTo => "COMPOSER_CODE_CONNECT_TO",
                CodeUnsupported.Proxy => "COMPOSER_CODE_PROXY",
                CodeUnsupported.ManagedRoute => "COMPOSER_CODE_MANAGED_ROUTE",
                CodeUnsupported.ClientCertificate => "COMPOSER_CODE_CLIENT_CERT",
                CodeUnsupported.WindowsAuth => "COMPOSER_CODE_WINDOWS_AUTH",
                _ => "COMPOSER_CODE_RAW",
            });

        private static string CodeRefusalText(OperationResult<CodeExport> result, CodeExportRequest request)
        {
            OperationDiagnostic refusal = result.Diagnostics.Count > 0 ? result.Diagnostics[0] : null;
            return refusal?.Code switch
            {
                RequestFileCodes.RequestIncomplete =>
                    Localization.GetLocalizedString("COMPOSER_CODE_INCOMPLETE", PendingParts(request.Draft.Omissions)),
                CodeExportCodes.BodyTooLarge => Localization.GetLocalizedString(
                    request.Inline ? "COMPOSER_CODE_LARGE_BODY" : "COMPOSER_CODE_BODY_TOO_LARGE"),
                CodeExportCodes.Unsupported =>
                    UnsupportedCodeText(RequestCodeExportOperation.Unsupported(request) ?? CodeUnsupported.Raw),
                CodeExportCodes.HeadBody => Localization.GetLocalizedString("COMPOSER_CODE_HEAD_BODY"),
                ReplayControlHeaders.Code => Localization.GetLocalizedString("COMPOSER_CURL_CONTROL_HEADER"),
                ReplayOperation.Http2HttpsCode => Localization.GetLocalizedString("COMPOSER_HTTP_VERSION_HTTPS"),
                ReplayDestination.ScopedIpv6Code => Localization.GetLocalizedString(
                    "COMPOSER_CURL_INVALID", Localization.GetLocalizedString("REPLAY_DESTINATION_SCOPED_IPV6")),
                _ => Localization.GetLocalizedString("COMPOSER_CURL_INVALID", refusal?.Message ?? string.Empty),
            };
        }

        private bool TryFreezeForCode(
            CodeLanguage language, bool copying, out CodeExportRequest request, out bool form)
        {
            request = null;
            form = false;
            string unavailable = CodeUnavailableText(language, copying);
            if (unavailable != null || !TryReadTransport(out ReplayTransportOptions transport))
            {
                StatusText.Text = unavailable ?? UnsupportedCodeText(CodeUnsupported.ConnectTo);
                return false;
            }

            UpdateDraft();
            request = new CodeExportRequest(_draft.WithUrl(_draft.Url), transport, MaxRedirects, language, copying);
            form = _formSeed != null;
            return true;
        }

        private static Task<OperationResult<CodeExport>> PrepareCodeWithOperation(
            CodeExportRequest request, CancellationToken cancellationToken) =>
            new RequestCodeExportOperation().ExecuteAsync(request, OperationContext.None, cancellationToken);

        private string NewCodeFolderName() => CodeFolderName((CodeClock ?? (() => DateTimeOffset.Now))());

        internal static string CodeFolderName(DateTimeOffset time)
        {
            Span<byte> random = stackalloc byte[4];
            RandomNumberGenerator.Fill(random);
            return "xmat-code-" + time.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" +
                Convert.ToHexStringLower(random);
        }

        internal static int CodeFolderNameChars => CodeFolderName(DateTimeOffset.MinValue).Length;

        internal static int MaxCodeParentChars => PrivateFolderPublisher.MaxPathChars - CodeFolderNameChars - 1;

        private static string CodeTargetRefusal(string parent, string path) =>
            PrivateFolderPublisher.IsTargetPath(path)
                ? null
                : PrivateFolderPublisher.IsPlainPath(parent) && path.Length > PrivateFolderPublisher.MaxPathChars
                    ? Localization.GetLocalizedString("COMPOSER_SAVE_PATH_TOO_LONG", MaxCodeParentChars)
                    : Localization.GetLocalizedString("COMPOSER_SAVE_UNSUPPORTED");

        private string ChooseCodeFolderInDialog(CodeLanguage language)
        {
            var dialog = new OpenFolderDialog
            {
                Title = Localization.GetLocalizedString("COMPOSER_SAVE_CODE_TITLE", CodeLanguageName(language)),
                Multiselect = false,
            };
            return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
        }

        private static string CodeSaveResultText(PrivateFilePublication published, string shown) => published switch
        {
            PrivateFilePublication.Published => Localization.GetLocalizedString("COMPOSER_SAVED_CODE", shown),
            PrivateFilePublication.Exists => Localization.GetLocalizedString("COMPOSER_SAVE_CODE_EXISTS", shown),
            PrivateFilePublication.Unsupported => Localization.GetLocalizedString("COMPOSER_SAVE_UNSUPPORTED"),
            PrivateFilePublication.Cancelled => Localization.GetLocalizedString("COMPOSER_SAVE_CANCELLED"),
            PrivateFilePublication.CleanupFailed =>
                Localization.GetLocalizedString("COMPOSER_SAVE_CODE_CLEANUP_FAILED", shown),
            _ => Localization.GetLocalizedString("COMPOSER_SAVE_CODE_FAILED", shown),
        };

        private double PlaceExportCodeButton(
            bool stacked, double gap, double width, double curlButtonsWidth, double warningNaturalWidth)
        {
            double codeWidth = ExportCodeButton.DesiredSize.Width;
            bool beforeWarning = stacked
                ? curlButtonsWidth + codeWidth <= width
                : width - curlButtonsWidth - codeWidth - gap >= Math.Min(warningNaturalWidth, 240);
            int warning = CurlPanel.Children.IndexOf(CurlWarningText);
            if (beforeWarning != CurlPanel.Children.IndexOf(ExportCodeButton) < warning)
            {
                bool focused = ExportCodeButton.IsKeyboardFocused;
                CurlPanel.Children.Remove(ExportCodeButton);
                CurlPanel.Children.Insert(
                    CurlPanel.Children.IndexOf(CurlWarningText) + (beforeWarning ? 0 : 1), ExportCodeButton);
                if (focused)
                    ExportCodeButton.Focus();
            }

            return beforeWarning && !stacked ? codeWidth : 0;
        }

        private void PrepareExportCodeMenu()
        {
            GroupedMenu.ApplyLook(ExportCodeMenu);
            bool newLook = LookState.Current.IsNewLook;
            CodeWarningNote.Visibility = newLook ? Visibility.Visible : Visibility.Collapsed;
            CodeWarningItem.Visibility = newLook ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ExportCode_Click(object sender, RoutedEventArgs e)
        {
            PrepareExportCodeMenu();
            ExportCodeMenu.PlacementTarget = ExportCodeButton;
            ExportCodeMenu.IsOpen = true;
        }

        private async void CopyCode_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: CodeLanguage language })
                await CopyCodeAsync(language);
        }

        private async void SaveCode_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: CodeLanguage language })
                await SaveCodeAsync(language);
        }
    }
}