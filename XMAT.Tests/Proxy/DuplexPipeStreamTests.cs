// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.IO.Pipelines;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    public sealed class DuplexPipeStreamTests
    {
        private sealed record Duplex(PipeReader Input, PipeWriter Output) : IDuplexPipe;

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task AnUnacceptedOutputFlushIsNotASuccessfulStreamWrite(bool closed, bool flushOnly)
        {
            var pipe = new Pipe();
            using var stream = new DuplexPipeStream(new Duplex(pipe.Reader, pipe.Writer));
            try
            {
                if (closed) await pipe.Reader.CompleteAsync();
                else pipe.Writer.CancelPendingFlush();

                await Assert.ThrowsAsync<IOException>(() => flushOnly
                    ? stream.FlushAsync()
                    : stream.WriteAsync(new byte[] { 1 }, 0, 1, CancellationToken.None));
            }
            finally
            {
                await pipe.Writer.CompleteAsync();
                if (!closed) await pipe.Reader.CompleteAsync();
            }
        }
    }
}
