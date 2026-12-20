// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;

namespace XMAT.Operations.Replay
{
    internal static class PowerShellCodeRenderer
    {
        private const string Certificates = "[System.Security.Cryptography.X509Certificates.";

        private const string ChildScope = "& {";

        private const string Changed =
            "[System.Console]::Error.WriteLine('The body file is not the one that this script was made with: " +
            "nothing was sent.')";

        internal static string Literal(string value) => RequestCurlExporter.Literal(value);

        internal static void Render(CodeWriter code, CodeExport export, CodeBodyFile bodyFile, string trustedRoot)
        {
            string length = export.Body.Length.ToString(CultureInfo.InvariantCulture);
            string version = RequestCodeExportOperation.Features(CodeLanguage.PowerShell).MinimumVersion;
            void Line(string line) => code.Line("    " + line);
            code.Line("#Requires -Version " + version);
            code.Line("# Made by XMAT. Running it sends one HTTP request with .NET's HttpClient, as XMAT sends it,");
            code.Line("# and does nothing else. It holds the request's URL, headers and body, which can contain");
            code.Line("# credentials, cookies and other secrets: keep it as private as the capture that it came from,");
            code.Line("# and delete it when it is no longer needed. It needs PowerShell 7.4 or later.");
            code.Line(ChildScope);
            Line("Set-StrictMode -Version 3.0");
            Line("$ErrorActionPreference = 'Stop'");
            Line("function Add-Header(");
            Line("    [System.Net.Http.Headers.HttpHeaders] $Headers, [string] $Name, [string] $Value) {");
            Line("    if (-not $Headers.TryAddWithoutValidation($Name, $Value)) {");
            Line("        throw 'A header could not be added: nothing was sent.'");
            Line("    }");
            Line("}");
            if (bodyFile == null)
            {
                Line("$body = [System.Convert]::FromBase64String(" + Literal(Convert.ToBase64String(export.Body.Span)) +
                    ")");
            }
            else
            {
                Line("$bodyPath = [System.IO.Path]::Join($PSScriptRoot, " + Literal(bodyFile.RelativePath) + ")");
                Line("$bodyFile = [System.IO.File]::Open($bodyPath, [System.IO.FileMode]::Open, " +
                    "[System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)");
                Line("try {");
                Line("    if ($bodyFile.Length -ne " + length + ") {");
                Line("        " + Changed);
                Line("        exit 2");
                Line("    }");
                Line("    $body = [byte[]]::new(" + length + ")");
                Line("    $bodyFile.ReadExactly($body, 0, $body.Length)");
                Line("} finally {");
                Line("    $bodyFile.Dispose()");
                Line("}");
                Line("$sha256 = [System.Convert]::ToHexString(");
                Line("    [System.Security.Cryptography.SHA256]::HashData($body))");
                Line("if ($sha256 -cne " + Literal(export.BodySha256) + ") {");
                Line("    " + Changed);
                Line("    exit 2");
                Line("}");
            }

            Line("$handler = [System.Net.Http.SocketsHttpHandler]::new()");
            Line("$handler.UseProxy = $false");
            Line("$handler.UseCookies = $false");
            Line("$handler.AllowAutoRedirect = $false");
            Line("$handler.AutomaticDecompression = [System.Net.DecompressionMethods]::None");
            if (trustedRoot != null)
            {
                Line("$handler.SslOptions.CertificateChainPolicy = " + Certificates + "X509ChainPolicy]::new()");
                Line("$handler.SslOptions.CertificateChainPolicy.TrustMode = " + Certificates +
                    "X509ChainTrustMode]::CustomRootTrust");
                Line("$handler.SslOptions.CertificateChainPolicy.RevocationMode = " + Certificates +
                    "X509RevocationMode]::NoCheck");
                Line("$null = $handler.SslOptions.CertificateChainPolicy.CustomTrustStore.Add(" + Certificates +
                    "X509Certificate2]::new([System.Convert]::FromBase64String(" + Literal(trustedRoot) + ")))");
            }

            Line("$client = [System.Net.Http.HttpClient]::new($handler)");
            Line("$method = [System.Net.Http.HttpMethod]::new(" + Literal(export.Method) + ")");
            Line("$url = [System.Uri]::new(" + Literal(export.Url) + ")");
            Line("$request = [System.Net.Http.HttpRequestMessage]::new($method, $url)");
            Line("$request.Version = [System.Net.HttpVersion]::" +
                (export.HttpVersion == ReplayHttpVersion.Http11 ? "Version11" : "Version20"));
            Line("$request.VersionPolicy = [System.Net.Http.HttpVersionPolicy]::" +
                (export.HttpVersion == ReplayHttpVersion.Auto ? "RequestVersionOrLower" : "RequestVersionExact"));
            Line("$request.Content = [System.Net.Http.ByteArrayContent]::new($body)");
            foreach (CodeHeader header in export.RequestHeaders)
            {
                Line("Add-Header $request.Headers " + Literal(header.Name) + " " + Literal(header.Value));
            }

            foreach (CodeHeader header in export.ContentHeaders)
            {
                Line("Add-Header $request.Content.Headers " + Literal(header.Name) + " " + Literal(header.Value));
            }

            Line("$response = $client.SendAsync($request).GetAwaiter().GetResult()");
            Line("[System.Console]::Out.WriteLine([int]$response.StatusCode)");
            Line("$received = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()");
            Line("$output = [System.Console]::OpenStandardOutput()");
            Line("$output.Write($received, 0, $received.Length)");
            Line("$output.Flush()");
            code.Line("}");
        }
    }
}