// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using XMAT.DataAbstractionLayer;

namespace XMAT
{
    // Screen readers hear the status meaning and any intervention label.
    public sealed class StatusText : Control
    {
        public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(
            nameof(Status), typeof(string), typeof(StatusText),
            new PropertyMetadata(null, (text, e) => ((StatusText)text).UpdateMeaning()));

        public static readonly DependencyProperty IsStreamingProperty = DependencyProperty.Register(
            nameof(IsStreaming), typeof(bool), typeof(StatusText),
            new PropertyMetadata(false, (text, e) => ((StatusText)text).UpdateMeaning()));

        public static readonly DependencyProperty InterventionProperty = DependencyProperty.Register(
            nameof(Intervention), typeof(string), typeof(StatusText),
            new PropertyMetadata(null, (text, e) => ((StatusText)text).UpdateIntervention()));

        private static readonly DependencyPropertyKey MeaningPropertyKey = DependencyProperty.RegisterReadOnly(
            nameof(Meaning), typeof(StatusMeaning), typeof(StatusText), new PropertyMetadata(StatusMeaning.Routine));

        public static readonly DependencyProperty MeaningProperty = MeaningPropertyKey.DependencyProperty;

        private static readonly DependencyPropertyKey InterventionLabelPropertyKey = DependencyProperty.RegisterReadOnly(
            nameof(InterventionLabel), typeof(string), typeof(StatusText), new PropertyMetadata(null));

        public static readonly DependencyProperty InterventionLabelProperty = InterventionLabelPropertyKey.DependencyProperty;

        private static readonly DependencyPropertyKey HasInterventionLabelPropertyKey = DependencyProperty.RegisterReadOnly(
            nameof(HasInterventionLabel), typeof(bool), typeof(StatusText), new PropertyMetadata(false));

        public static readonly DependencyProperty HasInterventionLabelProperty = HasInterventionLabelPropertyKey.DependencyProperty;

        private static readonly DependencyPropertyKey InterventionDescriptionPropertyKey = DependencyProperty.RegisterReadOnly(
            nameof(InterventionDescription), typeof(string), typeof(StatusText), new PropertyMetadata(null));

        public static readonly DependencyProperty InterventionDescriptionProperty =
            InterventionDescriptionPropertyKey.DependencyProperty;

        static StatusText()
        {
            // The default template matches a text column and creates a label only when shown.
            var code = new FrameworkElementFactory(typeof(TextBlock)) { Name = "Code" };
            code.SetValue(TextBlock.TextProperty, new TemplateBindingExtension(StatusProperty));
            code.SetValue(StyleProperty, DataGridTextColumn.DefaultElementStyle);
            code.SetValue(DockPanel.DockProperty, Dock.Left);
            var label = new FrameworkElementFactory(typeof(TextBlock));
            label.SetValue(TextBlock.TextProperty, new TemplateBindingExtension(ContentPresenter.ContentProperty));
            label.SetValue(StyleProperty, DataGridTextColumn.DefaultElementStyle);
            label.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            var labelTemplate = new DataTemplate { VisualTree = label };
            labelTemplate.Seal();
            var intervention = new FrameworkElementFactory(typeof(ContentPresenter)) { Name = "Intervention" };
            // At large text sizes even the ellipsis can exceed the space left after the code.
            intervention.SetValue(ClipToBoundsProperty, true);
            intervention.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(InterventionLabelProperty));
            intervention.SetValue(ContentPresenter.ContentTemplateProperty, labelTemplate);
            intervention.SetValue(VisibilityProperty, new TemplateBindingExtension(HasInterventionLabelProperty)
            {
                Converter = new BooleanToVisibilityConverter(),
            });
            var cell = new FrameworkElementFactory(typeof(DockPanel));
            cell.SetValue(ToolTipProperty, new TemplateBindingExtension(InterventionDescriptionProperty));
            cell.AppendChild(code);
            cell.AppendChild(intervention);
            var template = new ControlTemplate(typeof(StatusText)) { VisualTree = cell };
            template.Seal();
            TemplateProperty.OverrideMetadata(typeof(StatusText), new FrameworkPropertyMetadata(template));
            FocusableProperty.OverrideMetadata(typeof(StatusText), new FrameworkPropertyMetadata(false));
            IsTabStopProperty.OverrideMetadata(typeof(StatusText), new FrameworkPropertyMetadata(false));
        }

