// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using XMAT.Scripting;

namespace XMAT.Tests
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public class ScriptEditorViewTests
    {
        private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        private readonly CaptureUiApplicationFixture _application;

        public ScriptEditorViewTests(CaptureUiApplicationFixture application)
        {
            _application = application;
            Localization.LoadLanguage("en-us");
        }

        // The event selector uses DisplayMemberPath, which WPF applies through ItemTemplateSelector, so the
        // app's ComboBox template must hand that selector to its selection box.
        [Fact]
        public void EventSelector_ShowsTheSelectedEventName()
        {
            _application.Run(window =>
            {
                window.Resources[typeof(ComboBox)] = AppComboBoxStyle();
                var scripts = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType));
                var view = new ScriptEditorView { ScriptCollection = scripts };
                WpfTestHost.Show(window, view);
                view.EventSelector.SelectedItem = scripts[WebServiceCaptureScriptableEventType.WebRequest];
                WpfTestHost.Pump();

                var selectionBox = (ContentPresenter)view.EventSelector.Template.FindName("ContentSite", view.EventSelector);
                Assert.Equal("Web Request", Descendants(selectionBox).OfType<TextBlock>().Single().Text);
            });
        }

        [Fact]
        public void SaveWritesTheSelectedSourceSnapshotWithoutCompilingOrChangingItsFilename()
        {
            _application.Run(window =>
            {
                using var directory = new CaptureFileExportTests.DirectoryFixture();
                var scripts = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType));
                var script = scripts[WebServiceCaptureScriptableEventType.WebRequest];
                const string source = "// \u03bb\U0001F600\r\nINVALID_UNCOMPILED_SOURCE(???);\n";
                script.Script = source;
                script.Filename = Path.Combine(directory.Path, "source.txt");
                var view = new ScriptEditorView { ScriptCollection = scripts };
                WpfTestHost.Show(window, view);
                view.EventSelector.SelectedItem = script;
                WpfTestHost.Pump();

                ScriptCommands.SaveScript.Execute(script, view);
                script.Script = "// newer unsaved edit";
                PumpUntil(() => File.Exists(script.Filename));

                Assert.Equal(Encoding.UTF8.GetBytes(source), File.ReadAllBytes(script.Filename));
                Assert.False(script.IsEnabled);
                Assert.False(script.IsCompiling);
                Assert.Equal("// newer unsaved edit", script.Script);
                Assert.Equal(Path.Combine(directory.Path, "source.txt"), script.Filename);
                Assert.Single(Directory.GetFiles(directory.Path));
            });
        }

        [Fact]
        public void BusyState_DisablesToggleAndPreventsDuplicateEnable()
        {
            _application.Run(window =>
            {
                var gate = new ViewCompileGate();
                var scripts = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType));
                var model = new ScriptModel(
                    WebServiceCaptureScriptableEventType.WebRequest,
                    new ScriptHost(gate.WaitAsync))
                {
                    Script = "// slow\nParams.Continue = true;"
                };
                scripts[WebServiceCaptureScriptableEventType.WebRequest] = model;
                var view = new ScriptEditorView { ScriptCollection = scripts };
                WpfTestHost.Show(window, view);
                view.EventSelector.SelectedItem = model;
                WpfTestHost.Pump();

                ScriptCommands.ValidateScript.Execute(model, view);
                PumpUntil(() => gate.Started.Task.IsCompleted);

                Assert.True(model.IsCompiling);
                Assert.False(model.IsEnabled);
                Assert.False(scripts.HasActiveScripts);
                Assert.False(view.ScriptEnabled.IsEnabled);
                Assert.True(view.ScriptEditor.IsEnabled);
                Assert.True(view.EventSelector.IsEnabled);
                Assert.Equal("Compiling…", ToggleText(view));
                Assert.False(ScriptCommands.ValidateScript.CanExecute(model, view));
                Assert.False(ScriptCommands.LoadScript.CanExecute(model, view));
                Assert.False(ScriptCommands.SaveScript.CanExecute(model, view));

                ScriptCommands.ValidateScript.Execute(model, view);
                WpfTestHost.Pump();
                Assert.Equal(1, gate.InvocationCount);

                view.EventSelector.SelectedItem =
                    scripts[WebServiceCaptureScriptableEventType.WebResponse];
                WpfTestHost.Pump();
                Assert.True(view.ScriptEnabled.IsEnabled);
                Assert.Equal("Enable", ToggleText(view));
                Assert.True(ScriptCommands.LoadScript.CanExecute(
                    scripts[WebServiceCaptureScriptableEventType.WebResponse],
                    view));

                view.EventSelector.SelectedItem = model;
                WpfTestHost.Pump();
                Assert.False(view.ScriptEnabled.IsEnabled);
                Assert.Equal("Compiling…", ToggleText(view));

                gate.Release();
                PumpUntil(() => model.IsEnabled);

                Assert.False(model.IsCompiling);
                Assert.True(view.ScriptEnabled.IsChecked.GetValueOrDefault());
                Assert.Equal("Disable", ToggleText(view));
                Assert.Equal("Script compiled successfully.", view.ScriptSuccess.Text);
                Assert.False(ScriptCommands.LoadScript.CanExecute(model, view));
                Assert.False(ScriptCommands.SaveScript.CanExecute(model, view));
            });
        }

        [Fact]
        public void EditDuringCompilation_InvalidatesOldWorkAndRefreshesCommands()
        {
            _application.Run(window =>
            {
                var gate = new ViewCompileGate();
                var scripts = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType));
                var model = new ScriptModel(
                    WebServiceCaptureScriptableEventType.WebRequest,
                    new ScriptHost(gate.WaitAsync))
                {
                    Script = "// slow\nParams.Continue = false;"
                };
                scripts[WebServiceCaptureScriptableEventType.WebRequest] = model;
                var view = new ScriptEditorView { ScriptCollection = scripts };
                WpfTestHost.Show(window, view);
                view.EventSelector.SelectedItem = model;
                WpfTestHost.Pump();

                ScriptCommands.ValidateScript.Execute(model, view);
                PumpUntil(() => gate.Started.Task.IsCompleted);

                model.Script = "Params.Continue = true;";
                WpfTestHost.Pump();

                Assert.False(model.IsCompiling);
                Assert.False(model.IsEnabled);
                Assert.True(view.ScriptEnabled.IsEnabled);
                Assert.Equal("Enable", ToggleText(view));
                Assert.True(ScriptCommands.LoadScript.CanExecute(model, view));
                Assert.True(ScriptCommands.SaveScript.CanExecute(model, view));
                Assert.Equal(Visibility.Collapsed, view.ScriptSuccess.Visibility);
                Assert.Equal(Visibility.Collapsed, view.ScriptOutput.Visibility);

                ScriptCommands.ValidateScript.Execute(model, view);
                PumpUntil(() => model.IsEnabled);
                gate.Release();
                WpfTestHost.Pump();

                Assert.True(model.IsEnabled);
                Assert.False(model.IsCompiling);
                Assert.Equal(2, gate.InvocationCount);
            });
        }

        [Fact]
        public async Task Status_FollowsSelectedModelAndShowsWarnings()
        {
            var scripts = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType));
            ScriptModel warning = scripts[WebServiceCaptureScriptableEventType.WebRequest];
            warning.Script = "#warning xmat-test\nParams.Continue = true;";
            Assert.Equal(
                ScriptActivationResult.Enabled,
                await warning.EnableScriptAsync<WebServiceCaptureScriptParams>());
            ScriptModel error = scripts[WebServiceCaptureScriptableEventType.WebResponse];
            error.Script = "Params.Continue = ;";
            Assert.Equal(
                ScriptActivationResult.Failed,
                await error.EnableScriptAsync<WebServiceCaptureScriptParams>());

            _application.Run(window =>
            {
                var view = new ScriptEditorView { ScriptCollection = scripts };
                WpfTestHost.Show(window, view);

                view.EventSelector.SelectedItem = warning;
                WpfTestHost.Pump();
                Assert.True(warning.IsEnabled);
                Assert.Equal(Visibility.Visible, view.ScriptSuccess.Visibility);
                Assert.Equal(
                    "Script compiled successfully with warnings.",
                    view.ScriptSuccess.Text);
                Assert.Equal(Visibility.Visible, view.ScriptOutput.Visibility);
                Assert.NotEmpty(view.ScriptOutput.Items);
                Assert.False(ScriptCommands.LoadScript.CanExecute(warning, view));
                Assert.False(ScriptCommands.SaveScript.CanExecute(warning, view));

                view.EventSelector.SelectedItem = error;
                WpfTestHost.Pump();
                Assert.Equal(Visibility.Collapsed, view.ScriptSuccess.Visibility);
                Assert.Equal(Visibility.Visible, view.ScriptOutput.Visibility);
                Assert.NotEmpty(view.ScriptOutput.Items);
                Assert.True(ScriptCommands.LoadScript.CanExecute(error, view));
                Assert.True(ScriptCommands.SaveScript.CanExecute(error, view));

                view.EventSelector.SelectedItem =
                    scripts[WebServiceCaptureScriptableEventType.SslConnectionRequest];
                WpfTestHost.Pump();
                Assert.Equal(Visibility.Collapsed, view.ScriptSuccess.Visibility);
                Assert.Equal(Visibility.Collapsed, view.ScriptOutput.Visibility);
            });
        }

        [Fact]
        public void UnexpectedCompileFailure_ShowsInlineAndRestoresCommands()
        {
            _application.Run(window =>
            {
                var gate = new ViewCompileGate();
                var scripts = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType));
                var model = new ScriptModel(
                    WebServiceCaptureScriptableEventType.WebRequest,
                    new ScriptHost(gate.WaitAsync))
                {
                    Script = "// unexpected-fault\nParams.Continue = true;"
                };
                scripts[WebServiceCaptureScriptableEventType.WebRequest] = model;
                var view = new ScriptEditorView { ScriptCollection = scripts };
                WpfTestHost.Show(window, view);
                view.EventSelector.SelectedItem = model;
                WpfTestHost.Pump();

                ScriptCommands.ValidateScript.Execute(model, view);
                PumpUntil(() => model.HasCompilationMessage);

                Assert.False(model.IsEnabled);
                Assert.False(model.IsCompiling);
                Assert.True(view.ScriptEnabled.IsEnabled);
                Assert.False(view.ScriptEnabled.IsChecked.GetValueOrDefault());
                Assert.Equal(
                    "Could not compile; script remains disabled. See the app log.",
                    view.ScriptSuccess.Text);
                Assert.Equal(Visibility.Visible, view.ScriptSuccess.Visibility);
                Assert.Equal(Visibility.Collapsed, view.ScriptOutput.Visibility);
                Assert.True(ScriptCommands.LoadScript.CanExecute(model, view));
                Assert.True(ScriptCommands.SaveScript.CanExecute(model, view));
            });
        }

        [Fact]
        public void Editor_FollowsSelectedScriptAndWritesEditsBack()
        {
            _application.Run(window =>
            {
                var scripts = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType));
                ScriptModel request = scripts[WebServiceCaptureScriptableEventType.WebRequest];
                ScriptModel response = scripts[WebServiceCaptureScriptableEventType.WebResponse];
                request.Script = "Params.Continue = true;";
                response.Script = "// response";
                var view = new ScriptEditorView { ScriptCollection = scripts };
                WpfTestHost.Show(window, view);
                view.EventSelector.SelectedItem = request;
                WpfTestHost.Pump();
                Assert.Equal("Params.Continue = true;", view.ScriptEditor.Text);
                Assert.Equal("Script", AutomationProperties.GetName(view.ScriptEditor.TextArea));

                view.ScriptEditor.Document.Insert(0, "// edited\n");
                Assert.Equal("// edited\nParams.Continue = true;", request.Script);

                view.EventSelector.SelectedItem = response;
                WpfTestHost.Pump();
                Assert.Equal("// response", view.ScriptEditor.Text);
                Assert.False(view.ScriptEditor.CanUndo);

                // Load and Revert replace the model's script.
                response.Script = "// loaded";
                Assert.Equal("// loaded", view.ScriptEditor.Text);

                view.EventSelector.SelectedItem = request;
                WpfTestHost.Pump();
                Assert.Equal("// edited\nParams.Continue = true;", view.ScriptEditor.Text);
            });
        }

        [Fact]
        public void ScriptErrorSelected_SelectsTheWholeDiagnosticSpan()
        {
            _application.Run(window =>
            {
                const string script = "int a = 1;\nint b = 2;\nint c = 3;";
                int start = script.IndexOf("b = 2", StringComparison.Ordinal);
                int end = script.IndexOf("int c", StringComparison.Ordinal) + "int".Length;
                var scripts = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType));
                ScriptModel model = scripts[WebServiceCaptureScriptableEventType.WebRequest];
                model.Script = script;
                var view = new ScriptEditorView { ScriptCollection = scripts };
                WpfTestHost.Show(window, view);
                view.EventSelector.SelectedItem = model;
                WpfTestHost.Pump();

                var diagnostic = Diagnostic.Create(
                    new DiagnosticDescriptor("XT0001", "test", "test", "test", DiagnosticSeverity.Error, true),
                    Location.Create(CSharpSyntaxTree.ParseText(script), TextSpan.FromBounds(start, end)));
                ScriptCommands.ScriptErrorSelected.Execute(diagnostic, view);

                Assert.Equal(start, view.ScriptEditor.SelectionStart);
                Assert.Equal(end - start, view.ScriptEditor.SelectionLength);
            });
        }

        // Tab indents the script, so Ctrl+Tab and Ctrl+Shift+Tab are how keyboard users leave the editor. The editor is
        // a control around a text area, so it's checked that focus really goes out and doesn't bounce back in.
        [Fact]
        public void LeavingTheEditor_MovesFocusOutInBothDirections()
        {
            _application.Run(window =>
            {
                var view = new ScriptEditorView { ScriptCollection = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType)) };
                WpfTestHost.Show(window, view);
                view.EventSelector.SelectedItem = view.ScriptCollection[WebServiceCaptureScriptableEventType.WebRequest];
                WpfTestHost.Pump();

                foreach (bool backwards in new[] { false, true })
                {
                    view.ScriptEditor.Focus();
                    WpfTestHost.Pump();
                    Assert.True(view.ScriptEditor.TextArea.IsKeyboardFocused);

                    view.LeaveEditor(backwards);
                    WpfTestHost.Pump();

                    var focused = Assert.IsAssignableFrom<DependencyObject>(Keyboard.FocusedElement);
                    Assert.False(ReferenceEquals(focused, view.ScriptEditor) || view.ScriptEditor.IsAncestorOf(focused),
                        $"Focus stayed in the editor going {(backwards ? "backwards" : "forwards")}.");
                }
            });
        }

        [Fact]
        public void Highlighting_FollowsThemeCodeColorsWithReadableContrast()
        {
            _application.Run(window =>
            {
                var view = new ScriptEditorView { ScriptCollection = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType)) };
                foreach (var name in new[] { "Light", "Dark" })
                {
                    var theme = new ResourceDictionary
                    {
                        Source = new Uri($"pack://application:,,,/XboxMultiplayerAnalysisTool;component/Themes/{name}Theme.xaml")
                    };
                    window.Resources.MergedDictionaries.Clear();
                    window.Resources.MergedDictionaries.Add(theme);
                    WpfTestHost.Show(window, view);
                    WpfTestHost.Pump();

                    var highlighting = view.ScriptEditor.SyntaxHighlighting;
                    foreach (var (category, key) in new[]
                    {
                        ("Keywords", "CodeKeywordBrush"), ("String", "CodeStringBrush"),
                        ("Comment", "CodeCommentBrush"), ("NumberLiteral", "CodeNumberBrush")
                    })
                    {
                        Assert.Equal(((SolidColorBrush)theme[key]).Color, highlighting.GetNamedColor(category).Foreground.GetColor(null));
                    }
                    var background = ((SolidColorBrush)view.ScriptEditor.Background).Color;
                    Assert.Equal(((SolidColorBrush)theme["SurfacePanelBrush"]).Color, background);
                    Assert.All(highlighting.NamedHighlightingColors.Where(color => color.Foreground != null), color =>
                        Assert.True(Contrast(color.Foreground.GetColor(null).Value, background) >= 4.5,
                            $"{name} {color.Name} code must meet 4.5:1 contrast."));
                }
            });
        }

        [Fact]
        public void Copy_OffersPlainTextOnly()
        {
            _application.Run(window =>
            {
                var scripts = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType));
                ScriptModel model = scripts[WebServiceCaptureScriptableEventType.WebRequest];
                model.Script = "// copy\nstring name = \"game\";\nint count = 2;";
                var view = new ScriptEditorView { ScriptCollection = scripts };
                WpfTestHost.Show(window, view);
                view.EventSelector.SelectedItem = model;
                WpfTestHost.Pump();

                PlainTextCopyAssert.OffersPlainTextOnly(view.ScriptEditor.TextArea);
            });
        }

        private static double Contrast(Color foreground, Color background)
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

            double first = Luminance(foreground);
            double second = Luminance(background);
            return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
        }

        private static string ToggleText(ScriptEditorView view) =>
            ((StackPanel)view.ScriptEnabled.Content).Children
                .OfType<TextBlock>()
                .Single()
                .Text;

        private static void PumpUntil(Func<bool> condition)
        {
            var timeout = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(
                    timeout.Elapsed < TimeSpan.FromSeconds(5),
                    "Timed out waiting for the WPF state change.");
                WpfTestHost.Pump();
                Thread.Sleep(10);
            }
            WpfTestHost.Pump();
        }

        private static Style AppComboBoxStyle()
        {
            var document = NewLookMarkup.Document;
            var style = new XElement(document.Descendants(Presentation + "Style")
                .Single(element => (string)element.Attribute("TargetType") == "ComboBox"));
            foreach (var declaration in document.Root.Attributes().Where(attribute =>
                attribute.IsNamespaceDeclaration && !attribute.Value.StartsWith("clr-namespace:", StringComparison.Ordinal)))
            {
                style.SetAttributeValue(declaration.Name, declaration.Value);
            }
            return (Style)XamlReader.Parse(style.ToString());
        }

        private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                yield return child;
                foreach (var descendant in Descendants(child))
                {
                    yield return descendant;
                }
            }
        }

        private sealed class ViewCompileGate
        {
            private readonly TaskCompletionSource<bool> _release =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _invocationCount;

            internal TaskCompletionSource<bool> Started { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal int InvocationCount => Volatile.Read(ref _invocationCount);

            internal async Task WaitAsync(string script)
            {
                Interlocked.Increment(ref _invocationCount);
                if (script.Contains("// unexpected-fault", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Unexpected compile failure.");
                }
                if (!script.Contains("// slow", StringComparison.Ordinal))
                    return;

                Started.TrySetResult(true);
                await _release.Task;
            }

            internal void Release() => _release.TrySetResult(true);
        }
    }
}
