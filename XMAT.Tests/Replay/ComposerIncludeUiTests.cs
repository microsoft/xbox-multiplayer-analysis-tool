// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using XMAT.Operations.Replay;
using XMAT.Operations.Storage;
using XMAT.Tests.Cli;
using XMAT.WebServiceCapture;
using static XMAT.Tests.Replay.IncludeTestSupport;

namespace XMAT.Tests.Replay
{
    // The composer's Resolve includes: only on request, and only for a body typed as text, its <@INCLUDE@> tokens
    // become the bytes of the files that they name, read once, off the UI thread, after one question that names every
    // file. The body is then held like an uploaded file, and is sent, saved and exported byte for byte; until then, and
    // whenever a resolution does not happen, the tokens are text. Requests go to loopback servers only, and files to
    // folders under the test output.
    [Collection(CaptureUiApplicationCollection.Name)]
    public class ComposerIncludeUiTests
    {
        private const string A = @"C:\data\a.bin";
        private const string B = @"C:\data\b.bin";

        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

        private static readonly Func<string, bool> NoQuestion =
            message => throw new Xunit.Sdk.XunitException("Nothing needs confirmation here: " + message);

        // Every path that a question names is shown whole: at most this many characters, each of which can be an
        // escape.
        private static readonly int ShownPathChars = IncludeTemplate.MaxPathChars * 6;

        private readonly CaptureUiApplicationFixture _application;

        public ComposerIncludeUiTests(CaptureUiApplicationFixture application)
        {
            _application = application;
        }

        static ComposerIncludeUiTests()
        {
            Localization.LoadLanguage("en-us");
        }

        // One question names every file, once each, by the spelling that it was first given; then each is read once,
        // off the UI thread, and the body is the resolved bytes, held like an uploaded file. Changing the files
        // afterwards changes nothing: a send, Save request as and Save as cURL script all take exactly those bytes, and
        // read nothing again.
        [Fact]
        public Task Resolving_AsksOnceNamingEveryFile_AndItsSnapshotIsSentSavedAndExportedByteForByte() =>
            _application.RunAsync(async () =>
            {
                string directory = FixtureDirectory();
                await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
                using var client = new RequestReplayClient();
                var questions = new List<string>();
                var window = RequestComposerWindow.ForNewRequest(client, Answer(questions, true));
                var reads = new List<(string Path, bool OnUiThread)>();
                var saved = new List<byte[]>();
                var exported = new List<byte[]>();
                byte[] a = { 0, 1, 2, 13, 10, 255 };
                byte[] b = "h\u00e9llo"u8.ToArray();
                try
                {
                    string first = Path.Join(directory, "a.bin");
                    string second = Path.Join(directory, "b.txt");
                    File.WriteAllBytes(first, a);
                    File.WriteAllBytes(second, b);
                    window.ReadIncludeFile = (path, maxBytes, token) =>
                    {
                        lock (reads)
                        {
                            reads.Add((path, window.Dispatcher.CheckAccess()));
                        }

                        return IncludeFiles.ReadAsync(path, maxBytes, token);
                    };
                    window.ChooseSavePath = () => Path.Join(directory, "request.xmat-request.json");
                    window.ChooseSaveContent = _ => new RequestSaveChoice(RequestFileProfile.Content);
                    window.PublishRequestFile = (_, write, _) =>
                    {
                        using var stream = new MemoryStream();
                        write(stream);
                        saved.Add(RequestFileReader.Read(stream.ToArray()).Content.Body);
                        return PrivateFilePublication.Published;
                    };
                    window.ChooseCurlScriptPath = () => Path.Join(directory, "request.ps1");
                    window.WriteCurlScript = (request, form, sidecar, stream, token) =>
                    {
                        exported.Add(request.Body.ToArray());
                        RequestCurlExporter.Write(request, form, sidecar, stream, token);
                    };
                    window.PublishCurlScript = (_, write, _) =>
                    {
                        write(Stream.Null);
                        return PrivateFilePublication.Published;
                    };
                    Find<TextBox>(window, "MethodBox").Text = "POST";
                    Find<TextBox>(window, "UrlBox").Text = server.Origin + "/upload";
                    string text = "a=" + Token(first) + "&b=" + Token(second, base64: true);
                    Find<TextBox>(window, "BodyBox").Text = text + "&again=" + Token(first.ToUpperInvariant());
                    byte[] expected = Concat(
                        "a="u8.ToArray(), a, "&b="u8.ToArray(), Encoding.ASCII.GetBytes(Convert.ToBase64String(b)),
                        "&again="u8.ToArray(), a);

                    await window.ResolveIncludesAsync();

                    Assert.Equal(new[] { Review(3, first, second) }, questions);
                    Assert.Equal(new[] { (first, false), (second, false) }, reads);
                    Assert.Equal(expected, Field<byte[]>(window, "_fileBody"));
                    Assert.Equal(Visibility.Collapsed, Find<TextBox>(window, "BodyBox").Visibility);
                    Assert.Equal(
                        Words("COMPOSER_BODY_INCLUDES", Words("COMPOSER_INCLUDES_FILES", 2), expected.LongLength),
                        Find<TextBlock>(window, "BodyFileText").Text);
                    Assert.Equal(Words("COMPOSER_INCLUDES_RESOLVED", 3, 2, expected.LongLength), Status(window));
                    File.WriteAllBytes(first, "changed after resolving"u8.ToArray());
                    File.Delete(second);

                    await window.SendAsync();
                    await window.SaveRequestAsync();
                    await window.SaveCurlScriptAsync();

                    Assert.Equal(expected, Assert.Single(server.Requests).Body);
                    Assert.Equal(expected, Assert.Single(saved));
                    Assert.Equal(expected, Assert.Single(exported));
                    Assert.Equal(2, reads.Count);
                }
                finally
                {
                    window.Close();
                    Directory.Delete(directory, recursive: true);
                }
            });

