using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace DualRoute
{
    internal static class MacChrome
    {
        internal static void Attach(Window window)
        {
            var host = window.FindName("WindowControls") as Grid;
            if (host == null) return;

            // Keep the native resizable window style so the shell handles dragging,
            // double-click, snapping, system shortcuts and the monitor's work area.
            WindowChrome.SetWindowChrome(window, new WindowChrome
            {
                CaptionHeight = 48,
                ResizeBorderThickness = new Thickness(5),
                GlassFrameThickness = new Thickness(1),
                UseAeroCaptionButtons = false
            });
            window.SourceInitialized += RoundCorners;

            var group = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
            WindowChrome.SetIsHitTestVisibleInChrome(group, true);
            host.Children.Add(group);
            var close = new Light(group, "关闭", 0xFF5F57, "M -2.6,-2.6 L 2.6,2.6 M -2.6,2.6 L 2.6,-2.6");
            var minimize = new Light(group, "最小化", 0xFEBC2E, "M -3,0 H 3");
            var zoom = new Light(group, "最大化", 0x28C840, "M -3,0 H 3 M 0,-3 V 3");
            close.Click += (sender, args) => SystemCommands.CloseWindow(window);
            minimize.Click += (sender, args) => SystemCommands.MinimizeWindow(window);
            zoom.Click += (sender, args) =>
            {
                if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
                else SystemCommands.MaximizeWindow(window);
            };
            var normalBorder = window.BorderThickness;
            window.StateChanged += (sender, args) =>
            {
                bool maximized = window.WindowState == WindowState.Maximized;
                zoom.SetLabel(maximized ? "还原" : "最大化");
                // The native maximized frame extends beyond the work area on each edge.
                window.BorderThickness = maximized ? new Thickness(8) : normalBorder;
            };
        }

        private static void RoundCorners(object sender, EventArgs args)
        {
            const int cornerPreference = 33;
            int round = 3; // DWMWCP_ROUNDSMALL
            // Windows 10 simply ignores this Windows 11 DWM attribute.
            DwmSetWindowAttribute(new WindowInteropHelper((Window)sender).Handle, cornerPreference, ref round, sizeof(int));
        }

        [DllImport("dwmapi.dll", ExactSpelling = true)]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        // Drawing only the face keeps normal Button keyboard and automation behavior.
        private sealed class Light : Button
        {
            private readonly Brush face;
            private readonly Geometry glyph;
            private readonly StackPanel group;
            private static readonly Brush PressTint = new SolidColorBrush(Color.FromArgb(54, 0, 0, 0));
            private static readonly Pen Edge = new Pen(new SolidColorBrush(Color.FromArgb(40, 0, 0, 0)), .7);
            private static readonly Pen Symbol = new Pen(new SolidColorBrush(Color.FromArgb(155, 0, 0, 0)), 1.4)
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            private static readonly Pen FocusRing = new Pen(SystemColors.HighlightBrush, 1.5);

            internal Light(StackPanel group, string label, int rgb, string path)
            {
                this.group = group;
                face = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
                glyph = Geometry.Parse(path);
                Style = null;
                Template = null;
                FocusVisualStyle = null;
                Width = 21;
                Height = 32;
                SetLabel(label);
                group.Children.Add(this);
                group.MouseEnter += (sender, args) => InvalidateVisual();
                group.MouseLeave += (sender, args) => InvalidateVisual();
                IsKeyboardFocusedChanged += (sender, args) => InvalidateVisual();
            }

            internal void SetLabel(string label)
            {
                ToolTip = label;
                AutomationProperties.SetName(this, label);
            }

            protected override void OnIsPressedChanged(DependencyPropertyChangedEventArgs args)
            {
                base.OnIsPressedChanged(args);
                InvalidateVisual();
            }

            protected override void OnRender(DrawingContext drawing)
            {
                drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
                var center = new Point(RenderSize.Width / 2, RenderSize.Height / 2);
                if (IsKeyboardFocused) drawing.DrawEllipse(null, FocusRing, center, 8.5, 8.5);
                drawing.DrawEllipse(face, Edge, center, 6, 6);
                if (IsPressed) drawing.DrawEllipse(PressTint, null, center, 6, 6);
                if (!group.IsMouseOver && !IsKeyboardFocused && !SystemParameters.HighContrast) return;
                drawing.PushTransform(new TranslateTransform(center.X, center.Y));
                drawing.DrawGeometry(null, Symbol, glyph);
                drawing.Pop();
            }
        }
    }
}
