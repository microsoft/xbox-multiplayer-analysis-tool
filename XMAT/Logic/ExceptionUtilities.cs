// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;

namespace XMAT
{
    internal static class ExceptionUtilities
    {
        internal static bool IsFatal(Exception exception)
            => IsFatal(exception, badImageFormatIsFatal: true);

        // A wrong-architecture optional native SDK must not crash application startup.
        internal static bool IsFatalExceptBadImageFormat(Exception exception)
            => IsFatal(exception, badImageFormatIsFatal: false);

        private static bool IsFatal(Exception exception, bool badImageFormatIsFatal)
        {
            if (exception is OutOfMemoryException and not InsufficientMemoryException or
                StackOverflowException or
                AccessViolationException or
                AppDomainUnloadedException or
                CannotUnloadAppDomainException or
                InvalidProgramException)
            {
                return true;
            }
            if (badImageFormatIsFatal && exception is BadImageFormatException)
            {
                return true;
            }

            if (exception is AggregateException aggregateException)
            {
                return aggregateException.InnerExceptions.Any(
                    inner => IsFatal(inner, badImageFormatIsFatal));
            }

            return exception.InnerException != null &&
                IsFatal(exception.InnerException, badImageFormatIsFatal);
        }
    }
}
