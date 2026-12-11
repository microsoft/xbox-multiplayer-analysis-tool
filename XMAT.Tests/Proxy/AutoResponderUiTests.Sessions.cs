// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests.Proxy
{
    // Captured sessions as AutoResponder rules: dragging rows, what a drop takes, and which responses can become rules.
    public partial class AutoResponderUiTests
    {
        // Pressing a cell of a multi-row selection keeps it for a drag, as in File Explorer; releasing without a drag
        // selects the row alone, as a click does; a press whose grid lost the mouse or row was removed selects nothing.
        [Theory]
        [InlineData("released")]
        [InlineData("lost")]
        [InlineData("removed")]
        public void PressingASelectionOfSeveralRows_KeepsItUntilTheButtonIsReleasedWithoutADrag(string ending)
        {
            application.Run(window =>
            {
                (_, DataGrid grid, WebServiceDeviceCaptureController controller) =
                    ShowCapture(window, readOnly: false, Session(1, "/one"), Session(2, "/two"), Session(3, "/three"));
                ProxyConnectionModel[] rows = controller.ProxyConnections.ToArray();
                grid.SelectAll();
                WpfTestHost.Pump();
                Assert.True(TextCell(grid, rows[0]).Focus());
                WpfTestHost.Pump();
                Assert.Equal(rows, SelectedRows(grid));
                ProxyConnectionModel pressed = ending == "removed" ? rows[2] : rows[1];
                DataGridCell cell = TextCell(grid, pressed);
                try
                {
                    Assert.True(RaiseButton(Descendants(cell).OfType<TextBlock>().First(), Mouse.PreviewMouseDownEvent, Mouse.MouseDownEvent));
                    Assert.Same(grid, Mouse.Captured);
                    Assert.Equal(rows, SelectedRows(grid));
                    if (ending == "lost")
                    {
                        Mouse.Capture(null);
                    }
                    else if (ending == "removed")
                    {
                        controller.ProxyConnections.Remove(pressed);
                        Assert.Same(grid, Mouse.Captured);
                    }

                    RaiseButton(ending == "removed" ? grid : cell, Mouse.PreviewMouseUpEvent, Mouse.MouseUpEvent);
                    WpfTestHost.Pump();
                    Assert.Null(Mouse.Captured);
                    if (ending == "released")
                    {
                        Assert.Equal(new[] { pressed }, SelectedRows(grid));
                        Assert.Same(pressed, grid.CurrentCell.Item);
                        Assert.True(cell.IsKeyboardFocusWithin);
                        FieldInfo anchor = typeof(DataGrid).GetField("_selectionAnchor", BindingFlags.Instance | BindingFlags.NonPublic);
                        Assert.NotNull(anchor);
                        Assert.Same(pressed, Assert.IsType<DataGridCellInfo>(anchor.GetValue(grid)).Item);
                    }
                    else
                    {
                        Assert.Equal(ending == "lost" ? rows : rows[..2], SelectedRows(grid));
                    }
                }
                finally
                {
                    Mouse.Capture(null);
                }
            });
        }

        // The drag's format with an unlent id or another kind of value, and data of other formats, add nothing.
        [Fact]
        public void DroppingDataThatNoCaptureLent_AddsNoRules()
        {
            application.Run(window =>
            {
                var rules = new AutoResponderRules();
                AutoResponderView view = Show(window, rules);
                var list = Find<ListBox>(view, "RuleList");
                foreach (IDataObject data in new IDataObject[]
                {
                    new DataObject(AutoResponderSessionDrag.Format, Guid.NewGuid().ToString("N")),
                    new DataObject(AutoResponderSessionDrag.Format, 7),
                    new DataObject(DataFormats.UnicodeText, "GET https://example.com/ HTTP/1.1"),
                })
                {
                    Assert.Equal(DragDropEffects.None, DragOver(list, data));
                    Drop(list, data);
                    WpfTestHost.Pump();
                }

                Assert.Empty(rules.Items);
                Assert.Empty(Find<TextBlock>(view, "NoticeText").Text);
            });
        }

        // The body as it crossed the wire, which the proxy never decodes; the rule sends its own length.
        [Fact]
        public void CapturedResponse_KeepsCookiesAndTheContentCodingWithTheBodyAsSent()
        {
            byte[] body;
            using (var stream = new MemoryStream())
            {
                using (var gzip = new GZipStream(stream, CompressionLevel.Optimal, leaveOpen: true))
                {
                    gzip.Write("hello"u8);
                }

                body = stream.ToArray();
            }

            var capture = new ProxyConnectionModel(1, "200", DateTime.Now, TimeSpan.Zero, "https", "example.com", "GET", "/z",
                "GET /z HTTP/1.1\r\n", Array.Empty<byte>(),
                $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Encoding: gzip\r\nSet-Cookie: id=1; Secure; HttpOnly\r\nContent-Length: {body.Length}\r\n\r\n",
                body, "127.0.0.1");

            Assert.True(AutoResponderRule.TryCreateFromCapturedResponse(capture, out AutoResponderRule rule, out _));
            Assert.Equal(("https://example.com/z", "GET", 200, false), (rule.Pattern, rule.Method, rule.Status, rule.Enabled));
            Assert.Contains("Content-Encoding: gzip", rule.HeadersText);
            Assert.Contains("Set-Cookie: id=1; Secure; HttpOnly", rule.HeadersText);
            Assert.DoesNotContain("Content-Length", rule.HeadersText);
            Assert.True(rule.BodyIsBase64);
            Assert.Equal(Convert.ToBase64String(body), rule.BodyText);
        }

        // Bodiless only when the recorded length agrees with no body (none, or 0); interim responses never become rules.
        [Theory]
        [InlineData("HEAD", "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n\r\n", true)]
        [InlineData("HEAD", "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n", true)]
        [InlineData("HEAD", "HTTP/1.1 200 OK\r\nContent-Length: 42\r\n\r\n", false)]
        [InlineData("GET", "HTTP/1.1 204 No Content\r\n\r\n", true)]
        [InlineData("GET", "HTTP/1.1 304 Not Modified\r\nETag: \"a\"\r\n\r\n", true)]
        [InlineData("GET", "HTTP/1.1 304 Not Modified\r\nContent-Length: 0\r\n\r\n", true)]
        [InlineData("GET", "HTTP/1.1 304 Not Modified\r\nContent-Length: 42\r\n\r\n", false)]
        [InlineData("GET", "HTTP/1.1 100 Continue\r\n\r\n", false)]
        [InlineData("GET", "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n\r\n", false)]
        public void CapturedResponse_WithoutABody_BecomesARuleOnlyWhenItsLengthAgrees(string method, string head, bool becomesRule)
        {
            var capture = new ProxyConnectionModel(1, head.Split(' ')[1], DateTime.Now, TimeSpan.Zero, "https", "example.com", method,
                "/", $"{method} / HTTP/1.1\r\n", Array.Empty<byte>(), head, Array.Empty<byte>(), "127.0.0.1");

            Assert.Equal(becomesRule, AutoResponderRule.TryCreateFromCapturedResponse(capture, out _, out _));
        }

        // Not one still arriving, cut short by the capture, or ended with trailers, which a rule cannot send.
        [Theory]
        [InlineData("complete", true)]
        [InlineData("streaming", false)]
        [InlineData("truncated", false)]
        [InlineData("trailers", false)]
        public void CapturedResponse_BecomesARuleOnlyWhenComplete(string state, bool becomesRule)
        {
            ProxyConnectionModel capture = Session(1, "/one");
            switch (state)
            {
                case "complete":
                case "streaming":
                    capture.UpdateFromDataRecord(
                        new RecordWithoutDetails(responseEnded: state == "complete"), XMAT.DataAbstractionLayer.CaptureTextSource.Literal);
                    Assert.Equal(state == "streaming", capture.IsResponseStreaming);
                    break;
                case "truncated":
                    capture.SetResponseCaptureDetails(string.Empty, 1);
                    break;
                default:
                    capture.SetResponseCaptureDetails("X-Checksum: 1\r\n", 0);
                    break;
            }

            Assert.Equal(becomesRule, AutoResponderRule.TryCreateFromCapturedResponse(capture, out _, out _));
        }

        // Holds no details, only when its response ended, if it has.
        private sealed class RecordWithoutDetails(bool responseEnded) : IDataRecord
        {
            public int RowId => 1;

            public long Int(string fieldName) => 0;

            public string Str(string fieldName) =>
                responseEnded && fieldName == "ResponseTimestamp" ? DateTime.UnixEpoch.ToString("o") : string.Empty;
        }

        private static DataGridCell TextCell(DataGrid grid, ProxyConnectionModel row) =>
            Descendants(CaptureProcessFilterViewTests.Container(grid, row)).OfType<DataGridCell>()
                .First(cell => Descendants(cell).OfType<TextBlock>().Any());

        private static ProxyConnectionModel[] SelectedRows(DataGrid grid) =>
            grid.Items.OfType<ProxyConnectionModel>().Where(grid.SelectedItems.Contains).ToArray();

        // As the input manager raises them: the preview, then the bubbling event only if the preview wasn't handled.
        private static bool RaiseButton(UIElement target, RoutedEvent preview, RoutedEvent bubbling)
        {
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = preview };
            target.RaiseEvent(args);
            if (!args.Handled)
            {
                target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = bubbling });
            }

            return args.Handled;
        }
    }
}
