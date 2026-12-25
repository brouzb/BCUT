#nullable disable
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace VideoCutter.Helpers
{
    public static class Win32DragDropHelper
    {
        private const uint WM_DROPFILES = 0x0233;
        private const uint WM_COPYDATA = 0x004A;
        private const uint WM_COPYGLOBALDATA = 0x0049;
        private const uint MSGFLT_ALLOW = 1;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint msg, uint action, IntPtr changeInfo);

        [DllImport("shell32.dll")]
        private static extern void DragAcceptFiles(IntPtr hWnd, bool fAccept);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern uint DragQueryFile(IntPtr hDrop, uint iFile, StringBuilder lpszFile, uint cch);

        [DllImport("shell32.dll")]
        private static extern void DragFinish(IntPtr hDrop);

        [DllImport("shell32.dll")]
        private static extern bool IsUserAnAdmin();

        public static void AttachAdminBypass(Window window, Action<string> onFileDropped)
        {
            try
            {
                if (!IsUserAnAdmin()) return;

                window.AllowDrop = false;
                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                ChangeWindowMessageFilterEx(hwnd, WM_DROPFILES, MSGFLT_ALLOW, IntPtr.Zero);
                ChangeWindowMessageFilterEx(hwnd, WM_COPYDATA, MSGFLT_ALLOW, IntPtr.Zero);
                ChangeWindowMessageFilterEx(hwnd, WM_COPYGLOBALDATA, MSGFLT_ALLOW, IntPtr.Zero);
                DragAcceptFiles(hwnd, true);

                HwndSource.FromHwnd(hwnd)?.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                {
                    if (msg == WM_DROPFILES)
                    {
                        try
                        {
                            uint count = DragQueryFile(wParam, 0xFFFFFFFF, null, 0);
                            if (count > 0)
                            {
                                uint len = DragQueryFile(wParam, 0, null, 0);
                                var sb = new StringBuilder((int)len + 1);
                                DragQueryFile(wParam, 0, sb, (uint)sb.Capacity);
                                string droppedFile = sb.ToString();
                                if (!string.IsNullOrWhiteSpace(droppedFile) && File.Exists(droppedFile))
                                    window.Dispatcher.BeginInvoke(new Action(() => onFileDropped?.Invoke(droppedFile)));
                            }
                        }
                        finally { DragFinish(wParam); }
                        handled = true;
                    }
                    return IntPtr.Zero;
                });
            }
            catch { }
        }

        public static ImageSource CreateAppleStudioVectorIcon()
        {
            try
            {
                var group = new DrawingGroup();
                var bgBrush = new LinearGradientBrush(Color.FromRgb(38, 38, 44), Color.FromRgb(16, 16, 20), new Point(0, 0), new Point(0, 1));
                var borderPen = new Pen(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), 2);
                group.Children.Add(new GeometryDrawing(bgBrush, borderPen, new RectangleGeometry(new Rect(4, 4, 56, 56), 14, 14)));

                var bluePen = new Pen(new SolidColorBrush(Color.FromRgb(0, 113, 227)), 5.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                group.Children.Add(new GeometryDrawing(null, bluePen, new LineGeometry(new Point(18, 18), new Point(46, 46))));

                var greenPen = new Pen(new SolidColorBrush(Color.FromRgb(52, 199, 89)), 5.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                group.Children.Add(new GeometryDrawing(null, greenPen, new LineGeometry(new Point(18, 46), new Point(46, 18))));

                group.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(29, 29, 6, 6), 1.5, 1.5)));

                var drawingImage = new DrawingImage(group);
                drawingImage.Freeze();
                return drawingImage;
            }
            catch { return null; }
        }
    }
}