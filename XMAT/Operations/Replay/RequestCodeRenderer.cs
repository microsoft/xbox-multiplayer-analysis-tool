// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace XMAT.Operations.Replay
{
    internal static class RequestCodeRenderer
    {
        private static readonly UTF8Encoding StrictUtf8 =
            new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        internal static void Write(
            CodeExport export, CodeBodyFile bodyFile, Stream destination, CancellationToken cancellationToken) =>
            Render(export, bodyFile, null, destination, cancellationToken);

        internal static void WriteWithTestHooks(
            CodeExport export,
            CodeBodyFile bodyFile,
            CodeExportTestHooks hooks,
            Stream destination,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(hooks);
            Render(export, bodyFile, hooks, destination, cancellationToken);
        }

        private static void Render(
            CodeExport export,
            CodeBodyFile bodyFile,
            CodeExportTestHooks hooks,
            Stream destination,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(export);
            ArgumentNullException.ThrowIfNull(destination);
            if (bodyFile != null && export.Body.IsEmpty)
            {
                throw new ArgumentException("A body file holds a body that is not empty.", nameof(bodyFile));
            }

            if (bodyFile == null && export.Body.Length > RequestCodeExportOperation.MaxInlineBodyBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(export), "Code holds a body of at most 64 KiB.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            string trustedRoot = hooks == null ? null : RootBase64(hooks.TrustedRootPem);
            var code = new CodeWriter(cancellationToken);
            switch (export.Language)
            {
                case CodeLanguage.PowerShell:
                    PowerShellCodeRenderer.Render(code, export, bodyFile, trustedRoot);
                    break;
                case CodeLanguage.CSharp:
                    CSharpCodeRenderer.Render(code, export, bodyFile, trustedRoot);
                    break;
                case CodeLanguage.Python:
                    PythonCodeRenderer.Render(code, export, bodyFile, trustedRoot);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(export));
            }

            byte[] text = StrictUtf8.GetBytes(code.ToString());
            cancellationToken.ThrowIfCancellationRequested();
            if (export.Language == CodeLanguage.PowerShell)
            {
                destination.Write(Encoding.UTF8.Preamble);
            }

            destination.Write(text);
            destination.Flush();
        }

        private static string RootBase64(string pem)
        {
            ArgumentException.ThrowIfNullOrEmpty(pem);
            using X509Certificate2 root = X509Certificate2.CreateFromPem(pem);
            return Convert.ToBase64String(root.RawData);
        }
    }

    internal sealed class CodeWriter(CancellationToken cancellationToken)
    {
        private readonly StringBuilder _text = new();

        internal void Line(string line = "")
        {
            cancellationToken.ThrowIfCancellationRequested();
            _text.Append(line).Append("\r\n");
        }

        public override string ToString() => _text.ToString();
    }
}