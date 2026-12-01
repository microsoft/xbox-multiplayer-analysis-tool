// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Win32;
using XMAT.Scripting;

namespace XMAT
{
    /// <summary>
    /// Interaction logic for ScriptEditorView.xaml
    /// </summary>
    public partial class ScriptEditorView : UserControl
    {
        private const string ScriptFileExtension = "txt";
        private const string CSharpSyntaxResource = "ICSharpCode.AvalonEdit.Highlighting.Resources.CSharp-Mode.xshd";
        private readonly string ScriptFilter = $"{PublicUtilities.AppName} Script File (*.{ScriptFileExtension})|*.{ScriptFileExtension}";
        private ScriptModel _selectedScript;
        private bool _updatingText;

        private static readonly DependencyProperty KeywordBrushProperty = DependencyProperty.Register(
            "KeywordBrush", typeof(SolidColorBrush), typeof(ScriptEditorView),
            new PropertyMetadata(null, SyntaxBrushChanged));
        private static readonly DependencyProperty StringBrushProperty = DependencyProperty.Register(
            "StringBrush", typeof(SolidColorBrush), typeof(ScriptEditorView),
            new PropertyMetadata(null, SyntaxBrushChanged));
        private static readonly DependencyProperty CommentBrushProperty = DependencyProperty.Register(
            "CommentBrush", typeof(SolidColorBrush), typeof(ScriptEditorView),
            new PropertyMetadata(null, SyntaxBrushChanged));
        private static readonly DependencyProperty NumberBrushProperty = DependencyProperty.Register(
            "NumberBrush", typeof(SolidColorBrush), typeof(ScriptEditorView),
            new PropertyMetadata(null, SyntaxBrushChanged));

        public ScriptCollection ScriptCollection
        {
            get { return (ScriptCollection)this.GetValue(ScriptCollectionProperty); }
            set { this.SetValue(ScriptCollectionProperty, value); }
        }
        public static readonly DependencyProperty ScriptCollectionProperty =
            DependencyProperty.Register("ScriptCollection", typeof(ScriptCollection), typeof(ScriptEditorView));

        public ScriptTypeCollection ScriptTypeCollection
        {
            get { return (ScriptTypeCollection)this.GetValue(ScriptTypeInfoProperty); }
            set { this.SetValue(ScriptTypeInfoProperty, value); }
        }
        public static readonly DependencyProperty ScriptTypeInfoProperty =
            DependencyProperty.Register("ScriptTypeCollection", typeof(ScriptTypeCollection), typeof(ScriptEditorView));

        public int TabSize
        {
            get { return (int)this.GetValue(TabSizeProperty); }
            set { this.SetValue(TabSizeProperty, value); }
        }
        public static readonly DependencyProperty TabSizeProperty =
            DependencyProperty.Register("TabSize", typeof(int), typeof(ScriptEditorView),
                new PropertyMetadata(4, (d, e) => ((ScriptEditorView)d).ScriptEditor.Options.IndentationSize = (int)e.NewValue));

        public static string EnabledText
        {
            get { return Localization.GetLocalizedString("SCRIPT_CMD_ENABLED"); }
        }

        public static string DisabledText
        {
            get { return Localization.GetLocalizedString("SCRIPT_CMD_DISABLED"); }
        }

        public static string CompilingText
        {
            get { return Localization.GetLocalizedString("SCRIPT_CMD_COMPILING"); }
        }

        public ScriptEditorView()
        {
            InitializeComponent();

            ScriptLabel.Content = Localization.GetLocalizedString("SCRIPT_CONTENT_LABEL");
            EventSelectorLabel.Content = Localization.GetLocalizedString("SCRIPT_EVENT_LABEL");
            ScriptStatusLabel.Content = Localization.GetLocalizedString("SCRIPT_STATUS_LABEL");

            // Keyboard focus lands on the inner text area, so it needs the label's name for screen readers.
            AutomationProperties.SetName(ScriptEditor.TextArea, ((string)ScriptLabel.Content).Replace("_", string.Empty));
            ScriptEditor.Options.ConvertTabsToSpaces = true;
            ScriptEditor.Options.IndentationSize = TabSize;
            SetResourceReference(KeywordBrushProperty, "CodeKeywordBrush");
            SetResourceReference(StringBrushProperty, "CodeStringBrush");
            SetResourceReference(CommentBrushProperty, "CodeCommentBrush");
            SetResourceReference(NumberBrushProperty, "CodeNumberBrush");
            RefreshHighlighting();

            EventSelector.SelectionChanged += EventSelector_SelectionChanged;
            AttachSelectedScript(EventSelector.SelectedItem as ScriptModel);
        }

