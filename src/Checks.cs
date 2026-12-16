using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Usugami {
    static partial class SelfTest {
        static string Document(string body) { return "<usugami version=\"1\" x=\"0\" y=\"0\" zoom=\"1\">" + body + "</usugami>"; }
        static void RejectDocument(Scene scene, string path, string xml, string name) {
            var items = scene.Items; var offset = scene.Offset; double zoom = scene.Zoom; bool dirty = scene.Dirty, undo = scene.CanUndo, redo = scene.CanRedo;
            File.WriteAllText(path, xml); bool rejected = false;
            try { scene.Load(path); } catch (InvalidDataException) { rejected = true; }
            Require(rejected && ReferenceEquals(items, scene.Items) && offset == scene.Offset && zoom == scene.Zoom && dirty == scene.Dirty && undo == scene.CanUndo && redo == scene.CanRedo, name + " preserves scene and history");
        }
        static void TestUntrustedDocuments(Scene scene, string path, BitmapSource bitmap) {
            scene.Remember();
            const string textStart = "<text color=\"#FF000000\" size=\"20\" x=\"0\" y=\"0\">";
            const string strokeStart = "<stroke color=\"#FF000000\" width=\"2\" marker=\"false\">";
            RejectDocument(scene, path, "<!DOCTYPE usugami [<!ENTITY x 'injected'>]>" + Document(textStart + "&x;</text>"), "DTD/entity rejected");
            RejectDocument(scene, path, Document("<unknown/>"), "unknown element rejected");
            RejectDocument(scene, path, Document(textStart + "a<nested><deeper>b</deeper></nested></text>"), "nested XML rejected");
            RejectDocument(scene, path, Document(textStart.Replace("size=\"20\"", "size=\"1000000\"") + "a</text>"), "oversized font rejected before rendering");
            RejectDocument(scene, path, Document(textStart.Replace("#FF000000", "#FF000000&#10;") + "a</text>"), "color trailing newline rejected");
            RejectDocument(scene, path, Document(strokeStart + "0,0,1.1</stroke>"), "out-of-range pressure rejected");
            RejectDocument(scene, path, Document(strokeStart + "</stroke>"), "empty stroke rejected");
            RejectDocument(scene, path, Document(strokeStart + new string(',', 10000) + "</stroke>"), "oversized point token rejected");
            RejectDocument(scene, path, Document(strokeStart + "0,0,1,2</stroke>"), "extra point fields rejected");
            RejectDocument(scene, path, Document("<text " + string.Join(" ", Enumerable.Range(0, 17).Select(i => "a" + i + "=\"x\"")) + ">a</text>"), "XML attribute budget");
            RejectDocument(scene, path, Document(strokeStart + string.Concat(Enumerable.Repeat("0,0,1 ", Scene.MaxPoints + 1)) + "</stroke>"), "stroke point budget");
            RejectDocument(scene, path, Document(string.Concat(Enumerable.Repeat(textStart + new string('a', TextItem.MaxLength) + "</text>", Scene.MaxText / TextItem.MaxLength + 1))), "total text budget");
            RejectDocument(scene, path, Document(string.Concat(Enumerable.Repeat(textStart + "a</text>", Scene.MaxItems + 1))), "item count budget");
            bool rejected = false; try { Pictures.CheckTotal(Pictures.MaxDocumentPixels - 3 + Pictures.PngPixels(new PngBitmapEncoder().With(bitmap))); } catch (InvalidDataException) { rejected = true; }
            Require(rejected, "remaining image pixel budget checked before full decode");
            using (var file = new FileStream(path, FileMode.Create, FileAccess.Write)) file.SetLength(Scene.MaxDocumentBytes + 1L);
            rejected = false; try { scene.Load(path); } catch (InvalidDataException) { rejected = true; }
            Require(rejected, "oversized document rejected before XML parsing");
            rejected = false; try { Pictures.Load(path); } catch (InvalidDataException) { rejected = true; }
            Require(rejected, "oversized image file rejected before decode");
            // A scene exceeding the reader limits must never overwrite a valid saved file.
            File.WriteAllText(path, "original"); var oversized = new Scene(); oversized.Items.Add(new TextItem { Text = new string('a', TextItem.MaxLength + 1), Color = Colors.Black });
            rejected = false; try { oversized.Save(path); } catch (InvalidDataException) { rejected = true; }
            Require(rejected && File.ReadAllText(path) == "original", "unsavable scene preserves original document");
        }
    }

    static class MoreChecks {
        public static void Require(bool condition, string name) { if (!condition) throw new Exception(name); }
        [DllImport("kernel32.dll")] static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr data);
        [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr data);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr data);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr handle);
        // Test the same Win32 handles as paste, without opening or replacing the system clipboard.
        static Native.ClipboardImages ReadBlock(uint id, byte[] data) {
            var block = GlobalAlloc(0x42, (UIntPtr)(uint)data.Length);
            if (block == IntPtr.Zero) throw new OutOfMemoryException();
            try {
                var address = GlobalLock(block);
                if (address == IntPtr.Zero) throw new OutOfMemoryException();
                try { Marshal.Copy(data, 0, address, data.Length); } finally { GlobalUnlock(block); }
                return Native.DecodeClipboardImages(51, format => format == id ? block : IntPtr.Zero);
            } finally { GlobalFree(block); }
        }
        public static void ClipboardFormats() {
            var source = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 1, 2, 3, 255, 0, 0, 0, 0 }, 8);
            using (var png = new MemoryStream()) {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source)); encoder.Save(png);
                var data = ReadBlock(51, png.ToArray());
                var decoded = Pictures.Decode(data.Png, true);
                var pixels = new byte[8];
                new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, 8, 0);
                Require(pixels[3] == 255 && pixels[7] == 0, "PNG paste preserves alpha");
                Require(!(decoded is BitmapFrame) && decoded.IsFrozen, "only detached image pixels are kept");
            }
            using (var bitmap = new System.Drawing.Bitmap(7, 3)) {
                var handle = bitmap.GetHbitmap();
                try {
                    var data = Native.DecodeClipboardImages(51, format => format == 2 ? handle : IntPtr.Zero);
                    Require(data.Bitmap.PixelWidth == 7 && data.Bitmap.PixelHeight == 3, "pasted bitmap dimensions");
                } finally { DeleteObject(handle); }
            }
            var paths = new[] { @"C:\Pictures\一枚目.png", @"C:\Pictures\photo.jpg" };
            var bytes = new byte[20].Concat(Encoding.Unicode.GetBytes(string.Join("\0", paths) + "\0\0")).ToArray();
            bytes[0] = 20; bytes[16] = 1;
            Require(ReadBlock(15, bytes).Files.SequenceEqual(paths), "Unicode file drop");
            var truncated = bytes.Take(bytes.Length - 2).ToArray();
            var oversized = new byte[20].Concat(Encoding.Unicode.GetBytes(string.Concat(Enumerable.Repeat("C:\\a.png\0", 101)) + "\0")).ToArray();
            oversized[0] = 20; oversized[16] = 1;
            var invalid = (byte[])bytes.Clone(); invalid[0] = 19;
            foreach (var bad in new[] { truncated, oversized, invalid, new byte[64] }) {
                bool rejected = false;
                try { Native.FileList(bad); } catch (InvalidDataException) { rejected = true; }
                Require(rejected, "malformed or oversized DROPFILES list");
            }
            foreach (var path in new[] { @"\\server\share\file.png", @"\\?\UNC\server\file.png", @"C:relative.png", @"C:\path.png:stream", "http://example.test/image.jpg" })
                Require(!LocalPath.CanOpen(path), "non-local and special paths rejected before file access");
            Require(ReadBlock(99, bytes).Files == null, "unrecognized clipboard format ignored");
        }
        public static void Documents() {
            var scene = new Scene();
            var text = new TextItem { Text = "手元のメモ\r\n2行目", Color = Colors.Red, Origin = new Point(1500, -350) };
            scene.Items.Add(text);
            scene.Items.Add(new ShapeItem { Kind = ShapeKind.Ellipse, Start = new Point(100, 200), End = new Point(200, 400), Width = 2, Color = Colors.Black });
            var frame = new Rect(0, 0, 800, 600);
            Require(scene.Fit(frame) && scene.Items.All(i => frame.Contains(scene.Screen(i.Bounds.TopLeft)) && frame.Contains(scene.Screen(i.Bounds.BottomRight))), "fit offscreen items");
            string path = Path.Combine(Path.GetTempPath(), "usugami-check-" + Guid.NewGuid().ToString("N") + ".bin");
            try {
                scene.Dirty = true; LocalData.WriteRecovery(path, scene);
                Require(scene.Dirty && !Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(text.Text.Substring(0, 6)), "protected recovery bytes");
                var copy = new Scene();
                LocalData.ReadRecovery(path, copy);
                Require(copy.Items.Count == 2 && ((TextItem)copy.Items[0]).Text == text.Text, "protected recovery and CRLF round trip");
                var damaged = File.ReadAllBytes(path); damaged[damaged.Length - 1] ^= 1; File.WriteAllBytes(path, damaged);
                bool rejected = false;
                try { LocalData.ReadRecovery(path, copy); } catch (CryptographicException) { rejected = true; }
                Require(rejected && copy.Items.Count == 2, "recovery integrity");
                scene.Save(path);
                var original = File.ReadAllBytes(path);
                bool failed = false;
                try { AtomicFile.Write(path, s => { s.WriteByte(1); throw new IOException(); }); } catch (IOException) { failed = true; }
                Require(failed && File.ReadAllBytes(path).SequenceEqual(original), "failed atomic write preserves target");
                var bad = new[] {
                    "<text color=\"#123456\" size=\"90000\" x=\"1\" y=\"2\">bad</text>",
                    "<text color=\"#123456\" size=\"12\" x=\"1\" y=\"2\"><x>bad</x></text>",
                    "<unknown/>", "<stroke width=\"2\" color=\"#123456\" marker=\"true\">   </stroke>",
                    "<stroke width=\"2\" color=\"#123456\" marker=\"true\">1,2,3</stroke>",
                    "<stroke width=\"2\" color=\"#123456\" marker=\"true\">" + string.Concat(Enumerable.Repeat("1,2,1 ", Scene.MaxStrokePoints + 1)) + "</stroke>",
                    "<text color=\"#123456\" size=\"12\" x=\"1\" y=\"2\">" + new string('t', TextItem.MaxLength + 1) + "</text>",
                    "<shape kind=\"1\" color=\"#123456\" width=\"1\" x1=\"0\" x2=\"1\" y1=\"0\" y2=\"1\"/>",
                    "<image x=\"1\" y=\"1\" w=\"2\" h=\"3\">aGVsbG8=</image>"
                };
                foreach (var item in bad) {
                    RequireInvalid(copy, "<layer version=\"1\" x=\"1\" y=\"1\" zoom=\"1\">" + item + "</layer>");
                }
                RequireInvalid(copy, "<!DOCTYPE layer [<!ENTITY sample 'none'>]><layer version=\"1\" x=\"0\" y=\"0\" zoom=\"1\"/>");
                RequireInvalid(copy, "<layer version=\"1\" x=\"1\" y=\"1\" zoom=\"1\"/><extra/>");
                scene.Items.Clear(); scene.Save(path); copy.Load(path); Require(copy.Items.Count == 0, "empty document");
                var line = new StrokeItem { Width = 3, Color = Colors.Red };
                line.Add(new Mark(new Point(1, 2), 1));
                var other = (StrokeItem)line.Copy(); line.Add(new Mark(new Point(3, 4), 1));
                Require(other.Points.Count == 1, "history points are isolated");
                Require(!Settings.ValidKey(Settings.NewKey() + "\n"), "no trailing key characters");
                Require(Surface.BoardBrush(Board.White).Opacity == 1 && ((SolidColorBrush)Surface.BoardBrush(Board.White)).Color.A == 255, "opaque whiteboard");
            } finally { if (File.Exists(path)) File.Delete(path); }
        }
        static void RequireInvalid(Scene copy, string content) {
            bool rejected = false;
            var items = copy.Items; var original = copy.Offset;
            try { using (var input = new MemoryStream(Encoding.UTF8.GetBytes(content))) copy.LoadFrom(input); }
            catch (InvalidDataException) { rejected = true; }
            Require(rejected && copy.Items == items && copy.Offset == original, "invalid data must leave the document unchanged");
        }
    }

    static class BridgeChecks {
        static void Require(bool condition, string name) { MoreChecks.Require(condition, name); }
        const string Origin = "chrome-extension://abcdefghijklmnopabcdefghijklmnop";
        sealed class Response { public int Code; public string Result, Mac; }
        static Response Call(int port, string path, string body, string extra, string origin, string host) {
            using (var client = new TcpClient()) {
                client.Connect(IPAddress.Loopback, port); client.ReceiveTimeout = 3500; client.SendTimeout = 1500;
                var stream = client.GetStream();
                string request = "POST /v2/" + path + " HTTP/1.1\r\nHost: " + (host ?? ("127.0.0.1:" + port)) + "\r\n" +
                    (origin == null ? "" : "Origin: " + origin + "\r\n") + "Content-Type: application/json\r\nContent-Length: " + body.Length + "\r\n" + extra + "\r\n" + body;
                var bytes = Encoding.ASCII.GetBytes(request); stream.Write(bytes, 0, bytes.Length);
                using (var reader = new StreamReader(stream, Encoding.ASCII)) {
                    var status = reader.ReadLine(); if (status == null) throw new IOException("No HTTP response.");
                    var result = new Response { Code = int.Parse(status.Split(' ')[1]) };
                    string line;
                    while (!string.IsNullOrEmpty(line = reader.ReadLine())) {
                        if (line.StartsWith("X-Usugami-Result: ")) result.Result = line.Substring(line.IndexOf(' ') + 1);
                        if (line.StartsWith("X-Usugami-Proof: ")) result.Mac = line.Substring(line.IndexOf(' ') + 1);
                        Require(!line.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase), "no CORS");
                    }
                    return result;
                }
            }
        }
        static Response Send(int port, string key, string id, string route, int seq, string data) {
            string payload = route + "\n" + id + "\n" + seq + "\n" + data;
            string headers = "X-Usugami-Session: " + id + "\r\nX-Usugami-Sequence: " + seq + "\r\nX-Usugami-Proof: " + Proof.Mac(key, "request\n" + payload) + "\r\n";
            var result = Call(port, route, data, headers, Origin, null);
            if (result.Code == 204) Require(Proof.Equal(result.Mac, Proof.Mac(key, "response\n" + payload + "\n" + result.Result)), "reply authenticity");
            return result;
        }
        static void Pairing(Bridge bridge, int port, string master, Action<long> advance) {
            using (var rsa = new RSACng(2048)) {
                var id = Settings.NewKey();
                var body = id + Convert.ToBase64String(rsa.ExportParameters(false).Modulus);
                var input = "pair\n" + Origin + "\n" + body;
                Func<string, string> headers = value => "X-Usugami-Proof: " + Proof.Mac(value, "request\n" + input) + "\r\n";
                Require(!bridge.PairingOpen && Call(port, "pair", body, headers(master), Origin, null).Code == 403, "pairing closed by default");
                var expired = bridge.BeginPairing();
                advance(59999); Require(bridge.PairingOpen, "registration available before the deadline");
                advance(1);
                Require(!bridge.PairingOpen && Call(port, "pair", body, headers(expired), Origin, null).Code == 403, "registration expires at 60 seconds");
                var old = bridge.BeginPairing();
                var code = bridge.BeginPairing();
                Require(Call(port, "pair", body, headers(old), Origin, null).Code == 403, "new code revokes the old one");
                Require(Call(port, "pair", body, headers(code), Origin.Replace("a", "b"), null).Code == 403, "pairing origin bound");
                var response = Call(port, "pair", body, headers(code), Origin, null);
                Require(response.Code == 204 && Proof.Equal(response.Mac, Proof.Mac(code, "response\n" + input + "\n" + response.Result)), "one-time proof");
                var clear = Encoding.ASCII.GetString(rsa.Decrypt(Convert.FromBase64String(response.Result), RSAEncryptionPadding.OaepSHA256));
                Require(clear != master && clear != code && clear == Proof.BrowserKey(master, Origin, id), "wrapped per-browser key");
                Require(!bridge.PairingOpen && Call(port, "pair", body, headers(code), Origin, null).Code == 403, "cannot reuse clipboard pairing");
                code = bridge.BeginPairing(); bridge.CancelPairing();
                Require(!bridge.PairingOpen && Call(port, "pair", body, headers(code), Origin, null).Code == 403, "cancel closes pairing");
            }
        }
        public static void Run() {
            var master = Settings.NewKey(); string page = Settings.NewKey();
            string client = Settings.NewKey();
            var key = Proof.BrowserKey(master, Origin, client);
            int received = 0; double lastY = 0;
            long elapsed = 0;
            var bridge = new Bridge(master, m => { Interlocked.Increment(ref received); lastY = m.Y; }, () => Interlocked.Read(ref elapsed));
            int port = bridge.Start(0);
            try {
                Require(!bridge.Connected && !bridge.QueueWheel(0, 120), "disconnected wheel ignored");
                Pairing(bridge, port, master, n => Interlocked.Add(ref elapsed, n));
                string nonce = client + Settings.NewKey();
                foreach (var origin in new[] { null, "https://example.test", "chrome-extension://short", Origin + ".test" })
                    Require(Call(port, "hello", nonce, "", origin, null).Code == 403, "origin policy");
                Require(Call(port, "hello", nonce, "", Origin, "other.test:" + port).Code == 403, "loopback host policy");
                Require(Call(port, "hello", nonce, "Content-Length: 32\r\n", Origin, null).Code == 403, "duplicate header");
                Require(Call(port, "hello", nonce, "Transfer-Encoding: chunked\r\n", Origin, null).Code == 403, "body framing");
                Require(Call(port, "hello", new string('a', 513), "", Origin, null).Code == 403, "over the body limit");
                Require(Call(port, "hello", nonce, "Origin: " + Origin + "\r\n", Origin, null).Code == 403, "duplicate Origin");
                Require(Call(port, "hello", nonce, "Content-Encoding: gzip\r\n", Origin, null).Code == 403, "compressed request rejected");
                var hello = Call(port, "hello", nonce, "", Origin, null);
                string id = hello.Result;
                Require(hello.Code == 204 && Settings.ValidKey(id) && Proof.Equal(hello.Mac, Proof.Mac(key, "hello\n" + nonce + "\n" + id)), "server proof");
                var reset = "{\"kind\":\"reset\",\"page\":\"" + page + "\",\"x\":2.5,\"y\":300,\"ratio\":1.25}";
                Require(Send(port, Settings.NewKey(), id, "scroll", 1, reset).Code == 403 && received == 0, "invalid request proof");
                foreach (var invalid in new[] { reset + "{}", reset + "!", reset.Replace("\"x\":2.5", "\"x\":0,\"x\":2.5"),
                    reset.Replace("\"x\":2.5", "\"x\":\"2.5\""), reset.Replace("2.5", "NaN"), reset.Replace("300", "1e400"),
                    reset.Replace("300", "01"), reset.Replace("300", "1e8"), reset.Replace("\"y\"", "\"extra\":0,\"y\"") }) {
                    Require(Send(port, key, id, "scroll", 1, invalid).Code == 400 && received == 0 && !bridge.Connected, "ambiguous or invalid signed payload rejected");
                }
                Require(Send(port, key, id, "scroll", 1, reset).Code == 204 && received == 1 && lastY == 300 && bridge.Connected, "first reset");
                Require(Send(port, key, id, "scroll", 1, reset).Code == 403 && received == 1, "no replay");
                Require(Send(port, key, id, "scroll", 2, reset.Replace("1.25", "71")).Code == 400, "invalid ratio");
                Require(Send(port, key, id, "scroll", 2, reset.Replace("\"y\":300,", "")).Code == 400, "required coordinate");
                Require(Send(port, key, id, "scroll", 2, reset.Replace(page, Settings.NewKey())).Code == 403, "document binding");
                Require(Send(port, key, id, "scroll", 2, reset.Replace("reset", "scroll").Replace("\"y\":300", "\"y\":420")).Code == 204 && received == 2 && lastY == 420, "scroll delivery");
                Require(bridge.QueueWheel(40, -120) && Send(port, key, id, "wheel", 1, "{}").Result == "40,-120", "signed wheel reply");
                Require(Send(port, key, id, "wheel", 1, "{}").Code == 403, "wheel replay");
                var other = Call(port, "hello", client + Settings.NewKey(), "", Origin, null);
                Require(Send(port, key, other.Result, "scroll", 1, reset.Replace(page, Settings.NewKey())).Code == 409, "concurrent page refused");
                Require(Send(port, key, id, "stop", 3, "{}").Code == 204 && !bridge.Connected, "release session");
                Require(Send(port, key, id, "scroll", 1, reset).Code == 403, "closed session cannot be replayed");
                var pending = Call(port, "hello", client + Settings.NewKey(), "", Origin, null);
                Interlocked.Add(ref elapsed, 5000);
                Require(Send(port, key, pending.Result, "scroll", 1, reset).Code == 403, "expired challenge refused");
                pending = Call(port, "hello", client + Settings.NewKey(), "", Origin, null);
                Require(Send(port, key, pending.Result, "scroll", 1, reset).Code == 204, "another session can begin");
                Interlocked.Add(ref elapsed, 4000);
                Require(!bridge.Connected && !bridge.QueueWheel(120, 0) && Send(port, key, pending.Result, "scroll", 2, reset).Code == 403, "idle session expires");
                bridge.Deadline = 350;
                using (var slow = new TcpClient()) {
                    slow.Connect(IPAddress.Loopback, port); slow.ReceiveTimeout = 4000;
                    var stream = slow.GetStream(); stream.WriteByte((byte)'P');
                    var watch = Stopwatch.StartNew(); bool closed;
                    try { closed = stream.ReadByte() < 0; } catch (IOException) { closed = true; }
                    Require(closed && watch.ElapsedMilliseconds < 2500, "slow connection deadline");
                }
            } finally { bridge.Stop(); }
            Require(!bridge.Running && !bridge.Connected, "listener stopped");
            var reopened = new Bridge(master, m => { });
            try { Require(reopened.Start(port) == port, "immediate restart"); } finally { reopened.Stop(); }
        }
    }
}
