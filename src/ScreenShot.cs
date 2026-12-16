using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Usugami {
    static class ScreenShot {
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, uint operation);
        // CAPTUREBLT includes layered windows, which is what the transparent drawing overlay is.
        // BitBlt directly: .NET Framework's CopyFromScreen rejects SourceCopy | CaptureBlt as an invalid enum value.
        public static System.Drawing.Bitmap Capture(System.Drawing.Rectangle bounds) {
            Pictures.Check(bounds.Width, bounds.Height);
            var bitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            try {
                using (var g = System.Drawing.Graphics.FromImage(bitmap)) {
                    IntPtr dest = g.GetHdc(), screen = GetDC(IntPtr.Zero);
                    try { if (screen == IntPtr.Zero || !BitBlt(dest, 0, 0, bounds.Width, bounds.Height, screen, bounds.X, bounds.Y, 0x00CC0020 | 0x40000000)) throw new InvalidOperationException("画面を取り込めませんでした。"); }
                    finally { if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen); g.ReleaseHdc(dest); }
                }
                return bitmap;
            } catch { bitmap.Dispose(); throw; }
        }
        public static byte[] Png(System.Drawing.Bitmap bitmap) { using (var memory = new MemoryStream()) { bitmap.Save(memory, System.Drawing.Imaging.ImageFormat.Png); return memory.ToArray(); } }
        // Rows of R,G,B bytes without padding, as a PDF DeviceRGB image expects.
        public static byte[] Rgb(System.Drawing.Bitmap bitmap) {
            var rect = new System.Drawing.Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var data = bitmap.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            try {
                var row = new byte[Math.Abs(data.Stride)]; var rgb = new byte[checked(bitmap.Width * bitmap.Height * 3)];
                for (int y = 0; y < bitmap.Height; y++) {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                    for (int x = 0, o = y * bitmap.Width * 3; x < bitmap.Width; x++, o += 3) { rgb[o] = row[x * 3 + 2]; rgb[o + 1] = row[x * 3 + 1]; rgb[o + 2] = row[x * 3]; }
                }
                return rgb;
            } finally { bitmap.UnlockBits(data); }
        }
        // A single page holding one lossless (Flate) RGB image, scaled to fit A4 in the image's orientation for printing.
        // Only numbers and fixed names are written, so nothing from the screen or file name can alter the PDF structure.
        public static byte[] Pdf(int width, int height, byte[] rgb) {
            if (width <= 0 || height <= 0 || rgb.Length != (long)width * height * 3) throw new ArgumentException("画像の大きさが不正です。");
            double longSide = 842, shortSide = 595;
            double scale = width >= height ? Math.Min(longSide / width, shortSide / height) : Math.Min(shortSide / width, longSide / height);
            string w = (width * scale).ToString("0.##", CultureInfo.InvariantCulture), h = (height * scale).ToString("0.##", CultureInfo.InvariantCulture);
            byte[] image = Zlib(rgb), content = Encoding.ASCII.GetBytes("q " + w + " 0 0 " + h + " 0 0 cm /Im0 Do Q");
            var output = new MemoryStream(); var offsets = new List<long>();
            Action<string> text = t => { var b = Encoding.ASCII.GetBytes(t); output.Write(b, 0, b.Length); };
            Action<string, byte[]> obj = (head, stream) => {
                offsets.Add(output.Position); text(offsets.Count + " 0 obj\n" + head);
                if (stream != null) { text("\nstream\n"); output.Write(stream, 0, stream.Length); text("\nendstream"); }
                text("\nendobj\n");
            };
            text("%PDF-1.4\n");
            obj("<< /Type /Catalog /Pages 2 0 R >>", null);
            obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>", null);
            obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 " + w + " " + h + "] /Resources << /XObject << /Im0 5 0 R >> >> /Contents 4 0 R >>", null);
            obj("<< /Length " + content.Length + " >>", content);
            obj("<< /Type /XObject /Subtype /Image /Width " + width + " /Height " + height + " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode /Length " + image.Length + " >>", image);
            long xref = output.Position;
            text("xref\n0 " + (offsets.Count + 1) + "\n0000000000 65535 f \n");
            foreach (var offset in offsets) text(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
            text("trailer\n<< /Size " + (offsets.Count + 1) + " /Root 1 0 R >>\nstartxref\n" + xref + "\n%%EOF\n");
            return output.ToArray();
        }
        // FlateDecode expects the zlib wrapper (header and Adler-32) around .NET's raw deflate stream.
        public static byte[] Zlib(byte[] data) {
            using (var memory = new MemoryStream()) {
                memory.WriteByte(0x78); memory.WriteByte(0x9C);
                using (var deflate = new System.IO.Compression.DeflateStream(memory, System.IO.Compression.CompressionLevel.Optimal, true)) deflate.Write(data, 0, data.Length);
                uint a = 1, b = 0;
                foreach (byte value in data) { a = (a + value) % 65521; b = (b + a) % 65521; }
                uint adler = (b << 16) | a;
                memory.WriteByte((byte)(adler >> 24)); memory.WriteByte((byte)(adler >> 16)); memory.WriteByte((byte)(adler >> 8)); memory.WriteByte((byte)adler);
                return memory.ToArray();
            }
        }
    }

    partial class Controller {
        void SaveScreen() {
            if (barHandle == IntPtr.Zero) return;
            var monitor = Forms.Screen.FromHandle(barHandle);
            var bounds = monitor.Bounds;
            Pictures.Check(bounds.Width, bounds.Height);
            var dialog = new SaveFileDialog {
                Title = "この画面を通知やほかのウィンドウも含めて保存",
                Filter = "PNG 画像|*.png|PDF|*.pdf", AddExtension = true, OverwritePrompt = true,
                FileName = file == null ? "画面" : Path.GetFileNameWithoutExtension(file)
            };
            if (Modal(() => dialog.ShowDialog(bar)) != true) return;
            string path = dialog.FileName;
            bool pdf = string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase);
            if (!pdf && !string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("ファイル名の末尾を .png か .pdf にしてください。");
            // No background capture. Let the dialog disappear, then capture just the selected display once.
            bool helpOpen = help != null && help.IsVisible;
            var wait = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
            wait.Tick += delegate {
                wait.Stop();
                if (exiting) return;
                byte[] bytes = null;
                try {
                    try {
                        if (!Forms.Screen.AllScreens.Any(s => s.DeviceName == monitor.DeviceName && s.Bounds == bounds))
                            throw new InvalidOperationException("画面の配置が変わったため、画面保存を中止しました。");
                        using (var shot = ScreenShot.Capture(bounds))
                            bytes = pdf ? ScreenShot.Pdf(shot.Width, shot.Height, ScreenShot.Rgb(shot)) : ScreenShot.Png(shot);
                    } finally {
                        modal--; UpdateKeys();
                        ShowToolbar(); if (helpOpen && help != null) help.Show();
                    }
                    AtomicFile.Write(path, stream => stream.Write(bytes, 0, bytes.Length));
                    Toast(Path.GetFileName(path) + " に画面を保存しました");
                } catch (Exception e) { ShowError(e); }
                finally { if (bytes != null) Array.Clear(bytes, 0, bytes.Length); }
                UpdateStatus();
            };
            bar.Hide(); if (helpOpen) help.Hide();
            modal++; UpdateKeys();
            wait.Start();
        }
    }

    static partial class SelfTest {
        static void TestScreenShot() {
            // BGR rows with padding become tight RGB rows.
            using (var bitmap = new System.Drawing.Bitmap(3, 2, System.Drawing.Imaging.PixelFormat.Format24bppRgb)) {
                bitmap.SetPixel(0, 0, System.Drawing.Color.FromArgb(10, 20, 30)); bitmap.SetPixel(2, 1, System.Drawing.Color.FromArgb(200, 150, 100));
                var rgb = ScreenShot.Rgb(bitmap);
                Require(rgb.Length == 18 && rgb[0] == 10 && rgb[1] == 20 && rgb[2] == 30 && rgb[15] == 200 && rgb[16] == 150 && rgb[17] == 100, "screen capture RGB rows");
                Require(ScreenShot.Png(bitmap).Take(8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }), "screen capture PNG");
            }
            var pixels = new byte[640 * 360 * 3]; new Random(5).NextBytes(pixels);
            var pdf = ScreenShot.Pdf(640, 360, pixels);
            string text = Encoding.ASCII.GetString(pdf);
            Require(text.StartsWith("%PDF-1.4\n", StringComparison.Ordinal) && text.EndsWith("%%EOF\n", StringComparison.Ordinal), "PDF header and trailer");
            // Every xref entry must point at the start of its object, or viewers repair or reject the file.
            int xref = int.Parse(Regex.Match(text, @"startxref\n(\d+)\n").Groups[1].Value, CultureInfo.InvariantCulture);
            Require(text.Substring(xref, 4) == "xref", "PDF startxref offset");
            var entries = Regex.Matches(text.Substring(xref), @"(\d{10}) 00000 n ");
            Require(entries.Count == 5, "PDF object count");
            for (int i = 0; i < entries.Count; i++) Require(text.Substring(int.Parse(entries[i].Groups[1].Value, CultureInfo.InvariantCulture)).StartsWith((i + 1) + " 0 obj\n", StringComparison.Ordinal), "PDF xref offset " + (i + 1));
            Require(text.Contains("/MediaBox [0 0 842 473.63]"), "PDF page fits A4 landscape");
            // The embedded image decompresses back to the exact pixels, and the zlib checksum is valid.
            int start = text.IndexOf("/Subtype /Image", StringComparison.Ordinal); int data = text.IndexOf("stream\n", start, StringComparison.Ordinal) + 7;
            int length = int.Parse(Regex.Match(text.Substring(start), @"/Length (\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
            var zlib = pdf.Skip(data).Take(length).ToArray();
            Require(zlib[0] == 0x78 && (zlib[0] * 256 + zlib[1]) % 31 == 0, "zlib header");
            byte[] inflated;
            using (var input = new MemoryStream(zlib, 2, zlib.Length - 6)) using (var inflate = new System.IO.Compression.DeflateStream(input, System.IO.Compression.CompressionMode.Decompress)) using (var output = new MemoryStream()) { inflate.CopyTo(output); inflated = output.ToArray(); }
            Require(inflated.SequenceEqual(pixels), "PDF image round trip");
            uint a = 1, b = 0; foreach (byte value in pixels) { a = (a + value) % 65521; b = (b + a) % 65521; }
            uint stored = (uint)(zlib[zlib.Length - 4] << 24 | zlib[zlib.Length - 3] << 16 | zlib[zlib.Length - 2] << 8 | zlib[zlib.Length - 1]);
            Require(stored == ((b << 16) | a), "zlib Adler-32");
            Require(ScreenShot.Pdf(300, 600, new byte[300 * 600 * 3]).Length > 0 && Encoding.ASCII.GetString(ScreenShot.Pdf(300, 600, new byte[300 * 600 * 3])).Contains("/MediaBox [0 0 421 842]"), "PDF page fits A4 portrait");
            bool rejected = false; try { ScreenShot.Pdf(10, 10, new byte[5]); } catch (ArgumentException) { rejected = true; }
            Require(rejected, "PDF rejects a mismatched pixel buffer");
        }
    }
}
