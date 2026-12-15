// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace XMAT
{
    // Screen readers announce capture start; the dot pulses only when animations are enabled.
    public sealed class RecordingIndicator : Control
    {
        public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
            nameof(IsActive), typeof(bool), typeof(RecordingIndicator),
            new PropertyMetadata(false, (indicator, _) => ((RecordingIndicator)indicator).UpdatePulse()));

        private static readonly DependencyPropertyKey IsPulsingPropertyKey = DependencyProperty.RegisterReadOnly(
            nameof(IsPulsing), typeof(bool), typeof(RecordingIndicator), new PropertyMetadata(false));

        public static readonly DependencyProperty IsPulsingProperty = IsPulsingPropertyKey.DependencyProperty;

        public RecordingIndicator() =>
            // A weak handler, so the shared settings don't keep indicators alive.
            PropertyChangedEventManager.AddHandler(
                MotionSettings.Current, MotionSettings_PropertyChanged, nameof(MotionSettings.AnimationsEnabled));

        public static string CapturingText => Localization.GetLocalizedString("CAPTURE_CAPTURING");

        public bool IsActive
        {
            get => (bool)GetValue(IsActiveProperty);
            set => SetValue(IsActiveProperty, value);
        }

        public bool IsPulsing => (bool)GetValue(IsPulsingProperty);

        private void MotionSettings_PropertyChanged(object sender, PropertyChangedEventArgs e) => UpdatePulse();

        private void UpdatePulse() =>
            SetValue(IsPulsingPropertyKey, IsActive && MotionSettings.Current.AnimationsEnabled);
    }
}