        // Until the user resolves them, tokens are text: a send, a saved request and a cURL export carry them as typed,
        // and nothing reads the file that they name.
        [Fact]
        public Task UntilResolved_TheTokensAreSentSavedAndExportedAsTyped() => _application.RunAsync(async () =>
        {
            string directory = FixtureDirectory();
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            using var client = new RequestReplayClient();
            var window = RequestComposerWindow.ForNewRequest(client, _ => true);
            var saved = new List<byte[]>();
            var exported = new List<byte[]>();
            try
            {
                string secret = Path.Join(directory, "secret.txt");
                File.WriteAllText(secret, "file contents that must not be sent");
                window.ReadIncludeFile = (_, _, _) => throw new Xunit.Sdk.XunitException("Nothing resolves here.");
                window.ChooseSavePath = () => Path.Join(directory, "request.xmat-request.json");
                window.ChooseSaveContent = _ => new RequestSaveChoice(RequestFileProfile.Content);
                window.PublishRequestFile = (_, write, _) =>
                {
                    using var stream = new MemoryStream();
                    write(stream);
                    saved.Add(RequestFileReader.Read(stream.ToArray()).Content.Body);
                    return PrivateFilePublication.Published;
                };
                window.CopyText = _ => { };
                window.WriteCurlScript = (request, form, sidecar, stream, token) =>
                {
                    exported.Add(request.Body.ToArray());
                    RequestCurlExporter.Write(request, form, sidecar, stream, token);
                };
                string text = Token(secret) + Token(secret, base64: true);
                Find<TextBox>(window, "MethodBox").Text = "POST";
                Find<TextBox>(window, "UrlBox").Text = server.Origin + "/upload";
                Find<TextBox>(window, "BodyBox").Text = text;

                await window.SendAsync();
                await window.SaveRequestAsync();
                await window.CopyAsCurlAsync();

                byte[] typed = Encoding.UTF8.GetBytes(text);
                Assert.Equal(typed, Assert.Single(server.Requests).Body);
                Assert.Equal(typed, Assert.Single(saved));
                Assert.Equal(typed, Assert.Single(exported));
            }
            finally
            {
                window.Close();
                Directory.Delete(directory, recursive: true);
            }
        });

