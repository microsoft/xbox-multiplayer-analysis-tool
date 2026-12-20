// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Text;

namespace XMAT.Operations.Replay
{
    internal static class PythonCodeRenderer
    {
        internal static string Literal(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            var literal = new StringBuilder(value.Length + 2).Append('\'');
            for (int index = 0; index < value.Length; index++)
            {
                char character = value[index];
                if (character is '\'' or '\\')
                {
                    literal.Append('\\').Append(character);
                }
                else if (character is >= ' ' and <= '~')
                {
                    literal.Append(character);
                }
                else if (character < '\u0100')
                {
                    literal.Append("\\x").Append(((int)character).ToString("x2", CultureInfo.InvariantCulture));
                }
                else if (char.IsHighSurrogate(character) && index + 1 < value.Length &&
                    char.IsLowSurrogate(value[index + 1]))
                {
                    int codePoint = char.ConvertToUtf32(character, value[++index]);
                    literal.Append("\\U").Append(codePoint.ToString("x8", CultureInfo.InvariantCulture));
                }
                else
                {
                    literal.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                }
            }

            return literal.Append('\'').ToString();
        }

        internal static void Render(CodeWriter code, CodeExport export, CodeBodyFile bodyFile, string trustedRoot)
        {
            string length = export.Body.Length.ToString(CultureInfo.InvariantCulture);
            code.Line("# Made by XMAT. Running it sends one HTTP request with Python's http.client and does");
            code.Line("# nothing else. It holds the request's URL, headers and body, which can contain credentials,");
            code.Line("# cookies and other secrets: keep it as private as the capture that it came from, and delete");
            code.Line("# it when it is no longer needed. It needs Python 3.10 or later on Windows.");
            code.Line("import sys");
            code.Line();
            code.Line("if sys.version_info < (3, 10):");
            code.Line("    sys.exit('This program needs Python 3.10 or later: nothing was sent.')");
            code.Line();
            code.Line("import base64");
            code.Line("import hashlib");
            code.Line("import http.client");
            code.Line("import os");
            if (export.Secure)
            {
                code.Line("import ssl");
            }

            code.Line();
            code.Line("method = " + Literal(export.Method));
            code.Line("url = " + Literal(export.Url));
            code.Line("host = " + Literal(export.Host));
            code.Line("port = " + export.Port.ToString(CultureInfo.InvariantCulture));
            code.Line("target = " + Literal(export.Target));
            code.Line("authority = " + Literal(export.Authority));
            code.Line("headers = [");
            foreach (CodeHeader header in export.RequestHeaders)
            {
                code.Line("    (" + Literal(header.Name) + ", " + Literal(header.Value) + "),");
            }

            foreach (CodeHeader header in export.ContentHeaders)
            {
                code.Line("    (" + Literal(header.Name) + ", " + Literal(header.Value) + "),");
            }

            code.Line("]");
            if (bodyFile == null)
            {
                code.Line("body = base64.b64decode(" + Literal(Convert.ToBase64String(export.Body.Span)) + ")");
            }
            else
            {
                code.Line("folder = os.path.dirname(os.path.abspath(__file__))");
                code.Line("body_path = os.path.join(folder, " + Literal(bodyFile.RelativePath) + ")");
                code.Line("with open(body_path, 'rb') as body_file:");
                code.Line("    body = body_file.read(" + length + " + 1)");
                code.Line("if len(body) != " + length + " or hashlib.sha256(body).hexdigest().upper() != " +
                    Literal(export.BodySha256) + ":");
                code.Line("    sys.exit('The body file is not the one that this program was made with: '");
                code.Line("             'nothing was sent.')");
            }

            code.Line();
            if (export.Secure)
            {
                code.Line("context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)");
                code.Line("context.verify_mode = ssl.CERT_REQUIRED");
                code.Line("context.check_hostname = True");
                code.Line("context.verify_flags &= ~ssl.VERIFY_X509_PARTIAL_CHAIN");
                if (trustedRoot == null)
                {
                    code.Line("roots = bytearray()");
                    code.Line("for certificate, encoding, trust in ssl.enum_certificates('ROOT'):");
                    code.Line("    if encoding == 'x509_asn' and (trust is True or '1.3.6.1.5.5.7.3.1' in trust):");
                    code.Line("        roots.extend(certificate)");
                    code.Line("if roots:");
                    code.Line("    context.load_verify_locations(cadata=bytes(roots))");
                }
                else
                {
                    code.Line("context.load_verify_locations(cadata=base64.b64decode(" + Literal(trustedRoot) + "))");
                }

                code.Line("connection = http.client.HTTPSConnection(host, port, context=context, timeout=100)");
            }
            else
            {
                code.Line("connection = http.client.HTTPConnection(host, port, timeout=100)");
            }

            code.Line("connection.putrequest(method, target, skip_host=True, skip_accept_encoding=True)");
            code.Line("connection.putheader('Host', authority)");
            code.Line("for name, value in headers:");
            code.Line("    connection.putheader(name, value)");
            code.Line("connection.putheader('Content-Length', str(len(body)))");
            code.Line("connection.endheaders(body)");
            code.Line("response = connection.getresponse()");
            code.Line("received = response.read()");
            code.Line("connection.close()");
            code.Line("print(response.status)");
            code.Line("sys.stdout.flush()");
            code.Line("sys.stdout.buffer.write(received)");
            code.Line("sys.stdout.buffer.flush()");
        }
    }
}