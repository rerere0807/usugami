using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Xml;
using System.Xml.Linq;

namespace Usugami {
    static class LocalPath {
        public static bool IsLocal(string path) {
            if (string.IsNullOrEmpty(path) || !System.Text.RegularExpressions.Regex.IsMatch(path, @"\A[A-Za-z]:[\\/][^:\0]*\z")) return false;
            var type = new DriveInfo(Path.GetPathRoot(path)).DriveType;
            return type == DriveType.Fixed || type == DriveType.Removable || type == DriveType.Ram;
        }
        // Do not let clipboard drops or launch arguments follow junctions to network locations.
        public static bool CanOpen(string path) {
            try {
                if (!IsLocal(path)) return false;
                var full = Path.GetFullPath(path);
                var prefix = Path.GetPathRoot(full);
                foreach (var name in full.Substring(prefix.Length).Split(Path.DirectorySeparatorChar)) {
                    if (name.Length == 0) continue;
                    prefix = Path.Combine(prefix, name);
                    if ((File.GetAttributes(prefix) & FileAttributes.ReparsePoint) != 0) return false;
                }
                return true;
            } catch (Exception) { return false; }
        }
    }

    static class AtomicFile {
        // CreateNew prevents an existing link or file from being opened as our temporary file.
        public static void Write(string path, Action<Stream> writer) {
            path = Path.GetFullPath(path);
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                path.IndexOf(':', 2) >= 0 || (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
                throw new IOException("リンクや特殊なファイルには保存できません。別の保存先を選んでください。");
            var directory = Path.GetDirectoryName(path);
            var temporary = Path.Combine(directory, ".usugami-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool created = false;
            try {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    created = true;
                    writer(output);
                    output.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                created = false;
            } finally {
                if (created) { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            }
        }
    }

    static class LocalData {
        static readonly byte[] KeyPurpose = Encoding.ASCII.GetBytes("Usugami/settings/key/v2");
        static readonly byte[] RecoveryPurpose = Encoding.ASCII.GetBytes("Usugami/recovery/v2");
        static readonly byte[] Header = Encoding.ASCII.GetBytes("USUGAMI-RECOVERY-2\n");
        public static string ProtectKey(string key) {
            if (!Settings.ValidKey(key)) throw new InvalidDataException("接続キーの形式が正しくありません。");
            var data = Encoding.ASCII.GetBytes(key);
            try { return Convert.ToBase64String(ProtectedData.Protect(data, KeyPurpose, DataProtectionScope.CurrentUser)); }
            finally { Array.Clear(data, 0, data.Length); }
        }
        public static string ReadKey(string protectedKey) {
            if (string.IsNullOrEmpty(protectedKey) || protectedKey.Length > 8192) return null;
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedKey), KeyPurpose, DataProtectionScope.CurrentUser);
            try {
                var value = Encoding.ASCII.GetString(bytes);
                return Settings.ValidKey(value) ? value : null;
            } finally { Array.Clear(bytes, 0, bytes.Length); }
        }
        // Ordinary user documents stay portable. Only automatic recovery files are bound to this Windows user.
        public static void WriteRecovery(string path, Scene scene) {
            using (var memory = new MemoryStream()) {
                try {
                    scene.WriteTo(memory);
                    var clear = memory.ToArray();
                    byte[] data;
                    try { data = ProtectedData.Protect(clear, RecoveryPurpose, DataProtectionScope.CurrentUser); }
                    finally { Array.Clear(clear, 0, clear.Length); }
                    AtomicFile.Write(path, delegate(Stream s) { s.Write(Header, 0, Header.Length); s.Write(data, 0, data.Length); });
                } finally { Array.Clear(memory.GetBuffer(), 0, (int)memory.Length); }
            }
        }
        public static void ReadRecovery(string path, Scene scene) {
            using (var input = File.OpenRead(path)) {
                if (input.Length <= Header.Length || input.Length > Scene.MaxDocumentBytes + 65536) throw new InvalidDataException("復元用ファイルのサイズが正しくありません。");
                var reader = new BinaryReader(input);
                if (!reader.ReadBytes(Header.Length).SequenceEqual(Header)) throw new InvalidDataException("復元用ファイルの形式が正しくありません。");
                var data = reader.ReadBytes((int)(input.Length - Header.Length));
                var clear = ProtectedData.Unprotect(data, RecoveryPurpose, DataProtectionScope.CurrentUser);
                try { using (var memory = new MemoryStream(clear, false)) scene.LoadFrom(memory); }
                finally { Array.Clear(clear, 0, clear.Length); }
            }
        }
    }