        // A template that cannot be resolved asks nothing and reads nothing, and the body stays as typed: one without
        // tokens, one with a token that is not whole or in another case, one with too many tokens, or text that is not
        // valid Unicode. The status says why, naming a token by its number.
        [Theory]
        [InlineData("none")]
        [InlineData("malformed")]
        [InlineData("lowercase")]
        [InlineData("too-many")]
        [InlineData("invalid-text")]
        public Task ATemplateThatCannotBeResolved_AsksAndReadsNothing_AndKeepsTheText(string kind) =>
            _application.RunAsync(async () =>
            {
                var window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
                int reads = 0;
                window.ReadIncludeFile = (_, _, _) =>
                {
                    Interlocked.Increment(ref reads);
                    return Task.FromResult(new ReplayBodyRead(new byte[] { 1 }, null));
                };
                try
                {
                    string text = kind switch
                    {
                        "none" => "plain text",
                        "malformed" => Token(A) + "<@INCLUDE *relative.bin*@>",
                        "lowercase" => "<@include *" + A + "*@>",
                        "too-many" => string.Concat(Enumerable.Repeat(Token(A), 129)),
                        _ => Token(A) + "\uD800",
                    };
                    Find<TextBox>(window, "BodyBox").Text = text;

                    await window.ResolveIncludesAsync();

                    Assert.Equal(
                        kind switch
                        {
                            "none" => Words("COMPOSER_INCLUDES_NONE"),
                            "malformed" => Words("COMPOSER_INCLUDES_MALFORMED", 2),
                            "lowercase" => Words("COMPOSER_INCLUDES_MALFORMED", 1),
                            "too-many" => Words("COMPOSER_INCLUDES_TOO_MANY"),
                            _ => Words("COMPOSER_INCLUDES_INVALID_TEXT"),
                        },
                        Status(window));
                    Assert.Equal(0, reads);
                    Assert.Equal(text, Find<TextBox>(window, "BodyBox").Text);
                    Assert.Equal(Visibility.Visible, Find<TextBox>(window, "BodyBox").Visibility);
                    Assert.Null(Field<byte[]>(window, "_fileBody"));
                    Assert.True(Find<Button>(window, "ResolveIncludesButton").IsEnabled);
                }
                finally
                {
                    window.Close();
                }
            });

        // A body is a template of at most 64 MiB of UTF-8, counted before anything is encoded or asked: exactly 64 MiB,
        // with its token, gets the question, and a byte more is refused before it, reading nothing. The text is mostly
        // three-byte characters, so that the editor holds as few characters as 64 MiB of UTF-8 can be.
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public Task ATemplateOver64MiB_IsRefusedBeforeTheQuestion(int over) => _application.RunAsync(async () =>
        {
            var questions = new List<string>();
            var window = RequestComposerWindow.ForNewRequest(
                confirm: over == 0 ? Answer(questions, false) : NoQuestion);
            window.ReadIncludeFile = (_, _, _) => throw new Xunit.Sdk.XunitException("Nothing is read here.");
            try
            {
                string text = Utf8Text(IncludeTemplate.MaxTemplateBytes + over, Token(A));
                var body = Find<TextBox>(window, "BodyBox");
                body.Text = text;

                await window.ResolveIncludesAsync();

                Assert.Equal(over == 0 ? new[] { Review(1, A) } : Array.Empty<string>(), questions);
                Assert.Equal(
                    Words(over == 0 ? "COMPOSER_INCLUDES_DECLINED" : "COMPOSER_INCLUDES_TEMPLATE_TOO_LARGE"),
                    Status(window));
                Assert.True(string.Equals(text, body.Text, StringComparison.Ordinal), "The body changed.");
                Assert.Null(Field<byte[]>(window, "_fileBody"));
            }
            finally
            {
                window.Close();
            }
        });

        // Declining, Cancel, the default, reads nothing and keeps the text, which a send then sends as typed: declining
        // is no expansion, and a send never expands by itself.
        [Fact]
        public Task DecliningTheQuestion_ReadsNothing_AndASendSendsTheTextAsTyped() => _application.RunAsync(async () =>
        {
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            using var client = new RequestReplayClient();
            var answers = new Queue<bool>(new[] { false, true });
            var questions = new List<string>();
            var window = RequestComposerWindow.ForNewRequest(client, message =>
            {
                questions.Add(message);
                return answers.Dequeue();
            });
            int reads = 0;
            window.ReadIncludeFile = (_, _, _) =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult(new ReplayBodyRead(new byte[] { 1 }, null));
            };
            try
            {
                string text = "x" + Token(A);
                Find<TextBox>(window, "MethodBox").Text = "POST";
                Find<TextBox>(window, "UrlBox").Text = server.Origin + "/upload";
                Find<TextBox>(window, "BodyBox").Text = text;

                await window.ResolveIncludesAsync();

                Assert.Single(questions);
                Assert.Equal(0, reads);
                Assert.Equal(Words("COMPOSER_INCLUDES_DECLINED"), Status(window));
                Assert.Equal(text, Find<TextBox>(window, "BodyBox").Text);

                await window.SendAsync();

                Assert.Equal(Encoding.UTF8.GetBytes(text), Assert.Single(server.Requests).Body);
                Assert.Equal(0, reads);
            }
            finally
            {
                window.Close();
            }
        });

