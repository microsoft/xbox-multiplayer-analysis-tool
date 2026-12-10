// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.CodeCompletion;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using XMAT.Models;
using XMAT.Scripting;
using XMAT.WebServiceCapture.Proxy;
using static XMAT.Tests.SqlQueryWorkspaceTestData;
using static XMAT.Tests.VimTestInput;

namespace XMAT.Tests
{
    // The two editors that offer Vim keys, as the app builds them: the setting turns the keys on, each editor shows its
    // mode, and the keys work beside what each editor does for the code around it.
    [Collection(CaptureUiApplicationCollection.Name)]
    public class VimEditorViewTests
    {
        private const string TestScript = "int a = 1;\nint b = 2;\nint c = 3;";
        private const string Query = "SELECT t.so FROM \"A table\" AS t";
        private const string QueryWithTheCompletion = "SELECT t.\"some value\" FROM \"A table\" AS t";
        private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(15);

        private readonly CaptureUiApplicationFixture _application;

        public VimEditorViewTests(CaptureUiApplicationFixture application)
        {
            _application = application;
            Localization.LoadLanguage("en-us");
        }

        // The SQL editor over a new, empty document of a workspace, in the shared test window and focused, with the keys on
        // or, if VIM is false, off.
        private void RunSql(Action<SqlQueryEditorView, SqlQueryDocumentModel, SqlQueryWorkspaceModel> test, bool vim = true) =>
            _application.Run(window =>
            {
                bool wasEnabled = VimSettings.Current.IsEnabled;
                var workspace = new SqlQueryWorkspaceModel(new Sources(), window.Dispatcher);
                try
                {
                    WpfTestHost.Complete(workspace.RefreshSourcesAsync(), WaitLimit);
                    SqlQueryDocumentModel document = workspace.NewDocument();
                    Assert.True(WpfTestHost.Complete(document.RefreshSchemaAsync(), WaitLimit));
                    var view = new SqlQueryEditorView { DataContext = document };
                    WpfTestHost.Show(window, view);
                    Keyboard.Focus(view.Editor.TextArea);
                    Assert.True(view.Editor.TextArea.IsKeyboardFocused);
                    VimSettings.Current.IsEnabled = vim;
                    WpfTestHost.Pump();
                    test(view, document, workspace);
                }
                finally
                {
                    VimSettings.Current.IsEnabled = wasEnabled;
                    foreach (CompletionWindow completion in OpenCompletions())
                    {
                        completion.Close();
                    }

                    WpfTestHost.Complete(workspace.DisposeAsync().AsTask(), WaitLimit);
                }
            });