        private void LoadScript_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (e.Parameter is not ScriptModel sm)
                return;

            var openFileDialog = new OpenFileDialog
            {
                Filter = ScriptFilter
            };

            if (openFileDialog.ShowDialog() == true && !string.IsNullOrEmpty(openFileDialog.FileName))
            {
                MessageBoxResult result = MessageBox.Show(Localization.GetLocalizedString("SCRIPT_OVERWRITE_MESSAGE"), Localization.GetLocalizedString("SCRIPT_OVERWRITE_TITLE"),
                                                          MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                if (result == MessageBoxResult.Yes)
                {
                    string script = File.ReadAllText(openFileDialog.FileName);
                    sm.Filename = openFileDialog.FileName;
                    sm.Script = script;
                }
            }
        }

        private void SaveScript_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (e.Parameter is not ScriptModel sm)
                return;

            // if we don't already have a filename, get one, otherwise just overwrite the one we have
            if (string.IsNullOrEmpty(sm.Filename))
            {
                var saveFileDialog = new SaveFileDialog
                {
                    Filter = ScriptFilter
                };

                if (saveFileDialog.ShowDialog() == true && !string.IsNullOrEmpty(saveFileDialog.FileName))
                {
                    sm.Filename = saveFileDialog.FileName;
                }
            }

            if (!string.IsNullOrEmpty(sm.Filename))
                File.WriteAllText(sm.Filename, sm.Script);
        }

        private void RevertScript_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (e.Parameter is not ScriptModel sm)
                return;

            MessageBoxResult result = MessageBox.Show(Localization.GetLocalizedString("SCRIPT_REVERT_MESSAGE"), Localization.GetLocalizedString("SCRIPT_REVERT_TITLE"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (result == MessageBoxResult.Yes)
            {
                sm.Script = File.ReadAllText(sm.Filename);
            }
        }

        private void RevertScript_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            if (e.Parameter is not ScriptModel sm)
                return;

            e.CanExecute = !string.IsNullOrEmpty(sm.Filename);
        }

        private async void ValidateScript_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (e.Parameter is not ScriptModel sm)
                return;

            if (sm.IsCompiling)
                return;

            if (sm.IsEnabled)
            {
                sm.DisableScript();
                return;
            }

