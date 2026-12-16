using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using Shapes = System.Windows.Shapes;

[assembly: AssemblyTitle("Usugami")]
[assembly: AssemblyProduct("Usugami")]
[assembly: AssemblyVersion("2.0.0.0")]
[assembly: AssemblyFileVersion("2.0.0.0")]

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Usugami {
    static class Program {
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetDefaultDllDirectories(uint directories);
        internal static void HardenDllSearch() {
            // Windows 10/11. Never search the current document's directory or PATH for native dependencies.
            const uint system32 = 0x800;
            if (!SetDefaultDllDirectories(system32)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        [STAThread] static void Main(string[] args) {
            HardenDllSearch();
            if (args.Length == 1 && args[0] == "--self-test") { SelfTest.Run(); return; }
            bool first;
            using (var mutex = new Mutex(true, "Local\\UsugamiOverlayDesktop", out first)) {
                if (!first) {
                    try { using (var signal = EventWaitHandle.OpenExisting("Local\\UsugamiShowToolbar")) signal.Set(); }
                    catch (WaitHandleCannotBeOpenedException) { MessageBox.Show("Usugami は起動中です。タスクトレイからツールバーを表示できます。", "Usugami"); }
                    return;
                }
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var controller = new Controller(app);
                app.DispatcherUnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs e) { controller.ShowError(e.Exception); e.Handled = true; };
                app.SessionEnding += delegate { controller.SessionEnding(); };
                // Last chance on a fatal crash: keep a recovery copy of unsaved work.
                AppDomain.CurrentDomain.UnhandledException += delegate { controller.SessionEnding(); };
                using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\UsugamiShowToolbar")) {
                    controller.Start(args.FirstOrDefault(a => LocalPath.CanOpen(a) && Scene.IsDocument(a)));
                    var show = ThreadPool.RegisterWaitForSingleObject(signal, delegate { app.Dispatcher.BeginInvoke(new Action(controller.RevealToolbar)); }, null, Timeout.Infinite, false);
                    try { app.Run(); } finally { show.Unregister(null); }
                }
            }
        }
    }

    class Mark {
        public readonly Point Position; public readonly double Pressure;
        public Mark(Point p, double pressure) { Position = p; Pressure = pressure; }
    }
    abstract class Item {
        Drawing cache;
        public abstract Item Copy();
        public abstract Rect Bounds { get; }
        protected abstract void Render(DrawingContext dc);
        public abstract void Move(Vector delta);
        public abstract void Scale(Point anchor, double factor);
        public virtual void Recolor(Color color) { }
        public virtual bool Hit(Point p, double radius) { var b = Bounds; return !b.IsEmpty && Rect.Inflate(b, radius, radius).Contains(p); }
        public void Invalidate() { cache = null; }
        // Each item keeps a frozen drawing, so redraws only rebuild what changed.
        public void Draw(DrawingContext dc) {
            if (cache == null) { var group = new DrawingGroup(); using (var c = group.Open()) Render(c); RenderOptions.SetBitmapScalingMode(group, BitmapScalingMode.HighQuality); group.Freeze(); cache = group; }
            dc.DrawDrawing(cache);
        }
        protected T Clone<T>(T copy) where T : Item { ((Item)copy).cache = cache; return copy; }
        protected static Point Scaled(Point p, Point anchor, double factor) { return anchor + (p - anchor) * factor; }
        protected static Brush Fill(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        protected static Pen Line(Brush brush, double width) { var pen = new Pen(brush, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }; pen.Freeze(); return pen; }
    }
    class StrokeItem : Item {
        public List<Mark> Points = new List<Mark>();
        public Color Color; public double Width; public bool Marker;
        bool shared;
        public override Item Copy() {
            shared = true;
            return Clone(new StrokeItem { Points = Points, shared = true, Color = Color, Width = Width, Marker = Marker });
        }
        public void Add(Mark mark) {
            if (shared) { Points = new List<Mark>(Points); shared = false; }
            Points.Add(mark); Invalidate();
        }
        public override Rect Bounds { get { var r = Rect.Empty; foreach (var p in Points) r.Union(p.Position); if (!r.IsEmpty) r.Inflate(Width, Width); return r; } }
        public override void Move(Vector d) { Points = Points.Select(p => new Mark(p.Position + d, p.Pressure)).ToList(); shared = false; Invalidate(); }
        public override void Scale(Point a, double f) { Points = Points.Select(p => new Mark(Scaled(p.Position, a, f), p.Pressure)).ToList(); shared = false; Width = Math.Min(Scene.MaxWidth, Width * f); Invalidate(); }
        public override void Recolor(Color color) { Color = color; Invalidate(); }
        double Thickness(double pressure) { return Marker ? Width : Width * (0.35 + 0.65 * pressure); }
        protected override void Render(DrawingContext dc) {
            if (Points.Count == 0) return;
            var brush = Fill(Color);
            if (Marker) dc.PushOpacity(0.35);
            if (Points.Count == 1) { double w = Thickness(Points[0].Pressure); dc.DrawEllipse(brush, null, Points[0].Position, w / 2, w / 2); }
            else if (Marker || Points.All(p => Math.Abs(p.Pressure - Points[0].Pressure) < 0.02)) dc.DrawGeometry(null, Line(brush, Thickness(Points[0].Pressure)), Smooth(Points.Select(p => p.Position).ToList()));
            else for (int i = 1; i < Points.Count; i++) dc.DrawLine(Line(brush, Thickness((Points[i - 1].Pressure + Points[i].Pressure) / 2)), Points[i - 1].Position, Points[i].Position);
            if (Marker) dc.Pop();
        }
        // Quadratic curves through segment midpoints remove the polyline's corners.
        public static Geometry Smooth(IList<Point> pts) {
            var g = new StreamGeometry();
            using (var ctx = g.Open()) {
                ctx.BeginFigure(pts[0], false, false);
                for (int i = 1; i < pts.Count - 1; i++) ctx.QuadraticBezierTo(pts[i], new Point((pts[i].X + pts[i + 1].X) / 2, (pts[i].Y + pts[i + 1].Y) / 2), true, true);
                ctx.LineTo(pts[pts.Count - 1], true, true);
            }
            g.Freeze(); return g;
        }
        public override bool Hit(Point p, double radius) {
            if (Points.Count == 0 || !Rect.Inflate(Bounds, radius, radius).Contains(p)) return false;
            for (int i = 0; i < Points.Count; i++) {
                Point a = Points[Math.Max(0, i - 1)].Position, b = Points[i].Position;
                Vector ab = b - a;
                double t = ab.LengthSquared < 0.001 ? 0 : Math.Max(0, Math.Min(1, Vector.Multiply(p - a, ab) / ab.LengthSquared));
                if ((p - (a + ab * t)).Length <= radius + Width / 2) return true;
            }
            return false;
        }
    }
    enum ShapeKind { Line, Arrow, Rectangle, Ellipse }
    class ShapeItem : Item {
        public ShapeKind Kind; public Point Start, End; public Color Color; public double Width;
        public override Item Copy() { return Clone(new ShapeItem { Kind = Kind, Start = Start, End = End, Color = Color, Width = Width }); }
        double Head { get { return Math.Max(10, Width * 3.2); } }
        public override Rect Bounds { get { var r = new Rect(Start, End); double pad = Width / 2 + (Kind == ShapeKind.Arrow ? Head * 0.6 : 0); r.Inflate(pad, pad); return r; } }
        public override void Move(Vector d) { Start += d; End += d; Invalidate(); }
        public override void Scale(Point a, double f) { Start = Scaled(Start, a, f); End = Scaled(End, a, f); Width = Math.Min(Scene.MaxWidth, Width * f); Invalidate(); }
        public override void Recolor(Color color) { Color = color; Invalidate(); }
        Geometry Outline() {
            if (Kind == ShapeKind.Rectangle) return new RectangleGeometry(new Rect(Start, End), Width, Width);
            if (Kind == ShapeKind.Ellipse) return new EllipseGeometry(new Rect(Start, End));
            var v = End - Start; double length = v.Length;
            if (Kind == ShapeKind.Arrow && length > 0.01) { v /= length; return new LineGeometry(Start, length > Head * 0.6 ? End - v * Head * 0.6 : Start); }
            return new LineGeometry(Start, End);
        }
        Geometry ArrowHead() {
            var v = End - Start; if (Kind != ShapeKind.Arrow || v.Length < 0.01) return null;
            v.Normalize(); var n = new Vector(-v.Y, v.X); var b = End - v * Head;
            var g = new StreamGeometry();
            using (var ctx = g.Open()) { ctx.BeginFigure(End, true, true); ctx.LineTo(b + n * Head * 0.55, true, true); ctx.LineTo(b - n * Head * 0.55, true, true); }
            g.Freeze(); return g;
        }
        protected override void Render(DrawingContext dc) {
            var brush = Fill(Color);
            dc.DrawGeometry(null, Line(brush, Width), Outline());
            var head = ArrowHead(); if (head != null) dc.DrawGeometry(brush, Line(brush, Width * 0.5), head);
        }
        public override bool Hit(Point p, double radius) {
            if (Outline().StrokeContains(new Pen(Brushes.Black, Width + 2 * radius), p)) return true;
            var head = ArrowHead(); return head != null && head.FillContains(p, radius, ToleranceType.Absolute);
        }
    }
    class TextItem : Item {
        public const int MaxLength = 10000;
        public string Text = ""; public Point Origin; public double FontSize = 24; public Color Color;
        static readonly Typeface Face = new Typeface(new FontFamily("Yu Gothic UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        public override Item Copy() { return Clone(new TextItem { Text = Text, Origin = Origin, FontSize = FontSize, Color = Color }); }
        FormattedText Format() { return new FormattedText(Text, CultureInfo.GetCultureInfo("ja-JP"), FlowDirection.LeftToRight, Face, FontSize, Brushes.Black, 1.0); }
        public override Rect Bounds { get { var f = Format(); return new Rect(Origin, new Size(Math.Max(f.WidthIncludingTrailingWhitespace, FontSize * 0.5), f.Height)); } }
        public override void Move(Vector d) { Origin += d; Invalidate(); }
        public override void Scale(Point a, double f) { Origin = Scaled(Origin, a, f); FontSize = Math.Max(4, Math.Min(4000, FontSize * f)); Invalidate(); }
        public override void Recolor(Color color) { Color = color; Invalidate(); }
        protected override void Render(DrawingContext dc) {
            var geometry = Format().BuildGeometry(Origin);
            // A soft contrasting halo keeps text readable on any page underneath.
            bool light = 0.299 * Color.R + 0.587 * Color.G + 0.114 * Color.B > 150;
            var halo = Fill(light ? Color.FromArgb(190, 0, 0, 0) : Color.FromArgb(220, 255, 255, 255));
            dc.DrawGeometry(null, Line(halo, FontSize * 0.14), geometry);
            dc.DrawGeometry(Fill(Color), null, geometry);
        }
    }
    class ImageItem : Item {
        public BitmapSource Bitmap; public Rect Rectangle; public long EncodedBytes;
        public override Rect Bounds { get { return Rectangle; } }
        public override Item Copy() { return Clone(new ImageItem { Bitmap = Bitmap, Rectangle = Rectangle, EncodedBytes = EncodedBytes }); }
        public override void Move(Vector d) { var r = Rectangle; r.Offset(d); Rectangle = r; Invalidate(); }
        public override void Scale(Point a, double f) { f = Math.Min(f, 1e6 / Math.Max(Rectangle.Width, Rectangle.Height)); Rectangle = new Rect(Scaled(Rectangle.TopLeft, a, f), new Size(Rectangle.Width * f, Rectangle.Height * f)); Invalidate(); }
        protected override void Render(DrawingContext dc) { dc.DrawImage(Bitmap, Rectangle); }
    }
    static class Pictures {
        public const int MaxSide = 20000; const long MaxPixels = 40000000;
        public const long MaxDocumentPixels = 80000000, MaxFileBytes = 80L * 1024 * 1024;
        static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        // Dimensions from the IHDR chunk, which the PNG format requires to come first; read without invoking any decoder.
        public static long PngPixels(byte[] data) {
            if (data.Length < 33 || !PngSignature.SequenceEqual(data.Take(8)) || data[8] != 0 || data[9] != 0 || data[10] != 0 || data[11] != 13 || Encoding.ASCII.GetString(data, 12, 4) != "IHDR") throw new InvalidDataException("埋め込み画像の形式が不正です。");
            long width = (uint)(data[16] << 24 | data[17] << 16 | data[18] << 8 | data[19]), height = (uint)(data[20] << 24 | data[21] << 16 | data[22] << 8 | data[23]);
            Check((int)width, (int)height);
            return width * height;
        }
        public static long Total(IEnumerable<Item> items) { return items.OfType<ImageItem>().Sum(i => (long)i.Bitmap.PixelWidth * i.Bitmap.PixelHeight); }
        public static void CheckTotal(long pixels) {
            if (pixels < 0 || pixels > MaxDocumentPixels) throw new InvalidDataException("画像の合計が8,000万画素を超えます。画像を縮小するか、別のファイルに分けてください。");
        }
        public static BitmapSource Decode(byte[] data, bool pngOnly) {
            CheckFile(data.LongLength);
            if (pngOnly) PngPixels(data);
            using (var memory = new MemoryStream(data, false)) return Decode(memory);
        }
        public static void CheckFile(long length) { if (length <= 0 || length > MaxFileBytes) throw new InvalidDataException("画像は1枚80 MBまでです。"); }
        public static BitmapSource Load(string path) {
            using (var input = File.OpenRead(path)) { CheckFile(input.Length); return Decode(input); }
        }
        // Decode only the first frame. Detach pixels from the file, its metadata (including GPS),
        // embedded colour profiles, thumbnails and other frames before exporting or saving a document.
        public static BitmapSource Decode(Stream stream) {
            if (!stream.CanSeek) throw new InvalidDataException("画像の大きさを確認できません。");
            CheckFile(stream.Length);
            var header = new BinaryReader(stream).ReadBytes(12);
            if (header.Length < 12) throw new InvalidDataException("画像ファイルを読み取れません。");
            stream.Position = 0;
            var flags = BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile;
            var cache = BitmapCacheOption.None;
            BitmapDecoder decoder;
            if (PngSignature.SequenceEqual(header.Take(8))) decoder = new PngBitmapDecoder(stream, flags, cache);
            else if (header[0] == 0xff && header[1] == 0xd8 && header[2] == 0xff) decoder = new JpegBitmapDecoder(stream, flags, cache);
            else if (header[0] == 'B' && header[1] == 'M') decoder = new BmpBitmapDecoder(stream, flags, cache);
            else if (Encoding.ASCII.GetString(header, 0, 3) == "GIF") decoder = new GifBitmapDecoder(stream, flags, cache);
            else if ((header[0] == 'I' && header[1] == 'I' && header[2] == 42 && header[3] == 0) ||
                     (header[0] == 'M' && header[1] == 'M' && header[2] == 0 && header[3] == 42)) decoder = new TiffBitmapDecoder(stream, flags, cache);
            else if (header[0] == 0 && header[1] == 0 && header[2] == 1 && header[3] == 0) decoder = new IconBitmapDecoder(stream, flags, cache);
            else if (Encoding.ASCII.GetString(header, 0, 4) == "RIFF" && Encoding.ASCII.GetString(header, 8, 4) == "WEBP")
                decoder = BitmapDecoder.Create(stream, flags, cache);
            else throw new InvalidDataException("この形式の画像は開けません。PNGまたはJPEGなどの画像を選んでください。");
            if (decoder.Frames.Count == 0 || decoder.Frames.Count > 512) throw new InvalidDataException("画像のフレーム数が範囲外です。");
            var frame = decoder.Frames[0];
            int width = frame.PixelWidth, height = frame.PixelHeight;
            Check(width, height);
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            int stride = checked(width * 4);
            var pixels = new byte[checked(stride * height)];
            converted.CopyPixels(pixels, stride, 0);
            var clean = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            clean.Freeze();
            return clean;
        }
        public static long PixelRoom(IEnumerable<Item> items) { return MaxDocumentPixels - Total(items); }
        public static long ByteRoom(IEnumerable<Item> items) {
            long other = 0, images = 0;
            foreach (var item in items) {
                var stroke = item as StrokeItem; var text = item as TextItem; var image = item as ImageItem;
                if (stroke != null) other += 120 + stroke.Points.Count * 72L;
                else if (text != null) other += 200 + text.Text.Length * 6L;
                else if (image != null) { other += 200; images += (image.EncodedBytes + 2) / 3 * 4; }
                else other += 300;
            }
            return Math.Min(MaxFileBytes, (Scene.MaxDocumentBytes * 95L / 100 - other - images) * 3 / 4);
        }
        public static long EncodedSize(BitmapSource bitmap) {
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var memory = new MemoryStream()) { encoder.Save(memory); return memory.Length; }
        }
        public static BitmapSource Shrink(BitmapSource bitmap, double scale) {
            var scaled = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
            // Cache the pixels so every redraw does not resample the original again.
            var cached = new CachedBitmap(scaled, BitmapCreateOptions.None, BitmapCacheOption.OnLoad); cached.Freeze(); return cached;
        }
        public static void Check(int width, int height) {
            if (width <= 0 || height <= 0 || width > MaxSide || height > MaxSide || (long)width * height > MaxPixels) throw new InvalidDataException("画像を縮小してください。1枚につき一辺20,000 px、4,000万画素までです。");
        }
    }
    partial class Scene {
        public List<Item> Items = new List<Item>();
        public Point Offset = new Point(0, 0); public double Zoom = 1;
        class Snapshot {
            public List<Item> Items;
            public long Revision;
        }
        readonly List<Snapshot> undo = new List<Snapshot>(), redo = new List<Snapshot>();
        long revision, nextRevision, savedRevision, viewRevision, savedViewRevision;
        public long Revision { get { return revision; } }
        public long ViewRevision { get { return viewRevision; } }
        public bool Dirty {
            get { return revision != savedRevision || (Items.Count > 0 && viewRevision != savedViewRevision); }
            set { savedRevision = value ? -1 : revision; savedViewRevision = viewRevision; }
        }
        public bool CanUndo { get { return undo.Count > 0; } }
        public bool CanRedo { get { return redo.Count > 0; } }
        Snapshot Capture() { return new Snapshot { Items = Items.Select(i => i.Copy()).ToList(), Revision = revision }; }
        // Frozen bitmaps and unchanged stroke lists are shared by snapshots. Count each only once
        // while capping memory retained by past edits, even after a series of large paste/delete operations.
        public void Remember() {
            undo.Add(Capture()); redo.Clear(); revision = ++nextRevision;
            int copies = 0;
            long pixels = 0, points = 0;
            var images = new HashSet<BitmapSource>();
            var lines = new HashSet<List<Mark>>();
            for (int i = undo.Count - 1; i >= 0; i--) {
                var snapshot = undo[i];
                copies += snapshot.Items.Count;
                foreach (var item in snapshot.Items) {
                    var image = item as ImageItem;
                    if (image != null && images.Add(image.Bitmap)) pixels += (long)image.Bitmap.PixelWidth * image.Bitmap.PixelHeight;
                    var stroke = item as StrokeItem;
                    if (stroke != null && lines.Add(stroke.Points)) points += stroke.Points.Count;
                }
                if (i < undo.Count - 1 && (undo.Count - i > 100 || copies > 200000 || pixels > Pictures.MaxDocumentPixels || points > MaxPoints * 2L)) {
                    undo.RemoveRange(0, i + 1);
                    break;
                }
            }
        }
        public void Undo(bool forward) {
            var from = forward ? redo : undo; var to = forward ? undo : redo;
            if (from.Count == 0) return;
            to.Add(Capture()); var previous = from[from.Count - 1]; from.RemoveAt(from.Count - 1);
            Items = previous.Items; revision = previous.Revision;
        }
        public Point World(Point p) { return new Point((p.X - Offset.X) / Zoom, (p.Y - Offset.Y) / Zoom); }
        public Point Screen(Point p) { return new Point(p.X * Zoom + Offset.X, p.Y * Zoom + Offset.Y); }
        public void ZoomAt(Point p, double factor) {
            var world = World(p); double zoom = Math.Max(0.15, Math.Min(5, Zoom * factor));
            SetView(new Point(p.X - world.X * zoom, p.Y - world.Y * zoom), zoom);
        }
        public void SetView(Point offset, double zoom) { if (Offset == offset && Zoom == zoom) return; Offset = offset; Zoom = zoom; if (Items.Count > 0) viewRevision++; }
        public void Pan(Vector delta) { SetView(Offset + delta, Zoom); }
        public bool Fit(Rect view) {
            var bounds = Rect.Empty;
            foreach (var item in Items) bounds.Union(item.Bounds);
            if (bounds.IsEmpty || view.Width <= 80 || view.Height <= 80) return false;
            double ratio = Math.Min((view.Width - 80) / Math.Max(1, bounds.Width), (view.Height - 80) / Math.Max(1, bounds.Height));
            double zoom = Math.Min(1, Math.Max(0.15, ratio));
            SetView(new Point(view.Left + view.Width / 2 - (bounds.Left + bounds.Width / 2) * zoom,
                              view.Top + view.Height / 2 - (bounds.Top + bounds.Height / 2) * zoom), zoom);
            return ratio >= 0.15;
        }
        public const string Extension = ".usugami", LegacyExtension = ".layer";
        public const int MaxItems = 30000;
        public const int MaxStrokePoints = 60000, MaxPoints = 1000000, MaxText = 250000;
        public const long MaxDocumentBytes = 150000000;
        public static bool IsDocument(string path) { var ext = Path.GetExtension(path ?? "") ?? ""; return ext.Equals(Extension, StringComparison.OrdinalIgnoreCase) || ext.Equals(LegacyExtension, StringComparison.OrdinalIgnoreCase); }
        public void ClearHistory() { undo.Clear(); redo.Clear(); revision = ++nextRevision; }
        public void CheckSpace(int newItems, int newCharacters) {
            if (Items.Count + newItems > MaxItems) throw new InvalidDataException("項目数の上限です。新しいファイルに分けてください。");
            if (newCharacters > 0 && Items.OfType<TextItem>().Sum(t => t.Text.Length) + newCharacters > MaxText)
                throw new InvalidDataException("文字数の上限です。テキストを短くしてください。");
        }
        public void Save(string path) { Write(path); Dirty = false; }
        public void Write(string path) { AtomicFile.Write(path, WriteTo); }
        public void Load(string path) {
            using (var input = File.OpenRead(path)) LoadFrom(input);
        }
        public static string F(double n) { return n.ToString("R", CultureInfo.InvariantCulture); }
        // Only #AARRGGBB / #RRGGBB: ColorConverter also accepts "ContextColor <uri>", which would load an ICC profile from an arbitrary location.
        public static Color ParseColor(string s) {
            if (s == null || !Regex.IsMatch(s, @"\A#([0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})\z")) throw new InvalidDataException("色の指定が不正です。");
            uint v = uint.Parse(s.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return s.Length == 7 ? Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v) : Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
        }
        static double Number(string s) { double n = double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture); if (double.IsNaN(n) || double.IsInfinity(n) || Math.Abs(n) > 1e9) throw new InvalidDataException("座標が範囲外です。"); return n; }
    }

    enum Tool { Pen, Marker, Eraser, Line, Arrow, Rectangle, Ellipse, Text, Select, Pan }
    enum Board { None, Dim, White }
    class Surface : FrameworkElement {
        readonly Controller owner; public readonly Scene Scene;
        public Tool Tool = Tool.Pen; public Color Color = Colors.Crimson; public double PenWidth = 4; public Board Board;
        public Item Selected;
        StrokeItem stroke; ShapeItem shape; Point previous, downPos, start; Rect startBounds;
        bool dragging, panning, resizing, moved, erased; Point? hover; int remainingPoints;
        const double EraserRadius = 12;
        // A nonzero alpha makes the entire HWND receive pen/mouse input.
        static readonly Brush HitBrush = Frozen(Color.FromArgb(1, 0, 0, 0)), DimBrush = Frozen(Color.FromArgb(140, 0, 0, 0)), WhiteBrush = Frozen(Color.FromRgb(250, 250, 252));
        static readonly Pen SelectPen = FrozenPen(Color.FromRgb(79, 125, 243), 1.5, true), HandlePen = FrozenPen(Color.FromRgb(79, 125, 243), 2, false), RingDark = FrozenPen(Color.FromArgb(150, 0, 0, 0), 3, false), RingLight = FrozenPen(Colors.White, 1.5, false);
        static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        static Pen FrozenPen(Color c, double w, bool dash) { var p = new Pen(Frozen(c), w); if (dash) p.DashStyle = new DashStyle(new double[] { 4, 3 }, 0); p.Freeze(); return p; }
        public static Brush BoardBrush(Board board) { return board == Board.Dim ? DimBrush : board == Board.White ? WhiteBrush : null; }
        public Surface(Controller owner, Scene scene) {
            this.owner = owner; Scene = scene; Focusable = true; ClipToBounds = true; Cursor = Cursors.Pen;
            MouseDown += Down; MouseMove += Move; MouseUp += Up; MouseWheel += Wheel;
            MouseLeave += delegate { if (hover != null) { hover = null; InvalidateVisual(); } };
            LostMouseCapture += delegate { Finish(); };
        }
        public bool Busy { get { return dragging || panning; } }
        protected override void OnRender(DrawingContext dc) {
            dc.DrawRectangle(owner.Drawing ? (BoardBrush(Board) ?? HitBrush) : Brushes.Transparent, null, new Rect(RenderSize));
            dc.PushTransform(new TranslateTransform(Scene.Offset.X, Scene.Offset.Y)); dc.PushTransform(new ScaleTransform(Scene.Zoom, Scene.Zoom));
            foreach (var item in Scene.Items) item.Draw(dc);
            if (shape != null) shape.Draw(dc);
            dc.Pop(); dc.Pop();
            if (Selected != null && owner.Drawing) {
                var b = Selected.Bounds; var r = new Rect(Scene.Screen(b.TopLeft), Scene.Screen(b.BottomRight)); r.Inflate(3, 3);
                dc.DrawRectangle(null, SelectPen, r);
                dc.DrawRoundedRectangle(Brushes.White, HandlePen, new Rect(r.Right - 6, r.Bottom - 6, 12, 12), 3, 3);
            }
            if (hover != null && owner.Drawing && Tool == Tool.Eraser) { dc.DrawEllipse(null, RingDark, hover.Value, EraserRadius, EraserRadius); dc.DrawEllipse(null, RingLight, hover.Value, EraserRadius, EraserRadius); }
        }
        IEnumerable<Mark> Marks(MouseEventArgs e) {
            // Promoted pen events carry every digitizer sample; use them all for smooth, pressure-aware lines.
            if (e.StylusDevice != null) {
                var points = e.StylusDevice.GetStylusPoints(this);
                bool pressure = points.Description.HasProperty(StylusPointProperties.NormalPressure);
                foreach (var sp in points) yield return new Mark(Scene.World(new Point(sp.X, sp.Y)), pressure ? sp.PressureFactor : 1);
                if (points.Count > 0) yield break;
            }
            yield return new Mark(Scene.World(e.GetPosition(this)), 1);
        }
        Item HitItem(Point p) { return Enumerable.Reverse(Scene.Items).FirstOrDefault(i => i.Hit(p, 6 / Scene.Zoom)); }
        bool OnHandle(Point pos) { if (Selected == null) return false; var b = Selected.Bounds; return (pos - Scene.Screen(b.BottomRight)).Length < 14; }
        void Down(object sender, MouseButtonEventArgs e) {
            if (!owner.Drawing || owner.InputBlocked || Busy) return;
            if (owner.CommitPrompt()) { e.Handled = true; return; }
            var pos = e.GetPosition(this); var p = Scene.World(pos);
            if (e.ChangedButton == MouseButton.Middle || (e.ChangedButton == MouseButton.Left && Tool == Tool.Pan)) {
                panning = true; previous = pos; CaptureMouse(); Cursor = Cursors.ScrollAll; e.Handled = true; return;
            }
            if (e.ChangedButton != MouseButton.Left) return;
            e.Handled = true; previous = downPos = pos; start = p; moved = false;
            switch (Tool) {
                case Tool.Pen: case Tool.Marker:
                    if (Scene.Items.Count >= Scene.MaxItems) { owner.Toast("項目数の上限です。新しいファイルに分けてください"); return; }
                    remainingPoints = Math.Min(Scene.MaxStrokePoints, Scene.MaxPoints - Scene.Items.OfType<StrokeItem>().Sum(i => i.Points.Count));
                    if (remainingPoints <= 0) { owner.Toast("線の上限です。新しいファイルに分けてください"); return; }
                    Selected = null; Scene.Remember();
                    stroke = new StrokeItem { Color = Color, Width = PenWidth * (Tool == Tool.Marker ? 4 : 1) / Scene.Zoom, Marker = Tool == Tool.Marker };
                    foreach (var m in Marks(e).Take(remainingPoints)) stroke.Add(m);
                    Scene.Items.Add(stroke); break;
                case Tool.Line: case Tool.Arrow: case Tool.Rectangle: case Tool.Ellipse:
                    if (Scene.Items.Count >= Scene.MaxItems) { owner.Toast("項目数の上限です。新しいファイルに分けてください"); return; }
                    Selected = null;
                    shape = new ShapeItem { Kind = Tool == Tool.Line ? ShapeKind.Line : Tool == Tool.Arrow ? ShapeKind.Arrow : Tool == Tool.Rectangle ? ShapeKind.Rectangle : ShapeKind.Ellipse, Start = p, End = p, Color = Color, Width = Math.Max(1.5, PenWidth) / Scene.Zoom };
                    break;
                case Tool.Eraser: erased = false; Erase(p); break;
                case Tool.Text: {
                    var text = Scene.Items.OfType<TextItem>().LastOrDefault(t => t.Hit(p, 4 / Scene.Zoom));
                    Dispatcher.BeginInvoke(new Action(delegate { if (text != null) owner.EditText(text); else owner.CreateText(p, pos); }));
                    return;
                }
                case Tool.Select: {
                    resizing = OnHandle(pos);
                    if (!resizing) Selected = HitItem(p);
                    var text = Selected as TextItem;
                    if (text != null && e.ClickCount == 2) { Dispatcher.BeginInvoke(new Action(delegate { owner.EditText(text); })); InvalidateVisual(); return; }
                    if (Selected != null) startBounds = Selected.Bounds;
                    break;
                }
            }
            dragging = true; CaptureMouse(); InvalidateVisual(); owner.UpdateStatus();
        }
        void Move(object sender, MouseEventArgs e) {
            var pos = e.GetPosition(this);
            if (Tool == Tool.Eraser && owner.Drawing) { hover = pos; if (!dragging) InvalidateVisual(); }
            if (!dragging && !panning && owner.Drawing && Tool == Tool.Select) Cursor = OnHandle(pos) ? Cursors.SizeNWSE : Cursors.Arrow;
            if (panning) { Scene.Pan(pos - previous); previous = pos; owner.UpdateStatus(); InvalidateVisual(); return; }
            if (!dragging) return;
            var p = Scene.World(pos);
            if (stroke != null) {
                foreach (var m in Marks(e)) {
                    if (stroke.Points.Count >= remainingPoints) { Finish(); ReleaseMouseCapture(); owner.Toast("線が長くなったので、ここで区切りました"); return; }
                    if ((m.Position - stroke.Points[stroke.Points.Count - 1].Position).Length > 0.4 / Scene.Zoom) stroke.Add(m);
                }
            }
            else if (shape != null) { shape.End = Constrain(shape.Kind, start, p); shape.Invalidate(); }
            else if (Tool == Tool.Eraser) {
                // Sample along the drag so fast movements still hit thin lines in between.
                var from = Scene.World(previous); var step = p - from; int n = Math.Max(1, (int)Math.Ceiling(step.Length * Scene.Zoom / (EraserRadius / 2)));
                for (int i = 1; i <= n; i++) Erase(from + step * ((double)i / n));
            } else if (Tool == Tool.Select && Selected != null) {
                if (!moved) { if ((pos - downPos).Length < 3) return; Scene.Remember(); moved = true; }
                if (resizing) { var b = Selected.Bounds; double width = Math.Max(16 / Scene.Zoom, p.X - startBounds.Left); if (b.Width > 0.001) Selected.Scale(b.TopLeft, width / b.Width); }
                else Selected.Move((pos - previous) / Scene.Zoom);
            }
            previous = pos; InvalidateVisual();
        }
        static Point Constrain(ShapeKind kind, Point a, Point b) {
            if (!Native.IsDown(0x10)) return b;
            var v = b - a;
            if (kind == ShapeKind.Line || kind == ShapeKind.Arrow) {
                double angle = Math.Round(Math.Atan2(v.Y, v.X) / (Math.PI / 4)) * (Math.PI / 4);
                return a + new Vector(Math.Cos(angle) * v.Length, Math.Sin(angle) * v.Length);
            }
            double s = Math.Max(Math.Abs(v.X), Math.Abs(v.Y));
            return a + new Vector(s * (v.X < 0 ? -1 : 1), s * (v.Y < 0 ? -1 : 1));
        }
        void Erase(Point p) {
            double r = EraserRadius / Scene.Zoom;
            var matches = Scene.Items.Where(i => !(i is ImageItem) && i.Hit(p, r)).ToList();
            if (matches.Count == 0) return;
            if (!erased) { Scene.Remember(); erased = true; }
            foreach (var item in matches) { Scene.Items.Remove(item); if (item == Selected) Selected = null; }
        }
        void Up(object sender, MouseButtonEventArgs e) { if (!Busy) return; Finish(); ReleaseMouseCapture(); }
        public void Finish() {
            if (shape != null && (Scene.Screen(shape.End) - Scene.Screen(shape.Start)).Length >= 3) { Scene.Remember(); Scene.Items.Add(shape); }
            bool was = Busy;
            dragging = panning = resizing = moved = false; stroke = null; shape = null;
            Cursor = owner.CursorFor(Tool);
            if (was) { owner.UpdateStatus(); InvalidateVisual(); }
        }
        void Wheel(object sender, MouseWheelEventArgs e) {
            if (!owner.Drawing || owner.InputBlocked) return;
            e.Handled = true;
            if (owner.Follow) { owner.ScrollPage(e.Delta, Native.IsDown(0x10)); return; }
            if (Native.IsDown(0x11)) Scene.ZoomAt(e.GetPosition(this), e.Delta > 0 ? 1.12 : 1 / 1.12);
            else if (Native.IsDown(0x10)) Scene.Pan(new Vector(e.Delta, 0));
            else Scene.Pan(new Vector(0, e.Delta));
            owner.UpdateStatus(); InvalidateVisual();
        }
    }

    static class Theme {
        public static readonly Brush Text = Make(0xF1, 0xF5, 0xFC), Muted = Make(0xAD, 0xBA, 0xCE), Accent = Make(0x36, 0x5F, 0xD1), Teal = Make(0x0B, 0x78, 0x66),
            Card = Make(0x14, 0x19, 0x22), Line = Make(0x2A, 0x31, 0x40), Good = Make(0x34, 0xD3, 0x99), Warn = Make(0xF5, 0x9E, 0x0B), Bad = Make(0xF8, 0x71, 0x71), Off = Make(0x3A, 0x44, 0x57), Field = Make(0x0B, 0x0F, 0x17), Key = Make(0x22, 0x2A, 0x38);
        static Brush Make(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
        public static ResourceDictionary Load() { return (ResourceDictionary)XamlReader.Parse(Xaml); }
        public static Border CardBorder(UIElement child) {
            return new Border { Child = child, Background = Card, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(10, 8, 10, 10), Margin = new Thickness(14),
                Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 4, Opacity = 0.45, Direction = 270 } };
        }
        // Lucide-style 24×24 stroke icons.
        public static readonly Dictionary<string, string> Icons = new Dictionary<string, string> {
            { "pen", "M12 20h9 M16.5 3.5a2.12 2.12 0 0 1 3 3L7 19l-4 1l1-4z" },
            { "highlighter", "M9 11l-6 6v3h9l3-3 M22 12l-4.6 4.6a2 2 0 0 1-2.8 0l-5.2-5.2a2 2 0 0 1 0-2.8L14 4" },
            { "eraser", "M7 21l-4.3-4.3c-1-1-1-2.5 0-3.4l9.6-9.6c1-1 2.5-1 3.4 0l5.6 5.6c1 1 1 2.5 0 3.4L13 21 M22 21H7 M5 11l9 9" },
            { "line", "M5 19L19 5" },
            { "arrow", "M5 19L19 5 M9 5h10v10" },
            { "rect", "M5 4h14a1 1 0 0 1 1 1v14a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1z" },
            { "ellipse", "M3 12a9 8 0 1 0 18 0a9 8 0 1 0-18 0z" },
            { "text", "M4 7V4h16v3 M9 20h6 M12 4v16" },
            { "pointer", "M4 4l7 17l2.5-7.5L21 11z M13.5 13.5l6 6" },
            { "hand", "M18 11V6a2 2 0 0 0-4 0 M14 10V4a2 2 0 0 0-4 0v2 M10 10.5V6a2 2 0 0 0-4 0v8 M18 8a2 2 0 1 1 4 0v6a8 8 0 0 1-8 8h-2c-2.8 0-4.5-0.9-6-2.3l-3.6-3.6a2 2 0 0 1 2.8-2.8L7 15" },
            { "undo", "M9 14L4 9l5-5 M4 9h10.5a5.5 5.5 0 0 1 0 11H11" },
            { "redo", "M15 14l5-5l-5-5 M20 9H9.5a5.5 5.5 0 0 0 0 11H13" },
            { "image", "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z M9 11a2 2 0 1 0 0-4a2 2 0 0 0 0 4z M21 15l-3.1-3.1a2 2 0 0 0-2.8 0L6 21" },
            { "paste", "M9 2h6a1 1 0 0 1 1 1v2a1 1 0 0 1-1 1H9a1 1 0 0 1-1-1V3a1 1 0 0 1 1-1z M16 4h2a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2h2" },
            { "trash", "M3 6h18 M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6 M8 6V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2 M10 11v6 M14 11v6" },
            { "save", "M19 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h11l5 5v11a2 2 0 0 1-2 2z M17 21v-8H7v8 M7 3v5h8" },
            { "folder", "M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.7-0.9L9.6 3.9A2 2 0 0 0 7.9 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2z" },
            { "download", "M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4 M7 10l5 5l5-5 M12 15V3" },
            { "monitor", "M4 3h16a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z M8 21h8 M12 17v4" },
            { "copy", "M10 8h10a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H10a2 2 0 0 1-2-2V10a2 2 0 0 1 2-2z M4 16a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h10a2 2 0 0 1 2 2" },
            { "clear", "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z M9 9l6 6 M15 9l-6 6" },
            { "target", "M12 2v4 M12 18v4 M2 12h4 M18 12h4 M12 17a5 5 0 1 0 0-10a5 5 0 0 0 0 10z" },
            { "eye", "M2 12C4.5 7.5 8 5 12 5s7.5 2.5 10 7c-2.5 4.5-6 7-10 7s-7.5-2.5-10-7z M12 15a3 3 0 1 0 0-6a3 3 0 0 0 0 6z" },
            { "board", "M3 4h18v12H3z M8 21l4-5l4 5" },
            { "key", "M7.5 20a4.5 4.5 0 1 0 0-9a4.5 4.5 0 0 0 0 9z M10.7 12.3L21 2 M17 6l3 3 M14.5 8.5l2 2" },
            { "help", "M12 22a10 10 0 1 0 0-20a10 10 0 0 0 0 20z M9.1 9a3 3 0 0 1 5.8 1c0 2-3 3-3 3 M12 17h0.01" },
            { "minus", "M5 12h14" }, { "x", "M18 6L6 18 M6 6l12 12" }, { "plus", "M12 5v14 M5 12h14" },
            { "chevronUp", "M6 15l6-6l6 6" }, { "chevronDown", "M6 9l6 6l6-6" }
        };
        public static FrameworkElement Icon(string name, double size) {
            var path = new Shapes.Path { Data = Geometry.Parse(Icons[name]), StrokeThickness = 1.9, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            path.SetBinding(Shapes.Shape.StrokeProperty, new Binding("Foreground") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Control), 1) });
            var canvas = new Canvas { Width = 24, Height = 24 }; canvas.Children.Add(path);
            return new Viewbox { Width = size, Height = size, Child = canvas };
        }
        public static FrameworkElement Logo(double size) {
            var grid = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
            grid.Children.Add(new Border { CornerRadius = new CornerRadius(size * 0.26), Background = new LinearGradientBrush(Color.FromRgb(99, 102, 241), Color.FromRgb(34, 211, 238), 45) });
            var canvas = new Canvas { Width = 24, Height = 24 };
            canvas.Children.Add(new Shapes.Path { Data = Geometry.Parse("M5.8 12C9.4 6.6 14 14 18.4 8.6"), Stroke = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)), StrokeThickness = 2.5, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            canvas.Children.Add(new Shapes.Path { Data = Geometry.Parse("M5.8 16.5C9.4 11 14 18.6 18.4 13.1"), Stroke = Brushes.White, StrokeThickness = 2.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            grid.Children.Add(new Viewbox { Child = canvas });
            return grid;
        }
        const string Xaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Style TargetType='ToolTip'>
    <Setter Property='Foreground' Value='#E6EAF2'/>
    <Setter Property='FontFamily' Value='Yu Gothic UI'/>
    <Setter Property='FontSize' Value='12'/>
    <Setter Property='HasDropShadow' Value='False'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ToolTip'>
      <Border Background='#0B0F17' BorderBrush='#343D4F' BorderThickness='1' CornerRadius='6' Padding='9,5'><ContentPresenter/></Border>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='Btn' TargetType='Button'>
    <Setter Property='Foreground' Value='#C9D1DE'/>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='Padding' Value='8'/>
    <Setter Property='Margin' Value='1'/>
    <Setter Property='MinWidth' Value='36'/>
    <Setter Property='MinHeight' Value='36'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='ToolTipService.InitialShowDelay' Value='300'/>
    <Setter Property='ToolTipService.ShowOnDisabled' Value='True'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
      <Border x:Name='b' Background='{TemplateBinding Background}' CornerRadius='8' Padding='{TemplateBinding Padding}' SnapsToDevicePixels='True'>
        <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
      </Border>
      <ControlTemplate.Triggers>
        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Background' Value='#262E3D'/><Setter Property='Foreground' Value='#FFFFFF'/></Trigger>
        <Trigger Property='IsPressed' Value='True'><Setter TargetName='b' Property='Background' Value='#313B4E'/></Trigger>
        <Trigger Property='Tag' Value='on'><Setter TargetName='b' Property='Background' Value='#365FD1'/><Setter Property='Foreground' Value='#FFFFFF'/></Trigger>
        <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.35'/></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='Action' TargetType='Button' BasedOn='{StaticResource Btn}'>
    <Setter Property='MinWidth' Value='54'/>
    <Setter Property='Padding' Value='6,6,6,5'/>
  </Style>
  <Style x:Key='Swatch' TargetType='Button'>
    <Setter Property='Width' Value='28'/>
    <Setter Property='Height' Value='28'/>
    <Setter Property='Margin' Value='1'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='Foreground' Value='#FFFFFF'/>
    <Setter Property='ToolTipService.InitialShowDelay' Value='300'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
      <Grid Background='Transparent'>
        <Ellipse x:Name='ring' Stroke='Transparent' StrokeThickness='2'/>
        <Ellipse Margin='5' Fill='{TemplateBinding Background}' Stroke='#40FFFFFF' StrokeThickness='1'/>
        <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
      </Grid>
      <ControlTemplate.Triggers>
        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='ring' Property='Stroke' Value='#5A6478'/></Trigger>
        <Trigger Property='Tag' Value='on'><Setter TargetName='ring' Property='Stroke' Value='#FFFFFF'/></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='Pill' TargetType='Button'>
    <Setter Property='Foreground' Value='#FFFFFF'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='Margin' Value='1,1,8,1'/>
    <Setter Property='Padding' Value='12,0,14,0'/>
    <Setter Property='Height' Value='36'/>
    <Setter Property='ToolTipService.InitialShowDelay' Value='300'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
      <Border x:Name='b' Background='{TemplateBinding Background}' CornerRadius='18' Padding='{TemplateBinding Padding}'>
        <ContentPresenter VerticalAlignment='Center'/>
      </Border>
      <ControlTemplate.Triggers>
        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Opacity' Value='0.88'/></Trigger>
        <Trigger Property='IsPressed' Value='True'><Setter TargetName='b' Property='Opacity' Value='0.75'/></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='Plain' TargetType='Button'>
    <Setter Property='Foreground' Value='#E6EAF2'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='ToolTipService.InitialShowDelay' Value='300'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
      <Border Background='Transparent' Padding='2,4'><ContentPresenter VerticalAlignment='Center'/></Border>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='Slim' TargetType='Slider'>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='IsMoveToPointEnabled' Value='True'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Slider'>
      <Grid Background='Transparent' Height='24'>
        <Border Height='4' CornerRadius='2' Background='#323B4C' VerticalAlignment='Center'/>
        <Track x:Name='PART_Track'>
          <Track.DecreaseRepeatButton><RepeatButton Focusable='False'><RepeatButton.Template><ControlTemplate TargetType='RepeatButton'><Grid Background='Transparent'><Border Height='4' CornerRadius='2' Background='#4F7DF3'/></Grid></ControlTemplate></RepeatButton.Template></RepeatButton></Track.DecreaseRepeatButton>
          <Track.IncreaseRepeatButton><RepeatButton Focusable='False'><RepeatButton.Template><ControlTemplate TargetType='RepeatButton'><Border Background='Transparent'/></ControlTemplate></RepeatButton.Template></RepeatButton></Track.IncreaseRepeatButton>
          <Track.Thumb><Thumb Focusable='False'><Thumb.Template><ControlTemplate TargetType='Thumb'><Ellipse Width='14' Height='14' Fill='#FFFFFF' Stroke='#4F7DF3' StrokeThickness='2'/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
        </Track>
      </Grid>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
</ResourceDictionary>";
    }

    partial class Controller {
        readonly Application app; public readonly Scene Scene = new Scene();
        Window overlay, bar, help, prompt; Action commitPrompt; Surface surface; Settings settings; string settingsPath;
        TextBlock status, bridgeText, fileText, modeText, boardText; Shapes.Ellipse bridgeDot, widthPreview; Border followTrack; Shapes.Ellipse followKnob;
        Button mode, undoButton, redoButton, compactButton, miniButton, miniMode, customSwatch; Panel extra, toolsRow; DockPanel header; Slider widthSlider;
        Button miniUndo, miniPen, miniMarker, miniEraser, miniEye, eyeButton, deleteButton, clearButton, followButton;
        TextBlock visibilityLabel, widthValue, miniTitle, toolLabel;
        Panel miniTools;
        string clipboardCode;
        readonly Stopwatch clipboardAge = new Stopwatch();
        uint clipboardNumber;
        bool recoveryPending, recoveryError, settingsError;
        long lastRecovery = -1, lastRecoveryView = -1;
        readonly Dictionary<Tool, Button> toolButtons = new Dictionary<Tool, Button>();
        readonly List<KeyValuePair<Color, Button>> swatches = new List<KeyValuePair<Color, Button>>();
        public bool InputBlocked { get { return exiting || (modal > 0 && prompt == null); } }
        public bool Drawing = false, Follow; bool visible = true, exiting, drawKeys, mini, offeringRecovery; int modal, ticks;
        IntPtr overlayHandle, barHandle; Forms.NotifyIcon tray; Bridge bridge;
        DispatcherTimer statusTimer; string notice = ""; DateTime noticeUntil; string file;
        readonly ScrollFollower follower = new ScrollFollower();
        string token;
        static readonly uint[] GlobalKeys = { 0x41, 0x48, 0x5A, 0x56, 0x51 };
        static readonly string[] GlobalNames = { "Ctrl+Alt+A", "Ctrl+Alt+H", "Ctrl+Alt+Z", "Ctrl+Alt+V", "Ctrl+Alt+Q" };
        // Registered only while drawing, and released whenever a dialog needs the keyboard.
        static readonly uint[,] DrawKeys = { { 10, 0x4000, 0x1B }, { 11, 0x4002, 0x5A }, { 12, 0x4002, 0x59 }, { 13, 0x4006, 0x5A }, { 14, 0x4000, 0x2E }, { 15, 0x4002, 0x53 } };
        static readonly string[] DrawNames = { "Esc", "Ctrl+Z", "Ctrl+Y", "Ctrl+Shift+Z", "Delete", "Ctrl+S" };
        readonly List<string> unavailableKeys = new List<string>();
        readonly List<string> unavailableDrawKeys = new List<string>();
        static readonly string[,] Palette = { { "#F43F5E", "赤" }, { "#FB923C", "オレンジ" }, { "#FACC15", "黄" }, { "#22C55E", "緑" }, { "#38BDF8", "水色" }, { "#A78BFA", "紫" }, { "#FFFFFF", "白" }, { "#111827", "黒" } };
        string RecoveryPath { get { return Path.Combine(Settings.Folder, "recovery.bin"); } }
        string OldRecoveryPath { get { return Path.Combine(Settings.Folder, "recovery.usugami"); } }
        public Controller(Application app) { this.app = app; }

        public void Start(string startupFile) {
            settingsPath = Path.Combine(Settings.Folder, "settings.xml");
            settings = Settings.Load(settingsPath);
            // The connection key survives restarts so the browser extension stays paired.
            bool newKey = !Settings.ValidKey(settings.Key);
            if (newKey) settings.Key = Settings.NewKey();
            if (!settings.Unreadable && (newKey || settings.NeedsMigration)) SaveSettings();
            token = settings.Key;
            app.Resources = Theme.Load();
            overlay = new Window { Title = "Usugami Canvas", WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ResizeMode = ResizeMode.NoResize, Topmost = true, ShowInTaskbar = false, ShowActivated = false };
            surface = new Surface(this, Scene) { Color = settings.Color, PenWidth = settings.Width }; overlay.Content = surface;
            overlay.SourceInitialized += delegate {
                overlayHandle = new WindowInteropHelper(overlay).Handle;
                Native.SetStyle(overlayHandle, true); ResizeOverlay();
            };
            overlay.Show();
            BuildToolbar();
            bar.SourceInitialized += delegate {
                barHandle = new WindowInteropHelper(bar).Handle;
                Native.OwnBy(barHandle, overlayHandle);
                HwndSource.FromHwnd(barHandle).AddHook(WndProc);
                for (int i = 0; i < GlobalKeys.Length; i++) if (!Native.RegisterHotKey(barHandle, i + 1, 0x4003, GlobalKeys[i])) unavailableKeys.Add(GlobalNames[i]);
                if (unavailableKeys.Count > 0) Toast(KeyWarning());
            };
            bar.Show(); PlaceToolbar();
            tray = new Forms.NotifyIcon { Icon = TrayIcon(), Text = "Usugami", Visible = true };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("ツールバーを手前に戻す", null, delegate { Later(RevealToolbar); });
            menu.Items.Add("描画 / 操作を切替  (Ctrl+Alt+A)", null, delegate { Later(ToggleDrawing); });
            menu.Items.Add("表示 / 非表示  (Ctrl+Alt+H)", null, delegate { Later(ToggleVisible); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Usugami を終了  (Ctrl+Alt+Q)", null, delegate { Later(Exit); });
            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate(object s, Forms.MouseEventArgs e) { if (e.Button == Forms.MouseButtons.Left) Later(RevealToolbar); };
            if (settings.Unreadable) Toast("設定を読み込めませんでした。元の設定を残し、今回は一時的な接続キーを使います");
            else if (settingsError) Toast("設定を保護して保存できませんでした。今回の設定は終了時に失われる可能性があります");
            else if (settings.KeyUnavailable) Toast("以前のキーを復元できなかったため、新しい接続キーを発行しました");
            statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            statusTimer.Tick += delegate { Tick(); }; statusTimer.Start();
            SystemEvents.DisplaySettingsChanged += DisplayChanged;
            UpdateTray(); UpdateStatus();
            app.Dispatcher.BeginInvoke(new Action(delegate {
                OfferRecovery();
                if (startupFile != null && !Scene.Dirty) Run(delegate { LoadFile(startupFile); });
            }), DispatcherPriority.ApplicationIdle);
        }
        void Later(Action action) { app.Dispatcher.BeginInvoke(new Action(delegate { Run(action); })); }
        void DisplayChanged(object sender, EventArgs e) { app.Dispatcher.BeginInvoke(new Action(delegate { ResizeOverlay(); if (bar.IsVisible) PlaceToolbar(); })); }
        void ResizeOverlay() {
            var transform = HwndSource.FromHwnd(overlayHandle).CompositionTarget.TransformFromDevice;
            var rect = Forms.SystemInformation.VirtualScreen;
            var top = transform.Transform(new Point(rect.Left, rect.Top)); var size = transform.Transform(new Point(rect.Width, rect.Height));
            overlay.Left = top.X; overlay.Top = top.Y; overlay.Width = size.X; overlay.Height = size.Y;
        }
        double DeviceScale() {
            var source = PresentationSource.FromVisual(surface);
            return source == null || source.CompositionTarget == null ? 1 : source.CompositionTarget.TransformToDevice.M11;
        }

        // ---------- Toolbar ----------
        Style S(string key) { return (Style)app.Resources[key]; }
        Button Btn(object content, Action action, string tip, string style) {
            var b = new Button { Content = content, ToolTip = tip, Style = S(style) };
            AutomationProperties.SetName(b, tip.Split('（', '\n')[0]);
            b.Click += delegate { Run(action); }; return b;
        }
        Button Act(Panel panel, string icon, string label, Action action, string tip) {
            var stack = new StackPanel(); var ic = Theme.Icon(icon, 18); ic.HorizontalAlignment = HorizontalAlignment.Center; stack.Children.Add(ic);
            stack.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Margin = new Thickness(0, 3, 0, 0), HorizontalAlignment = HorizontalAlignment.Center });
            var b = Btn(stack, action, tip, "Action"); panel.Children.Add(b); return b;
        }
        static StackPanel Inline(string icon, string text, out TextBlock label) {
            var s = new StackPanel { Orientation = Orientation.Horizontal }; var ic = Theme.Icon(icon, 15); ic.VerticalAlignment = VerticalAlignment.Center; s.Children.Add(ic);
            label = new TextBlock { Text = text, Margin = new Thickness(6, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center }; s.Children.Add(label); return s;
        }
        static StackPanel Inline(string icon, string text) { TextBlock unused; return Inline(icon, text, out unused); }
        static StackPanel Row(Panel parent, double top) { var r = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, top, 0, 0) }; parent.Children.Add(r); return r; }
        static void Sep(Panel p) { p.Children.Add(new Border { Width = 1, Height = 22, Margin = new Thickness(6, 0, 6, 0), Background = Theme.Line, VerticalAlignment = VerticalAlignment.Center }); }
        void BuildToolbar() {
            bar = new Window { Title = "Usugami", SizeToContent = SizeToContent.WidthAndHeight, WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ResizeMode = ResizeMode.NoResize, Topmost = true, ShowInTaskbar = true, ShowActivated = false, Foreground = Theme.Text, FontFamily = new FontFamily("Yu Gothic UI"), FontSize = 12, UseLayoutRounding = true,
                Left = double.IsNaN(settings.Left) ? SystemParameters.WorkArea.Left + 24 : settings.Left, Top = double.IsNaN(settings.Top) ? SystemParameters.WorkArea.Top + 24 : settings.Top };
            TextOptions.SetTextFormattingMode(bar, TextFormattingMode.Display);
            var icon = AppIcon(); if (icon != null) bar.Icon = icon;
            bar.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e) { if (!exiting) { e.Cancel = true; Later(Exit); } };
            var root = new StackPanel(); var card = Theme.CardBorder(root);
            bar.Content = new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Child = card, MaxWidth = SystemParameters.WorkArea.Width, MaxHeight = SystemParameters.WorkArea.Height };

            var header = new DockPanel { Background = Brushes.Transparent, Margin = new Thickness(2, 0, 0, 6), Cursor = Cursors.SizeAll, ToolTip = "ドラッグで移動" };
            header.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) {
                if (e.ClickCount == 2) { ToggleMini(); e.Handled = true; return; }
                if (e.ButtonState == MouseButtonState.Pressed) try { bar.DragMove(); PlaceToolbar(); } catch (InvalidOperationException) { }
            };
            var exitButton = Btn(Inline("x", "終了"), Exit, "Usugami を終了（Ctrl+Alt+Q）", "Btn");
            exitButton.Foreground = new SolidColorBrush(Color.FromRgb(255, 183, 179));
            foreach (var b in new[] { exitButton, miniButton = Btn(Theme.Icon("minus", 14), ToggleMini, "ミニバーにする（タイトルをダブルクリックでも切替）", "Btn"), compactButton = Btn(Theme.Icon(settings.Compact ? "chevronDown" : "chevronUp", 14), ToggleCompact, "ツールバーを折りたたむ / 広げる", "Btn") }) {
                b.MinWidth = 30; b.MinHeight = 30; b.Padding = new Thickness(6); DockPanel.SetDock(b, Dock.Right); header.Children.Add(b);
            }
            var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(Theme.Logo(18));
            miniTitle = new TextBlock { Text = "Usugami", FontWeight = FontWeights.SemiBold, FontSize = 14, Margin = new Thickness(8, 0, 12, 1), VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(miniTitle);
            fileText = new TextBlock { Foreground = Theme.Muted, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 230 };
            toolLabel = new TextBlock { Foreground = Theme.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12,0,0,0) };
            // Shown only while minimized, so the draw/operate switch never disappears from the screen.
            miniMode = Btn(new TextBlock { FontWeight = FontWeights.SemiBold }, ToggleDrawing, "描画 / 操作を切り替え（Ctrl+Alt+A）", "Pill");
            miniMode.Height = 28; miniMode.Padding = new Thickness(12, 0, 12, 1); miniMode.Margin = new Thickness(0, 0, 6, 0); miniMode.Visibility = Visibility.Collapsed;
            title.Children.Add(fileText); title.Children.Add(toolLabel); title.Children.Add(miniMode);
            miniTools = Row(title, 0); miniTools.Visibility = Visibility.Collapsed;
            miniTools.Children.Add(miniPen = Btn(Theme.Icon("pen", 17), delegate { SelectTool(Tool.Pen); }, "ペン", "Btn"));
            miniTools.Children.Add(miniMarker = Btn(Theme.Icon("highlighter", 17), delegate { SelectTool(Tool.Marker); }, "蛍光ペン", "Btn"));
            miniTools.Children.Add(miniEraser = Btn(Theme.Icon("eraser", 17), delegate { SelectTool(Tool.Eraser); }, "消しゴム", "Btn"));
            miniTools.Children.Add(miniUndo = Btn(Theme.Icon("undo", 17), delegate { Undo(false); }, "元に戻す", "Btn"));
            miniTools.Children.Add(miniEye = Btn(Theme.Icon("eye", 17), ToggleVisible, "書き込みを隠す / 表示する", "Btn"));
            foreach (Button small in miniTools.Children) { small.MinHeight = small.MinWidth = 30; small.Padding = new Thickness(5); }
            header.Children.Add(title); root.Children.Add(header);
            this.header = header;

            var tools = toolsRow = Row(root, 0);
            var pill = new StackPanel { Orientation = Orientation.Horizontal };
            pill.Children.Add(new Shapes.Ellipse { Width = 8, Height = 8, Fill = Brushes.White, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            modeText = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center }; pill.Children.Add(modeText);
            pill.Children.Add(new TextBlock { Text = "Ctrl+Alt+A", FontSize = 10.5, Opacity = 0.75, Margin = new Thickness(8, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            mode = Btn(pill, ToggleDrawing, "描画モードと、下のアプリを操作するモードを切り替え", "Pill"); tools.Children.Add(mode);
            AddTool(tools, Tool.Pen, "pen", "ペン（筆圧対応）"); AddTool(tools, Tool.Marker, "highlighter", "蛍光ペン"); AddTool(tools, Tool.Eraser, "eraser", "消しゴム（なぞった線・図形・文字を消す）");
            Sep(tools);
            AddTool(tools, Tool.Line, "line", "直線（Shift で 45° 単位）"); AddTool(tools, Tool.Arrow, "arrow", "矢印（Shift で 45° 単位）"); AddTool(tools, Tool.Rectangle, "rect", "四角形（Shift で正方形）"); AddTool(tools, Tool.Ellipse, "ellipse", "楕円（Shift で正円）"); AddTool(tools, Tool.Text, "text", "テキスト（クリックした位置に入力）");
            Sep(tools);
            AddTool(tools, Tool.Select, "pointer", "選択（ドラッグで移動・右下で拡大縮小・ダブルクリックで文字編集）"); AddTool(tools, Tool.Pan, "hand", "手のひら（キャンバスを移動。中ボタンドラッグでも可）");
            Sep(tools);
            undoButton = Btn(Theme.Icon("undo", 18), delegate { Undo(false); }, "元に戻す（描画中 Ctrl+Z / いつでも Ctrl+Alt+Z）", "Btn"); tools.Children.Add(undoButton);
            redoButton = Btn(Theme.Icon("redo", 18), delegate { Undo(true); }, "やり直す（描画中 Ctrl+Y）", "Btn"); tools.Children.Add(redoButton);

            extra = new StackPanel { Visibility = settings.Compact ? Visibility.Collapsed : Visibility.Visible }; root.Children.Add(extra);
            var style = Row(extra, 6);
            for (int i = 0; i < Palette.GetLength(0); i++) {
                var color = Scene.ParseColor(Palette[i, 0]);
                var sw = new Button { Style = S("Swatch"), Background = new SolidColorBrush(color), ToolTip = Palette[i, 1] };
                AutomationProperties.SetName(sw, Palette[i, 1]);
                sw.Click += delegate { Run(delegate { SetColor(color); }); }; swatches.Add(new KeyValuePair<Color, Button>(color, sw)); style.Children.Add(sw);
            }
            customSwatch = new Button { Style = S("Swatch"), Background = new LinearGradientBrush(Color.FromRgb(244, 63, 94), Color.FromRgb(56, 189, 248), 45), ToolTip = "ほかの色を選ぶ", Content = Theme.Icon("plus", 11) };
            AutomationProperties.SetName(customSwatch, "ほかの色を選ぶ"); customSwatch.Click += delegate { Run(PickColor); }; style.Children.Add(customSwatch);
            Sep(style);
            style.Children.Add(new TextBlock { Text = "太さ", Foreground = Theme.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 8, 1) });
            widthSlider = new Slider { Style = S("Slim"), Minimum = 1, Maximum = 24, Value = settings.Width, Width = 112, VerticalAlignment = VerticalAlignment.Center, ToolTip = "ペン・図形の太さ（文字の大きさにも反映）" };
            AutomationProperties.SetName(widthSlider, "太さ");
            widthSlider.ValueChanged += delegate { surface.PenWidth = widthSlider.Value; UpdatePreview(); }; style.Children.Add(widthSlider);
            widthValue = new TextBlock { Foreground = Theme.Text, Width = 42, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center }; style.Children.Add(widthValue);
            var previewBox = new Border { Width = 32, Height = 32, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            widthPreview = new Shapes.Ellipse { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }; previewBox.Child = widthPreview; style.Children.Add(previewBox);
            Sep(style);
            style.Children.Add(Btn(Inline("board", "背景: なし", out boardText), CycleBoard, "背景を切り替え: なし → 暗く → ホワイトボード", "Btn"));

            var actions = Row(extra, 4);
            Act(actions, "image", "画像", ImportImage, "画像ファイルを配置");
            Act(actions, "paste", "貼り付け", Paste, "クリップボードの画像を配置（Ctrl+Alt+V）");
            deleteButton = Act(actions, "trash", "削除", DeleteSelected, "選択中の項目を削除（描画中 Delete）");
            Sep(actions);
            Act(actions, "save", "保存", delegate { Save(Native.IsDown(0x10)); }, "上書き保存（描画中 Ctrl+S）\nShift+クリックで名前を付けて保存");
            Act(actions, "folder", "開く", Open, ".usugami ファイルを開く");
            Act(actions, "download", "PNG", Export, "書き込み全体を透明PNGで書き出す");
            Act(actions, "monitor", "画面保存", SaveScreen, "通知も含めてこの画面を PNG または PDF で保存\n（ツールバーのある画面が対象。保存中はツールバーを隠します）");
            Act(actions, "copy", "コピー", CopyImage, "書き込み全体を画像としてクリップボードへ");
            Sep(actions);
            clearButton = Act(actions, "clear", "全消去", Clear, "すべて消去（元に戻せます）");
            Act(actions, "target", "全体表示", FitContent, "書き込み全体を画面に収める（Shift+クリックで位置と倍率をリセット）");
            eyeButton = Act(actions, "eye", "隠す", ToggleVisible, "書き込みを一時的に隠す（Ctrl+Alt+H）");
            visibilityLabel = (TextBlock)((StackPanel)eyeButton.Content).Children[1];
            Act(actions, "plus", "新規", NewFile, "新しいレイヤーを開く。未保存の変更は保存を確認します");

            extra.Children.Add(new Border { Height = 1, Background = Theme.Line, Margin = new Thickness(2, 8, 2, 6) });
            var connect = new DockPanel(); extra.Children.Add(connect);
            var help = Btn(Inline("help", "使い方"), ShowHelp, "操作方法・ショートカット・ブラウザー連携の設定", "Btn"); DockPanel.SetDock(help, Dock.Right); connect.Children.Add(help);
            var copyKey = Btn(Inline("key", "接続キーをコピー"), CopyKey, "拡張機能に貼り付ける登録用のキーを発行（1分間、1回限り）", "Btn"); DockPanel.SetDock(copyKey, Dock.Right); connect.Children.Add(copyKey);
            var sw2 = new StackPanel { Orientation = Orientation.Horizontal };
            followTrack = new Border { Width = 34, Height = 20, CornerRadius = new CornerRadius(10), VerticalAlignment = VerticalAlignment.Center };
            followKnob = new Shapes.Ellipse { Width = 14, Height = 14, Fill = Brushes.White, Margin = new Thickness(3, 0, 3, 0), VerticalAlignment = VerticalAlignment.Center }; followTrack.Child = followKnob;
            sw2.Children.Add(followTrack); sw2.Children.Add(new TextBlock { Text = "ページ追従", Margin = new Thickness(8, 0, 0, 1), VerticalAlignment = VerticalAlignment.Center });
            followButton = Btn(sw2, ToggleFollow, "ページ追従を切り替える。オンのときだけブラウザーとの通信を受け付けます", "Plain");
            connect.Children.Add(followButton);
            bridgeDot = new Shapes.Ellipse { Width = 7, Height = 7, Margin = new Thickness(14, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center }; connect.Children.Add(bridgeDot);
            bridgeText = new TextBlock { Foreground = Theme.Muted, VerticalAlignment = VerticalAlignment.Center }; connect.Children.Add(bridgeText);

            status = new TextBlock { FontSize = 11.5, Foreground = Theme.Muted, Margin = new Thickness(4, 6, 4, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Left };
            root.Children.Add(status);
            SelectTool(Tool.Pen, false); UpdatePreview(); UpdateSwatches();
        }
        void AddTool(Panel panel, Tool tool, string icon, string tip) { var b = Btn(Theme.Icon(icon, 18), delegate { SelectTool(tool); }, tip, "Btn"); toolButtons.Add(tool, b); panel.Children.Add(b); }
        public Cursor CursorFor(Tool tool) {
            switch (tool) {
                case Tool.Pan: return Cursors.ScrollAll;
                case Tool.Select: return Cursors.Arrow;
                case Tool.Text: return Cursors.IBeam;
                case Tool.Pen: case Tool.Marker: return Cursors.Pen;
                default: return Cursors.Cross;
            }
        }
        void SelectTool(Tool tool) { SelectTool(tool, true); }
        void RememberStyle() {
            if (surface.Tool == Tool.Marker) { settings.MarkerColor = surface.Color; settings.MarkerWidth = surface.PenWidth; }
            else { settings.Color = surface.Color; settings.Width = surface.PenWidth; }
        }
        void SelectTool(Tool tool, bool activate) {
            RememberStyle();
            surface.Tool = tool; surface.Selected = null; surface.Cursor = CursorFor(tool);
            surface.Color = tool == Tool.Marker ? settings.MarkerColor : settings.Color;
            widthSlider.Value = surface.PenWidth = tool == Tool.Marker ? settings.MarkerWidth : settings.Width;
            UpdatePreview(); UpdateSwatches();
            // Picking a tool means the user wants to draw now.
            if (activate && !Drawing) ToggleDrawing();
            surface.InvalidateVisual(); UpdateStatus();
        }
        void SetColor(Color color) {
            surface.Color = color;
            var selected = surface.Selected;
            if (selected != null && !(selected is ImageItem)) { Scene.Remember(); selected.Recolor(color); surface.InvalidateVisual(); Toast("選択中の項目の色を変更しました"); }
            else if (surface.Tool == Tool.Eraser || surface.Tool == Tool.Select || surface.Tool == Tool.Pan) SelectTool(Tool.Pen);
            else if (!Drawing) ToggleDrawing();
            UpdateSwatches(); UpdatePreview();
        }
        void PickColor() {
            var c = surface.Color;
            using (var dialog = new Forms.ColorDialog { FullOpen = true, Color = System.Drawing.Color.FromArgb(c.R, c.G, c.B) }) {
                if (Modal(() => dialog.ShowDialog(new Owner32(barHandle))) != Forms.DialogResult.OK) return;
                SetColor(Color.FromRgb(dialog.Color.R, dialog.Color.G, dialog.Color.B));
            }
        }
        void UpdateSwatches() {
            bool matched = false;
            foreach (var pair in swatches) { bool on = pair.Key == surface.Color; pair.Value.Tag = on ? "on" : null; matched |= on; }
            customSwatch.Tag = matched ? null : "on";
            if (!matched) customSwatch.Background = new SolidColorBrush(surface.Color);
        }
        void UpdatePreview() {
            if (widthPreview == null) return;
            widthValue.Text = (surface.Tool == Tool.Text ? 12 + surface.PenWidth * 2.5 : surface.PenWidth * (surface.Tool == Tool.Marker ? 4 : 1)).ToString("0.#", CultureInfo.CurrentCulture) + " px";
            double d = Math.Max(2, Math.Min(26, surface.PenWidth)); widthPreview.Width = d; widthPreview.Height = d;
            widthPreview.Fill = new SolidColorBrush(surface.Color); widthPreview.Stroke = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)); widthPreview.StrokeThickness = 1;
        }
        void CycleBoard() {
            surface.Board = (Board)(((int)surface.Board + 1) % 3);
            if (surface.Board != Board.None && !Drawing) ToggleDrawing();
            surface.InvalidateVisual();
            Toast(surface.Board == Board.None ? "背景をなしに戻しました" : surface.Board == Board.Dim ? "背景を暗くしました。書き込みが目立ちます" : "ホワイトボードにしました。下の画面は隠れます");
        }
        void ToggleCompact() {
            settings.Compact = !settings.Compact;
            UpdateLayout();
            compactButton.Content = Theme.Icon(settings.Compact ? "chevronDown" : "chevronUp", 14);
        }
        void ToggleMini() { mini = !mini; UpdateLayout(); }
        void UpdateLayout() {
            var collapsed = mini ? Visibility.Collapsed : Visibility.Visible;
            toolsRow.Visibility = status.Visibility = fileText.Visibility = toolLabel.Visibility = compactButton.Visibility = collapsed;
            extra.Visibility = mini || settings.Compact ? Visibility.Collapsed : Visibility.Visible;
            miniMode.Visibility = miniTools.Visibility = mini ? Visibility.Visible : Visibility.Collapsed;
            header.Margin = new Thickness(2, 0, 0, mini ? 0 : 6);
            miniButton.Content = Theme.Icon(mini ? "chevronDown" : "minus", 14);
            miniButton.ToolTip = mini ? "ツールバーを元の大きさに戻す" : "ミニバーにする";
            AutomationProperties.SetName(miniButton, (string)miniButton.ToolTip);
            UpdateStatus();
            bar.Dispatcher.BeginInvoke(new Action(PlaceToolbar), DispatcherPriority.Loaded);
        }
        void PlaceToolbar() {
            if (exiting) return;
            var source = PresentationSource.FromVisual(bar); if (source == null) return;
            var scale = source.CompositionTarget.TransformToDevice.M11;
            var monitor = Forms.Screen.FromPoint(new System.Drawing.Point((int)((bar.Left + 50) * scale), (int)((bar.Top + 32) * scale)));
            var bounds = monitor.WorkingArea;
            var view = (Viewbox)bar.Content;
            view.MaxWidth = bounds.Width / scale; view.MaxHeight = bounds.Height / scale;
            bar.UpdateLayout();
            bar.Left = Math.Max(bounds.Left / scale, Math.Min(bar.Left, bounds.Right / scale - bar.ActualWidth));
            bar.Top = Math.Max(bounds.Top / scale, Math.Min(bar.Top, bounds.Bottom / scale - bar.ActualHeight));
        }
        void ShowToolbar() { bar.WindowState = WindowState.Normal; bar.Show(); PlaceToolbar(); Native.Raise(barHandle); }
        public void RevealToolbar() {
            if (exiting || bar == null || modal > 0) return;
            if (mini) ToggleMini();
            bar.Left = SystemParameters.WorkArea.Left + 12; bar.Top = SystemParameters.WorkArea.Top + 12;
            ShowToolbar();
            Toast("ツールバーを戻しました。終了するには右上の「終了」または Ctrl+Alt+Q を押します");
        }
        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled) {
            // Keep keyboard focus in the browser when clicking drawing tools.
            if (msg == 0x0021) { handled = true; return new IntPtr(3); } // MA_NOACTIVATE
            if (msg == 0x0312) {
                int id = w.ToInt32();
                if (modal == 0 || prompt != null) app.Dispatcher.BeginInvoke(new Action(delegate {
                    if (exiting || (modal > 0 && prompt == null) || (id >= 10 && !drawKeys)) return;
                    Run(delegate { Hotkey(id); });
                }));
                handled = true;
            }
            return IntPtr.Zero;
        }
        void Hotkey(int id) {
            switch (id) {
                case 1: ToggleDrawing(); break;
                case 2: ToggleVisible(); break;
                case 3: case 11: Undo(false); break;
                case 4: Paste(); break;
                case 5: Exit(); break;
                // While drawing, Esc is a global hotkey and never reaches the help window's own key handler.
                case 10: if (help != null && help.IsActive) help.Close(); else if (surface.Selected != null) { surface.Selected = null; surface.InvalidateVisual(); } else if (Drawing) ToggleDrawing(); break;
                case 12: case 13: Undo(true); break;
                case 14: DeleteSelected(); break;
                case 15: Save(false); break;
            }
        }
        void UpdateKeys() {
            bool want = Drawing && visible && modal == 0 && !exiting;
            if (want == drawKeys || barHandle == IntPtr.Zero) return; drawKeys = want;
            unavailableDrawKeys.Clear();
            for (int i = 0; i < DrawKeys.GetLength(0); i++) {
                if (want) {
                    if (!Native.RegisterHotKey(barHandle, (int)DrawKeys[i, 0], DrawKeys[i, 1], DrawKeys[i, 2])) unavailableDrawKeys.Add(DrawNames[i]);
                }
                else Native.UnregisterHotKey(barHandle, (int)DrawKeys[i, 0]);
            }
            if (unavailableDrawKeys.Count > 0) Toast(KeyWarning());
        }
        string KeyWarning() {
            return "使えないキーがあります（" + string.Join("、", unavailableKeys.Concat(unavailableDrawKeys)) + "）。ツールバーのボタンを使ってください。";
        }
        T Modal<T>(Func<T> show) {
            if (bar != null && !bar.IsVisible) ShowToolbar();
            modal++; UpdateKeys();
            try { return show(); } finally { modal--; UpdateKeys(); }
        }
        void Run(Action action) {
            if (exiting || (modal > 0 && prompt == null)) return;
            try { CommitPrompt(); surface.Finish(); surface.ReleaseMouseCapture(); action(); }
            catch (Exception e) { ShowError(e); }
            if (!exiting) UpdateStatus();
        }
        public void ShowError(Exception e) {
            if (bar == null) { MessageBox.Show(e.Message, "Usugami — エラー", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            Modal(() => MessageBox.Show(bar, e.Message, "Usugami — エラー", MessageBoxButton.OK, MessageBoxImage.Warning));
        }

        // ---------- Modes ----------
        public void ToggleDrawing() {
            surface.Finish(); Drawing = !Drawing;
            noticeUntil = DateTime.MinValue;
            if (!Drawing) surface.Board = Board.None;
            if (Drawing && !visible) SetVisible(true);
            if (overlayHandle != IntPtr.Zero) Native.SetStyle(overlayHandle, !Drawing);
            surface.Selected = null; surface.InvalidateVisual();
            Native.Raise(barHandle); UpdateKeys(); UpdateTray(); UpdateStatus();
        }
        void ToggleVisible() { SetVisible(!visible); }
        void SetVisible(bool show) {
            visible = show;
            if (visible) { overlay.Show(); noticeUntil = DateTime.MinValue; }
            else { if (Drawing) ToggleDrawing(); overlay.Hide(); }
            Native.Raise(barHandle); UpdateKeys(); UpdateStatus();
            if (!show) Toast("書き込みを隠しました。Ctrl+Alt+H で再表示します");
        }
        void UpdateTray() { if (tray != null) tray.Text = "Usugami  " + (Drawing ? "描画中" : "操作中") + "  /  Ctrl+Alt+Q で終了"; }
        public void Toast(string text) { notice = text; noticeUntil = DateTime.UtcNow.AddSeconds(6); UpdateStatus(); }
        void Tick() {
            UpdateStatus();
            // Crash/power-loss protection: keep a recovery copy of unsaved work.
            // The timer keeps running under the restore question; the copy must survive until it is answered.
            if (++ticks % 60 == 0 && !offeringRecovery && !surface.Busy && modal == 0) UpdateRecovery();
            if (clipboardCode != null && (clipboardAge.ElapsedMilliseconds >= 60000 || bridge == null || !bridge.PairingOpen)) ClearCopiedKey();
        }
        public void UpdateStatus() {
            if (status == null) return;
            modeText.Text = !visible ? "非表示" : Drawing ? "描画中" : "操作中";
            mode.Background = miniMode.Background = Drawing ? Theme.Accent : Theme.Teal;
            ((TextBlock)miniMode.Content).Text = modeText.Text;
            string action = Drawing ? "下のアプリを操作する" : "描画を始める";
            mode.ToolTip = miniMode.ToolTip = action + "（Ctrl+Alt+A）";
            AutomationProperties.SetName(mode, modeText.Text + "。押すと" + action);
            AutomationProperties.SetName(miniMode, AutomationProperties.GetName(mode));
            foreach (var pair in toolButtons) pair.Value.Tag = Drawing && pair.Key == surface.Tool ? "on" : null;
            miniPen.Tag = toolButtons[Tool.Pen].Tag; miniMarker.Tag = toolButtons[Tool.Marker].Tag; miniEraser.Tag = toolButtons[Tool.Eraser].Tag;
            undoButton.IsEnabled = miniUndo.IsEnabled = Scene.CanUndo; redoButton.IsEnabled = Scene.CanRedo;
            deleteButton.IsEnabled = surface.Selected != null; clearButton.IsEnabled = Scene.Items.Count > 0;
            visibilityLabel.Text = visible ? "隠す" : "再表示";
            eyeButton.ToolTip = miniEye.ToolTip = visible ? "書き込みを隠す（Ctrl+Alt+H）" : "書き込みを再表示（Ctrl+Alt+H）";
            AutomationProperties.SetName(eyeButton, (string)eyeButton.ToolTip); AutomationProperties.SetName(miniEye, (string)miniEye.ToolTip);
            miniEye.Tag = visible ? null : "on";
            followTrack.Background = Follow ? Theme.Good : Theme.Off; followKnob.HorizontalAlignment = Follow ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            bool running = bridge != null && bridge.Running, seen = running && bridge.Connected;
            bool badKey = running && !seen && DateTime.UtcNow - bridge.LastRejected < TimeSpan.FromSeconds(4);
            bridgeDot.Fill = !Follow ? Theme.Off : !running || badKey ? Theme.Bad : seen ? Theme.Good : Theme.Warn;
            bridgeText.Text = !Follow ? "オフ" : !running ? "接続できません" : seen ? "追従中" : badKey ? "キーが一致しません" : "拡張から開始してください";
            AutomationProperties.SetName(followButton, "ページ追従 " + bridgeText.Text);
            bridgeText.ToolTip = badKey ? "拡張機能のキーが古いか違います。「接続キーをコピー」して拡張の設定に貼り直してください" : null;
            fileText.Text = (file == null ? "新規レイヤー" : Path.GetFileName(file)) + (Scene.Dirty ? "  •  未保存" : "");
            miniTitle.Text = mini && Scene.Dirty ? "Usugami •" : "Usugami";
            toolLabel.Text = Drawing ? AutomationProperties.GetName(toolButtons[surface.Tool]) + "   " + Scene.Zoom.ToString("P0") : "";
            boardText.Text = surface.Board == Board.None ? "背景  なし" : surface.Board == Board.Dim ? "背景  暗く" : "背景  白";
            status.Text = DateTime.UtcNow < noticeUntil ? notice : Hint();
            status.Foreground = DateTime.UtcNow < noticeUntil ? Theme.Text : Theme.Muted;
        }
        string Hint() {
            if (unavailableDrawKeys.Count > 0 || unavailableKeys.Count > 0) return KeyWarning();
            if (!visible) return "レイヤー非表示中  ·  Ctrl+Alt+H で再表示";
            if (settings.Unreadable) return "設定を読み込めません。接続できない場合は設定ファイルを確認し、Usugami を再起動してください。";
            if (recoveryError) return "自動復元用の控えを保存できません。「保存」で書き込みを残してください。";
            if (Follow && bridge != null && !bridge.Connected) return "ブラウザーで Usugami を開き、「このページで開始」か「スクロールする枠を選ぶ」を押してください";
            if (!Drawing) return Follow ? "ページをスクロールできます。ペンを選ぶと書き込めます" : "ペンを選ぶと画面に書き込めます。下のアプリに戻るには Esc を押します";
            string tip;
            switch (surface.Tool) {
                case Tool.Pen: tip = "ドラッグで描画"; break;
                case Tool.Marker: tip = "なぞって強調"; break;
                case Tool.Eraser: tip = "なぞった線・図形・文字を消去"; break;
                case Tool.Line: case Tool.Arrow: tip = "ドラッグで描画 · Shift で角度固定"; break;
                case Tool.Rectangle: case Tool.Ellipse: tip = "ドラッグで描画 · Shift で縦横比固定"; break;
                case Tool.Text: tip = "クリックで文字を追加 · 文字をクリックで編集"; break;
                case Tool.Select: tip = "ドラッグで移動 · 右下で拡大縮小 · 色をクリックで色変更"; break;
                default: tip = "ドラッグでキャンバスを移動"; break;
            }
            return tip + (Follow ? "   ·   ホイールでページを移動" : "") + (surface.Selected != null ? "   ·   Esc で選択解除" : "   ·   Esc で下のアプリを操作");
        }

        // ---------- Editing ----------
        void Undo(bool forward) { surface.Finish(); Scene.Undo(forward); surface.Selected = null; surface.InvalidateVisual(); UpdateStatus(); }
        void DeleteSelected() {
            if (surface.Selected == null) { Toast("「選択」ツールで項目をクリックしてから削除してください"); return; }
            Scene.Remember(); Scene.Items.Remove(surface.Selected); surface.Selected = null; surface.InvalidateVisual();
        }
        void Clear() {
            if (Scene.Items.Count == 0) return;
            Scene.Remember(); Scene.Items.Clear(); surface.Selected = null; surface.InvalidateVisual(); Toast("すべて消去しました（元に戻せます）");
        }
        void ResetView() { Scene.SetView(new Point(), Follow ? Scene.Zoom : 1); follower.Reset(); surface.InvalidateVisual(); }
        void FitContent() {
            if (Native.IsDown(0x10) || Scene.Items.Count == 0) { ResetView(); Toast("表示位置と倍率を元に戻しました"); return; }
            if (Follow) { Toast("全体を表示するには、先に「ページ追従」をオフにしてください"); return; }
            if (!visible) SetVisible(true);
            var area = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
            var view = new Rect(surface.PointFromScreen(new Point(area.Left, area.Top)), surface.PointFromScreen(new Point(area.Right, area.Bottom)));
            bool fitted = Scene.Fit(view);
            surface.InvalidateVisual();
            Toast(fitted ? "書き込み全体を表示しました。Shift を押しながら「全体表示」で原点に戻ります" : "最小倍率の15%で表示しました。手のひらで移動できます");
        }
        void NewFile() {
            if (!SaveIfNeeded()) return;
            Scene.ClearHistory(); Scene.Items.Clear(); Scene.Dirty = false; file = null;
            surface.Selected = null; surface.Board = Board.None; ResetView(); DeleteRecovery();
            if (!visible) SetVisible(true);
            Toast("新しいレイヤーを開きました");
        }
        public void CreateText(Point world, Point at) {
            OpenPrompt("", at, delegate(string text) {
                Scene.CheckSpace(1, text.Length);
                Scene.Remember();
                var item = new TextItem { Text = text, Origin = world, Color = surface.Color, FontSize = (12 + surface.PenWidth * 2.5) / Scene.Zoom };
                Scene.Items.Add(item); surface.Selected = null; surface.InvalidateVisual();
            });
        }
        public void EditText(TextItem item) {
            OpenPrompt(item.Text, Scene.Screen(item.Origin), delegate(string text) {
                if (text == item.Text) return;
                Scene.CheckSpace(0, text.Length - item.Text.Length);
                Scene.Remember();
                if (text.Length == 0) { Scene.Items.Remove(item); if (surface.Selected == item) surface.Selected = null; }
                else { item.Text = text; item.Invalidate(); }
                surface.InvalidateVisual();
            }, true);
        }
        void OpenPrompt(string initial, Point at, Action<string> done) { OpenPrompt(initial, at, done, false); }
        void OpenPrompt(string initial, Point at, Action<string> done, bool allowEmpty) {
            CommitPrompt();
            var screen = HwndSource.FromHwnd(overlayHandle).CompositionTarget.TransformFromDevice.Transform(surface.PointToScreen(at));
            // The same limit as loading, so every saved text can be opened again.
            var box = new TextBox { Text = initial, MaxLength = TextItem.MaxLength, MinWidth = 280, MaxWidth = 560, MaxHeight = Math.Min(300, SystemParameters.WorkArea.Height * 0.55), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 16, Background = Theme.Field, Foreground = Brushes.White, CaretBrush = Brushes.White, SelectionBrush = Theme.Accent, BorderBrush = Theme.Line, BorderThickness = new Thickness(1), Padding = new Thickness(8, 6, 8, 6), TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, FontFamily = new FontFamily("Yu Gothic UI") };
            var stack = new StackPanel();
            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            top.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(surface.Color), BorderBrush = Theme.Off, BorderThickness = new Thickness(1), Margin = new Thickness(2, 0, 8, 0) });
            top.Children.Add(new TextBlock { Text = initial.Length > 0 ? "テキストを編集（空にすると削除）" : "テキストを追加", Foreground = Theme.Text, FontSize = 12 });
            stack.Children.Add(top); stack.Children.Add(box);
            stack.Children.Add(new TextBlock { Text = "Enter で確定 · Shift+Enter で改行 · Esc で取消", Foreground = Theme.Muted, FontSize = 11, Margin = new Thickness(2, 6, 0, 0) });
            var card = Theme.CardBorder(stack); card.Padding = new Thickness(10);
            var win = new Window { WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.WidthAndHeight, Content = card, FontFamily = new FontFamily("Yu Gothic UI"), Left = screen.X - 26, Top = screen.Y - 50 };
            bool finished = false;
            Action<bool> finish = delegate(bool accept) {
                if (finished) return; finished = true; prompt = null; commitPrompt = null; modal--; UpdateKeys();
                app.Dispatcher.BeginInvoke(new Action(win.Close));
                var text = Regex.Replace(box.Text, @"[\x00-\x08\x0B\x0C\x0E-\x1F]", "").TrimEnd();
                if (accept && (text.Length > 0 || allowEmpty)) { try { done(text); } catch (Exception e) { ShowError(e); } }
                UpdateStatus();
            };
            commitPrompt = delegate { finish(true); };
            box.PreviewKeyDown += delegate(object s, KeyEventArgs e) {
                if (e.Key == Key.Escape) { finish(false); e.Handled = true; }
                else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { finish(true); e.Handled = true; }
            };
            win.Deactivated += delegate { finish(true); };
            var point = surface.PointToScreen(at);
            var work = Forms.Screen.FromPoint(new System.Drawing.Point((int)point.X, (int)point.Y)).WorkingArea;
            win.SizeChanged += delegate {
                var dpi = DeviceScale();
                win.Left = Math.Max(work.Left / dpi, Math.Min(win.Left, work.Right / dpi - win.ActualWidth));
                win.Top = Math.Max(work.Top / dpi, Math.Min(win.Top, work.Bottom / dpi - win.ActualHeight));
            };
            win.Loaded += delegate { win.Activate(); box.Focus(); Keyboard.Focus(box); box.SelectAll(); };
            if (!bar.IsVisible) ShowToolbar();
            modal++; UpdateKeys(); prompt = win; win.Owner = bar; win.Show();
        }
        public bool CommitPrompt() { if (prompt == null) return false; commitPrompt(); return true; }

        // ---------- Images ----------
        void AddImage(BitmapSource bitmap, int index) {
            Scene.CheckSpace(1, 0);
            Pictures.Check(bitmap.PixelWidth, bitmap.PixelHeight);
            long encoded;
            bitmap = FitImage(bitmap, out encoded);
            if (bitmap == null) return;
            if (!visible) SetVisible(true);
            if (bitmap.CanFreeze && !bitmap.IsFrozen) bitmap.Freeze();
            // Place on the monitor under the cursor, at its real pixel size when it fits.
            var monitor = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
            var area = new Rect(surface.PointFromScreen(new Point(monitor.Left, monitor.Top)), surface.PointFromScreen(new Point(monitor.Right, monitor.Bottom)));
            double width = Math.Min(bitmap.PixelWidth / DeviceScale(), area.Width * 0.6), height = width * bitmap.PixelHeight / bitmap.PixelWidth;
            if (height > area.Height * 0.7) { height = area.Height * 0.7; width = height * bitmap.PixelWidth / bitmap.PixelHeight; }
            var center = Scene.World(new Point(area.X + area.Width / 2 + index * 28, area.Y + area.Height / 2 + index * 28));
            width /= Scene.Zoom; height /= Scene.Zoom;
            Scene.Remember();
            var image = new ImageItem { Bitmap = bitmap, EncodedBytes = encoded, Rectangle = new Rect(center.X - width / 2, center.Y - height / 2, width, height) };
            Scene.Items.Add(image);
            SelectTool(Tool.Select); surface.Selected = image; surface.InvalidateVisual();
            Toast("画像をドラッグで移動、右下のハンドルで拡大縮小できます");
        }
        BitmapSource FitImage(BitmapSource bitmap, out long encoded) {
            long pixelRoom = Pictures.PixelRoom(Scene.Items), byteRoom = Pictures.ByteRoom(Scene.Items);
            long pixels = (long)bitmap.PixelWidth * bitmap.PixelHeight;
            encoded = Pictures.EncodedSize(bitmap);
            if (pixels <= pixelRoom && encoded <= byteRoom) return bitmap;
            const string limits = "（画像は合計8,000万画素、PNGは1枚80 MiB、文書は150 MBまで）";
            if (pixelRoom < 10000 || byteRoom < 100000) throw new InvalidDataException("これ以上画像を追加すると保存できなくなります" + limits + "。不要な画像を削除してください。");
            double scale = Math.Min(Math.Sqrt((double)pixelRoom / pixels), Math.Sqrt((double)byteRoom / encoded)) * 0.95;
            string question = string.Format("この画像をそのまま追加すると、ドキュメントの上限{0}を超えて保存できなくなります。\n\n縮小して追加しますか？（{1}×{2} → 約 {3}×{4}）",
                limits, bitmap.PixelWidth, bitmap.PixelHeight, Math.Max(1, (int)(bitmap.PixelWidth * scale)), Math.Max(1, (int)(bitmap.PixelHeight * scale)));
            if (Modal(() => MessageBox.Show(bar, question, "Usugami", MessageBoxButton.YesNo, MessageBoxImage.Question)) != MessageBoxResult.Yes) { Toast("画像の追加を取りやめました"); return null; }
            // PNG size does not shrink exactly with the pixel count, so verify and step down if needed.
            for (int attempt = 0; attempt < 5; attempt++, scale *= 0.8) {
                var smaller = Pictures.Shrink(bitmap, scale);
                encoded = Pictures.EncodedSize(smaller);
                if ((long)smaller.PixelWidth * smaller.PixelHeight <= pixelRoom && encoded <= byteRoom) return smaller;
            }
            throw new InvalidDataException("画像を十分に縮小できませんでした" + limits + "。不要な画像を削除してください。");
        }
        static bool IsImageFile(string path) { return Regex.IsMatch(Path.GetExtension(path) ?? "", @"^\.(png|jpe?g|bmp|gif|tiff?|ico|webp)$", RegexOptions.IgnoreCase); }
        // Clipboard DIBs from many screenshot tools have an all-zero alpha channel; treat those as opaque.
        static BitmapSource FixAlpha(BitmapSource source) {
            if (source.Format != PixelFormats.Bgra32 && source.Format != PixelFormats.Pbgra32) return source;
            var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int stride = converted.PixelWidth * 4; var pixels = new byte[stride * converted.PixelHeight]; converted.CopyPixels(pixels, stride, 0);
            for (int i = 3; i < pixels.Length; i += 4) if (pixels[i] != 0) return source;
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            return BitmapSource.Create(converted.PixelWidth, converted.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        }
        void ImportImage() {
            var dialog = new OpenFileDialog { Filter = "画像|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.ico;*.webp|すべてのファイル|*.*", Multiselect = true };
            if (Modal(() => dialog.ShowDialog(bar)) != true) return;
            for (int i = 0; i < dialog.FileNames.Length; i++) AddImage(Pictures.Load(dialog.FileNames[i]), i);
        }
        void Paste() {
            var clip = WithClipboard(() => Native.ReadImages(barHandle));
            if (clip.Png != null) { AddImage(Pictures.Decode(clip.Png, true), 0); return; }
            if (clip.Bitmap != null) { AddImage(FixAlpha(clip.Bitmap), 0); return; }
            if (clip.Files != null) {
                var files = clip.Files.Where(IsImageFile).ToList();
                if (files.Any(f => !LocalPath.CanOpen(f))) { Toast("共有フォルダーやリンク先の画像は「画像」から選んでください"); return; }
                for (int i = 0; i < files.Count; i++) AddImage(Pictures.Load(files[i]), i);
                if (files.Count > 0) return;
            }
            Toast("クリップボードに画像がありません");
        }
        // Another app holding the clipboard open makes these calls fail briefly; retry before reporting.
        static T WithClipboard<T>(Func<T> action) {
            for (int attempt = 0; ; attempt++) {
                try { return action(); }
                catch (ExternalException) { if (attempt >= 5) throw new IOException("クリップボードを使用できません。少し待ってからもう一度お試しください。"); Thread.Sleep(60); }
            }
        }

        // ---------- Files ----------
        bool SaveIfNeeded() {
            if (!Scene.Dirty || (Scene.Items.Count == 0 && file == null)) return true;
            var result = Modal(() => MessageBox.Show(bar, "書き込みの変更を保存しますか？", "Usugami", MessageBoxButton.YesNoCancel, MessageBoxImage.Question));
            if (result == MessageBoxResult.Cancel) return false;
            if (result == MessageBoxResult.Yes) return Save(false);
            return true;
        }
        bool Save(bool saveAs) {
            string path = file;
            if (path == null || saveAs || string.Equals(Path.GetExtension(path), Scene.LegacyExtension, StringComparison.OrdinalIgnoreCase)) {
                var dialog = new SaveFileDialog { Filter = "Usugami ドキュメント|*.usugami", DefaultExt = Scene.Extension, FileName = file == null ? "解説.usugami" : Path.GetFileNameWithoutExtension(file) + Scene.Extension };
                if (Modal(() => dialog.ShowDialog(bar)) != true) return false;
                path = dialog.FileName;
            }
            if (!string.Equals(Path.GetExtension(path), Scene.Extension, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("ファイル名の末尾を .usugami にしてください。");
            Scene.Save(path); file = path; DeleteRecovery(); Toast(Path.GetFileName(path) + " を保存しました"); return true;
        }
        void Open() {
            if (!SaveIfNeeded()) return;
            var dialog = new OpenFileDialog { Filter = "Usugami ドキュメント|*.usugami;*.layer" };
            if (Modal(() => dialog.ShowDialog(bar)) != true) return;
            LoadFile(dialog.FileName);
        }
        void LoadFile(string path) {
            if (!Scene.IsDocument(path)) throw new InvalidDataException(".usugami または .layer ファイルを選んでください。");
            Scene.Load(path); file = path; surface.Selected = null; follower.Reset();
            if (Follow) StopBridge();
            if (!visible) SetVisible(true);
            surface.InvalidateVisual(); DeleteRecovery();
            Toast(Path.GetFileName(path) + " を開きました。書き込みが見えない場合は「全体表示」を押してください");
        }
        void OfferRecovery() {
            bool legacy = !File.Exists(RecoveryPath) && File.Exists(OldRecoveryPath);
            if (!legacy && !File.Exists(RecoveryPath)) return;
            recoveryPending = true;
            MessageBoxResult answer;
            offeringRecovery = true;
            try { answer = Modal(() => MessageBox.Show(bar, "前回、保存されずに終了した書き込みがあります。復元しますか？", "Usugami", MessageBoxButton.YesNo, MessageBoxImage.Question)); }
            finally { offeringRecovery = false; }
            if (answer == MessageBoxResult.Yes) Run(delegate {
                if (legacy) Scene.Load(OldRecoveryPath); else LocalData.ReadRecovery(RecoveryPath, Scene);
                recoveryPending = false; Scene.Dirty = true; surface.InvalidateVisual();
                if (legacy) UpdateRecovery();
                Toast("前回の書き込みを復元しました。「保存」でファイルに残せます");
            });
            else { recoveryPending = false; DeleteRecovery(); }
        }
        void DeleteRecovery() {
            if (recoveryPending) return;
            lastRecovery = -1; recoveryError = false;
            foreach (var path in new[] { RecoveryPath, OldRecoveryPath }) {
                try { if (File.Exists(path)) File.Delete(path); }
                catch (IOException) { recoveryError = true; } catch (UnauthorizedAccessException) { recoveryError = true; }
            }
        }
        void UpdateRecovery() {
            if (offeringRecovery || recoveryPending || exiting) return;
            if (!Scene.Dirty || (Scene.Items.Count == 0 && file == null)) { DeleteRecovery(); return; }
            if (lastRecovery == Scene.Revision && lastRecoveryView == Scene.ViewRevision && !recoveryError) return;
            try {
                Directory.CreateDirectory(Settings.Folder);
                LocalData.WriteRecovery(RecoveryPath, Scene);
                if (File.Exists(OldRecoveryPath)) File.Delete(OldRecoveryPath);
                lastRecovery = Scene.Revision; lastRecoveryView = Scene.ViewRevision; recoveryError = false;
            } catch (Exception) { recoveryError = true; }
        }
        public void SessionEnding() { try { UpdateRecovery(); SaveSettings(); ClearCopiedKey(); } catch (Exception) { } }
        BitmapSource RenderContent(bool flatten) {
            var world = Rect.Empty; foreach (var item in Scene.Items) world.Union(item.Bounds);
            if (world.IsEmpty) return null;
            var area = new Rect(Scene.Screen(world.TopLeft), Scene.Screen(world.BottomRight)); area.Inflate(16, 16);
            double scale = DeviceScale();
            double w = Math.Ceiling(area.Width * scale), h = Math.Ceiling(area.Height * scale);
            if (!(w >= 1 && h >= 1 && w <= 32768 && h <= 32768 && w * h <= 40000000)) throw new InvalidOperationException("書き込みの範囲が大きすぎます。「全体表示」で縮小してから書き出してください。");
            int width = (int)w, height = (int)h;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) {
                var board = Surface.BoardBrush(surface.Board);
                if (board != null || flatten) dc.DrawRectangle(board != null && surface.Board == Board.White ? board : flatten ? Brushes.White : board, null, new Rect(0, 0, area.Width, area.Height));
                dc.PushTransform(new TranslateTransform(Scene.Offset.X - area.X, Scene.Offset.Y - area.Y)); dc.PushTransform(new ScaleTransform(Scene.Zoom, Scene.Zoom));
                foreach (var item in Scene.Items) item.Draw(dc);
                dc.Pop(); dc.Pop();
            }
            var target = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32); target.Render(visual); target.Freeze();
            return target;
        }
        static byte[] Png(BitmapSource bitmap) { var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using (var memory = new MemoryStream()) { encoder.Save(memory); return memory.ToArray(); } }
        void Export() {
            var image = RenderContent(false); if (image == null) { Toast("書き出す書き込みがありません"); return; }
            var dialog = new SaveFileDialog { Filter = "透明PNG|*.png", DefaultExt = ".png", FileName = (file == null ? "書き込み" : Path.GetFileNameWithoutExtension(file)) + ".png" };
            if (Modal(() => dialog.ShowDialog(bar)) != true) return;
            if (!string.Equals(Path.GetExtension(dialog.FileName), ".png", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("ファイル名の末尾を .png にしてください。");
            AtomicFile.Write(dialog.FileName, delegate(Stream stream) {
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); encoder.Save(stream);
            });
            Toast(Path.GetFileName(dialog.FileName) + " に書き出しました");
        }
        void CopyImage() {
            var image = RenderContent(false); if (image == null) { Toast("コピーする書き込みがありません"); return; }
            // PNG keeps transparency for apps that understand it; the flattened bitmap is for everything else.
            var data = new DataObject();
            data.SetData("PNG", new MemoryStream(Png(image)), false);
            data.SetImage(RenderContent(true));
            WithClipboard(() => { Clipboard.SetDataObject(data, true); return true; });
            Toast("書き込みを画像としてコピーしました");
        }

        // ---------- Browser bridge ----------
        void CopyKey() {
            if (!visible) SetVisible(true);
            if (Drawing) ToggleDrawing();
            StartBridge();
            ClearCopiedKey();
            string code = bridge.BeginPairing();
            // Ask Windows not to put the pairing string in clipboard history or sync it.
            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, code);
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[] { 1, 0, 0, 0 }), false);
            data.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[4]), false);
            data.SetData("CanUploadToCloudClipboard", new MemoryStream(new byte[4]), false);
            try { WithClipboard(() => { Clipboard.SetDataObject(data, true); return true; }); }
            catch { bridge.CancelPairing(); throw; }
            clipboardCode = code; clipboardNumber = Native.GetClipboardSequenceNumber(); clipboardAge.Restart();
            Toast("接続キーをコピーしました。1分以内に拡張機能に貼り付けて開始してください（1回限り）");
        }
        void ClearCopiedKey() {
            if (clipboardCode == null) return;
            if (Native.ClearIfCurrent(barHandle, clipboardNumber, clipboardCode)) {
                clipboardCode = null; clipboardNumber = 0; clipboardAge.Reset();
            }
        }
        void RegenerateKey() {
            if (Modal(() => MessageBox.Show(bar, "接続キーを再発行しますか？\n現在の追従を止め、以前のキーを無効にします。", "Usugami", MessageBoxButton.OKCancel, MessageBoxImage.Question)) != MessageBoxResult.OK) return;
            string replacement = Settings.NewKey();
            settings.Key = replacement;
            try { settings.Save(settingsPath); }
            catch { settings.Key = token; throw new IOException("新しい接続キーを保護して保存できませんでした。以前のキーを引き続き使えます。"); }
            StopBridge(); ClearCopiedKey(); token = replacement;
            CopyKey();
        }
        void StartBridge() {
            if (Follow && bridge != null && bridge.Running) return;
            StopBridge();
            Bridge next = null;
            next = new Bridge(token, delegate(ScrollMessage m) {
                app.Dispatcher.BeginInvoke(new Action(delegate {
                    if (next == bridge && Follow && !exiting) OnScroll(m);
                }), DispatcherPriority.Input);
            });
            try { next.Start(); }
            catch (SocketException) {
                next.Stop();
                throw new IOException("ページ追従を開始できません。ほかのアプリがこのPCのポート47831を使用中か、接続が制限されています。");
            }
            bridge = next; Follow = true; follower.Reset();
            if (Math.Abs(Scene.Zoom - 1) > 0.0001) Scene.ZoomAt(new Point(surface.ActualWidth / 2, surface.ActualHeight / 2), 1 / Scene.Zoom);
            surface.InvalidateVisual();
        }
        void StopBridge() {
            Follow = false; follower.Reset();
            var previous = bridge; bridge = null;
            if (previous != null) previous.Stop();
            ClearCopiedKey();
        }
        void ToggleFollow() {
            if (Follow) { StopBridge(); Toast("ページ追従をオフにしました。書き込みは画面に固定されます"); }
            else {
                if (Drawing) ToggleDrawing();
                StartBridge();
                Toast("ブラウザーで Usugami を開き、「このページで開始」を押してください。初回は接続キーを貼り付けます");
            }
        }
        public void ScrollPage(int delta, bool horizontal) {
            if (surface.Busy || delta == 0 || !Follow || bridge == null) return;
            if (surface.Board == Board.White) { Toast("ページを動かすには、背景を「なし」に戻してください"); return; }
            if (!bridge.QueueWheel(horizontal ? -delta : 0, horizontal ? 0 : -delta))
                Toast("ブラウザーの拡張で追従を開始してください。Ctrl+Alt+A で操作に戻れます");
        }
        void OnScroll(ScrollMessage m) {
            if (!Follow) return;
            var previous = Scene.Offset;
            follower.Apply(Scene, m, DeviceScale());
            if (previous != Scene.Offset) surface.InvalidateVisual();
            if (m.Kind == "reset") { noticeUntil = DateTime.MinValue; UpdateStatus(); }
        }
        // ---------- Help ----------
        void ShowHelp() {
            if (help != null) { help.Activate(); return; }
            var stack = new StackPanel { Width = 540, Margin = new Thickness(6, 2, 6, 4) };
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 4), Background = Brushes.Transparent, Cursor = Cursors.SizeAll };
            var close = new Button { Content = Theme.Icon("x", 14), Style = S("Btn"), ToolTip = "閉じる", MinWidth = 30, MinHeight = 30, Padding = new Thickness(6) }; DockPanel.SetDock(close, Dock.Right); head.Children.Add(close);
            var t = new StackPanel { Orientation = Orientation.Horizontal }; t.Children.Add(Theme.Logo(22));
            t.Children.Add(new TextBlock { Text = "Usugami の使い方", FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(10, 0, 0, 1), VerticalAlignment = VerticalAlignment.Center }); head.Children.Add(t);
            stack.Children.Add(head);
            Section(stack, "書き込む、元のアプリに戻る、終了する");
            Para(stack, "ペンを選ぶと画面に書き込めます。Esc で下のアプリに戻っても、書き込みは残ります。終了するときは右上の「終了」か Ctrl+Alt+Q を使います。");
            Para(stack, "タイトルをダブルクリックするとミニバーになります。見失ったら Usugami.exe をもう一度開いてください。");
            Section(stack, "ショートカット");
            var grid = new Grid(); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) }); grid.ColumnDefinitions.Add(new ColumnDefinition());
            var keys = new[] {
                new[] { "Ctrl+Alt+A", "描画と操作を切り替える" }, new[] { "Ctrl+Alt+Q", "Usugami を終了する" }, new[] { "Ctrl+Alt+H", "書き込みを隠す、再表示する" }, new[] { "Ctrl+Alt+Z", "元に戻す（いつでも）" }, new[] { "Ctrl+Alt+V", "クリップボードの画像を貼り付ける" },
                new[] { "Esc", "選択解除 → 操作モードへ（描画中）" }, new[] { "Ctrl+Z / Ctrl+Y", "元に戻す / やり直す（描画中）" }, new[] { "Delete", "選択中の項目を削除（描画中）" }, new[] { "Ctrl+S", "上書き保存（描画中）" },
                new[] { "Shift + ドラッグ", "直線・矢印は45°単位、四角・楕円は縦横比固定" }, new[] { "ホイール / Shift+ホイール", "上下 / 左右へ移動。追従中はページをスクロール" }, new[] { "Ctrl + ホイール", "追従オフのときに拡大縮小" }, new[] { "中ボタンドラッグ", "キャンバスを移動" } };
            for (int i = 0; i < keys.Length; i++) {
                grid.RowDefinitions.Add(new RowDefinition());
                var k = new Border { Background = Theme.Key, CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 2, 7, 3), Margin = new Thickness(0, 2, 8, 2), HorizontalAlignment = HorizontalAlignment.Left, Child = new TextBlock { Text = keys[i][0], FontSize = 11.5 } };
                var d = new TextBlock { Text = keys[i][1], Foreground = Theme.Muted, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
                Grid.SetRow(k, i); Grid.SetRow(d, i); Grid.SetColumn(d, 1); grid.Children.Add(k); grid.Children.Add(d);
            }
            stack.Children.Add(grid);
            Section(stack, "Webページのスクロールに追従させる（Edge / Chrome）");
            Para(stack, "1. edge://extensions または chrome://extensions で「開発者モード」をオンにし、付属の extension フォルダーを読み込みます。旧版をお使いなら拡張も更新してください。\n2. 初回は「接続キーをコピー」を押し、1分以内に拡張に貼り付けて開始します。キーは1回限りです。次回からは「ページ追従」をオンにします。\n3. 対象のページで拡張を開き、「このページで開始」を押します。ページの一部分だけが動く場合は「スクロールする枠を選ぶ」を押し、青い枠の中をクリックします。");
            Para(stack, "「追従中」になると描画したままホイールを使えます。別のタブに移るか、ページを読み直すと止まります。ブラウザー内のPDFや別のページを埋め込んだ枠（iframe）は対象外です。");
            Section(stack, "保存と復元");
            Para(stack, "「保存」で後から編集できるファイルを作ります。「PNG」と「コピー」には書き込みだけが入ります。「画面保存」では、通知も含めてツールバーのある画面をPNGかPDFに保存します。未保存の書き込みは1分ごとに、今のWindowsユーザーで復元できるよう暗号化して控えを取ります。");
            var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            buttons.Children.Add(Btn(Inline("key", "接続キーをコピー"), CopyKey, "拡張機能に貼り付けるキー", "Btn"));
            buttons.Children.Add(Btn(Inline("key", "キーを再発行"), RegenerateKey, "キーが漏れた場合などに新しいキーへ切り替え", "Btn"));
            buttons.Children.Add(Btn(Inline("help", "画像付きの使い方"), OpenReadme, "このPCの使い方ガイドを開く", "Btn"));
            stack.Children.Add(buttons);
            var card = Theme.CardBorder(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }); card.Padding = new Thickness(14, 10, 10, 12);
            help = new Window { Title = "Usugami の使い方", WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ResizeMode = ResizeMode.NoResize, Topmost = true, ShowInTaskbar = false, SizeToContent = SizeToContent.WidthAndHeight, MaxHeight = SystemParameters.WorkArea.Height, Foreground = Theme.Text, FontFamily = new FontFamily("Yu Gothic UI"), FontSize = 12.5, Content = card, WindowStartupLocation = WindowStartupLocation.CenterScreen, UseLayoutRounding = true };
            TextOptions.SetTextFormattingMode(help, TextFormattingMode.Display);
            head.MouseLeftButtonDown += delegate { try { help.DragMove(); } catch (InvalidOperationException) { } };
            close.Click += delegate { help.Close(); };
            help.PreviewKeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Escape) help.Close(); };
            help.Closed += delegate { help = null; };
            if (!bar.IsVisible) ShowToolbar();
            help.Owner = bar; help.Show(); help.Activate();
        }
        static void Section(Panel p, string text) { p.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, FontSize = 13.5, Margin = new Thickness(0, 12, 0, 6) }); }
        static void Para(Panel p, string text) { p.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 21, Foreground = Theme.Muted, Margin = new Thickness(0, 0, 0, 4) }); }
        void OpenReadme() {
            string guide = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "README.html");
            if (Drawing) ToggleDrawing();
            if (File.Exists(guide)) {
                try {
                    Process.Start(new ProcessStartInfo(guide) { UseShellExecute = true });
                    if (help != null) help.Close();
                    return;
                } catch (System.ComponentModel.Win32Exception) { }
            }
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "README.md");
            if (!File.Exists(path)) { Toast("README.md が見つかりません"); return; }
            // .md often has no associated app; fall back to Notepad.
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"), "\"" + path + "\"") { UseShellExecute = false }); }
        }

        // ---------- Icons / settings / exit ----------
        static Stream IconStream() { return Assembly.GetExecutingAssembly().GetManifestResourceStream("Usugami.usugami.ico"); }
        static System.Drawing.Icon TrayIcon() {
            try { using (var s = IconStream()) if (s != null) return new System.Drawing.Icon(s, Forms.SystemInformation.SmallIconSize); } catch (Exception) { }
            return System.Drawing.SystemIcons.Application;
        }
        static ImageSource AppIcon() {
            try {
                using (var s = IconStream()) {
                    if (s == null) return null;
                    var decoder = BitmapDecoder.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    var frame = decoder.Frames.OrderBy(f => Math.Abs(f.PixelWidth - 48)).First(); frame.Freeze(); return frame;
                }
            } catch (Exception) { return null; }
        }
        void SaveSettings() {
            if (settings.Unreadable) return;
            try {
                if (bar != null) { settings.Left = bar.Left; settings.Top = bar.Top; }
                if (surface != null) RememberStyle();
                settings.Save(settingsPath);
                settingsError = false;
            } catch (Exception) { settingsError = true; }
        }
        void Exit() {
            if (exiting || !SaveIfNeeded()) return;
            exiting = true; ClearCopiedKey(); DeleteRecovery(); SaveSettings();
            SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            if (statusTimer != null) statusTimer.Stop();
            UpdateKeys(); for (int i = 1; i <= GlobalKeys.Length; i++) Native.UnregisterHotKey(barHandle, i);
            StopBridge();
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
            if (help != null) help.Close();
            bar.Close(); overlay.Close(); app.Shutdown();
        }
    }
    class Owner32 : Forms.IWin32Window { readonly IntPtr handle; public Owner32(IntPtr handle) { this.handle = handle; } public IntPtr Handle { get { return handle; } } }

    class ScrollFollower {
        string page; double x, y, ratio; bool baseline;
        public void Reset() { baseline = false; }
        public void Apply(Scene scene, ScrollMessage m, double dpi) {
            bool reset = !baseline || page != m.Page || m.Kind == "reset" || Math.Abs(ratio - m.Ratio) > 0.001;
            if (!reset) {
                var offset = scene.Offset + new Vector(-(m.X - x) * m.Ratio / dpi, -(m.Y - y) * m.Ratio / dpi);
                if (Math.Abs(offset.X) <= 1e9 && Math.Abs(offset.Y) <= 1e9) scene.Offset = offset;
            }
            page = m.Page; x = m.X; y = m.Y; ratio = m.Ratio; baseline = true;
        }
    }

    static class Native {
        [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] static extern bool OpenClipboard(IntPtr owner);
        [DllImport("user32.dll")] static extern bool CloseClipboard();
        [DllImport("user32.dll")] static extern bool EmptyClipboard();
        [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint format);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormat(string format);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr data);
        [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr data);
        [DllImport("kernel32.dll")] static extern UIntPtr GlobalSize(IntPtr data);
        [StructLayout(LayoutKind.Sequential)] struct BitmapHeader {
            public int Type, Width, Height, Stride;
            public ushort Planes, Bits;
            public IntPtr Buffer;
        }
        [DllImport("gdi32.dll", EntryPoint = "GetObjectW", ExactSpelling = true)]
        static extern int GetBitmapInfo(IntPtr bitmap, int size, out BitmapHeader header);
        public sealed class ClipboardImages {
            public byte[] Png;
            public BitmapSource Bitmap;
            public List<string> Files;
        }
        // Read a single clipboard snapshot, using only the native formats we support. No object deserialization.
        public static ClipboardImages ReadImages(IntPtr owner) {
            var format = RegisterClipboardFormat("PNG");
            if (!OpenClipboard(owner)) throw new ExternalException();
            try { return DecodeClipboardImages(format, GetClipboardData); }
            finally { CloseClipboard(); }
        }
        internal static ClipboardImages DecodeClipboardImages(uint format, Func<uint, IntPtr> get) {
            var memory = format == 0 ? IntPtr.Zero : get(format);
            if (memory != IntPtr.Zero) {
                var size = GlobalSize(memory).ToUInt64();
                if (size == 0 || size > (ulong)Pictures.MaxFileBytes) throw new InvalidDataException("貼り付ける画像は1枚80 MBまでです。");
                var p = GlobalLock(memory);
                if (p == IntPtr.Zero) throw new ExternalException();
                try {
                    var bytes = new byte[(int)size];
                    Marshal.Copy(p, bytes, 0, bytes.Length);
                    return new ClipboardImages { Png = bytes };
                } finally { GlobalUnlock(memory); }
            }
            var handle = get(2); // CF_BITMAP (Windows converts DIBs as needed)
            if (handle != IntPtr.Zero) {
                BitmapHeader header;
                int length = Marshal.SizeOf(typeof(BitmapHeader));
                if (GetBitmapInfo(handle, length, out header) != length) throw new InvalidDataException("画像の大きさを確認できません。");
                Pictures.Check(header.Width, header.Height);
                var bitmap = Imaging.CreateBitmapSourceFromHBitmap(handle, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bitmap.Freeze();
                return new ClipboardImages { Bitmap = bitmap };
            }
            var drop = get(15); // CF_HDROP
            if (drop == IntPtr.Zero) return new ClipboardImages();
            var dropBytes = GlobalSize(drop).ToUInt64();
            if (dropBytes < 22 || dropBytes > 1024 * 1024) throw new InvalidDataException("画像ファイルの一覧を読み取れません。");
            var address = GlobalLock(drop);
            if (address == IntPtr.Zero) throw new ExternalException();
            try {
                var data = new byte[(int)dropBytes];
                Marshal.Copy(address, data, 0, data.Length);
                return new ClipboardImages { Files = FileList(data) };
            } finally { GlobalUnlock(drop); }
        }
        // Parse DROPFILES only inside its actual allocation, including the final double terminator.
        internal static List<string> FileList(byte[] data) {
            const string malformed = "画像ファイルの一覧を読み取れません。";
            if (data.Length < 22 || data.Length > 1024 * 1024) throw new InvalidDataException(malformed);
            int start = BitConverter.ToInt32(data, 0);
            bool wide = BitConverter.ToInt32(data, 16) != 0;
            if (start < 20 || start >= data.Length || (wide && (start & 1) != 0)) throw new InvalidDataException(malformed);
            var encoding = wide ? new UnicodeEncoding(false, false, true) : Encoding.GetEncoding(0, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            int step = wide ? 2 : 1;
            var files = new List<string>();
            for (int i = start; i <= data.Length - step; i += step) {
                if (data[i] != 0 || (wide && data[i + 1] != 0)) continue;
                if (start == i) {
                    if (files.Count == 0) throw new InvalidDataException(malformed);
                    return files;
                }
                if (files.Count >= 100) throw new InvalidDataException("一度に貼り付ける画像ファイルは100枚までです。");
                if (i - start > 65534) throw new InvalidDataException(malformed);
                string name;
                try { name = encoding.GetString(data, start, i - start); }
                catch (DecoderFallbackException e) { throw new InvalidDataException(malformed, e); }
                if (name.Length > 32767) throw new InvalidDataException(malformed);
                files.Add(name); start = i + step;
            }
            throw new InvalidDataException(malformed);
        }
        public static bool ClearIfCurrent(IntPtr owner, uint sequence, string key) {
            if (GetClipboardSequenceNumber() != sequence) return true;
            if (!OpenClipboard(owner)) return false;
            try {
                if (GetClipboardSequenceNumber() != sequence) return true;
                var memory = GetClipboardData(13); // CF_UNICODETEXT
                if (memory == IntPtr.Zero || GlobalSize(memory).ToUInt64() < (ulong)(key.Length + 1) * 2) return true;
                var p = GlobalLock(memory); if (p == IntPtr.Zero) return false;
                bool matches;
                try { matches = Marshal.PtrToStringUni(p, key.Length + 1) == key + "\0"; }
                finally { GlobalUnlock(memory); }
                return !matches || EmptyClipboard();
            } finally { CloseClipboard(); }
        }
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong(IntPtr h, int index, int value);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr64(IntPtr h, int index, IntPtr value);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern IntPtr SetWindowLongPtr32(IntPtr h, int index, IntPtr value);
        // An owned window always stays above its owner, so clicks on the drawing canvas can never cover the toolbar.
        // Owner-hiding does not hide owned windows in Win32; WS_EX_APPWINDOW keeps the taskbar button.
        public static void OwnBy(IntPtr window, IntPtr owner) {
            if (IntPtr.Size == 8) SetWindowLongPtr64(window, -8, owner); else SetWindowLongPtr32(window, -8, owner);
            SetWindowLong(window, -20, GetWindowLong(window, -20) | 0x40000);
        }
        public static void Raise(IntPtr h) { if (h != IntPtr.Zero) SetWindowPos(h, new IntPtr(-1), 0, 0, 0, 0, 0x13); }
        public static void SetStyle(IntPtr hwnd, bool through) { int style = GetWindowLong(hwnd, -20) | 0x08000000 | 0x80; if (through) style |= 0x20; else style &= ~0x20; SetWindowLong(hwnd, -20, style); }
        // The overlay never takes keyboard focus, so WPF's Keyboard.Modifiers can be stale; ask the system instead.
        public static bool IsDown(int key) { return (GetAsyncKeyState(key) & 0x8000) != 0; }
    }
    static partial class SelfTest {
        public static void Run() {
            string output = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "self-test.txt");
            try {
                var scene = new Scene(); scene.Remember();
                var tracking = new Scene(); var follower = new ScrollFollower();
                tracking.Items.Add(new TextItem { Text = "test" });
                follower.Apply(tracking, new ScrollMessage { Kind = "reset", Page = "a", X = 0, Y = 500, Ratio = 1.5 }, 1.25);
                follower.Apply(tracking, new ScrollMessage { Kind = "scroll", Page = "a", X = 100, Y = 700, Ratio = 1.5 }, 1.25);
                Require(tracking.Offset == new Point(-120, -240) && !tracking.Dirty, "automatic scroll scaling without save prompt");
                follower.Apply(tracking, new ScrollMessage { Kind = "scroll", Page = "a", X = 0, Y = 500, Ratio = 1.5 }, 1.25);
                Require(tracking.Offset == new Point(0, 0), "reverse scroll returns to anchor");
                follower.Apply(tracking, new ScrollMessage { Kind = "scroll", Page = "b", X = 0, Y = 900, Ratio = 1.5 }, 1.25);
                Require(tracking.Offset == new Point(0, 0), "tab change baseline");
                TestBridge();
                var stroke = new StrokeItem { Color = Colors.Red, Width = 5 };
                stroke.Points.Add(new Mark(new Point(10, 20), 1)); stroke.Points.Add(new Mark(new Point(100, 20), 0.5)); scene.Items.Add(stroke);
                Require(stroke.Hit(new Point(50, 22), 2), "segment eraser"); Require(!stroke.Hit(new Point(50, 200), 2), "eraser miss");
                Require(!new StrokeItem { Width = 3 }.Hit(new Point(0, 0), 5), "empty stroke hit");
                scene.Undo(false); Require(scene.Items.Count == 0, "undo"); scene.Undo(true); Require(scene.Items.Count == 1, "redo");
                scene.Dirty = false; scene.Remember(); scene.Items.Clear(); scene.Undo(false);
                Require(!scene.Dirty && scene.CanUndo && scene.CanRedo, "undo to saved revision clears dirty state");
                scene.Undo(true); Require(scene.Dirty && scene.Items.Count == 0, "redo after save becomes dirty"); scene.Undo(false);
                var anchor = scene.World(new Point(200, 300)); scene.ZoomAt(new Point(200, 300), 1.5); Require((anchor - scene.World(new Point(200, 300))).Length < 0.001, "zoom anchor");
                Require(scene.Dirty, "zooming saved content marks the saved view dirty");
                scene.Dirty = false; scene.Pan(new Vector(0, 20)); Require(scene.Dirty, "panning content marks the saved view dirty");
                scene.Dirty = false; scene.Pan(new Vector()); Require(!scene.Dirty, "unchanged view remains clean");
                var emptyView = new Scene(); emptyView.Pan(new Vector(10, 10)); Require(!emptyView.Dirty, "empty canvas movement needs no save prompt");
                Require((scene.Screen(scene.World(new Point(37, 81))) - new Point(37, 81)).Length < 0.001, "screen/world inverse");
                var arrow = new ShapeItem { Kind = ShapeKind.Arrow, Start = new Point(0, 0), End = new Point(100, 0), Color = Colors.Blue, Width = 4 };
                Require(arrow.Hit(new Point(50, 3), 1) && arrow.Hit(new Point(99, 0), 1) && !arrow.Hit(new Point(50, 40), 1), "arrow hit test");
                var box = new ShapeItem { Kind = ShapeKind.Rectangle, Start = new Point(0, 0), End = new Point(100, 100), Color = Colors.Blue, Width = 4 };
                Require(box.Hit(new Point(0, 50), 2) && !box.Hit(new Point(50, 50), 2), "rectangle outline hit test");
                var text = new TextItem { Text = "説明\n2行目", Origin = new Point(10, 300), FontSize = 20, Color = Colors.Black };
                Require(text.Bounds.Height > 40 && text.Hit(new Point(15, 310), 0), "multi-line text bounds");
                var moved = (StrokeItem)stroke.Copy(); moved.Move(new Vector(5, 5)); Require(moved.Points[0].Position == new Point(15, 25) && stroke.Points[0].Position == new Point(10, 20), "move copies independently");
                var scaled = (ShapeItem)box.Copy(); scaled.Scale(new Point(0, 0), 2); Require(scaled.End == new Point(200, 200) && scaled.Width == 8, "uniform scale");
                scene.Items.Add(arrow); scene.Items.Add(text);
                var bitmap = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, new byte[16], 8); bitmap.Freeze();
                scene.Items.Add(new ImageItem { Bitmap = bitmap, Rectangle = new Rect(50, 60, 100, 100) });
                string path = Path.Combine(Path.GetTempPath(), "usugami-document-" + Guid.NewGuid().ToString("N") + ".usugami");
                try {
                    scene.Save(path); var loaded = new Scene(); loaded.Load(path);
                    Require(loaded.Items.Count == 4 && loaded.Zoom == scene.Zoom && loaded.Offset == scene.Offset, "document round trip");
                    Require(((StrokeItem)loaded.Items[0]).Points[1].Pressure == 0.5, "pen pressure round trip");
                    var arrowBack = (ShapeItem)loaded.Items[1]; Require(arrowBack.Kind == ShapeKind.Arrow && arrowBack.End == new Point(100, 0) && arrowBack.Width == 4, "shape round trip");
                    var textBack = (TextItem)loaded.Items[2]; Require(textBack.Text == "説明\n2行目" && textBack.FontSize == 20 && textBack.Origin == new Point(10, 300), "text round trip");
                    Require(((ImageItem)loaded.Items[3]).Bitmap.PixelWidth == 2, "embedded image round trip");
                    Require(((ImageItem)loaded.Items[3]).EncodedBytes > 0, "image size remembered");
                    var visual = new DrawingVisual(); using (var dc = visual.RenderOpen()) { foreach (var item in loaded.Items) item.Draw(dc); foreach (var item in loaded.Items) item.Draw(dc); }
                    var target = new RenderTargetBitmap(300, 400, 96, 96, PixelFormats.Pbgra32); target.Render(visual);
                    var pixels = new byte[300 * 400 * 4]; target.CopyPixels(pixels, 300 * 4, 0);
                    Require(pixels.Where((b, i) => i % 4 == 3).Any(a => a != 0), "render draws pixels");
                    File.WriteAllText(path, "<layer version=\"1\" x=\"0\" y=\"0\" zoom=\"NaN\"/>");
                    bool rejected = false; try { loaded.Load(path); } catch (InvalidDataException) { rejected = true; }
                    Require(rejected && loaded.Items.Count == 4, "invalid document preserves scene");
                    File.WriteAllText(path, "<layer version=\"1\" x=\"0\" y=\"0\" zoom=\"1\"><shape kind=\"9\" color=\"#FF000000\" width=\"1\" x1=\"0\" y1=\"0\" x2=\"1\" y2=\"1\"/></layer>");
                    rejected = false; try { loaded.Load(path); } catch (InvalidDataException) { rejected = true; }
                    Require(rejected, "unknown shape kind rejected");
                    File.WriteAllText(path, "<layer version=\"1\" x=\"0\" y=\"0\" zoom=\"1\"><stroke color=\"ContextColor file://evil/profile.icc 1,0,0,0\" width=\"1\" marker=\"false\">0,0,1</stroke></layer>");
                    rejected = false; try { loaded.Load(path); } catch (InvalidDataException) { rejected = true; }
                    Require(rejected, "context color URI rejected");
                    var bmp = Convert.ToBase64String(new BmpBitmapEncoder().With(bitmap));
                    File.WriteAllText(path, "<layer version=\"1\" x=\"0\" y=\"0\" zoom=\"1\"><image x=\"0\" y=\"0\" w=\"1\" h=\"1\">" + bmp + "</image></layer>");
                    rejected = false; try { loaded.Load(path); } catch (InvalidDataException) { rejected = true; }
                    Require(rejected, "non-PNG embedded image rejected");
                    // A 67-byte PNG whose header claims 60000×60000 pixels must be refused before decoding.
                    var bomb = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 0xEA, 0x60, 0, 0, 0xEA, 0x60, 8, 6, 0, 0, 0, 0, 0, 0, 0 };
                    rejected = false; try { Pictures.Decode(bomb, true); } catch (Exception) { rejected = true; }
                    Require(rejected, "oversized image header rejected");
                    rejected = false; try { Pictures.Check(15000, 15000); } catch (InvalidDataException) { rejected = true; }
                    Require(rejected, "pixel budget enforced"); Pictures.Check(4000, 3000);
                    rejected = false; try { Pictures.PngPixels(bomb); } catch (InvalidDataException) { rejected = true; }
                    Require(rejected, "oversized PNG header rejected without decoding");
                    var header = (byte[])bomb.Clone(); header[18] = 0x17; header[19] = 0x70; header[22] = 0x17; header[23] = 0x70;
                    Require(Pictures.PngPixels(header) == 36000000L, "PNG header dimensions");
                    Pictures.CheckTotal(Pictures.MaxDocumentPixels);
                    rejected = false; try { Pictures.CheckTotal(Pictures.MaxDocumentPixels + 1); } catch (InvalidDataException) { rejected = true; }
                    var big = BitmapSource.Create(400, 300, 96, 96, PixelFormats.Bgra32, null, new byte[400 * 300 * 4], 1600); big.Freeze();
                    var half = Pictures.Shrink(big, 0.5); Require(half.PixelWidth == 200 && half.PixelHeight == 150 && half.IsFrozen, "image shrink for document limits");
                    Require(Pictures.EncodedSize(big) > 0, "embedded PNG size estimate");
                    var placed = new List<Item> { new ImageItem { Bitmap = big, EncodedBytes = 1000 } };
                    Require(Pictures.PixelRoom(placed) == Pictures.MaxDocumentPixels - 120000 && Pictures.ByteRoom(placed) == Pictures.MaxFileBytes, "room left for new images");
                    Require(rejected, "document-wide pixel budget enforced");
                    var longText = new string('あ', TextItem.MaxLength);
                    File.WriteAllText(path, "<usugami version=\"1\" x=\"0\" y=\"0\" zoom=\"1\"><text color=\"#FF000000\" size=\"20\" x=\"0\" y=\"0\">" + longText + "</text></usugami>");
                    loaded.Load(path); Require(((TextItem)loaded.Items[0]).Text.Length == TextItem.MaxLength, "longest allowed text loads");
                    File.WriteAllText(path, "<layer version=\"1\" x=\"0\" y=\"0\" zoom=\"1\"><stroke color=\"#FF00FF00\" width=\"2\" marker=\"false\">0,0,1 5,5,1</stroke></layer>");
                    loaded.Remember(); loaded.Load(path);
                    Require(loaded.Items.Count == 1 && ((StrokeItem)loaded.Items[0]).Color == Colors.Lime && !loaded.CanUndo && !loaded.Dirty, "legacy file opens with a fresh history");
                    Require(Scene.IsDocument("a.USUGAMI") && Scene.IsDocument("b.layer") && !Scene.IsDocument("c.png"), "document extensions");
                    TestUntrustedDocuments(loaded, path, bitmap);
                } finally { if (File.Exists(path)) File.Delete(path); }
                string settingsPath = Path.Combine(Path.GetTempPath(), "usugami-settings-" + Guid.NewGuid().ToString("N") + ".xml");
                try {
                    var key = Settings.NewKey(); Require(Settings.ValidKey(key) && key != Settings.NewKey() && !Settings.ValidKey("ABC"), "connection key format");
                    new Settings { Key = key, Left = 120.5, Top = 40, Width = 7, Color = Colors.Teal, Compact = true }.Save(settingsPath);
                    var s = Settings.Load(settingsPath); Require(s.Key == key && s.Left == 120.5 && s.Top == 40 && s.Width == 7 && s.Color == Colors.Teal && s.Compact, "settings round trip");
                    Require(!File.ReadAllText(settingsPath).Contains(key), "settings do not contain the plaintext key");
                    using (File.Open(settingsPath, FileMode.Open, FileAccess.Read, FileShare.None)) s = Settings.Load(settingsPath);
                    Require(s.Unreadable && s.Key == null, "locked settings not replaced");
                    s.Key = Settings.NewKey();
                    bool preserved = false;
                    try { s.Save(settingsPath); } catch (IOException) { preserved = true; }
                    Require(preserved && Settings.Load(settingsPath).Key == key, "key preserved after the lock is released");
                    File.WriteAllText(settingsPath, "<settings key=\"" + key + "\" width=\"NaN\" compact=\"true\"/>");
                    s = Settings.Load(settingsPath); Require(s.NeedsMigration && s.Key == null && s.Width == 4 && s.Compact, "legacy settings are read safely");
                    s.Key = Settings.NewKey(); s.Save(settingsPath);
                    Require(!File.ReadAllText(settingsPath).Contains(key) && Settings.Load(settingsPath).Key == s.Key, "legacy plaintext key retired");
                    File.WriteAllText(settingsPath, "<settings version=\"2\" protectedKey=\"broken\" key=\"" + key + "\"/>");
                    Require(Settings.Load(settingsPath).Key == null, "damaged protected data cannot fall back to plaintext");
                    File.WriteAllText(settingsPath, "garbage"); s = Settings.Load(settingsPath); Require(s.Key == null && double.IsNaN(s.Left), "corrupt settings fall back to defaults");
                } finally { if (File.Exists(settingsPath)) File.Delete(settingsPath); }
                Require(Theme.Load().Contains("Btn"), "theme resources parse");
                foreach (var pair in Theme.Icons) Require(!Geometry.Parse(pair.Value).Bounds.IsEmpty, "icon " + pair.Key);
                TestScreenShot();
                MoreChecks.Documents();
                MoreChecks.ClipboardFormats();
                Report(output, "PASS: scroll tracking, one-time pairing and expiry, authenticated bridge v2, replay and invalid request rejection, wheel and stop, socket timeout, drawing, history, fit, rendering, screen PNG/PDF, clipboard PNG/bitmap/file drops, documents and old .layer format, input limits, atomic writes, DPAPI settings migration and recovery, theme and icons.\r\n");
            } catch (Exception e) { Environment.ExitCode = 1; Report(output, "FAIL: " + e); }
        }
        static void Report(string output, string message) {
            AtomicFile.Write(output, stream => {
                var data = Encoding.UTF8.GetBytes(message);
                stream.Write(data, 0, data.Length);
            });
        }
        static void Require(bool condition, string name) { if (!condition) throw new Exception(name); }
        static byte[] With(this BitmapEncoder encoder, BitmapSource bitmap) { encoder.Frames.Add(BitmapFrame.Create(bitmap)); using (var m = new MemoryStream()) { encoder.Save(m); return m.ToArray(); } }
        static void TestBridge() { BridgeChecks.Run(); }
    }
}
