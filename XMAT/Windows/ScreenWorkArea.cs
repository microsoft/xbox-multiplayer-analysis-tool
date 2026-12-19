// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace XMAT
{
    internal static class ScreenWorkArea
    {
        // The work area of the screen the window is on, without the taskbar, in the units of the window's position;
        // empty until the window has a handle.
        internal static Rect Of(Window window)
        {
            if (PresentationSource.FromVisual(window) is not HwndSource { CompositionTarget: { } target } source)
            {
                return Rect.Empty;
            }

            var monitor = new NativeMethods.MonitorInfo { Size = Marshal.SizeOf<NativeMethods.MonitorInfo>() };
            IntPtr screen = NativeMethods.MonitorFromWindow(source.Handle, NativeMethods.MonitorDefaultToNearest);
            if (!NativeMethods.GetMonitorInfo(screen, ref monitor))
            {
                return Rect.Empty;
            }

            Matrix fromDevice = target.TransformFromDevice;
            return new Rect(
                fromDevice.Transform(new Point(monitor.Work.Left, monitor.Work.Top)),
                fromDevice.Transform(new Point(monitor.Work.Right, monitor.Work.Bottom)));
        }

        internal static double Within(double low, double high, double start, double length) =>
            start < high && start + length > low ? Math.Max(low, Math.Min(start, high - length)) : start;

        private static class NativeMethods
        {
            internal const uint MonitorDefaultToNearest = 2;

            [StructLayout(LayoutKind.Sequential)]
            internal struct ScreenRect
            {
                internal int Left;
                internal int Top;
                internal int Right;
                internal int Bottom;
            }

            [StructLayout(LayoutKind.Sequential)]
            internal struct MonitorInfo
            {
                internal int Size;
                internal ScreenRect Monitor;
                internal ScreenRect Work;
                internal uint Flags;
            }

            [DllImport("user32.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            internal static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

            [DllImport("user32.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
        }
    }
}