            await sm.EnableScriptAsync<WebServiceCaptureScriptParams>();
        }

        private void ValidateScript_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            if (e.Parameter is not ScriptModel sm)
                return;

            e.CanExecute = !sm.IsCompiling && !string.IsNullOrEmpty(sm.Script);
        }

        private void ScriptErrorSelected_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (e.Parameter is not Diagnostic diag)
                return;

            FileLinePositionSpan lineSpan = diag.Location.GetLineSpan();

            // select the diagnostic's span, which may cover several lines
            int start = OffsetOf(lineSpan.StartLinePosition);
            int end = Math.Max(start, OffsetOf(lineSpan.EndLinePosition));
            ScriptEditor.Select(start, end - start);
            ScriptEditor.ScrollTo(ScriptEditor.Document.GetLineByOffset(start).LineNumber, lineSpan.StartLinePosition.Character + 1);
            ScriptEditor.Focus();
        }

        private int OffsetOf(LinePosition position)
        {
            // AvalonEdit lines and columns are 1-based; past-the-end columns resolve to the end of the line.
            int line = Math.Clamp(position.Line + 1, 1, ScriptEditor.Document.LineCount);
            return ScriptEditor.Document.GetOffset(line, position.Character + 1);
        }

        private void LoadSaveScript_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = e.Parameter is ScriptModel sm &&
                !sm.IsEnabled &&
                !sm.IsCompiling;
        }

        private void EventSelector_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e)
        {
            AttachSelectedScript(EventSelector.SelectedItem as ScriptModel);
            CommandManager.InvalidateRequerySuggested();
        }

        private void AttachSelectedScript(ScriptModel script)
        {
            if (ReferenceEquals(_selectedScript, script))
                return;

            if (_selectedScript != null)
            {
                PropertyChangedEventManager.RemoveHandler(
                    _selectedScript,
                    SelectedScript_PropertyChanged,
                    string.Empty);
            }

            _selectedScript = script;
            if (_selectedScript != null)
            {
                PropertyChangedEventManager.AddHandler(
                    _selectedScript,
                    SelectedScript_PropertyChanged,
                    string.Empty);
            }

            // A different script starts with fresh undo history, so undo never restores another script's text.
            SetEditorText(_selectedScript?.Script ?? string.Empty);
        }

        private void SelectedScript_PropertyChanged(
            object sender,
            PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName) ||
                e.PropertyName is nameof(ScriptModel.IsEnabled) or
                    nameof(ScriptModel.IsCompiling) or
                    nameof(ScriptModel.Script) or
                    nameof(ScriptModel.Filename))
            {
                CommandManager.InvalidateRequerySuggested();
            }

            // Load and Revert replace the script on the model; the editor's own edits are already shown.
            if ((string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(ScriptModel.Script)) &&
                !_updatingText &&
                ReferenceEquals(sender, _selectedScript))
            {
                string script = _selectedScript.Script ?? string.Empty;
                if (!string.Equals(ScriptEditor.Text, script, StringComparison.Ordinal))
                    SetEditorText(script);
            }
        }

        private void SetEditorText(string text)
        {
            _updatingText = true;
            try
            {
                ScriptEditor.Text = text;
                ScriptEditor.Document.UndoStack.ClearAll();
            }
            finally
            {
                _updatingText = false;
            }
        }

        private void ScriptEditor_TextChanged(object sender, EventArgs e)
        {
            if (_updatingText || _selectedScript == null)
                return;

            _updatingText = true;
            try
            {
                _selectedScript.Script = ScriptEditor.Text;
            }
            finally
            {
                _updatingText = false;
            }
        }

        private static void SyntaxBrushChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e) =>
            ((ScriptEditorView)sender).RefreshHighlighting();

        private void RefreshHighlighting()
        {
            if (ScriptEditor == null)
                return;

            // The theme's code colors; until they resolve, code is drawn in the editor's text color.
            Color Of(DependencyProperty property) =>
                (GetValue(property) as SolidColorBrush ?? ScriptEditor.Foreground as SolidColorBrush)?.Color ?? SystemColors.WindowTextColor;
            ScriptEditor.SyntaxHighlighting = CreateCSharpHighlighting(
                Of(KeywordBrushProperty), Of(StringBrushProperty), Of(CommentBrushProperty), Of(NumberBrushProperty));
        }

        // AvalonEdit's C# definition hard-codes light-background colors (Navy, Pink, Black, ...), so each category is
        // recolored from the theme before the definition is built.
        private static IHighlightingDefinition CreateCSharpHighlighting(Color keyword, Color text, Color comment, Color number)
        {
            using Stream stream = typeof(HighlightingManager).Assembly.GetManifestResourceStream(CSharpSyntaxResource)
                ?? throw new InvalidOperationException($"Missing AvalonEdit resource {CSharpSyntaxResource}.");
            using XmlReader reader = XmlReader.Create(stream);
            XshdSyntaxDefinition syntax = HighlightingLoader.LoadXshd(reader);
            foreach (XshdColor color in syntax.Elements.OfType<XshdColor>())
            {
                color.Foreground = color.Name switch
                {
                    "Comment" or "Preprocessor" => new SimpleHighlightingBrush(comment),
                    "String" or "Char" => new SimpleHighlightingBrush(text),
                    "NumberLiteral" => new SimpleHighlightingBrush(number),
                    // drawn in the editor's text color
                    "Punctuation" or "MethodCall" or "StringInterpolation" => null,
                    _ => new SimpleHighlightingBrush(keyword)
                };
                color.Background = null;
            }
            return HighlightingLoader.Load(syntax, HighlightingManager.Instance);
        }

        private void TreeViewItem_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            // always set focus back to the editor, even if we bail out below
            ScriptEditor.Focus();

            if (sender is not TreeViewItem tvi)
                return;

            if (!tvi.IsSelected)
                return;

            if (tvi.Tag is not ScriptTypeInfo sti)
                return;

            object parent;
            DependencyObject child = tvi;
            string path = sti.Name;

            do
            {
                parent = VisualTreeHelper.GetParent(child);
                if (parent is TreeViewItem parentTvi)
                {
                    if (parentTvi.Tag is ScriptTypeInfo parentSti)
                        path = path.Insert(0, $"{parentSti.Name}.");
                }

                child = parent as DependencyObject;
            } while (parent != null);

            // TODO / FIXME: this is a hack to make WebCapture scriptiong work better,
            // and likely would be incorrect for other scripting usage.  It assumes the
            // "base" parameter object is named "Params".  Bleech.
            // Overall, this + ScriptTypeCollection/ScriptTypeInfo should be rewritten
            // to better setup the parent/child relationship.
            if (!path.StartsWith("Params."))
                path = "Params." + path;

            // replace the selection (or insert at the caret) and leave the caret after the path
            ScriptEditor.TextArea.Selection.ReplaceSelectionWithText(path);
        }
    }
}
