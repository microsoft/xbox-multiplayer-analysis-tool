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
                if (flushOnly)
                {
                    // Bytes written past the stream leave its flush something to deliver; a pipe drops any
                    // written after its reader completes.
                    pipe.Writer.GetSpan(1)[0] = 1;
                    pipe.Writer.Advance(1);
                }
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

        [Fact]
        public async Task AFlushAfterAnAcceptedWriteSucceedsOnceTheReaderCloses()
        {
            var pipe = new Pipe();
            using var stream = new DuplexPipeStream(new Duplex(pipe.Reader, pipe.Writer));
            await stream.WriteAsync(new byte[] { 1 }, 0, 1, CancellationToken.None);
            ReadResult read = await pipe.Reader.ReadAsync();
            Assert.Equal(1L, read.Buffer.Length);
            pipe.Reader.AdvanceTo(read.Buffer.End);
            await pipe.Reader.CompleteAsync();

            // A client that read a Connection: close reply and hung up must not turn the reply into a failed write.
            await stream.FlushAsync();
            await pipe.Writer.CompleteAsync();
        }
    }
}
