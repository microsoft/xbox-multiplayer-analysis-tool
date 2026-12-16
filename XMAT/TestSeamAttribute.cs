// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;

namespace XMAT
{
    // A hook that tests set. Only its declaring type may use it (TestSeamTests).
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
    internal sealed class TestSeamAttribute : Attribute
    {
    }
}
