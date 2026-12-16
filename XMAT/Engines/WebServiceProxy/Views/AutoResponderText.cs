// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Windows.Data;
using XMAT.WebServiceCapture.Models;

namespace XMAT.WebServiceCapture
{
    // Words untrusted rule data as visible text or an accessible name.
    internal sealed class AutoResponderRuleDescriptionConverter : IValueConverter
    {
        private const int MaximumPatternShown = 1024;
        private const int MaximumMethodShown = 64;

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is not AutoResponderRule rule
                ? string.Empty
                : parameter as string == "Name" ? AccessibleName(rule) : Describe(rule);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();

        internal static string Describe(AutoResponderRule rule)
        {
            ArgumentNullException.ThrowIfNull(rule);
            string requests = Requests(rule);
            bool delayed = rule.DelayMilliseconds > 0;
            return rule.Action switch
            {
                AutoResponderAction.Drop => delayed
                    ? Text("AUTORESPONDER_RULE_DROP_DELAYED", rule.DelayMilliseconds, requests)
                    : Text("AUTORESPONDER_RULE_DROP", requests),
                AutoResponderAction.Reset => delayed
                    ? Text("AUTORESPONDER_RULE_RESET_DELAYED", rule.DelayMilliseconds, requests)
                    : Text("AUTORESPONDER_RULE_RESET", requests),
                _ => delayed
                    ? Text("AUTORESPONDER_RULE_RESPOND_DELAYED", rule.Status, rule.DelayMilliseconds, requests)
                    : Text("AUTORESPONDER_RULE_RESPOND", rule.Status, requests),
            };
        }

        internal static string AccessibleName(AutoResponderRule rule) =>
            Text(rule.Enabled ? "AUTORESPONDER_RULE_NAME_ON" : "AUTORESPONDER_RULE_NAME_OFF", Describe(rule));

        private static string Requests(AutoResponderRule rule)
        {
            string pattern = UntrustedText.Show(rule.Pattern, MaximumPatternShown);
            string urls = rule.MatchMode switch
            {
                AutoResponderMatchMode.Exact => Text("AUTORESPONDER_RULE_URL_EXACT", pattern),
                AutoResponderMatchMode.Contains when
                    rule.MatchComparison == AutoResponderMatchComparison.OrdinalIgnoreCase =>
                    Text("AUTORESPONDER_RULE_URL_CONTAINS_IGNORE_CASE", pattern),
                AutoResponderMatchMode.Contains => Text("AUTORESPONDER_RULE_URL_CONTAINS", pattern),
                AutoResponderMatchMode.Not when
                    rule.MatchComparison == AutoResponderMatchComparison.OrdinalIgnoreCase =>
                    Text("AUTORESPONDER_RULE_URL_NOT_IGNORE_CASE", pattern),
                AutoResponderMatchMode.Not => Text("AUTORESPONDER_RULE_URL_NOT", pattern),
                AutoResponderMatchMode.Regex => Text("AUTORESPONDER_RULE_URL_REGEX", pattern),
                _ => pattern,
            };
            return rule.Method == "*"
                ? urls
                : Text("AUTORESPONDER_RULE_METHOD", UntrustedText.Show(rule.Method, MaximumMethodShown), urls);
        }

        private static string Text(string key, params object[] args) => Localization.GetLocalizedString(key, args);
    }

    // Tab suffix reports only policy currently in effect.
    internal sealed class AutoResponderTabHeaderConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            (values is { Length: > 0 } && values[0] is string name ? name : string.Empty) +
            Badge(
                values is { Length: > 1 } && values[1] is true,
                values is { Length: > 2 } && values[2] is int count ? count : 0,
                values is { Length: > 3 } && values[3] is true);

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();

        internal static string Badge(bool enabled, int activeRules, bool localNotFound) =>
            !enabled ? string.Empty
            : activeRules > 0 && localNotFound ? Localization.GetLocalizedString("AUTORESPONDER_TAB_ACTIVE_404", activeRules)
            : activeRules > 0 ? Localization.GetLocalizedString("AUTORESPONDER_TAB_ACTIVE", activeRules)
            : localNotFound ? Localization.GetLocalizedString("AUTORESPONDER_TAB_404")
            : string.Empty;
    }
}
