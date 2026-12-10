// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using XMAT.Operations;
using XMAT.Operations.Inspection;

namespace XMAT.WebServiceCapture
{
    public class JsonTreeViewItem : INotifyPropertyChanged
    {
        public JsonTreeViewItem()
        {
            JsonTreeViewItems = new ObservableCollection<JsonTreeViewItem>();
        }

        public string PropertyDescriptor { get; set; }

        public ObservableCollection<JsonTreeViewItem> JsonTreeViewItems { get; }

        // Collapsed unless the tree expands it (BodyPreviewDisplay.Tree), so a large document never expands every node.
        private bool _autoExpandJson;
        public bool AutoExpandJson
        {
            get { return _autoExpandJson; }
            set { _autoExpandJson = value; RaisePropertyChange(); }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        public void RaisePropertyChange([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>
    /// Interaction logic for RequestResponseView.xaml
    /// </summary>
    /// <remarks>
    /// The Body and JSON tabs show one bounded preview of the body (BodyPreviewOperation), made off the UI thread
    /// whenever the headers, the body or its framing change and only while the view is loaded (BodyPreviewPipeline).
    /// </remarks>
    public partial class RequestResponseView : UserControl, IBodyPreviewTarget
    {
        private const string JsonSyntaxResource = "ICSharpCode.AvalonEdit.Highlighting.Resources.Json.xshd";
        private readonly BodyPreviewPipeline _preview;
        private readonly FoldingManager _folding;
        private IHighlightingDefinition _jsonHighlighting;
        private bool _isJson;

        private static readonly DependencyProperty KeywordBrushProperty = DependencyProperty.Register(
            "KeywordBrush", typeof(SolidColorBrush), typeof(RequestResponseView),
            new PropertyMetadata(null, SyntaxBrushChanged));
        private static readonly DependencyProperty StringBrushProperty = DependencyProperty.Register(
            "StringBrush", typeof(SolidColorBrush), typeof(RequestResponseView),
            new PropertyMetadata(null, SyntaxBrushChanged));
        private static readonly DependencyProperty NumberBrushProperty = DependencyProperty.Register(
            "NumberBrush", typeof(SolidColorBrush), typeof(RequestResponseView),
            new PropertyMetadata(null, SyntaxBrushChanged));
        private static readonly DependencyProperty FoldingBrushProperty = DependencyProperty.Register(
            "FoldingBrush", typeof(SolidColorBrush), typeof(RequestResponseView),
            new PropertyMetadata(null, FoldingBrushChanged));

        public static readonly DependencyProperty HeaderContentProperty =
            DependencyProperty.Register(nameof(HeaderContent), typeof(object), typeof(RequestResponseView));

        public object HeaderContent
        {
            get => GetValue(HeaderContentProperty);
            set => SetValue(HeaderContentProperty, value);
        }

        public string Title
        {
            get { return (string)GetValue(TitleProperty); }
            set { SetValue(TitleProperty, value); }
        }

        // Using a DependencyProperty as the backing store for Title.  This enables animation, styling, binding, etc...
        public static readonly DependencyProperty TitleProperty =
            DependencyProperty.Register("Title", typeof(string), typeof(RequestResponseView));

        public string FirstLineAndHeaders
        {
            get { return (string)GetValue(FirstLineAndHeadersProperty); }
            set { SetValue(FirstLineAndHeadersProperty, value); }
        }

        // Using a DependencyProperty as the backing store for FirstLineAndHeaders.  This enables animation, styling, binding, etc...
        public static readonly DependencyProperty FirstLineAndHeadersProperty =
            DependencyProperty.Register("FirstLineAndHeaders", typeof(string), typeof(RequestResponseView));

        public Dictionary<string, string> HeaderDictionary
        {
            get { return (Dictionary<string, string>)GetValue(HeaderDictionaryProperty); }
            set { SetValue(HeaderDictionaryProperty, value); }
        }

        // Using a DependencyProperty as the backing store for HeaderDictionary.  This enables animation, styling, binding, etc...
        public static readonly DependencyProperty HeaderDictionaryProperty =
            DependencyProperty.Register(
                "HeaderDictionary",
                typeof(Dictionary<string, string>),
                typeof(RequestResponseView),
                new PropertyMetadata(null, OnPreviewInputChanged));

        public byte[] BodyBytes
        {
            get { return (byte[])GetValue(BodyBytesProperty); }
            set { SetValue(BodyBytesProperty, value); }
        }

        // Using a DependencyProperty as the backing store for BodyBytes.  This enables animation, styling, binding, etc...
        public static readonly DependencyProperty BodyBytesProperty =
           DependencyProperty.Register(
               "BodyBytes",
               typeof(byte[]),
               typeof(RequestResponseView),
               new PropertyMetadata(null, OnPreviewInputChanged));

        // Whether the body is as the HTTP stack delivered it, its transfer framing already removed: the rows of the
        // Replays tab and the composer's response. Its Transfer-Encoding is then never decoded again; a captured or
        // imported body's chunked framing is decoded only when it parses (BodyFraming).
        public bool BodyIsDecoded
        {
            get => (bool)GetValue(BodyIsDecodedProperty);
            set => SetValue(BodyIsDecodedProperty, value);
        }

        public static readonly DependencyProperty BodyIsDecodedProperty =
            DependencyProperty.Register(
                nameof(BodyIsDecoded),
                typeof(bool),
                typeof(RequestResponseView),
                new PropertyMetadata(false, OnPreviewInputChanged));

        // Whether the body is a request's rather than a response's. Only that side's own body-not-kept marker says that
        // XMAT did not keep an empty body: a stored head can come from the peer, so the other side's marker says
        // nothing.
        public bool IsRequestBody
        {
            get => (bool)GetValue(IsRequestBodyProperty);
            set => SetValue(IsRequestBodyProperty, value);
        }

        public static readonly DependencyProperty IsRequestBodyProperty =
            DependencyProperty.Register(
                nameof(IsRequestBody),
                typeof(bool),
                typeof(RequestResponseView),
                new PropertyMetadata(false, OnPreviewInputChanged));

        // A note about the captured message, such as a truncated capture; hidden when empty.
        public string Notice
        {
            get => (string)GetValue(NoticeProperty);
            set => SetValue(NoticeProperty, value);
        }

        public static readonly DependencyProperty NoticeProperty =
            DependencyProperty.Register(nameof(Notice), typeof(string), typeof(RequestResponseView));

        // Trailer lines that followed the body; their section is hidden when empty. The section takes the look's
        // inspector text style, so its visibility is set here rather than by a style of its own.
        public string Trailers
        {
            get => (string)GetValue(TrailersProperty);
            set => SetValue(TrailersProperty, value);
        }

        public static readonly DependencyProperty TrailersProperty =
            DependencyProperty.Register(nameof(Trailers), typeof(string), typeof(RequestResponseView),
                new PropertyMetadata(null, (view, e) => ((RequestResponseView)view).TrailersText.Visibility =
                    string.IsNullOrEmpty((string)e.NewValue) ? Visibility.Collapsed : Visibility.Visible));

        public RequestResponseView()
        {
            _preview = new BodyPreviewPipeline(this);
            InitializeComponent();

            HeadersTab.Header = Localization.GetLocalizedString("WEBCAP_REQRES_TAB_HEADERS");
            BodyTab.Header = Localization.GetLocalizedString("WEBCAP_REQRES_TAB_BODY");
            JsonTab.Header = Localization.GetLocalizedString("WEBCAP_REQRES_TAB_JSON");
            AutomationProperties.SetName(JsonTree, Localization.GetLocalizedString("A11Y_JSON_TREE"));
            TrailersLabel.Text = Localization.GetLocalizedString("WEBCAP_REQRES_TRAILERS");
            ExpandJsonButton.Content = Localization.GetLocalizedString("BODY_PREVIEW_EXPAND_ALL");
            CollapseJsonButton.Content = Localization.GetLocalizedString("BODY_PREVIEW_COLLAPSE_ALL");
            AutomationProperties.SetName(BodyEditor.TextArea, Localization.GetLocalizedString("A11Y_BODY_PREVIEW"));
            AutomationProperties.SetHelpText(BodyEditor.TextArea, Localization.GetLocalizedString("A11Y_BODY_PREVIEW_HELP"));
            BodyEditor.Options.EnableHyperlinks = false;
            BodyEditor.Options.EnableEmailHyperlinks = false;
            BodyEditor.Document.UndoStack.SizeLimit = 0;
            PlainTextCopy.Install(BodyEditor.TextArea);
            _folding = FoldingManager.Install(BodyEditor.TextArea);
            // Keep AvalonEdit's manager wiring; only the placeholder renderer needs per-editor theme colors.
            BodyEditor.TextArea.TextView.ElementGenerators.Insert(0, new JsonBodyFolding.MarkerGenerator(_folding));
            SetResourceReference(KeywordBrushProperty, "CodeKeywordBrush");
            SetResourceReference(StringBrushProperty, "CodeStringBrush");
            SetResourceReference(NumberBrushProperty, "CodeNumberBrush");
            SetResourceReference(FoldingBrushProperty, "TextPrimaryBrush");

            Loaded += (_, _) => StartPreviews();
            Unloaded += (_, _) => StopPreview();
        }

        // Runs this view's previews (BodyPreviewPipeline.Runner); tests replace it to decide when previews complete.
        internal Func<BodyPreviewRequest, CancellationToken, Task<OperationResult<BodyPreview>>> PreviewRunner
        {
            get => _preview.Runner;
            set => _preview.Runner = value;
        }

        // Stops previewing: the preview in progress is cancelled and its result never shown. The view does so when it
        // is unloaded or the application exits, and a window that closes calls it at once.
        internal void StopPreview()
        {
            Dispatcher.ShutdownStarted -= Dispatcher_ShutdownStarted;
            _preview.Deactivate();
        }

        private void StartPreviews()
        {
            if (Dispatcher.HasShutdownStarted)
            {
                return;
            }

            Dispatcher.ShutdownStarted -= Dispatcher_ShutdownStarted;
            Dispatcher.ShutdownStarted += Dispatcher_ShutdownStarted;
            _preview.Activate();
        }

        private void Dispatcher_ShutdownStarted(object sender, EventArgs e) => StopPreview();

        private static void OnPreviewInputChanged(DependencyObject view, DependencyPropertyChangedEventArgs e) =>
            ((RequestResponseView)view)._preview.InputChanged();

        // The same dictionary, body array, framing and side are the same input.
        object IBodyPreviewTarget.InputIdentity =>
            HeaderDictionary == null && BodyBytes == null
                ? null
                : (object)(HeaderDictionary, BodyBytes, BodyIsDecoded, IsRequestBody);

        BodyPreviewRequest IBodyPreviewTarget.CreateRequest() =>
            BodyPreviewRequest.FromHeaders(
                HeaderDictionary,
                BodyBytes ?? Array.Empty<byte>(),
                IsRequestBody ? BodyPreviewSide.Request : BodyPreviewSide.Response,
                BodyIsDecoded ? BodyFraming.Decoded : BodyFraming.Advisory);

        void IBodyPreviewTarget.ShowNothing() => Show(null, null, null, null);

        void IBodyPreviewTarget.ShowPending() =>
            Show(BodyPreviewDisplay.Pending, BodyPreviewDisplay.Pending, null, null);

        void IBodyPreviewTarget.ShowFailure() => Show(BodyPreviewDisplay.Failed, BodyPreviewDisplay.Failed, null, null);

        void IBodyPreviewTarget.ShowPreview(BodyPreview preview)
        {
            string message = BodyPreviewDisplay.Message(preview, "BODY_PREVIEW_EMPTY");
            Show(message, BodyPreviewDisplay.JsonMessage(preview, message), preview.Text, preview.JsonDocuments, preview.TextKind);
        }

        void IBodyPreviewTarget.Post(Action action) =>
            _ = Dispatcher.InvokeAsync(action, DispatcherPriority.Background);

        private void Show(string message, string jsonMessage, string text, IReadOnlyList<BodyPreviewNode> documents,
            BodyPreviewTextKind kind = BodyPreviewTextKind.None)
        {
            ShowMessage(BodyMessage, message);
            ShowMessage(JsonMessage, jsonMessage);
            _folding.Clear();
            BodyEditor.Text = text ?? string.Empty;
            _isJson = kind == BodyPreviewTextKind.Json;
            RefreshHighlighting();
            if (_isJson)
            {
                _folding.UpdateFoldings(JsonBodyFolding.Create(BodyEditor.Text), -1);
            }
            JsonFoldingTools.Visibility = _folding.AllFoldings.Any() ? Visibility.Visible : Visibility.Collapsed;
            JsonTree.ItemsSource = BodyPreviewDisplay.Tree(documents);
        }

        private static void SyntaxBrushChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
        {
            var view = (RequestResponseView)sender;
            view._jsonHighlighting = null;
            view.RefreshHighlighting();
        }

        private static void FoldingBrushChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
        {
            var view = (RequestResponseView)sender;
            if (view.BodyEditor == null)
                return;

            // AvalonEdit freezes its pens; snapshot High Contrast's dynamic colors without freezing shared resources.
            var brush = (Brush)((Brush)e.NewValue ?? SystemColors.WindowTextBrush).GetCurrentValueAsFrozen();
            FoldingMargin.SetFoldingMarkerBrush(view.BodyEditor, brush);
            FoldingMargin.SetSelectedFoldingMarkerBrush(view.BodyEditor, brush);
        }

        private void RefreshHighlighting()
        {
            if (BodyEditor == null)
                return;

            Color Of(DependencyProperty property) =>
                (GetValue(property) as SolidColorBrush ?? BodyEditor.Foreground as SolidColorBrush)?.Color ?? SystemColors.WindowTextColor;
            BodyEditor.SyntaxHighlighting = _isJson
                ? _jsonHighlighting ??= CreateJsonHighlighting(Of(KeywordBrushProperty), Of(StringBrushProperty), Of(NumberBrushProperty))
                : null;
        }

        private static IHighlightingDefinition CreateJsonHighlighting(Color keyword, Color text, Color number)
        {
            using Stream stream = typeof(HighlightingManager).Assembly.GetManifestResourceStream(JsonSyntaxResource)
                ?? throw new InvalidOperationException($"Missing AvalonEdit resource {JsonSyntaxResource}.");
            using XmlReader reader = XmlReader.Create(stream);
            XshdSyntaxDefinition syntax = HighlightingLoader.LoadXshd(reader);
            foreach (XshdColor color in syntax.Elements.OfType<XshdColor>())
            {
                color.Foreground = color.Name switch
                {
                    "String" => new SimpleHighlightingBrush(text),
                    "Number" => new SimpleHighlightingBrush(number),
                    "Punctuation" => null,
                    _ => new SimpleHighlightingBrush(keyword),
                };
                color.Background = null;
            }
            return HighlightingLoader.Load(syntax, HighlightingManager.Instance);
        }

        private void ExpandJson_Click(object sender, RoutedEventArgs e) => SetJsonFolded(false);

        private void CollapseJson_Click(object sender, RoutedEventArgs e) => SetJsonFolded(true);

        private void SetJsonFolded(bool folded)
        {
            foreach (FoldingSection section in _folding.AllFoldings)
            {
                section.IsFolded = folded;
            }
        }

        private void BodyEditor_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Tab && (Keyboard.Modifiers & ~ModifierKeys.Shift) == 0)
            {
                e.Handled = true;
                bool backwards = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                (backwards ? BodyEditor : (UIElement)BodyEditor.TextArea).MoveFocus(new TraversalRequest(backwards
                    ? FocusNavigationDirection.Previous
                    : FocusNavigationDirection.Next));
            }
        }

        private static void ShowMessage(TextBlock bar, string message)
        {
            bar.Text = message ?? string.Empty;
            bar.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
