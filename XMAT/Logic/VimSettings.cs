// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.ComponentModel;

namespace XMAT
{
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
