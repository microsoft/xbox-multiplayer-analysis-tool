// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

namespace XMAT
{
    // The editing modes of the Vim keys in the code editors.
    internal enum VimMode
    {
        Normal,
        Insert,
        Visual,
        VisualLine,
    }

    // Keys the engine acts on that do not arrive as typed text. Everything else a person types reaches the engine as text,
    // so the engine reads command letters from the characters and works on any keyboard layout.
    internal enum VimKey
    {
        Escape,
        Enter,
        Backspace,
        Delete,
        Tab,
        Redo,
    }
}
