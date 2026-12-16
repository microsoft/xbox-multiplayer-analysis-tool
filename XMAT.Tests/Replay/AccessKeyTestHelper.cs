// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;
using System.Windows.Controls;

namespace XMAT.Tests.Replay
{
    internal static class AccessKeyTestHelper
    {
        internal static IReadOnlyList<char> Keys(
            DependencyObject root,
            bool visibleOnly)
        {
            ArgumentNullException.ThrowIfNull(root);
            var keys = new List<char>();
            Collect(root, visibleOnly, keys);
            return keys;
        }

        private static void Collect(
            DependencyObject element,
            bool visibleOnly,
            List<char> keys)
        {
            if (visibleOnly &&
                element is UIElement { Visibility: not Visibility.Visible })
            {
                return;
            }

            string text = element switch
            {
                HeaderedContentControl header => TextOf(header.Header),
                HeaderedItemsControl header => TextOf(header.Header),
                ContentControl content => TextOf(content.Content),
                AccessText access when LogicalTreeHelper.GetParent(access) is not ContentControl =>
                    access.Text,
                _ => null,
            };
            if (Key(text) is char key)
            {
                keys.Add(char.ToUpperInvariant(key));
            }

            foreach (object child in LogicalTreeHelper.GetChildren(element))
            {
                if (child is DependencyObject dependency)
                {
                    Collect(dependency, visibleOnly, keys);
                }
            }
        }

        private static string TextOf(object value) => value switch
        {
            string text => text,
            AccessText access => access.Text,
            _ => null,
        };

        private static char? Key(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }
            for (int index = 0; index + 1 < text.Length; index++)
            {
                if (text[index] != '_')
                {
                    continue;
                }
                if (text[index + 1] == '_')
                {
                    index++;
                    continue;
                }
                return text[index + 1];
            }
            return null;
        }
    }

    [Collection(CaptureUiApplicationCollection.Name)]
    public sealed class AccessKeyTestHelperTests
    {
        private readonly CaptureUiApplicationFixture _application;

        public AccessKeyTestHelperTests(CaptureUiApplicationFixture application) =>
            _application = application;

        [Fact]
        public void Keys_HandlesStringsAccessTextAndDoubledUnderscoresOnce()
        {
            _application.Run(_ =>
            {
                var access = new AccessText { Text = "_Beta" };
                var root = new StackPanel
                {
                    Children =
                    {
                        new Button { Content = "Literal __ underscore and _Alpha" },
                        new CheckBox { Content = access },
                    },
                };

                Assert.Equal(new[] { 'A', 'B' }, AccessKeyTestHelper.Keys(root, visibleOnly: false));
            });
        }
    }
}
