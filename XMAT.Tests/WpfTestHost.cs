// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace XMAT.Tests
{
    // WpfTestHost.Run runs each test on the shared WPF application's dispatcher, the one thread that reads the
    // application's resources: a ResourceDictionary fills a lookup cache on first use that is not thread-safe, so a test
    // on a dispatcher thread of its own could corrupt it, and every later UI test would then fail. The classes that use
    // Run also join this collection, which runs alone.
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class WpfTestHostCollection
    {
        public const string Name = "WPF test host";
    }

    internal static class WpfTestHost
    {
        // Runs the test on the shared application's dispatcher; a caller already on it runs the test in place.
        internal static void Run(Action<Window> test) => CaptureUiApplicationFixture.RunOnApplication(test);

        // Programmatic focus changes don't tell WPF which device initiated them. Restore the previous device in finally.
        internal static InputDevice UseLast(InputDevice device)
        {
            InputDevice before = InputManager.Current.MostRecentInputDevice;
            typeof(InputManager).GetProperty(nameof(InputManager.MostRecentInputDevice))
                .GetSetMethod(nonPublic: true).Invoke(InputManager.Current, new object[] { device });
            return before;
        }

        internal static void RunOnCurrentDispatcher(Action<Window> test)
        {
            var window = new Window
            {
                Width = 700,
                Height = 220,
                Left = -12000,
                Top = -12000,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false
            };
            window.Resources["TextPrimaryBrush"] = Brushes.Black;
            window.Resources["TextSecondaryBrush"] = Brushes.Gray;
            AllowSizesBeyondTheScreen(window);
            try
            {
                test(window);
            }
            finally
            {
                window.Close();
                Pump();
            }
        }

        // Windows keeps a window no larger than the screen, and WPF lays its content out at that size, so on a small screen
        // (the build agents' is 1024 x 768) a test window would be narrower than its test asks. The window's handle is
        // made at its first, small size so that the hook lifts the limit before the test sizes it.
        internal static void AllowSizesBeyondTheScreen(Window window) =>
            HwndSource.FromHwnd(new WindowInteropHelper(window).EnsureHandle()).AddHook(LiftMaximumSize);

        private static IntPtr LiftMaximumSize(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_GETMINMAXINFO = 0x0024;
            if (message == WM_GETMINMAXINFO)
            {
                var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                info.MaxTrackSize = new NativePoint { X = short.MaxValue, Y = short.MaxValue };
                Marshal.StructureToPtr(info, lParam, false);
            }
            return IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            internal int X;
            internal int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MinMaxInfo
        {
            internal NativePoint Reserved;
            internal NativePoint MaxSize;
            internal NativePoint MaxPosition;
            internal NativePoint MinTrackSize;
            internal NativePoint MaxTrackSize;
        }

        internal static void Show(Window window, FrameworkElement content)
        {
            window.Content = content;
            window.Show();
            Pump();
        }

        internal static void Pump()
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }

        // Pumps the shared application's dispatcher until TASK completes or TIMEOUT passes, then rethrows any failure.
        internal static void Complete(Task task, TimeSpan timeout)
        {
            Application.Current.Dispatcher.VerifyAccess();
            var clock = Stopwatch.StartNew();
            while (!task.IsCompleted && clock.Elapsed < timeout)
            {
                Pump();
            }
            if (!task.IsCompleted)
            {
                throw new TimeoutException("The dispatcher operation did not complete.");
            }
            task.GetAwaiter().GetResult();
        }

        internal static T Complete<T>(Task<T> task, TimeSpan timeout)
        {
            Complete((Task)task, timeout);
            return task.GetAwaiter().GetResult();
        }
    }
}
