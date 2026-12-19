// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace XMAT.SharedInterfaces
{
    // ReplaySummary is its own xmat-replay/1 input kind; AutoResponder kinds use explicit validated admission.
    public enum CaptureInputKind
    {
        ScriptSource,
        CaptureDatabase,
        FiddlerSaz,
        NetworkTraceEtl,
        ReplaySummary,
        AutoResponderRules,
        AutoResponderFarx,
        Har,
    }
    public sealed record InputFileDescriptor(
        Guid Id, CaptureInputKind Kind, string FileName, long Length, string Sha256);
    public sealed record ScriptFileInput(InputFileDescriptor File, string Source);

    public interface ICaptureFileInputs
    {
        Task<InputFileDescriptor> RegisterAsync(
            string path, long maximumBytes, CancellationToken cancellationToken = default);
        Task<InputFileDescriptor> RegisterAutoResponderRuleFileAsync(
            string path, CaptureInputKind expectedKind, long maximumBytes,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        IReadOnlyList<InputFileDescriptor> GetInputs();
        string GetOriginalPath(Guid inputId) => null;
        Task ValidateAsync(Guid inputId, long maximumBytes, CancellationToken cancellationToken = default);
        Task<ScriptFileInput> ReadScriptAsync(
            Guid inputId, long maximumBytes, CancellationToken cancellationToken = default);
        Task<InputFileDescriptor> CopyCaptureAsync(
            Guid inputId, Stream destination, long maximumBytes, CancellationToken cancellationToken = default);
        Task<InputFileDescriptor> CopySazAsync(
            Guid inputId, Stream destination, long maximumBytes, CancellationToken cancellationToken = default);
        Task<InputFileDescriptor> CopyHarAsync(
            Guid inputId, Stream destination, long maximumBytes, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        Task<InputFileDescriptor> CopyEtlAsync(
            Guid inputId, Stream destination, long maximumBytes, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        // Revalidate identity, length, and hash before exposing the held file, never its path.
        Task<T> ReadReplaySummaryAsync<T>(
            Guid inputId, long maximumBytes, Func<InputFileDescriptor, Stream, CancellationToken, Task<T>> read,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        Task<T> ReadAutoResponderRuleFileAsync<T>(
            Guid inputId, CaptureInputKind expectedKind, long maximumBytes,
            Func<InputFileDescriptor, Stream, CancellationToken, Task<T>> read,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