        // A file that cannot be read resolves nothing: the body stays as typed, no later file is read, and the status
        // says why, without naming the file.
        [Theory]
        [InlineData(ReplayBodyFile.NotFoundCode, "COMPOSER_INCLUDES_NOT_FOUND")]
        [InlineData(ReplayBodyFile.UnreadableCode, "COMPOSER_INCLUDES_UNREADABLE")]
        [InlineData(ReplayBodyFile.TooLargeCode, "COMPOSER_INCLUDES_TOO_LARGE")]
        [InlineData(IncludeCodes.UnsupportedFile, "COMPOSER_INCLUDES_UNSUPPORTED_FILE")]
        public Task AFileThatCannotBeRead_ResolvesNothing_AndTheStatusSaysWhy(string code, string key) =>
            _application.RunAsync(async () =>
            {
                var window = RequestComposerWindow.ForNewRequest(confirm: _ => true);
                var reads = new List<string>();
                window.ReadIncludeFile = (path, _, _) =>
                {
                    lock (reads)
                    {
                        reads.Add(path);
                    }

                    return Task.FromResult(ReplayBodyRead.Failed(code));
                };
                try
                {
                    string text = Token(A) + Token(B);
                    Find<TextBox>(window, "BodyBox").Text = text;

                    await window.ResolveIncludesAsync();

                    Assert.Equal(Words(key), Status(window));
                    Assert.Equal(new[] { A }, reads);
                    Assert.Equal(text, Find<TextBox>(window, "BodyBox").Text);
                    Assert.Null(Field<byte[]>(window, "_fileBody"));
                }
                finally
                {
                    window.Close();
                }
            });

        // The files are read through XMAT's guarded read: a junction on the way to a file is refused, and the file
        // behind it is never read, although the user allowed its path.
        [Fact]
        public Task AJunctionOnTheWayToAFile_IsRefused_AndNothingBehindItIsRead() => _application.RunAsync(async () =>
        {
            string directory = FixtureDirectory();
            var window = RequestComposerWindow.ForNewRequest(confirm: _ => true);
            try
            {
                string real = Directory.CreateDirectory(Path.Join(directory, "real")).FullName;
                File.WriteAllBytes(Path.Join(real, "a.bin"), new byte[] { 1 });
                Links.Junction(Path.Join(directory, "link"), real);
                string text = Token(Path.Join(directory, "link", "a.bin"));
                Find<TextBox>(window, "BodyBox").Text = text;

                await window.ResolveIncludesAsync();

                Assert.Equal(Words("COMPOSER_INCLUDES_UNSUPPORTED_FILE"), Status(window));
                Assert.Equal(text, Find<TextBox>(window, "BodyBox").Text);
                Assert.Null(Field<byte[]>(window, "_fileBody"));
            }
            finally
            {
                window.Close();
                Links.Remove(Path.Join(directory, "link"));
                Directory.Delete(directory, recursive: true);
            }
        });

