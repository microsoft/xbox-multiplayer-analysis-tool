// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.ComponentModel;

namespace XMAT
{
    // Whether the code editors, the script editor and the SQL query editor, edit with Vim-style keys. It is set from the
    // saved preference at startup and again when the preference is saved, and raises PropertyChanged, so XAML binds the
    // editors to VimSettings.Current.IsEnabled and each one follows without being told.
    public sealed class VimSettings : INotifyPropertyChanged
    {
        private bool _isEnabled;

        private VimSettings()
        {
        }

        public static VimSettings Current { get; } = new();

        public event PropertyChangedEventHandler PropertyChanged;

        public bool IsEnabled
        {
            get => _isEnabled;
            internal set
            {
                if (_isEnabled != value)
                {
                    _isEnabled = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
                }
            }
        }
    }
}
