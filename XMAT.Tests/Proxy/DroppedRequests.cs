// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

namespace XMAT.Tests.Proxy
{
    // HttpClient resends a bodyless HTTP/1 request on a new connection when the first closes before any reply; a body,
    // even an empty one, makes that first close final, so a test sees the proxy's close.
    internal static class DroppedRequests
    {
        internal static HttpContent EmptyBody() => new ByteArrayContent([]);

        // HTTP/1 drops a request by closing its connection. HTTP/2 resets only that request's stream, but a stopping
        // proxy can close the whole connection before the reset is sent.
        internal static async Task AssertClosedWithoutReplyAsync(
            Task<HttpResponseMessage> request, Version version = null, bool proxyStopping = false)
        {
            HttpRequestException closed = await Assert.ThrowsAsync<HttpRequestException>(() => request);
            HttpRequestError[] expected = version?.Major != 2 ? [HttpRequestError.ResponseEnded]
                : proxyStopping ? [HttpRequestError.HttpProtocolError, HttpRequestError.ResponseEnded]
                : [HttpRequestError.HttpProtocolError];
            Assert.Contains(closed.HttpRequestError, expected);
        }
    }
}
