// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations.AutoResponder;
using XMAT.SharedInterfaces;

namespace XMAT.ApplicationServices
{
    internal sealed class CaptureFileInputs : ICaptureFileInputs
    {
        internal const int MaximumRetiredInputs = 64;
        private readonly object _gate = new();
        private readonly Dictionary<Guid, Entry> _inputs = new();
        private readonly HashSet<Guid> _retired = new();

        public Task<InputFileDescriptor> RegisterAsync(
            string path, long maximumBytes, CancellationToken cancellationToken = default) =>
            RegisterAsync(path, maximumBytes, expectedRuleKind: null, cancellationToken: cancellationToken);

        public Task<InputFileDescriptor> RegisterAutoResponderRuleFileAsync(
            string path, CaptureInputKind expectedKind, long maximumBytes,
            CancellationToken cancellationToken = default)
        {
            if (expectedKind is not (CaptureInputKind.AutoResponderRules or CaptureInputKind.AutoResponderFarx))
                throw new ArgumentOutOfRangeException(nameof(expectedKind));
            return RegisterAsync(path, maximumBytes, expectedKind, cancellationToken);
        }

        private Task<InputFileDescriptor> RegisterAsync(
            string path, long maximumBytes, CaptureInputKind? expectedRuleKind,
            CancellationToken cancellationToken) =>
            Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                    throw new CaptureFileException(CaptureFileFailure.InvalidPath);
                string extension = Path.GetExtension(path).ToLowerInvariant();
                CaptureInputKind kind = expectedRuleKind ?? (extension switch
                {
                    ".txt" => CaptureInputKind.ScriptSource,
                    ".xmatcap" => CaptureInputKind.CaptureDatabase,
                    ".saz" => CaptureInputKind.FiddlerSaz,
                    ".har" => CaptureInputKind.Har,
                    ".etl" => CaptureInputKind.NetworkTraceEtl,
                    ".json" => CaptureInputKind.ReplaySummary,
                    _ => throw new CaptureFileException(CaptureFileFailure.InvalidPath)
                });
                if (expectedRuleKind != null &&
                    extension != (kind == CaptureInputKind.AutoResponderRules ? ".json" : ".farx"))
                    throw new CaptureFileException(CaptureFileFailure.InvalidPath);
                using var directory = new WindowsExportFolder(Path.GetDirectoryName(path));
                var fileName = Path.GetFileName(path);
                await using var file = directory.OpenInput(fileName, out var identity);
                // The admitted kind's own bound applies before validation or hashing.
                DemandLimit(file, LimitOf(kind, maximumBytes));
                if (expectedRuleKind != null)
                {
                    ValidateRuleFile(file, kind, cancellationToken);
                    file.Position = 0;
                }
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken));
                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    Entry[] samePath = _inputs.Values.Where(entry =>
                        entry.Descriptor.Kind == kind &&
                        entry.Directory.Equals(directory.Path, StringComparison.OrdinalIgnoreCase) &&
                        entry.Descriptor.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase)).ToArray();
                    var existing = samePath.FirstOrDefault(entry =>
                        entry.DirectoryIdentity == directory.Identity && entry.FileIdentity == identity &&
                        entry.Descriptor.Length == file.Length && entry.Descriptor.Sha256 == hash);
                    Entry[] retiring = existing == null
                        ? samePath
                        : samePath.Where(entry => !ReferenceEquals(entry, existing)).ToArray();
                    if (retiring.Length > MaximumRetiredInputs - _retired.Count)
                        throw new CaptureFileException(CaptureFileFailure.Unavailable);
                    if (existing != null)
                    {
                        Retire(retiring);
                        return existing.Descriptor;
                    }
                    if (_inputs.Count - samePath.Length >= 64)
                        throw new CaptureFileException(CaptureFileFailure.Unavailable);
                    Retire(retiring);
                    Guid id;
                    do { id = Guid.NewGuid(); }
                    while (_inputs.ContainsKey(id) || _retired.Contains(id));
                    var descriptor = new InputFileDescriptor(id, kind,
                        fileName, file.Length, hash);
                    _inputs.Add(descriptor.Id, new(descriptor, directory.Path, directory.Identity, identity));
                    return descriptor;
                }
            }, cancellationToken);

        public IReadOnlyList<InputFileDescriptor> GetInputs()
        {
            lock (_gate)
            { return _inputs.Values.Select(entry => entry.Descriptor).ToArray(); }
        }

        public string GetOriginalPath(Guid inputId)
        {
            lock (_gate)
            {
                var entry = _inputs.GetValueOrDefault(inputId) ?? throw new CaptureFileException(
                    _retired.Contains(inputId) ? CaptureFileFailure.InputChanged : CaptureFileFailure.Unavailable);
                return Path.Combine(entry.Directory, entry.Descriptor.FileName);
            }
        }

        public Task ValidateAsync(Guid inputId, long maximumBytes, CancellationToken cancellationToken = default) =>
            WithFileAsync(inputId, maximumBytes, (_, _, _) => Task.FromResult(true), cancellationToken);

        public Task<ScriptFileInput> ReadScriptAsync(
            Guid inputId, long maximumBytes, CancellationToken cancellationToken = default) =>
            WithFileAsync(inputId, maximumBytes, async (descriptor, file, _) =>
            {
                if (descriptor.Kind != CaptureInputKind.ScriptSource)
                    throw new CaptureFileException(CaptureFileFailure.InvalidPath);
                var source = await ScriptFiles.ReadAsync(file, maximumBytes, cancellationToken);
                return new ScriptFileInput(descriptor, source);
            }, cancellationToken);

        public Task<InputFileDescriptor> CopyCaptureAsync(
            Guid inputId, Stream destination, long maximumBytes, CancellationToken cancellationToken = default) =>
            CopyAsync(inputId, CaptureInputKind.CaptureDatabase, destination, maximumBytes, cancellationToken);

        public Task<InputFileDescriptor> CopySazAsync(
            Guid inputId, Stream destination, long maximumBytes, CancellationToken cancellationToken = default) =>
            CopyAsync(inputId, CaptureInputKind.FiddlerSaz, destination, maximumBytes, cancellationToken);

        public Task<InputFileDescriptor> CopyHarAsync(
            Guid inputId, Stream destination, long maximumBytes, CancellationToken cancellationToken = default) =>
            CopyAsync(inputId, CaptureInputKind.Har, destination, maximumBytes, cancellationToken);

        public Task<InputFileDescriptor> CopyEtlAsync(
            Guid inputId, Stream destination, long maximumBytes, CancellationToken cancellationToken = default) =>
            CopyAsync(inputId, CaptureInputKind.NetworkTraceEtl, destination, maximumBytes, cancellationToken);

        public Task<T> ReadReplaySummaryAsync<T>(
            Guid inputId, long maximumBytes, Func<InputFileDescriptor, Stream, CancellationToken, Task<T>> read,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(read);
            return WithFileAsync(inputId, maximumBytes, (descriptor, file, _) =>
                descriptor.Kind == CaptureInputKind.ReplaySummary
                    ? read(descriptor, file, cancellationToken)
                    : throw new CaptureFileException(CaptureFileFailure.InvalidPath), cancellationToken);
        }

        public Task<T> ReadAutoResponderRuleFileAsync<T>(
            Guid inputId, CaptureInputKind expectedKind, long maximumBytes,
            Func<InputFileDescriptor, Stream, CancellationToken, Task<T>> read,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(read);
            if (expectedKind is not (CaptureInputKind.AutoResponderRules or CaptureInputKind.AutoResponderFarx))
                throw new ArgumentOutOfRangeException(nameof(expectedKind));
            return WithFileAsync(inputId, maximumBytes, (descriptor, file, _) =>
                descriptor.Kind == expectedKind
                    ? read(descriptor, file, cancellationToken)
                    : throw new CaptureFileException(CaptureFileFailure.InvalidPath), cancellationToken);
        }

        private Task<InputFileDescriptor> CopyAsync(
            Guid inputId, CaptureInputKind kind, Stream destination, long maximumBytes, CancellationToken cancellationToken) =>
            WithFileAsync(inputId, maximumBytes, async (descriptor, file, path) =>
            {
                if (descriptor.Kind != kind)
                    throw new CaptureFileException(CaptureFileFailure.InvalidPath);
                if (kind == CaptureInputKind.CaptureDatabase)
                    await DataAbstractionLayer.DataAbstractionLayer.CopyCaptureInputAsync(path, file, destination, cancellationToken);
                else
                    await file.CopyToAsync(destination, cancellationToken);
                return descriptor;
            }, cancellationToken);

        private Task<T> WithFileAsync<T>(
            Guid inputId, long maximumBytes, Func<InputFileDescriptor, FileStream, string, Task<T>> action,
            CancellationToken cancellationToken) =>
            Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
                Entry entry;
                lock (_gate)
                {
                    entry = _inputs.GetValueOrDefault(inputId) ?? throw new CaptureFileException(
                        _retired.Contains(inputId) ? CaptureFileFailure.InputChanged : CaptureFileFailure.Unavailable);
                }
                using var directory = new WindowsExportFolder(entry.Directory);
                if (directory.Identity != entry.DirectoryIdentity)
                    throw new CaptureFileException(CaptureFileFailure.InputChanged);
                await using var file = directory.OpenInput(entry.Descriptor.FileName, out var identity);
                if (identity != entry.FileIdentity || file.Length != entry.Descriptor.Length)
                    throw new CaptureFileException(CaptureFileFailure.InputChanged);
                DemandLimit(file, LimitOf(entry.Descriptor.Kind, maximumBytes));
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken));
                if (hash != entry.Descriptor.Sha256)
                    throw new CaptureFileException(CaptureFileFailure.InputChanged);
                cancellationToken.ThrowIfCancellationRequested();
                file.Position = 0;
                return await action(entry.Descriptor, file, Path.Combine(entry.Directory, entry.Descriptor.FileName));
            }, cancellationToken);

        private static void DemandLimit(FileStream file, long maximumBytes)
        {
            if (file.Length > maximumBytes)
                throw new QueryException(QueryError.ResultLimit, "The input exceeds the approved data limit.");
        }

        private static long LimitOf(CaptureInputKind kind, long maximumBytes) => kind switch
        {
            CaptureInputKind.ReplaySummary =>
                Math.Min(maximumBytes, Operations.Replay.ReplaySummaryReader.MaximumInputBytes),
            CaptureInputKind.AutoResponderRules or CaptureInputKind.AutoResponderFarx =>
                Math.Min(maximumBytes, Operations.AutoResponder.AutoResponderRuleFileReader.MaximumFileBytes),
            _ => maximumBytes,
        };

        private static void ValidateRuleFile(
            Stream file, CaptureInputKind kind, CancellationToken cancellationToken)
        {
            try
            {
                if (kind == CaptureInputKind.AutoResponderRules)
                {
                    var result = AutoResponderRuleFileReader.Read(file, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!result.Succeeded)
                        throw new CaptureFileException(CaptureFileFailure.InvalidPath);
                }
                else
                {
                    _ = AutoResponderFarxOperation.Import(file, cancellationToken);
                }
            }
            catch (CaptureFileException)
            {
                throw;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception) when (exception is ArgumentException or FormatException or
                InvalidDataException or NotSupportedException or System.Xml.XmlException)
            {
                throw new CaptureFileException(CaptureFileFailure.InvalidPath);
            }
        }

        private void Retire(IEnumerable<Entry> entries)
        {
            foreach (Entry stale in entries)
            {
                _inputs.Remove(stale.Descriptor.Id);
                _retired.Add(stale.Descriptor.Id);
            }
        }

        private sealed record Entry(
            InputFileDescriptor Descriptor, string Directory,
            WindowsExportFolder.FileIdentity DirectoryIdentity, WindowsExportFolder.FileIdentity FileIdentity);
    }
}