        // Cancel request or closing the window stops the reads, which see the cancellation; a result that arrives after
        // Cancel request is dropped. Either way the body stays as typed.
        [Theory]
        [InlineData("cancel")]
        [InlineData("close")]
        [InlineData("late")]
        public Task StoppingWhileFilesAreRead_ResolvesNothing(string stop) => _application.RunAsync(async () =>
        {
            var window = RequestComposerWindow.ForNewRequest(confirm: _ => true);
            bool closed = false;
            bool sawCancel = false;
            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.ReadIncludeFile = async (_, _, token) =>
            {
                reading.TrySetResult();
                if (stop == "late")
                {
                    window.Dispatcher.Invoke(window.CancelSend);
                    return new ReplayBodyRead(new byte[] { 1 }, null);
                }

                await UntilCancelledAsync(token);
                sawCancel = token.IsCancellationRequested;
                token.ThrowIfCancellationRequested();
                return new ReplayBodyRead(new byte[] { 1 }, null);
            };
            try
            {
                string text = Token(A);
                Find<TextBox>(window, "BodyBox").Text = text;

                Task resolving = window.ResolveIncludesAsync();
                await reading.Task.WaitAsync(Patience);
                if (stop == "cancel")
                {
                    window.CancelSend();
                }
                else if (stop == "close")
                {
                    window.Close();
                    closed = true;
                }

                await resolving.WaitAsync(Patience);

                Assert.Equal(text, Find<TextBox>(window, "BodyBox").Text);
                Assert.Null(Field<byte[]>(window, "_fileBody"));
                Assert.Equal(stop != "late", sawCancel);
                if (!closed)
                {
                    Assert.Equal(Words("COMPOSER_INCLUDES_CANCELLED"), Status(window));
                    Assert.True(Find<Button>(window, "ResolveIncludesButton").IsEnabled);
                }
            }
            finally
            {
                if (!closed)
                {
                    window.Close();
                }
            }
        });

