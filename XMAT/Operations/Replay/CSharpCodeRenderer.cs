// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Text;

namespace XMAT.Operations.Replay
{
    internal static class CSharpCodeRenderer
    {
        private const string Certificates = "System.Security.Cryptography.X509Certificates.";

        private const string Changed =
            "System.Console.Error.WriteLine(\"The body file is not the one that this program was made with: " +
            "nothing was sent.\");";

        internal static string Literal(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            var literal = new StringBuilder(value.Length + 2).Append('"');
            foreach (char character in value)
            {
                if (character is '"' or '\\')
                {
                    literal.Append('\\').Append(character);
                }
                else if (character is >= ' ' and <= '~')
                {
                    literal.Append(character);
                }
                else
                {
                    literal.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                }
            }

            return literal.Append('"').ToString();
        }

        internal static void Render(CodeWriter code, CodeExport export, CodeBodyFile bodyFile, string trustedRoot)
        {
            string length = export.Body.Length.ToString(CultureInfo.InvariantCulture);
            code.Line("// Made by XMAT. Running it sends one HTTP request with .NET's HttpClient, as XMAT sends");
            code.Line("// it, and does nothing else. It holds the request's URL, headers and body, which can contain");
            code.Line("// credentials, cookies and other secrets: keep it as private as the capture that it came");
            code.Line("// from, and delete it when it is no longer needed. It needs the .NET SDK 10.0 or later:");
            code.Line("// dotnet run --file <this file>.");
            if (bodyFile == null)
            {
                code.Line("byte[] body = System.Convert.FromBase64String(" +
                    Literal(Convert.ToBase64String(export.Body.Span)) + ");");
            }
            else
            {
                code.Line("var folder = System.AppContext.GetData(\"EntryPointFileDirectoryPath\") as string;");
                code.Line("if (folder == null)");
                code.Line("{");
                code.Line("    System.Console.Error.WriteLine(");
                code.Line("        \"Run this program with dotnet run --file: nothing was sent.\");");
                code.Line("    return 2;");
                code.Line("}");
                code.Line("byte[] body;");
                code.Line("var bodyPath = System.IO.Path.Join(folder, " + Literal(bodyFile.RelativePath) + ");");
                code.Line("using (var bodyFile = new System.IO.FileStream(");
                code.Line("    bodyPath, System.IO.FileMode.Open, System.IO.FileAccess.Read,");
                code.Line("    System.IO.FileShare.Read))");
                code.Line("{");
                code.Line("    if (bodyFile.Length != " + length + "L)");
                code.Line("    {");
                code.Line("        " + Changed);
                code.Line("        return 2;");
                code.Line("    }");
                code.Line("    body = new byte[" + length + "];");
                code.Line("    bodyFile.ReadExactly(body);");
                code.Line("}");
                code.Line("var sha256 = System.Convert.ToHexString(");
                code.Line("    System.Security.Cryptography.SHA256.HashData(body));");
                code.Line("if (sha256 != " + Literal(export.BodySha256) + ")");
                code.Line("{");
                code.Line("    " + Changed);
                code.Line("    return 2;");
                code.Line("}");
            }

            code.Line("using var handler = new System.Net.Http.SocketsHttpHandler");
            code.Line("{");
            code.Line("    UseProxy = false,");
            code.Line("    UseCookies = false,");
            code.Line("    AllowAutoRedirect = false,");
            code.Line("    AutomaticDecompression = System.Net.DecompressionMethods.None,");
            code.Line("};");
            if (trustedRoot != null)
            {
                code.Line("handler.SslOptions.CertificateChainPolicy = new " + Certificates + "X509ChainPolicy");
                code.Line("{");
                code.Line("    TrustMode = " + Certificates + "X509ChainTrustMode.CustomRootTrust,");
                code.Line("    RevocationMode = " + Certificates + "X509RevocationMode.NoCheck,");
                code.Line("};");
                code.Line("handler.SslOptions.CertificateChainPolicy.CustomTrustStore.Add(" + Certificates +
                    "X509CertificateLoader.LoadCertificate(System.Convert.FromBase64String(" + Literal(trustedRoot) +
                    ")));");
            }

            code.Line("using var client = new System.Net.Http.HttpClient(handler);");
            code.Line("var method = new System.Net.Http.HttpMethod(" + Literal(export.Method) + ");");
            code.Line("var url = new System.Uri(" + Literal(export.Url) + ");");
            code.Line("using var request = new System.Net.Http.HttpRequestMessage(method, url)");
            code.Line("{");
            code.Line("    Version = System.Net.HttpVersion." +
                (export.HttpVersion == ReplayHttpVersion.Http11 ? "Version11" : "Version20") + ",");
            code.Line("    VersionPolicy = System.Net.Http.HttpVersionPolicy." +
                (export.HttpVersion == ReplayHttpVersion.Auto ? "RequestVersionOrLower" : "RequestVersionExact") + ",");
            code.Line("    Content = new System.Net.Http.ByteArrayContent(body),");
            code.Line("};");
            foreach (CodeHeader header in export.RequestHeaders)
            {
                code.Line("Add(request.Headers, " + Literal(header.Name) + ", " + Literal(header.Value) + ");");
            }

            foreach (CodeHeader header in export.ContentHeaders)
            {
                code.Line("Add(request.Content.Headers, " + Literal(header.Name) + ", " + Literal(header.Value) + ");");
            }

            code.Line("using System.Net.Http.HttpResponseMessage response = await client.SendAsync(request);");
            code.Line("System.Console.Out.WriteLine((int)response.StatusCode);");
            code.Line("byte[] received = await response.Content.ReadAsByteArrayAsync();");
            code.Line("using (System.IO.Stream output = System.Console.OpenStandardOutput())");
            code.Line("{");
            code.Line("    output.Write(received);");
            code.Line("}");
            code.Line("return 0;");
            code.Line();
            code.Line("static void Add(System.Net.Http.Headers.HttpHeaders headers, string name, string value)");
            code.Line("{");
            code.Line("    if (!headers.TryAddWithoutValidation(name, value))");
            code.Line("    {");
            code.Line("        throw new System.InvalidOperationException(");
            code.Line("            \"A header could not be added: nothing was sent.\");");
            code.Line("    }");
            code.Line("}");
        }
    }
}