    sealed class Settings {
        public string Key;
        public double Left = double.NaN, Top = double.NaN, Width = 4, MarkerWidth = 5;
        public Color Color = Color.FromRgb(0xF4, 0x3F, 0x5E), MarkerColor = Color.FromRgb(0xFA, 0xCC, 0x15);
        public bool Compact, NeedsMigration, KeyUnavailable;
        public bool Unreadable;
        public static readonly string Folder = DataFolder();
        static string DataFolder() {
            // Allow an isolated local test/portable directory. Never probe a UNC path from an environment variable.
            var directory = Environment.GetEnvironmentVariable("USUGAMI_DATA_DIR");
            if (!string.IsNullOrEmpty(directory)) {
                try {
                    if (LocalPath.IsLocal(directory)) return Path.GetFullPath(directory);
                } catch (Exception) { }
            }
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(appData)) appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(appData)) throw new IOException("Windows のアプリデータ用フォルダーが見つかりません。");
            return Path.Combine(appData, "Usugami");
        }
        public static bool ValidKey(string key) { return key != null && key.Length == 32 && key.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')); }
        public static string NewKey() {
            var bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return string.Concat(bytes.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }
        public static Settings Load(string path) {
            for (int attempt = 0; ; attempt++) {
                try { return ReadFromFile(path); }
                catch (FileNotFoundException) { return new Settings(); }
                catch (DirectoryNotFoundException) { return new Settings(); }
                catch (Exception e) {
                    if (!(e is IOException || e is UnauthorizedAccessException)) throw;
                    if (attempt >= 4) return new Settings { Unreadable = true };
                    Thread.Sleep(250);
                }
            }
        }
        static Settings ReadFromFile(string path) {
            var s = new Settings();
            try {
                XElement root;
                using (var input = File.OpenRead(path)) {
                    if (input.Length > 65536) return new Settings { Unreadable = true };
                    var options = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 32768 };
                    using (var reader = XmlReader.Create(input, options)) {
                        if (reader.MoveToContent() != XmlNodeType.Element || reader.Name != "settings" || reader.NamespaceURI != "" || reader.AttributeCount > 16)
                            return new Settings { Unreadable = true };
                        root = new XElement("settings");
                        while (reader.MoveToNextAttribute()) {
                            if (reader.NamespaceURI != "") return new Settings { Unreadable = true };
                            root.SetAttributeValue(reader.Name, reader.Value);
                        }
                        reader.MoveToElement();
                        bool empty = reader.IsEmptyElement;
                        reader.ReadStartElement();
                        if (!empty) reader.ReadEndElement();
                        if (reader.MoveToContent() != XmlNodeType.None) return new Settings { Unreadable = true };
                    }
                }
                s.Left = Read(root, "left", double.NaN); s.Top = Read(root, "top", double.NaN);
                s.Width = Math.Max(1, Math.Min(24, Read(root, "width", 4)));
                s.MarkerWidth = Math.Max(1, Math.Min(24, Read(root, "markerWidth", 5)));
                s.Color = ReadColor(root, "color", s.Color);
                s.MarkerColor = ReadColor(root, "markerColor", s.MarkerColor);
                s.Compact = (string)root.Attribute("compact") == "true";
                var version = (string)root.Attribute("version");
                if (version != null && version != "1" && version != "2") return new Settings { Unreadable = true };
                if (version == "2" && root.Attribute("protectedKey") != null) {
                    try { s.Key = LocalData.ReadKey((string)root.Attribute("protectedKey")); }
                    catch (CryptographicException) { } catch (FormatException) { }
                    s.KeyUnavailable = s.Key == null;
                } else {
                    // Never make a plaintext v1 key a v2 credential, even if its format is valid.
                    s.NeedsMigration = true;
                }
            } catch (XmlException) { return new Settings { Unreadable = true }; }
            return s;
        }
        static Color ReadColor(XElement root, string name, Color fallback) {
            var raw = (string)root.Attribute(name);
            if (raw == null) return fallback;
            try { var result = Scene.ParseColor(raw); return result.A == 255 ? result : fallback; }
            catch (InvalidDataException) { return fallback; }
        }
        static double Read(XElement e, string name, double fallback) {
            double n;
            return double.TryParse((string)e.Attribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out n)
                && !double.IsNaN(n) && Math.Abs(n) <= 1000000 ? n : fallback;
        }
        public void Save(string path) {
            if (Unreadable) throw new IOException("設定を読み込めなかったため、元のファイルを保護しました。Usugami を再起動してください。");
            var root = new XElement("settings", new XAttribute("version", 2), new XAttribute("protectedKey", LocalData.ProtectKey(Key)),
                new XAttribute("width", Scene.F(Width)), new XAttribute("color", Color.ToString()),
                new XAttribute("markerWidth", Scene.F(MarkerWidth)), new XAttribute("markerColor", MarkerColor.ToString()),
                new XAttribute("compact", Compact));
            if (!double.IsNaN(Left) && !double.IsNaN(Top)) {
                root.SetAttributeValue("left", Scene.F(Left)); root.SetAttributeValue("top", Scene.F(Top));
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            AtomicFile.Write(path, stream => new XDocument(root).Save(stream));
            NeedsMigration = false;
        }
    }
}
