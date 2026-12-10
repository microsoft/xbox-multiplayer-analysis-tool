// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Rendering;
using XMAT.Operations;
using XMAT.Operations.Inspection;
using XMAT.WebServiceCapture;

namespace XMAT.Tests
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public class RequestResponseJsonViewTests(CaptureUiApplicationFixture application)
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task JsonBodies_HighlightAndFoldWithoutChangingTheBody(bool request) => application.RunAsync(async () =>
        {
            const string body = """
                {"items":[{"name":"a\"} [\\","ok":true,"value":null,"count":42}],"empty":[]}
                """;
            var view = View(body);
            view.IsRequestBody = request;
            byte[] original = view.BodyBytes.ToArray();
            Window host = await ShowAsync(view);
            try
            {
                TextEditor editor = Editor(view);
                await WaitUntilAsync(() => editor.Text.Length > 0);
                Assert.True(editor.IsReadOnly);
                Assert.NotNull(editor.SyntaxHighlighting);
                Assert.Single(Find<TreeView>(view, "JsonTree").Items);
                FoldingManager folding = Foldings(editor);
                Assert.Equal(new[] { '{', '[', '{' },
                    folding.AllFoldings.Select(section => editor.Text[section.StartOffset - 1]));
                Assert.All(folding.AllFoldings, section =>
                {
                    Assert.False(section.IsFolded);
                    Assert.Contains(editor.Text[section.EndOffset], new[] { '}', ']' });
                });
                Assert.True(Find<FrameworkElement>(view, "JsonFoldingTools").IsVisible);

                string text = editor.Text;
                Click(view, "CollapseJsonButton");
                Assert.All(folding.AllFoldings, section => Assert.True(section.IsFolded));
                editor.SelectAll();
                Assert.Equal(text, editor.SelectedText);
                Click(view, "ExpandJsonButton");
                Assert.All(folding.AllFoldings, section => Assert.False(section.IsFolded));
                Assert.Equal(text, editor.Text);
                Assert.Equal(original, view.BodyBytes);
                Assert.False(editor.Document.UndoStack.CanUndo);
            }
            finally
            {
                host.Close();
            }
        });

        [Theory]
        [InlineData("{\n  \"text\": \"\\\" } [ \\\\\",\n  \"items\": [\n    1\n  ]\n}",
            new[] { "\n  \"text\": \"\\\" } [ \\\\\",\n  \"items\": [\n    1\n  ]\n", "\n    1\n  " })]
        [InlineData("{\r\n  \"one\": 1\r\n}\r\n[\r\n  2\r\n]",
            new[] { "\r\n  \"one\": 1\r\n", "\r\n  2\r\n" })]
        [InlineData("{\n  \"done\": [\n    1\n  ],\n  \"unfinished\": [\n", new[] { "\n    1\n  " })]
        [InlineData("{\"empty\": [], \"object\": {}}", new string[0])]
        public Task Folding_UsesOnlyCompleteMultilineContainers(string text, string[] foldedText) =>
            application.RunAsync(async () =>
            {
                var view = View("{}");
                view.PreviewRunner = (_, _) => Task.FromResult(OperationResult<BodyPreview>.Success(
                    Preview(text, BodyPreviewTextKind.Json, BodyPreviewState.Truncated, BodyPreviewNotice.TextLimit)));
                Window host = await ShowAsync(view);
                try
                {
                    TextEditor editor = Editor(view);
                    Assert.Equal(foldedText, Foldings(editor).AllFoldings
                        .Select(section => editor.Document.GetText(section.StartOffset, section.Length)));
                    Assert.Equal(Visibility.Visible, Find<TextBlock>(view, "BodyMessage").Visibility);
                    Assert.Equal(text, editor.Text);
                    Assert.Equal(foldedText.Length > 0, Find<FrameworkElement>(view, "JsonFoldingTools").IsVisible);
                }
                finally
                {
                    host.Close();
                }
            });

        [Theory]
        [InlineData("text/plain", "plain text\n{\n  not JSON\n}", false)]
        [InlineData("application/json", "{\n  \"bad\": ]\n}", false)]
        [InlineData("application/json", "{\n  \"partial\": [1", true)]
        [InlineData("application/json", "", false)]
        public Task ChangingTheBody_ClearsOldFoldsAndKeepsFallbackTextAndNotices(
            string contentType, string body, bool prefix) => application.RunAsync(async () =>
        {
            var view = View("{\"items\":[1,2]}");
            Window host = await ShowAsync(view);
            try
            {
                TextEditor editor = Editor(view);
                await WaitUntilAsync(() => editor.SyntaxHighlighting != null);
                Click(view, "CollapseJsonButton");
                Assert.Contains(Foldings(editor).AllFoldings, section => section.IsFolded);

                var completion = new TaskCompletionSource<OperationResult<BodyPreview>>();
                BodyPreviewRequest captured = null;
                view.PreviewRunner = (input, _) =>
                {
                    captured = input;
                    return completion.Task;
                };
                view.HeaderDictionary = new() { ["Content-Type"] = contentType };
                view.BodyBytes = Encoding.UTF8.GetBytes(body);
                Assert.Empty(Foldings(editor).AllFoldings);
                Assert.Null(editor.SyntaxHighlighting);
                Assert.Empty(editor.Text);
                Assert.False(Find<FrameworkElement>(view, "JsonFoldingTools").IsVisible);
                await SettleAsync();
                Assert.NotNull(captured);
                OperationResult<BodyPreview> preview = await new BodyPreviewOperation().ExecuteAsync(
                    captured with { StoredPrefix = prefix }, OperationContext.None, CancellationToken.None);
                completion.SetResult(preview);
                await SettleAsync();

                Assert.Equal(preview.Value.Text, editor.Text);
                Assert.Null(editor.SyntaxHighlighting);
                Assert.Empty(Foldings(editor).AllFoldings);
                Assert.Equal(
                    body.Length == 0 || contentType == "application/json",
                    Find<TextBlock>(view, "BodyMessage").Visibility == Visibility.Visible);

                view.PreviewRunner = (_, _) => Task.FromResult(OperationResult<BodyPreview>.Success(
                    Preview("{\n  \"new\": []\n}", BodyPreviewTextKind.Json)));
                view.BodyBytes = "{}"u8.ToArray();
                await SettleAsync();
                Assert.False(Assert.Single(Foldings(editor).AllFoldings).IsFolded);
            }
            finally
            {
                host.Close();
            }
        });

        [Fact]
        public Task ThemeChanges_RecolorJsonAndCollapsedMarkersWithoutChangingOtherEditors() =>
            application.RunAsync(async () =>
            {
                Brush globalFoldingBrush = FoldingElementGenerator.TextBrush;
                var first = View("{\"items\":[1]}");
                var second = View("{\"items\":[2]}");
                var layout = new Grid();
                layout.ColumnDefinitions.Add(new ColumnDefinition());
                layout.ColumnDefinitions.Add(new ColumnDefinition());
                Grid.SetColumn(second, 1);
                layout.Children.Add(first);
                layout.Children.Add(second);
                Window host = await ShowAsync(layout);
                try
                {
                    await WaitUntilAsync(() => Editor(first).SyntaxHighlighting != null &&
                        Editor(second).SyntaxHighlighting != null);
                    foreach (string themeName in new[] { "Light", "Dark", "HighContrast" })
                    {
                        ResourceDictionary theme = Theme(themeName);
                        first.Resources.MergedDictionaries.Clear();
                        first.Resources.MergedDictionaries.Add(theme);
                        second.Resources.MergedDictionaries.Clear();
                        second.Resources.MergedDictionaries.Add(Theme(themeName == "Light" ? "Dark" : "Light"));
                        Click(first, "CollapseJsonButton");
                        Click(second, "CollapseJsonButton");
                        await SettleAsync();

                        TextEditor editor = Editor(first);
                        foreach ((string category, string role) in new[]
                        {
                            ("FieldName", "CodeKeywordBrush"), ("Bool", "CodeKeywordBrush"),
                            ("Null", "CodeKeywordBrush"), ("String", "CodeStringBrush"), ("Number", "CodeNumberBrush"),
                        })
                        {
                            Assert.Equal(((SolidColorBrush)theme[role]).Color,
                                editor.SyntaxHighlighting.GetNamedColor(category).Foreground.GetColor(null));
                        }
                        var background = ((SolidColorBrush)editor.Background).Color;
                        Assert.All(editor.SyntaxHighlighting.NamedHighlightingColors.Where(color => color.Foreground != null),
                            color => Assert.True(Contrast(color.Foreground.GetColor(null).Value, background) >= 4.5,
                                $"{themeName} {color.Name} must have readable contrast."));
                        foreach (RequestResponseView view in new[] { first, second })
                        {
                            TextEditor bodyEditor = Editor(view);
                            TextView textView = bodyEditor.TextArea.TextView;
                            textView.EnsureVisualLines();
                            FormattedTextElement marker = Assert.Single(textView.VisualLines
                                .SelectMany(line => line.Elements).OfType<FormattedTextElement>());
                            Assert.Equal(((SolidColorBrush)bodyEditor.Foreground).Color,
                                ((SolidColorBrush)marker.TextRunProperties.ForegroundBrush).Color);
                            Assert.Equal(((SolidColorBrush)bodyEditor.Foreground).Color,
                                ((SolidColorBrush)FoldingMargin.GetFoldingMarkerBrush(bodyEditor)).Color);
                        }
                        Assert.Same(globalFoldingBrush, FoldingElementGenerator.TextBrush);
                    }
                }
                finally
                {
                    host.Close();
                }
            });

        [Fact]
        public void ReadOnlyBody_LeavesWithTab_AndDoesNotActivateLinks() => application.Run(window =>
        {
            var view = View("{}");
            view.Height = 200;
            view.PreviewRunner = (_, _) => Task.FromResult(OperationResult<BodyPreview>.Success(
                Preview("https://example.test\nuser@example.test", BodyPreviewTextKind.Text)));
            var next = new Button { Content = "Next control" };
            var panel = new StackPanel();
            panel.Children.Add(view);
            panel.Children.Add(next);
            window.Height = 300;
            WpfTestHost.Show(window, panel);

            TextEditor editor = Editor(view);
            Assert.False(editor.Options.EnableHyperlinks);
            Assert.False(editor.Options.EnableEmailHyperlinks);
            editor.Focus();
            WpfTestHost.Pump();
            Assert.True(editor.TextArea.IsKeyboardFocused);
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(editor), 0, Key.Tab)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
            };
            editor.TextArea.RaiseEvent(key);
            Assert.True(key.Handled);
            Assert.Same(next, Keyboard.FocusedElement);
        });

        [Fact]
        public Task ReloadingTheView_KeepsFoldsWithoutAddingAnotherManager() => application.RunAsync(async () =>
        {
            var view = View("{\"items\":[1]}");
            Window host = await ShowAsync(view);
            try
            {
                TextEditor editor = Editor(view);
                await WaitUntilAsync(() => editor.SyntaxHighlighting != null);
                FoldingManager manager = Foldings(editor);
                Click(view, "CollapseJsonButton");
                host.Content = null;
                await SettleAsync();
                host.Content = view;
                await SettleAsync();

                Assert.Same(manager, Foldings(editor));
                Assert.Equal(2, manager.AllFoldings.Count());
                Assert.All(manager.AllFoldings, section => Assert.True(section.IsFolded));
                Assert.Single(editor.TextArea.LeftMargins.OfType<FoldingMargin>());
                Click(view, "ExpandJsonButton");
                Assert.All(manager.AllFoldings, section => Assert.False(section.IsFolded));
            }
            finally
            {
                host.Close();
            }
        });

        [Fact]
        public Task Copy_OffersPlainTextOnly() => application.RunAsync(async () =>
        {
            var view = View("{\"items\":[{\"name\":\"game\",\"count\":2}]}");
            Window host = await ShowAsync(view);
            try
            {
                TextEditor editor = Editor(view);
                await WaitUntilAsync(() => editor.SyntaxHighlighting != null);
                PlainTextCopyAssert.OffersPlainTextOnly(editor.TextArea);
            }
            finally
            {
                host.Close();
            }
        });

        private static RequestResponseView View(string body)
        {
            var view = new RequestResponseView
            {
                HeaderDictionary = new() { ["Content-Type"] = "application/json" },
                BodyBytes = Encoding.UTF8.GetBytes(body),
            };
            Find<TabItem>(view, "BodyTab").IsSelected = true;
            return view;
        }

        private static async Task<Window> ShowAsync(FrameworkElement content)
        {
            var host = new Window
            {
                Width = 900,
                Height = 500,
                Left = -12000,
                Top = -12000,
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Content = content,
            };
            host.Show();
            await SettleAsync();
            return host;
        }

        private static async Task SettleAsync() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "The JSON preview did not finish in time.");
                await Task.Delay(10);
            }
        }

        private static BodyPreview Preview(string text, BodyPreviewTextKind kind,
            BodyPreviewState state = BodyPreviewState.Complete, params string[] notices) =>
            new(state, kind, text, Array.Empty<BodyPreviewNode>(), null, notices, text.Length, text.Length, text.Length, "utf-8");

        private static ResourceDictionary Theme(string name) => new()
        {
            Source = new Uri($"pack://application:,,,/XboxMultiplayerAnalysisTool;component/Themes/{name}Theme.xaml"),
        };

        private static double Contrast(Color first, Color second)
        {
            static double Luminance(Color color)
            {
                static double Linear(byte component)
                {
                    double value = component / 255.0;
                    return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
                }
                return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
            }
            double a = Luminance(first);
            double b = Luminance(second);
            return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
        }

        private static T Find<T>(FrameworkElement view, string name) where T : class =>
            Assert.IsAssignableFrom<T>(view.FindName(name));

        private static TextEditor Editor(RequestResponseView view) => Find<TextEditor>(view, "BodyEditor");

        private static FoldingManager Foldings(TextEditor editor) =>
            Assert.IsAssignableFrom<FoldingManager>(editor.TextArea.GetService(typeof(FoldingManager)));

        private static void Click(RequestResponseView view, string name) =>
            Find<Button>(view, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
