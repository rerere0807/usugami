// Test-only host. No real toolbar window, hotkeys, clipboard, tray, settings or recovery files.
using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Usugami {
    static class DesktopHarness {
        [STAThread] public static int Main() {
            Program.HardenDllSearch();
            Console.OutputEncoding = new UTF8Encoding(false);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown, Resources = Theme.Load() };
            var controller = new Controller(app);
            string secret = Console.ReadLine();
            if (!Settings.ValidKey(secret)) return 2;
            try {
                controller.InitTest(secret);
                var commands = new Thread(delegate() {
                    try {
                        Console.WriteLine("ready");
                        string command;
                        while ((command = Console.ReadLine()) != null && command != "quit") {
                            string line = command;
                            Console.WriteLine(app.Dispatcher.Invoke(new Func<string>(() => controller.TestCommand(line)), DispatcherPriority.Background));
                        }
                        app.Dispatcher.BeginInvoke(new Action(() => app.Shutdown(0)));
                    } catch (Exception ex) {
                        Console.Error.WriteLine(ex);
                        app.Dispatcher.BeginInvoke(new Action(() => app.Shutdown(1)));
                    }
                }) { IsBackground = true };
                commands.Start();
                return app.Run();
            } finally { controller.CloseTest(); }
        }
    }

    partial class Controller {
        public void InitTest(string secret) {
            settings = new Settings(); token = secret;
            surface = new Surface(this, Scene) { Color = settings.Color, PenWidth = settings.Width };
            BuildToolbar();
            if (Drawing || Follow || bridge != null) throw new Exception("Expected start in operate mode, listener off.");
            SelectTool(Tool.Marker);
            if (!Drawing || surface.Color != settings.MarkerColor || widthValue.Text != "20 px") throw new Exception("Highlighter defaults");
            widthSlider.Value = 6;
            SelectTool(Tool.Pen);
            if (surface.Color != settings.Color || surface.PenWidth != 4) throw new Exception("Independent pen");
            SelectTool(Tool.Marker);
            if (surface.PenWidth != 6) throw new Exception("Highlighter width");
            widthSlider.Value = 5;
            CycleBoard(); CycleBoard();
            if (surface.Board != Board.White) throw new Exception("Whiteboard");
            Hotkey(10);
            if (Drawing || surface.Board != Board.None) throw new Exception("Esc should show the underlying page.");
            ToggleMini();
            if (miniTools.Visibility != Visibility.Visible || extra.Visibility != Visibility.Collapsed) throw new Exception("Mini toolbar");
            ToggleMini(); ToggleFollow(); SelectTool(Tool.Pen);
        }
        public void CloseTest() { StopBridge(); }
        static double Number(string text) { return double.Parse(text, CultureInfo.InvariantCulture); }
        // Use the app's real ink, arrow, label and marker without moving the system cursor.
        void Annotate(string[] args) {
            if (!bridge.Connected) throw new Exception("Screenshot requires a live page.");
            double x = Number(args[1]), y = Number(args[2]), tx = Number(args[3]), ty = Number(args[4]);
            var pen = settings.Color;
            var circle = new StrokeItem { Width = 4.8, Color = pen };
            for (int i = 0; i <= 92; i++) {
                double t = i / 85.0 * Math.PI * 2.0 - 1.32;
                double dx = 40 * Math.Cos(t) + 1.5 * Math.Sin(3 * t) + 0.4 * Math.Sin(6 * t);
                double dy = 22 * Math.Sin(t) - 2.5 * Math.Cos(t) + 0.6 * Math.Sin(4 * t) - i * 0.047;
                circle.Add(new Mark(new Point(x + dx, y + dy), 0.65 + 0.28 * Math.Sin(1.7 * t)));
            }
            var line = new StrokeItem { Width = 19, Color = settings.MarkerColor, Marker = true };
            line.Add(new Mark(new Point(tx - 3, ty + 4), 1));
            line.Add(new Mark(new Point(tx + 25, ty + 5), 1));
            line.Add(new Mark(new Point(tx + Number(args[5]), ty + 2), 1));
            Scene.Remember();
            Scene.Items.Add(line);
            Scene.Remember();
            Scene.Items.Add(circle);
            Scene.Remember();
            Scene.Items.Add(new ShapeItem { Kind = ShapeKind.Arrow, Color = pen, Width = 4.5,
                Start = new Point(x - 167, y + 51), End = new Point(x - 56, y + 5) });
            Scene.Remember();
            Scene.Items.Add(new TextItem { Text = "土曜日がいちばん多い", Color = pen,
                Origin = new Point(x - 427, y + 37), FontSize = 26 });
            surface.InvalidateVisual();
            UpdateStatus();
        }
        static RenderTargetBitmap Render(UIElement element, Size limit) {
            element.Measure(limit);
            Size size = double.IsInfinity(limit.Width) ? element.DesiredSize : limit;
            element.Arrange(new Rect(size));
            element.UpdateLayout();
            var frame = new RenderTargetBitmap((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height), 96, 96, PixelFormats.Pbgra32);
            frame.Render(element);
            return frame;
        }
        static void SavePng(BitmapSource frame, string name) {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            using (var output = File.Create(name)) encoder.Save(output);
        }
        void Capture(bool after) {
            var view = (Viewbox)bar.Content;
            view.MaxWidth = 1280; view.MaxHeight = 720;
            var auto = new Size(double.PositiveInfinity, double.PositiveInfinity);
            UpdateStatus();
            if (!after) {
                SavePng(Render(view, auto), "toolbar.png");
                ToggleMini();
            }
            view.UpdateLayout();
            view.InvalidateMeasure();
            var tools = Render(view, auto);
            var background = Pictures.Load(after ? "page-after.png" : "page-before.png");
            var size = new Size(background.PixelWidth, background.PixelHeight);
            var surfaceFrame = Render(surface, size);
            var frame = new DrawingVisual();
            using (var dc = frame.RenderOpen()) {
                dc.DrawImage(background, new Rect(size));
                dc.DrawImage(surfaceFrame, new Rect(size));
                dc.DrawImage(tools, new Rect(Math.Floor((size.Width - tools.Width) / 2), 1, tools.Width, tools.Height));
            }
            var bitmap = new RenderTargetBitmap(background.PixelWidth, background.PixelHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(frame);
            SavePng(bitmap, after ? "scroll.png" : "usage.png");
        }
        public string TestCommand(string line) {
            string[] args = line.Split(' ');
            switch (args[0]) {
                case "pair": return bridge.BeginPairing();
                case "read":
                    return (bridge != null && bridge.Connected ? "on " : "off ") + Scene.F(Scene.Offset.X) + " " + Scene.F(Scene.Offset.Y);
                case "wheel":
                    ScrollPage(int.Parse(args[1], CultureInfo.InvariantCulture), args[2] == "x");
                    return "ok";
                case "stop": StopBridge(); return "ok";
                case "listen": StartBridge(); return "ok";
                case "ink": Annotate(args); return "ok";
                case "before": Capture(false); return "ok";
                case "after": Capture(true); return "ok";
                default: throw new InvalidOperationException("Unknown test command.");
            }
        }
    }
}
