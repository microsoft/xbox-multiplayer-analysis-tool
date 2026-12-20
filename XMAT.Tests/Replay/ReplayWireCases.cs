// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.Operations.Replay;
using XMAT.WebServiceCapture;

namespace XMAT.Tests.Replay
{
    internal static class ReplayWireCases
    {
        internal static IReadOnlyList<string> Names { get; } =
        [
            "get", "head", "post-content", "binary", "empty-post", "empty-get-content-type", "patch", "lower-method",
            "custom-method", "repeated", "empty-value", "dash-name", "unusual-path", "ipv6", "http11", "large-body",
        ];

        internal static (bool Ipv6, ReplayHttpVersion Version, Func<string, RequestReplayDraft> Make) Case(
            string name) => name switch
        {
            "get" => (false, ReplayHttpVersion.Auto, origin => Draft(
                "GET", origin + "/p?q=1", "X-First: 1\r\nAccept: x/y")),
            "head" => (false, ReplayHttpVersion.Auto, origin => Draft("HEAD", origin + "/p", "X-First: 1")),
            "post-content" => (false, ReplayHttpVersion.Auto, origin => Draft(
                "POST", origin + "/p",
                "X-First: 1\r\nContent-Type: text/plain\r\nX-Second: 2\r\nContent-Language: en\r\nAccept: x/y\r\n" +
                    "Content-Disposition: inline\r\nX-Third: 3",
                "hello")),
            "binary" => (false, ReplayHttpVersion.Auto, origin => Draft(
                "PUT", origin + "/b", "Content-Type: application/octet-stream",
                bytes: [0, 13, 10, 26, 255, 65, 10, 13, 34, 39])),
            "empty-post" => (false, ReplayHttpVersion.Auto, origin => Draft("POST", origin + "/e", string.Empty)),
            "empty-get-content-type" => (false, ReplayHttpVersion.Auto, origin => Draft(
                "GET", origin + "/e", "Content-Type: text/plain\r\nX-After: 1")),
            "patch" => (false, ReplayHttpVersion.Auto, origin => Draft(
                "PATCH", origin + "/p", "Content-Type: application/json", "{}")),
            "lower-method" => (false, ReplayHttpVersion.Auto, origin => Draft(
                "patch", origin + "/p", string.Empty, "x")),
            "custom-method" => (false, ReplayHttpVersion.Auto, origin => Draft("PROPFIND", origin + "/d", "Depth: 1")),
            "repeated" => (false, ReplayHttpVersion.Auto, origin => Draft(
                "POST", origin + "/r",
                "X-A: one\r\nCookie: a=1\r\nX-A: two\r\nCookie: b=2\r\nUser-Agent: UA1\r\nUser-Agent: UA2\r\n" +
                    "Accept: x/y\r\nAccept: z/w",
                "AB")),
            "empty-value" => (false, ReplayHttpVersion.Auto, origin => Draft(
                "GET", origin + "/v", "X-Empty:\r\nX-B: b")),
            "dash-name" => (false, ReplayHttpVersion.Auto, origin => Draft("GET", origin + "/d", "-X-Dash: 1")),
            "unusual-path" => (false, ReplayHttpVersion.Auto, origin => Draft(
                "GET",
                origin + "/a%20b/c;d=e/%7Euser/x+y/(z)!*'?q=1&r=%C3%A9&s=a+b&t=%2F&u=%5B1%5D",
                string.Empty)),
            "ipv6" => (true, ReplayHttpVersion.Auto, origin => Draft("GET", origin + "/six", "X-A: 1")),
            "http11" => (false, ReplayHttpVersion.Http11, origin => Draft("GET", origin + "/one", "X-A: 1")),
            "large-body" => (false, ReplayHttpVersion.Auto, origin => Draft(
                "POST", origin + "/l", "Content-Type: application/octet-stream",
                bytes: Enumerable.Range(0, 100 * 1024).Select(index => (byte)(index * 31)).ToArray())),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };

        internal static RequestReplayDraft Draft(
            string method, string url, string headers, string text = null, byte[] bytes = null)
        {
            var draft = new RequestReplayDraft
            {
                Method = method, Url = url, HeadersText = headers, BodyText = text ?? string.Empty,
            };
            if (bytes != null)
            {
                draft.SetBodyBytes(bytes);
            }

            return draft;
        }
    }
}