        // The script editor, in the shared test window and focused, showing the script of the Web Request event, with the
        // keys on; and, if WITHTYPES is true, the tree of the types that a script can use.
        private void RunScript(string script, Action<ScriptEditorView, ScriptCollection, ScriptModel> test, bool withTypes = false) =>
            _application.Run(window =>
            {
                bool wasEnabled = VimSettings.Current.IsEnabled;
                try
                {
                    var scripts = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType));
                    ScriptModel model = scripts[WebServiceCaptureScriptableEventType.WebRequest];
                    model.Script = script;
                    var view = new ScriptEditorView { ScriptCollection = scripts };
                    if (withTypes)
                    {
                        view.ScriptTypeCollection = new ScriptTypeCollection(new[]
                        {
                            typeof(WebServiceCaptureScriptParams), typeof(ClientRequest), typeof(ServerResponse)
                        });
                    }

                    WpfTestHost.Show(window, view);
                    view.EventSelector.SelectedItem = model;
                    WpfTestHost.Pump();
                    Keyboard.Focus(view.ScriptEditor.TextArea);
                    Assert.True(view.ScriptEditor.TextArea.IsKeyboardFocused);
                    VimSettings.Current.IsEnabled = true;
                    WpfTestHost.Pump();
                    test(view, scripts, model);
                }
                finally
                {
                    VimSettings.Current.IsEnabled = wasEnabled;
                }
            });

        private static CompletionWindow[] OpenCompletions() => Application.Current.Windows.OfType<CompletionWindow>().ToArray();

        // The popup closes itself when the editor loses the focus, and a pump lets the desktop take it, so the tests that
        // use the popup do not pump while it is open.
        private static void OpenTheCompletion(SqlQueryEditorView view)
        {
            view.ShowCompletion();
            Assert.Single(OpenCompletions());
        }

        // The editor shows the query, with the caret after "so", where the completion list has one item.
        private static void ShowTheQuery(SqlQueryEditorView view)
        {
            view.Editor.Text = Query;
            view.Editor.CaretOffset = "SELECT t.so".Length;
            WpfTestHost.Pump();
        }

        private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, index);
                yield return child;
                foreach (DependencyObject descendant in Descendants(child))
                {
                    yield return descendant;
                }
            }
        }

        // The SQL editor.

        // F5 runs the query: the view takes it before the editor does, and Vim, which gets what is left, must change
        // neither that nor the text.
        [Fact]
        public void SqlEditor_F5RunsTheQuery_InNormalAndInInsertMode_AndChangesNothing() => RunSql((view, _, _) =>
        {
            int runs = 0;
            view.RunRequested += (_, _) => runs++;
            view.Editor.Text = "SELECT 1;";

            Assert.True(Press(view.Editor, Key.F5));
            Assert.Equal(1, runs);

            TypeText(view.Editor, "i");
            Assert.True(Press(view.Editor, Key.F5));
            Assert.Equal(2, runs);
            Assert.Equal("SELECT 1;", view.Editor.Text);
            Assert.Equal(InsertText, Mode(view.Editor));
        });

        // A dot lists what the thing before it has, but only a dot that is typed into the code: in Normal mode it is a
        // command, and nothing is typed.
        [Fact]
        public void SqlEditor_ADotInNormalMode_OpensNoCompletion_ButInInsertModeItDoes() => RunSql((view, _, _) =>
        {
            view.Editor.Text = "SELECT t FROM \"A table\" AS t";
            view.Editor.CaretOffset = "SELECT t".Length;
            WpfTestHost.Pump();

            Assert.True(TypeText(view.Editor, "."));
            WpfTestHost.Pump();
            Assert.Empty(OpenCompletions());
            Assert.Equal("SELECT t FROM \"A table\" AS t", view.Editor.Text);

            TypeText(view.Editor, "i.");
            Assert.Single(OpenCompletions());
            Assert.Equal("SELECT t. FROM \"A table\" AS t", view.Editor.Text);
        });

        // The popup's keys belong to the popup: Enter takes the item, where Vim's Enter would move the caret down.
        [Fact]
        public void SqlEditor_EnterWithThePopupOpenInNormalMode_TakesTheCompletion() => RunSql((view, _, _) =>
        {
            ShowTheQuery(view);
            OpenTheCompletion(view);

            Assert.True(Press(view.Editor, Key.Enter));

            Assert.Equal(QueryWithTheCompletion, view.Editor.Text);
            Assert.Empty(OpenCompletions());
            Assert.Equal(NormalText, Mode(view.Editor));
        });

        // Esc closes the popup, as the view does it, and only the next Esc leaves Insert mode.
        [Fact]
        public void SqlEditor_EscWithThePopupOpenInInsertMode_ClosesThePopup_AndTheNextEscLeavesInsertMode() => RunSql((view, _, _) =>
        {
            ShowTheQuery(view);
            TypeText(view.Editor, "i");
            OpenTheCompletion(view);

            Assert.True(Press(view.Editor, Key.Escape));
            Assert.Empty(OpenCompletions());
            Assert.Equal(InsertText, Mode(view.Editor));

            Assert.True(Press(view.Editor, Key.Escape));
            Assert.Equal(NormalText, Mode(view.Editor));
            Assert.Equal(Query, view.Editor.Text);
        });

        // The popup puts its item into the text outside of what Vim records, so that is a step of its own: u takes back
        // what was typed after it, and then the item.
        [Fact]
        public void SqlEditor_ACompletionTakenInInsertMode_IsAnUndoStepOfItsOwn() => RunSql((view, document, _) =>
        {
            document.Text = Query;
            WpfTestHost.Pump();
            view.Editor.CaretOffset = "SELECT t.so".Length;
            TypeText(view.Editor, "i");
            OpenTheCompletion(view);
            Assert.True(Press(view.Editor, Key.Enter));
            TypeText(view.Editor, "x");
            Press(view.Editor, Key.Escape);
            Assert.Equal("SELECT t.\"some value\"x FROM \"A table\" AS t", view.Editor.Text);

            TypeText(view.Editor, "u");
            Assert.Equal(QueryWithTheCompletion, view.Editor.Text);

            TypeText(view.Editor, "u");
            Assert.Equal(Query, view.Editor.Text);
        });

        // What is typed reaches the document, which the workspace runs, and so do u and Ctrl+R.
        [Fact]
        public void SqlEditor_AnEditMadeInInsertMode_ReachesTheDocument_AndUndoAndRedoFollow() => RunSql((view, document, _) =>
        {
            document.Text = "SELECT 1";
            WpfTestHost.Pump();

            TypeText(view.Editor, "A;");
            Assert.Equal("SELECT 1;", document.Text);

            Press(view.Editor, Key.Escape);
            TypeText(view.Editor, "u");
            Assert.Equal("SELECT 1", view.Editor.Text);
            Assert.Equal("SELECT 1", document.Text);

            Press(view.Editor, Key.R, ModifierKeys.Control);
            Assert.Equal("SELECT 1;", view.Editor.Text);
            Assert.Equal("SELECT 1;", document.Text);
        });

        // The document may be given another text at any time, as when a query is loaded; the editor, which then drops its
        // own history, shows it, and the keys carry on, in the mode they were in.
        [Fact]
        public void SqlEditor_ADocumentGivenAnotherText_InInsertMode_KeepsVimWorking() => RunSql((view, document, _) =>
        {
            TypeText(view.Editor, "iab");
            Assert.Equal("ab", document.Text);

            document.Text = "SELECT 2";
            WpfTestHost.Pump();
            Assert.Equal("SELECT 2", view.Editor.Text);
            Assert.Equal(InsertText, Mode(view.Editor));

            view.Editor.CaretOffset = 0;
            TypeText(view.Editor, "x");
            Assert.Equal("xSELECT 2", view.Editor.Text);
            Assert.Equal("xSELECT 2", document.Text);

            Press(view.Editor, Key.Escape);
            TypeText(view.Editor, "u");
            Assert.Equal("SELECT 2", view.Editor.Text);
            Assert.Equal("SELECT 2", document.Text);
        });

        // The editor shows the document that is selected; changing to another one, in Insert mode, drops the history of
        // the first, and what is typed goes to the second only.
        [Fact]
        public void SqlEditor_AnotherDocumentShown_InInsertMode_KeepsVimWorking_AndTypesIntoThatDocumentOnly() => RunSql((view, document, workspace) =>
        {
            TypeText(view.Editor, "iab");
            SqlQueryDocumentModel other = workspace.NewDocument();
            other.Text = "SELECT 3";

            view.DataContext = other;
            WpfTestHost.Pump();
            Assert.Equal("SELECT 3", view.Editor.Text);
            Assert.Equal(InsertText, Mode(view.Editor));

            view.Editor.CaretOffset = 0;
            TypeText(view.Editor, "x");
            Assert.Equal("xSELECT 3", other.Text);
            Assert.Equal("ab", document.Text);
        });

        // The workspace puts a query into the editor from the history, and some SQL from the table list at the caret,
        // outside of what Vim records: each is a step of its own that u takes back, with the mode left as it was.
        [Fact]
        public void SqlEditor_SqlPutInByTheWorkspace_InNormalMode_IsAnUndoStepOfItsOwn() => RunSql((view, document, _) =>
        {
            document.Text = "SELECT 1";
            WpfTestHost.Pump();

            view.ReplaceSql("SELECT 22");
            WpfTestHost.Pump();
            Assert.Equal("SELECT 22", document.Text);
            Assert.Equal(NormalText, Mode(view.Editor));

            view.InsertSql("*, ");
            WpfTestHost.Pump();
            Assert.Equal("*, SELECT 22", document.Text);
            Assert.Equal(NormalText, Mode(view.Editor));

            TypeText(view.Editor, "u");
            Assert.Equal("SELECT 22", view.Editor.Text);
            Assert.Equal("SELECT 22", document.Text);

            TypeText(view.Editor, "u");
            Assert.Equal("SELECT 1", view.Editor.Text);
            Assert.Equal("SELECT 1", document.Text);
        });

        // The script editor.

        // A selection that the editor makes, as it does for an error picked from the list, is what Visual mode has;
        // commands act on exactly that.
        [Fact]
        public void ScriptEditor_AnErrorPickedFromTheList_IsASelectionInVisualMode_ThatCommandsActOn() => RunScript(TestScript, (view, _, model) =>
        {
            int start = TestScript.IndexOf("b = 2", StringComparison.Ordinal);
            int end = TestScript.IndexOf("int c", StringComparison.Ordinal) + "int".Length;
            var diagnostic = Diagnostic.Create(
                new DiagnosticDescriptor("XT0001", "test", "test", "test", DiagnosticSeverity.Error, true),
                Location.Create(CSharpSyntaxTree.ParseText(TestScript), TextSpan.FromBounds(start, end)));

            ScriptCommands.ScriptErrorSelected.Execute(diagnostic, view);
            WpfTestHost.Pump();

            Assert.Equal(VisualText, Mode(view.ScriptEditor));
            Assert.Equal(start, view.ScriptEditor.SelectionStart);
            Assert.Equal(end - start, view.ScriptEditor.SelectionLength);

            Assert.True(TypeText(view.ScriptEditor, "d"));
            Assert.Equal(TestScript.Remove(start, end - start), view.ScriptEditor.Text);
            Assert.Equal(view.ScriptEditor.Text, model.Script);
            Assert.Equal(NormalText, Mode(view.ScriptEditor));
        });

        // What is typed reaches the script, which is what gets compiled, and so do u and Ctrl+R.
        [Fact]
        public void ScriptEditor_AnEditMadeInInsertMode_ReachesTheScript_AndUndoAndRedoFollow() => RunScript("int a = 1;", (view, _, model) =>
        {
            TypeText(view.ScriptEditor, "A // x");
            Assert.Equal("int a = 1; // x", model.Script);

            Press(view.ScriptEditor, Key.Escape);
            TypeText(view.ScriptEditor, "u");
            Assert.Equal("int a = 1;", view.ScriptEditor.Text);
            Assert.Equal("int a = 1;", model.Script);

            Press(view.ScriptEditor, Key.R, ModifierKeys.Control);
            Assert.Equal("int a = 1; // x", view.ScriptEditor.Text);
            Assert.Equal("int a = 1; // x", model.Script);
        });

        // Picking another event shows its script and drops the editor's history; the keys carry on with that script, in the
        // mode they were in, and the first script is left as it was.
        [Fact]
        public void ScriptEditor_AnotherEventPicked_InInsertMode_ShowsItsScript_AndKeepsVimWorking() => RunScript("int a = 1;", (view, scripts, model) =>
        {
            ScriptModel other = scripts[WebServiceCaptureScriptableEventType.WebResponse];
            other.Script = "// other";
            TypeText(view.ScriptEditor, "Ax");
            Assert.Equal("int a = 1;x", model.Script);

            view.EventSelector.SelectedItem = other;
            WpfTestHost.Pump();
            Assert.Equal("// other", view.ScriptEditor.Text);
            Assert.Equal(InsertText, Mode(view.ScriptEditor));

            view.ScriptEditor.CaretOffset = 0;
            TypeText(view.ScriptEditor, "y");
            Assert.Equal("y// other", other.Script);
            Assert.Equal("int a = 1;x", model.Script);

            Press(view.ScriptEditor, Key.Escape);
            TypeText(view.ScriptEditor, "u");
            Assert.Equal("// other", other.Script);
            Assert.Equal("int a = 1;x", model.Script);
        });

        // Enter on a member of the type tree puts its path into the script at the caret, outside of what Vim records; in
        // Normal mode that is a step of its own, which u takes back.
        [Fact]
        public void ScriptEditor_ATypePathFromTheTree_InNormalMode_IsAnUndoStepOfItsOwn() => RunScript(TestScript, (view, _, model) =>
        {
            TreeViewItem type = Descendants(view.TypeInfoTree).OfType<TreeViewItem>().First();
            type.IsExpanded = true;
            WpfTestHost.Pump();
            TreeViewItem member = Descendants(type).OfType<TreeViewItem>().First();
            member.IsSelected = true;
            member.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(member), 0, Key.Enter)
            {
                RoutedEvent = Keyboard.KeyDownEvent,
            });
            WpfTestHost.Pump();

            Assert.StartsWith("Params.", view.ScriptEditor.Text);
            Assert.EndsWith(TestScript, view.ScriptEditor.Text);
            Assert.NotEqual(TestScript, view.ScriptEditor.Text);
            Assert.Equal(NormalText, Mode(view.ScriptEditor));

            TypeText(view.ScriptEditor, "u");
            Assert.Equal(TestScript, view.ScriptEditor.Text);
            Assert.Equal(TestScript, model.Script);
        }, withTypes: true);

        // The mode under each editor.

        [Fact]
        public void SqlEditor_ShowsItsMode_OnlyWhileTheSettingIsOn() => RunSql((view, _, _) => CheckIndicator(view.Editor, view.SqlVimMode));

        [Fact]
        public void ScriptEditor_ShowsItsMode_OnlyWhileTheSettingIsOn() =>
            RunScript(TestScript, (view, _, _) => CheckIndicator(view.ScriptEditor, view.ScriptVimMode));

        // The mode is announced as it changes, politely, is named for automation, and goes with the keys, after which the
        // editor is its own again.
        private static void CheckIndicator(TextEditor editor, TextBlock indicator)
        {
            Assert.Equal(Visibility.Visible, indicator.Visibility);
            Assert.Equal(NormalText, indicator.Text);
            Assert.Equal("Vim normal mode", AutomationProperties.GetName(indicator));
            Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(indicator));

            var announced = new List<UIElement>();
            void Record(UIElement element) => announced.Add(element);
            LiveRegion.Announced += Record;
            try
            {
                WpfTestHost.Pump();
                announced.Clear();
                TypeText(editor, "i");
                WpfTestHost.Pump();

                Assert.Equal(InsertText, indicator.Text);
                Assert.Equal("Vim insert mode", AutomationProperties.GetName(indicator));
                Assert.Equal(new UIElement[] { indicator }, announced);
            }
            finally
            {
                LiveRegion.Announced -= Record;
            }

            Press(editor, Key.Escape);
            TypeText(editor, "v");
            Assert.Equal(VisualText, indicator.Text);
            Assert.Equal("Vim visual mode", AutomationProperties.GetName(indicator));
            Press(editor, Key.Escape);
            TypeText(editor, "V");
            Assert.Equal(VisualLineText, indicator.Text);
            Assert.Equal("Vim visual line mode", AutomationProperties.GetName(indicator));
            Press(editor, Key.Escape);

            VimSettings.Current.IsEnabled = false;
            WpfTestHost.Pump();
            Assert.Equal(Visibility.Collapsed, indicator.Visibility);
            Assert.Equal(string.Empty, indicator.Text);
            Assert.False(TypeText(editor, "z"));
            Assert.Contains("z", editor.Text);

            VimSettings.Current.IsEnabled = true;
            WpfTestHost.Pump();
            Assert.Equal(Visibility.Visible, indicator.Visibility);
            Assert.Equal(NormalText, indicator.Text);
        }

        // Turning the keys on shows the mode, and announces it once.
        [Fact]
        public void TurningTheKeysOn_ShowsAndAnnouncesTheModeOfTheEditor() => RunSql((view, _, _) =>
        {
            Assert.Equal(Visibility.Collapsed, view.SqlVimMode.Visibility);
            Assert.Equal(string.Empty, Mode(view.Editor));

            var announced = new List<UIElement>();
            void Record(UIElement element) => announced.Add(element);
            LiveRegion.Announced += Record;
            try
            {
                VimSettings.Current.IsEnabled = true;
                WpfTestHost.Pump();

                Assert.Equal(Visibility.Visible, view.SqlVimMode.Visibility);
                Assert.Equal(NormalText, view.SqlVimMode.Text);
                Assert.Equal(new UIElement[] { view.SqlVimMode }, announced);
            }
            finally
            {
                LiveRegion.Announced -= Record;
            }
        }, vim: false);

        // Editors that are built while the setting is on, as when the app starts with it, begin in Normal mode.
        [Fact]
        public void EditorsBuiltWithTheSettingOn_StartInNormalMode() => _application.Run(window =>
        {
            bool wasEnabled = VimSettings.Current.IsEnabled;
            VimSettings.Current.IsEnabled = true;
            try
            {
                var script = new ScriptEditorView { ScriptCollection = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType)) };
                var sql = new SqlQueryEditorView();
                var panel = new StackPanel();
                panel.Children.Add(script);
                panel.Children.Add(sql);
                WpfTestHost.Show(window, panel);

                Assert.Equal(NormalText, Mode(script.ScriptEditor));
                Assert.Equal(NormalText, script.ScriptVimMode.Text);
                Assert.Equal(Visibility.Visible, script.ScriptVimMode.Visibility);
                Assert.True(script.ScriptEditor.TextArea.OverstrikeMode);
                Assert.Equal(NormalText, Mode(sql.Editor));
                Assert.Equal(NormalText, sql.SqlVimMode.Text);
                Assert.Equal(Visibility.Visible, sql.SqlVimMode.Visibility);
                Assert.True(sql.Editor.TextArea.OverstrikeMode);
            }
            finally
            {
                VimSettings.Current.IsEnabled = wasEnabled;
            }
        });

        // Lifetime.

        // The setting is one object for the whole app, and each handler listens to its editor: neither may keep an editor
        // alive once its window is closed.
        [Fact]
        public Task EditorsWithTheKeysOn_AreCollectedWithTheirWindow() => _application.RunAsync(async () =>
        {
            bool wasEnabled = VimSettings.Current.IsEnabled;
            VimSettings.Current.IsEnabled = true;
            try
            {
                WeakReference[] references = UseAndClose();
                await CollectAsync(references);

                Assert.All(references, reference => Assert.False(reference.IsAlive));
            }
            finally
            {
                VimSettings.Current.IsEnabled = wasEnabled;
            }
        });

        // The same with the keys off, as the baseline: if these were kept alive, it would not be the keys.
        [Fact]
        public Task EditorsWithTheKeysOff_AreCollectedWithTheirWindow() => _application.RunAsync(async () =>
        {
            bool wasEnabled = VimSettings.Current.IsEnabled;
            VimSettings.Current.IsEnabled = false;
            try
            {
                WeakReference[] references = UseAndClose();
                await CollectAsync(references);

                Assert.All(references, reference => Assert.False(reference.IsAlive));
            }
            finally
            {
                VimSettings.Current.IsEnabled = wasEnabled;
            }
        });

        // An accessibility client outside the tests, such as the touch keyboard or a screen reader, can hold on to the
        // automation elements of a closed window, and waiting or moving the focus elsewhere does not make it let go. UI
        // Automation drops them all first, so that what is still alive is what the editors themselves keep.
        private static async Task CollectAsync(WeakReference[] references)
        {
            Marshal.ThrowExceptionForHR(UiaDisconnectAllProviders());
            await GcTestSupport.CollectAsync(references);
        }

        [DllImport("UIAutomationCore.dll", ExactSpelling = true)]
        private static extern int UiaDisconnectAllProviders();

        // A bare editor with the keys bound to the setting, a script editor and a SQL editor are used in a window that is
        // then closed; only weak references to them come back, so that the caller keeps nothing of them.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference[] UseAndClose()
        {
            var window = new Window
            {
                Width = 700,
                Height = 600,
                Left = -12000,
                Top = -12000,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
            };
            window.Resources["TextPrimaryBrush"] = Brushes.Black;
            window.Resources["TextSecondaryBrush"] = Brushes.Gray;
            var bare = new TextEditor { Text = "abc" };
            BindingOperations.SetBinding(
                bare,
                VimKeys.IsEnabledProperty,
                new Binding(nameof(VimSettings.IsEnabled)) { Source = VimSettings.Current, Mode = BindingMode.OneWay });
            var script = new ScriptEditorView { ScriptCollection = new ScriptCollection(typeof(WebServiceCaptureScriptableEventType)) };
            var sql = new SqlQueryEditorView();
            var panel = new StackPanel();
            panel.Children.Add(bare);
            panel.Children.Add(script);
            panel.Children.Add(sql);

            WpfTestHost.Show(window, panel);
            foreach (TextEditor editor in new[] { bare, script.ScriptEditor, sql.Editor })
            {
                Keyboard.Focus(editor.TextArea);
                TypeText(editor, "ix");
                Press(editor, Key.Escape);
                TypeText(editor, "u");
                TypeText(editor, "vl");
            }

            window.Close();
            return [new WeakReference(window), new WeakReference(bare), new WeakReference(script), new WeakReference(sql)];
        }
    }
}