        // The status as the capture records it, such as "429", or empty for a request without one.
        public string Status
        {
            get => (string)GetValue(StatusProperty);
            set => SetValue(StatusProperty, value);
        }

        // Whether the response is still arriving, as a streamed response is until it ends. That's work under way
        // (StatusMeaning.Working), whatever its code.
        public bool IsStreaming
        {
            get => (bool)GetValue(IsStreamingProperty);
            set => SetValue(IsStreamingProperty, value);
        }

        public StatusMeaning Meaning
        {
            get => (StatusMeaning)GetValue(MeaningProperty);
            private set => SetValue(MeaningPropertyKey, value);
        }

        // Undefined kind names become Unknown.
        public string Intervention
        {
            get => (string)GetValue(InterventionProperty);
            set => SetValue(InterventionProperty, value);
        }

        // None and Unknown have no visible label.
        public string InterventionLabel
        {
            get => (string)GetValue(InterventionLabelProperty);
            private set => SetValue(InterventionLabelPropertyKey, value);
        }

        public bool HasInterventionLabel
        {
            get => (bool)GetValue(HasInterventionLabelProperty);
            private set => SetValue(HasInterventionLabelPropertyKey, value);
        }

        // Unknown remains available in tooltip/help text; None has none.
        public string InterventionDescription
        {
            get => (string)GetValue(InterventionDescriptionProperty);
            private set => SetValue(InterventionDescriptionPropertyKey, value);
        }

        public static string StreamingText => Localization.GetLocalizedString("STATUS_TEXT_STREAMING");

        // Accessible text includes semantic status meaning before the intervention.
        internal string SpokenText
        {
            get
            {
                string status = IsStreaming
                    ? Localization.GetLocalizedString("STATUS_TEXT_STREAMING_SPOKEN", Status)
                    : Meaning switch
                    {
                        StatusMeaning.Problem => Localization.GetLocalizedString("STATUS_TEXT_PROBLEM", Status),
                        StatusMeaning.Attention => Localization.GetLocalizedString("STATUS_TEXT_ATTENTION", Status),
                        _ => Status ?? string.Empty,
                    };
                if (InterventionLabel == null)
                {
                    return status;
                }

                string intervention = Localization.GetLocalizedString("STATUS_TEXT_INTERVENTION", InterventionLabel);
                return status.Length == 0
                    ? intervention
                    : Localization.GetLocalizedString("STATUS_TEXT_WITH_INTERVENTION", status, intervention);
            }
        }

        private void UpdateMeaning() => Meaning = IsStreaming
            ? StatusMeanings.Of(ResponseProgress.Streaming)
            : StatusMeanings.OfHttpStatus(Status);

