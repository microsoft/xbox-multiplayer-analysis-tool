// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using System.Threading;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Operations.AutoResponder
{
    internal static class AutoResponderRuleFileReader
    {
        private sealed class InvalidRuleInputException : Exception
        {
            internal InvalidRuleInputException(string message, Exception innerException = null)
                : base(message, innerException)
            {
            }
        }

        internal const int MaximumFileBytes = 4 * 1024 * 1024;
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        internal static OperationResult<AutoResponderRuleSet> Read(
            string path,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return Failure(
                    OperationOutcome.InvalidInput,
                    "autoresponder.options.invalid",
                    "AutoResponder options are invalid.");
            }

            string json;
            try
            {
                json = AutoResponderLocalInput.Read(path, stream => ReadBoundedText(stream, cancellationToken), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return Failure(
                    OperationOutcome.Cancelled,
                    "autoresponder.cancelled",
                    "AutoResponder validation was cancelled.");
            }
            catch (InvalidRuleInputException)
            {
                return InvalidFile();
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                return Failure(
                    OperationOutcome.InvalidInput,
                    "autoresponder.rules.unreadable",
                    "The AutoResponder rule file could not be read.");
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rules = new AutoResponderRules();
                AutoResponderRuleSet staged = rules.StageImport(json);
                cancellationToken.ThrowIfCancellationRequested();
                return OperationResult<AutoResponderRuleSet>.Success(staged);
            }
            catch (OperationCanceledException)
            {
                return Failure(
                    OperationOutcome.Cancelled,
                    "autoresponder.cancelled",
                    "AutoResponder validation was cancelled.");
            }
            catch (ArgumentException)
            {
                return InvalidFile();
            }
        }

        internal static OperationResult<AutoResponderRuleSet> Read(
            Stream stream, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(stream);
            try
            {
                string json = ReadBoundedText(stream, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var rules = new AutoResponderRules();
                return OperationResult<AutoResponderRuleSet>.Success(rules.StageImport(json));
            }
            catch (OperationCanceledException)
            {
                return Failure(
                    OperationOutcome.Cancelled,
                    "autoresponder.cancelled",
                    "AutoResponder validation was cancelled.");
            }
            catch (Exception exception) when (exception is InvalidRuleInputException or ArgumentException)
            {
                return InvalidFile();
            }
        }

        private static string ReadBoundedText(Stream stream, CancellationToken cancellationToken)
        {
            if (stream.CanSeek && stream.Length > MaximumFileBytes)
            {
                throw new InvalidRuleInputException("The rule file exceeds its size limit.");
            }

            using var buffer = new MemoryStream(stream.CanSeek ? checked((int)stream.Length) : 0);
            byte[] chunk = new byte[8192];
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (buffer.Length + read > MaximumFileBytes)
                {
                    throw new InvalidRuleInputException("The rule file exceeds its size limit.");
                }

                buffer.Write(chunk, 0, read);
            }

            string text;
            try
            {
                text = StrictUtf8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidRuleInputException("The rule file is not valid UTF-8.", ex);
            }

            return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
        }

        private static bool IsReadFailure(Exception exception) =>
            exception is IOException or UnauthorizedAccessException or ArgumentException or
                NotSupportedException or System.Security.SecurityException;

        private static OperationResult<AutoResponderRuleSet> InvalidFile() =>
            Failure(
                OperationOutcome.InvalidInput,
                "autoresponder.rules.invalid",
                "The AutoResponder rule file is invalid or exceeds its size limit.");

        private static OperationResult<AutoResponderRuleSet> Failure(
            OperationOutcome outcome,
            string code,
            string message) =>
            OperationResult<AutoResponderRuleSet>.Failure(
                outcome,
                new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, message));
    }
}