        // An edit while the question is asked makes the answer stale: nothing is read, and the edit stays.
        [Fact]
        public Task AnEditWhileTheQuestionIsAsked_ReadsNothing_AndKeepsTheEdit() => _application.RunAsync(async () =>
        {
            RequestComposerWindow window = null;
            window = RequestComposerWindow.ForNewRequest(confirm: _ =>
            {
                Find<TextBox>(window, "BodyBox").Text = "edited while asked";
                return true;
            });
            int reads = 0;
            window.ReadIncludeFile = (_, _, _) =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult(new ReplayBodyRead(new byte[] { 1 }, null));
            };
            try
            {
                Find<TextBox>(window, "BodyBox").Text = Token(A);

                await window.ResolveIncludesAsync();

                Assert.Equal(0, reads);
                Assert.Equal("edited while asked", Find<TextBox>(window, "BodyBox").Text);
                Assert.Null(Field<byte[]>(window, "_fileBody"));
                Assert.Equal(Words("COMPOSER_INCLUDES_STALE"), Status(window));
            }
            finally
            {
                window.Close();
            }
        });

        // An edit while the files are read makes the resolution stale: it is dropped when it arrives, and the edit
        // stays.
        [Fact]
        public Task AnEditWhileFilesAreRead_DropsTheResolution() => _application.RunAsync(async () =>
        {
            var window = RequestComposerWindow.ForNewRequest(confirm: _ => true);
            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.ReadIncludeFile = async (_, _, _) =>
            {
                reading.TrySetResult();
                await release.Task;
                return new ReplayBodyRead(new byte[] { 1 }, null);
            };
            try
            {
                Find<TextBox>(window, "BodyBox").Text = Token(A);

                Task resolving = window.ResolveIncludesAsync();
                await reading.Task.WaitAsync(Patience);
                Find<TextBox>(window, "BodyBox").Text = "edited while read";
                release.SetResult();
                await resolving.WaitAsync(Patience);

                Assert.Equal("edited while read", Find<TextBox>(window, "BodyBox").Text);
                Assert.Null(Field<byte[]>(window, "_fileBody"));
                Assert.Equal(Words("COMPOSER_INCLUDES_STALE"), Status(window));
            }
            finally
            {
                window.Close();
            }
        });

        // Resolve includes is for a body typed as text in Parsed mode, and says why otherwise, also while disabled:
        // Base64, a body held as bytes, such as an uploaded file, and Raw mode. In Raw mode it does nothing.
        [Fact]
        public Task ResolveIncludes_IsForABodyTypedAsText_AndSaysWhyOtherwise() => _application.RunAsync(async () =>
        {
            var window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
            window.ReadIncludeFile = (_, _, _) => throw new Xunit.Sdk.XunitException("Nothing is read here.");
            window.ChooseBodyFile = () => Path.Join(AppContext.BaseDirectory, "upload.bin");
            window.ReadBodyFile = (_, _) => Task.FromResult(new ReplayBodyRead(new byte[] { 1 }, null));
            try
            {
                var button = Find<Button>(window, "ResolveIncludesButton");
                Assert.Equal(Words("COMPOSER_RESOLVE_INCLUDES"), button.Content);
                Assert.True(ToolTipService.GetShowOnDisabled(button));
                AssertAvailable(button, true, "COMPOSER_RESOLVE_INCLUDES_HINT");

                Find<CheckBox>(window, "Base64Box").IsChecked = true;
                AssertAvailable(button, false, "COMPOSER_INCLUDES_TEXT_ONLY");
                Find<CheckBox>(window, "Base64Box").IsChecked = false;
                AssertAvailable(button, true, "COMPOSER_RESOLVE_INCLUDES_HINT");

                await window.UploadBodyAsync();
                AssertAvailable(button, false, "COMPOSER_INCLUDES_TEXT_ONLY");
                window.ClearBody();
                AssertAvailable(button, true, "COMPOSER_RESOLVE_INCLUDES_HINT");

                Find<TextBox>(window, "UrlBox").Text = "http://127.0.0.1:9/x";
                Find<TextBox>(window, "HeadersBox").Text = "";
                var version = Find<ComboBox>(window, "HttpVersionBox");
                version.SelectedItem = version.Items.Cast<ComboBoxItem>()
                    .Single(item => ReplayHttpVersion.Http11.Equals(item.Tag));
                await window.SwitchModeAsync();
                Assert.Equal(RequestComposerWindow.ComposerMode.Raw, window.Mode);
                AssertAvailable(button, false, "COMPOSER_RAW_OFF_RESOLVE_INCLUDES");
                string status = Status(window);
                await window.ResolveIncludesAsync();
                Assert.Equal(status, Status(window));

                await window.SwitchModeAsync();
                AssertAvailable(button, true, "COMPOSER_RESOLVE_INCLUDES_HINT");
            }
            finally
            {
                window.Close();
            }
        });

        // A resolved body is held like an uploaded file: the editor and Base64 give way to its description, the whole
        // 64 MiB is offered to its file, and Clear body removes it, after which the text can be resolved again.
        [Fact]
        public Task AResolvedBody_IsHeldLikeAnUpload_AndClearBodyRemovesIt() => _application.RunAsync(async () =>
        {
            var window = RequestComposerWindow.ForNewRequest(confirm: _ => true);
            var offers = new List<long>();
            window.ReadIncludeFile = (_, maxBytes, _) =>
            {
                lock (offers)
                {
                    offers.Add(maxBytes);
                }

                return Task.FromResult(new ReplayBodyRead(new byte[] { 1, 2 }, null));
            };
            try
            {
                Find<TextBox>(window, "BodyBox").Text = "xy" + Token(A);

                await window.ResolveIncludesAsync();

                Assert.Equal(new[] { ReplayBodyFile.MaxBytes - 2 }, offers);
                Assert.Equal(new byte[] { (byte)'x', (byte)'y', 1, 2 }, Field<byte[]>(window, "_fileBody"));
                Assert.Equal(Visibility.Collapsed, Find<TextBox>(window, "BodyBox").Visibility);
                Assert.Equal(Visibility.Visible, Find<TextBlock>(window, "BodyFileText").Visibility);
                Assert.Equal(
                    Words("COMPOSER_BODY_INCLUDES", "a.bin", 4L), Find<TextBlock>(window, "BodyFileText").Text);
                Assert.False(Find<CheckBox>(window, "Base64Box").IsEnabled);
                Assert.False(Find<Button>(window, "ResolveIncludesButton").IsEnabled);

                window.ClearBody();

                var body = Find<TextBox>(window, "BodyBox");
                Assert.Null(Field<byte[]>(window, "_fileBody"));
                Assert.Equal((Visibility.Visible, string.Empty), (body.Visibility, body.Text));
                Assert.True(Find<Button>(window, "ResolveIncludesButton").IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });

        // The question names each file whole, however long, with every character that could hide or reorder text shown
        // as \uXXXX; a file named again in another case is named once, and only its first spelling is read.
        [Fact]
        public Task TheQuestion_NamesEveryFileWhole_EscapingHiddenText() => _application.RunAsync(async () =>
        {
            var questions = new List<string>();
            var window = RequestComposerWindow.ForNewRequest(confirm: Answer(questions, false));
            window.ReadIncludeFile = (_, _, _) => throw new Xunit.Sdk.XunitException("No is the answer here.");
            try
            {
                string hidden = "C:\\data\\gpj.\u202eexe.bin";
                string folder = @"C:\" + new string('d', 118) + @"\" + new string('e', 118);
                string longest = folder + @"\" + new string('n', 19);
                string text = Token(hidden) + Token(longest) + Token(longest.ToUpperInvariant());
                Find<TextBox>(window, "BodyBox").Text = text;

                await window.ResolveIncludesAsync();

                string question = Assert.Single(questions);
                Assert.Equal(Review(3, hidden, longest), question);
                Assert.Contains(@"gpj.\u202Eexe.bin", question, StringComparison.Ordinal);
                Assert.DoesNotContain("\u202e", question, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

        // Resolve includes sits after Build form, in the same row and spaced as its siblings, in either look.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task ResolveIncludes_SitsAfterBuildForm_SpacedAsItsSiblings(bool newLook) => _application.RunAsync(() =>
        {
            bool previousLook = LookState.Current.IsNewLook;
            RequestComposerWindow window = null;
            try
            {
                LookState.Current.IsNewLook = newLook;
                ResourceDictionary look = ThemeManager.CreateLook(newLook);
                ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
                window.Resources.MergedDictionaries.Add(look);
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = -12000;
                window.Top = -12000;
                window.ShowInTaskbar = false;
                window.Show();
                WpfTestHost.Pump();

                var build = Find<Button>(window, "BuildFormButton");
                var resolve = Find<Button>(window, "ResolveIncludesButton");
                var row = Assert.IsType<WrapPanel>(build.Parent);
                Assert.Same(row, resolve.Parent);
                Assert.Equal(row.Children.IndexOf(build) + 1, row.Children.IndexOf(resolve));
                Assert.Equal((build.Margin, build.Padding), (resolve.Margin, resolve.Padding));
                Assert.True(resolve.IsVisible);
                double margins = resolve.Margin.Left + resolve.Margin.Right;
                Assert.True(resolve.ActualWidth + 0.5 >= resolve.DesiredSize.Width - margins);
            }
            finally
            {
                window?.Close();
                LookState.Current.IsNewLook = previousLook;
            }

            return Task.CompletedTask;
        });

        private static void AssertAvailable(Button button, bool enabled, string reason)
        {
            Assert.Equal(enabled, button.IsEnabled);
            Assert.Equal(Words(reason), button.ToolTip);
        }

        // Records each question and gives the answer.
        private static Func<string, bool> Answer(List<string> questions, bool answer) => message =>
        {
            questions.Add(message);
            return answer;
        };

        // Completes, without throwing, once the token is cancelled, which must happen within Patience.
        private static async Task UntilCancelledAsync(CancellationToken token)
        {
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => cancelled.TrySetResult()))
            {
                await cancelled.Task.WaitAsync(Patience);
            }
        }

        private static string Words(string key, params object[] args) =>
            args.Length == 0 ? Localization.GetLocalizedString(key) : Localization.GetLocalizedString(key, args);

        // The review as the confirm seam reads it: the question, then what reading does and every path, whole, a blank
        // line apart.
        private static string Review(int tokens, params string[] paths) =>
            (paths.Length == 1
                ? Words("COMPOSER_INCLUDES_REVIEW_QUESTION_ONE")
                : Words("COMPOSER_INCLUDES_REVIEW_QUESTION", paths.Length)) +
            "\n\n" + Words("COMPOSER_INCLUDES_REVIEW_NOTE", tokens) + "\n\n" + string.Join("\n\n", paths.Select(Shown));

        // A path as a question shows it: whole, with each character that could hide or reorder text as \uXXXX.
        private static string Shown(string path) => UntrustedText.Show(path, ShownPathChars);

        private static T Field<T>(object owner, string name) =>
            (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(owner);

        private static T Find<T>(Window window, string name) where T : class => Assert.IsType<T>(window.FindName(name));

        private static string Status(Window window) => Find<TextBlock>(window, "StatusText").Text;

        private static string FixtureDirectory()
        {
            string directory = Path.Join(
                AppContext.BaseDirectory, "ComposerIncludeFixtures", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            return directory;
        }
    }
}