        private void UpdateIntervention()
        {
            ResponseInterventionKind? kind = InterventionText.KindOf(Intervention);
            InterventionLabel = kind is ResponseInterventionKind labeled ? InterventionText.Label(labeled) : null;
            HasInterventionLabel = InterventionLabel != null;
            InterventionDescription = kind is ResponseInterventionKind described
                ? InterventionText.Description(described)
                : null;
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new StatusTextAutomationPeer(this);

        private sealed class StatusTextAutomationPeer(StatusText owner) : FrameworkElementAutomationPeer(owner)
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

            protected override string GetClassNameCore() => nameof(StatusText);

            protected override string GetNameCore() => ((StatusText)Owner).SpokenText;

            protected override string GetHelpTextCore()
            {
                string help = base.GetHelpTextCore();
                return string.IsNullOrEmpty(help) ? ((StatusText)Owner).InterventionDescription ?? string.Empty : help;
            }

            // The name says it all: the code and the icon inside aren't read again.
            protected override List<AutomationPeer> GetChildrenCore() => null;
        }
    }

    // Fixed intervention text; invalid names become Unknown and null remains unavailable.
    internal static class InterventionText
    {
        internal static ResponseInterventionKind? KindOf(string name)
        {
            if (name == null)
            {
                return null;
            }

            foreach (ResponseInterventionKind kind in Enum.GetValues<ResponseInterventionKind>())
            {
                if (string.Equals(name, kind.ToString(), StringComparison.Ordinal))
                {
                    return kind;
                }
            }

            return ResponseInterventionKind.Unknown;
        }

        internal static string Label(ResponseInterventionKind kind) =>
            kind is ResponseInterventionKind.None or ResponseInterventionKind.Unknown ? null : Name(kind);

        internal static string Name(ResponseInterventionKind kind) => Localization.GetLocalizedString(kind switch
        {
            ResponseInterventionKind.None => "STATUS_INTERVENTION_NONE",
            ResponseInterventionKind.AutoResponder => "STATUS_INTERVENTION_AUTO_RESPONDER",
            ResponseInterventionKind.ProxyGenerated => "STATUS_INTERVENTION_PROXY_GENERATED",
            ResponseInterventionKind.AutoResponderMiss => "STATUS_INTERVENTION_AUTO_RESPONDER_MISS",
            ResponseInterventionKind.AutoResponderDrop => "STATUS_INTERVENTION_AUTO_RESPONDER_DROP",
            ResponseInterventionKind.AutoResponderReset => "STATUS_INTERVENTION_AUTO_RESPONDER_RESET",
            ResponseInterventionKind.BreakpointAborted => "STATUS_INTERVENTION_BREAKPOINT_ABORTED",
            ResponseInterventionKind.BreakpointExpired => "STATUS_INTERVENTION_BREAKPOINT_EXPIRED",
            ResponseInterventionKind.BreakpointLimit => "STATUS_INTERVENTION_BREAKPOINT_LIMIT",
            ResponseInterventionKind.BreakpointRevoked => "STATUS_INTERVENTION_BREAKPOINT_REVOKED",
            ResponseInterventionKind.ManagedReplayRefused => "STATUS_INTERVENTION_MANAGED_REPLAY_REFUSED",
            ResponseInterventionKind.BreakpointEdited => "STATUS_INTERVENTION_BREAKPOINT_EDITED",
            _ => "STATUS_INTERVENTION_UNKNOWN",
        });

        internal static string Description(ResponseInterventionKind kind) => kind == ResponseInterventionKind.None
            ? null
            : Localization.GetLocalizedString(kind switch
            {
                ResponseInterventionKind.AutoResponder => "STATUS_INTERVENTION_AUTO_RESPONDER_DESCRIPTION",
                ResponseInterventionKind.ProxyGenerated => "STATUS_INTERVENTION_PROXY_GENERATED_DESCRIPTION",
                ResponseInterventionKind.AutoResponderMiss => "STATUS_INTERVENTION_AUTO_RESPONDER_MISS_DESCRIPTION",
                ResponseInterventionKind.AutoResponderDrop => "STATUS_INTERVENTION_AUTO_RESPONDER_DROP_DESCRIPTION",
                ResponseInterventionKind.AutoResponderReset => "STATUS_INTERVENTION_AUTO_RESPONDER_RESET_DESCRIPTION",
                ResponseInterventionKind.BreakpointAborted => "STATUS_INTERVENTION_BREAKPOINT_ABORTED_DESCRIPTION",
                ResponseInterventionKind.BreakpointExpired => "STATUS_INTERVENTION_BREAKPOINT_EXPIRED_DESCRIPTION",
                ResponseInterventionKind.BreakpointLimit => "STATUS_INTERVENTION_BREAKPOINT_LIMIT_DESCRIPTION",
                ResponseInterventionKind.BreakpointRevoked => "STATUS_INTERVENTION_BREAKPOINT_REVOKED_DESCRIPTION",
                ResponseInterventionKind.ManagedReplayRefused => "STATUS_INTERVENTION_MANAGED_REPLAY_REFUSED_DESCRIPTION",
                ResponseInterventionKind.BreakpointEdited => "STATUS_INTERVENTION_BREAKPOINT_EDITED_DESCRIPTION",
                _ => "STATUS_INTERVENTION_UNKNOWN_DESCRIPTION",
            });
    }

    public enum InterventionTextPart
    {
        Label,
        LabelVisibility,
        Description,
    }

    public sealed class InterventionTextConverter : IValueConverter
    {
        public InterventionTextPart Part { get; set; }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            ResponseInterventionKind? kind = InterventionText.KindOf(value as string);
            string label = kind is ResponseInterventionKind labeled ? InterventionText.Label(labeled) : null;
            return Part switch
            {
                InterventionTextPart.Label => label,
                InterventionTextPart.LabelVisibility => label == null ? Visibility.Collapsed : Visibility.Visible,
                _ => kind is ResponseInterventionKind described ? InterventionText.Description(described) : null,
            };
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    // An HTTP status's meaning (StatusMeanings), for what a status sets beyond its cell, such as its table row's wash
    // (STATUS-2).
    public sealed class HttpStatusMeaningConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            StatusMeanings.OfHttpStatus(value as string);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
