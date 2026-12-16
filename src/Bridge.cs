using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Usugami {
    sealed class ScrollMessage {
        public string Kind, Page;
        public double X, Y, Ratio;
        // Only the exact five fields in the order emitted by the worker. Reject ambiguous JSON,
        // including duplicates, strings in place of numbers, trailing data and unknown properties.
        const string Number = @"(-?(?:0|[1-9][0-9]{0,15})(?:\.[0-9]{1,24})?(?:[eE][+-]?[0-9]{1,3})?)";
        static readonly Regex Format = new Regex(@"\A\{""kind"":""(reset|scroll)"",""page"":""([0-9a-f]{32})"",""x"":" + Number +
            @",""y"":" + Number + @",""ratio"":" + Number + @"\}\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        static double Read(Group group) { return double.Parse(group.Value, NumberStyles.Float, CultureInfo.InvariantCulture); }
        public static ScrollMessage Parse(string body) {
            var m = Format.Match(body);
            if (!m.Success) return null;
            var value = new ScrollMessage { Kind = m.Groups[1].Value, Page = m.Groups[2].Value, X = Read(m.Groups[3]), Y = Read(m.Groups[4]), Ratio = Read(m.Groups[5]) };
            return Math.Abs(value.X) < 1e8 && Math.Abs(value.Y) < 1e8 && value.Ratio >= 0.1 && value.Ratio <= 10 ? value : null;
        }
    }

    // Both sides prove knowledge of the pairing key. A server at the wrong port must never receive
    // the key or page data. A new server nonce and per-channel sequence numbers prevent reuse.
    static class Proof {
        public static string Mac(string key, string value) {
            using (var h = new HMACSHA256(Encoding.ASCII.GetBytes(key))) {
                var bytes = h.ComputeHash(Encoding.UTF8.GetBytes("usugami/2\n" + value));
                return string.Concat(bytes.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
            }
        }
        public static string BrowserKey(string master, string origin, string id) {
            return Mac(master, "browser\n" + origin + "\n" + id);
        }
        public static bool Equal(string a, string b) {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }

    sealed class Bridge {
        public const int Port = 47831;
        const int MaxConnections = 12, HeaderLimit = 8192, BodyLimit = 512;
        readonly string master;
        string pairing;
        long pairingUntil;
        public bool PairingOpen {
            get {
                lock (gate) {
                    if (!Running || Now >= pairingUntil) pairing = null;
                    return pairing != null;
                }
            }
        }
        public string BeginPairing() {
            lock (gate) {
                if (!Running) throw new InvalidOperationException("ページ追従をオンにしてください。");
                pairing = Settings.NewKey();
                pairingUntil = Now + 60000;
                return pairing;
            }
        }
        public void CancelPairing() { lock (gate) { pairing = null; pairingUntil = 0; } }
        readonly Action<ScrollMessage> receive;
        readonly object gate = new object();
        readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
        readonly List<Session> challenges = new List<Session>();
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Func<long> testTime;
        long Now { get { return testTime == null ? clock.ElapsedMilliseconds : testTime(); } }
        static readonly Regex OriginPattern = new Regex(@"\Achrome-extension://[a-p]{32}\z", RegexOptions.CultureInvariant);
        sealed class Session {
            public string Id, Origin, Page, Key;
            public long Expires, ScrollSeq, WheelSeq;
        }
        Session current;
        TcpListener listener;
        int port, wheelX, wheelY;
        long lastSeenTicks, lastRejectedTicks, wheelUntil;
        public volatile bool Running;
        public int Deadline = 3000;
        public DateTime LastSeen { get { return new DateTime(Interlocked.Read(ref lastSeenTicks), DateTimeKind.Utc); } }
        public DateTime LastRejected { get { return new DateTime(Interlocked.Read(ref lastRejectedTicks), DateTimeKind.Utc); } }
        public bool Connected { get { lock (gate) return Running && current != null && current.Expires > Now; } }
        public Bridge(string key, Action<ScrollMessage> receive) : this(key, receive, null) { }
        internal Bridge(string key, Action<ScrollMessage> receive, Func<long> elapsed) {
            testTime = elapsed;
            if (!Settings.ValidKey(key)) throw new ArgumentException("接続キーが正しくありません。");
            master = key; this.receive = receive;
        }
        public void Start() { Start(Port); }
        public int Start(int requested) {
            if (listener != null) throw new InvalidOperationException();
            var socket = new TcpListener(IPAddress.Loopback, requested);
            try { socket.ExclusiveAddressUse = true; socket.Start(8); }
            catch { socket.Stop(); throw; }
            listener = socket; port = ((IPEndPoint)socket.LocalEndpoint).Port; Running = true;
            new Thread(Loop) { IsBackground = true, Name = "Usugami browser bridge" }.Start();
            return port;
        }
        public void Stop() {
            TcpClient[] closing;
            lock (gate) {
                Running = false; pairing = null; current = null; challenges.Clear(); wheelX = wheelY = 0;
                closing = clients.ToArray(); Monitor.PulseAll(gate);
            }
            if (listener != null) listener.Stop();
            foreach (var client in closing) client.Close();
        }
        public bool QueueWheel(int x, int y) {
            lock (gate) {
                if (!Connected) return false;
                if (Now > wheelUntil) wheelX = wheelY = 0;
                wheelX = Math.Max(-2400, Math.Min(2400, wheelX + x));
                wheelY = Math.Max(-2400, Math.Min(2400, wheelY + y));
                wheelUntil = Now + 450;
                Monitor.PulseAll(gate);
                return true;
            }
        }
        void Loop() {
            try {
                while (Running) {
                    var client = listener.AcceptTcpClient();
                    lock (gate) {
                        if (!Running || clients.Count >= MaxConnections) { client.Close(); continue; }
                        clients.Add(client);
                    }
                    var timer = new Timer(delegate { client.Close(); }, null, Deadline, Timeout.Infinite);
                    ThreadPool.QueueUserWorkItem(delegate {
                        try {
                            using (client) using (timer) {
                                Handle(client);
                                // Let a client read a rejection even if its request body was not consumed.
                                client.Client.Shutdown(SocketShutdown.Send);
                                client.ReceiveTimeout = 150;
                                var buffer = new byte[1024];
                                int count = 0, n;
                                while (count < HeaderLimit && (n = client.GetStream().Read(buffer, 0, buffer.Length)) > 0) count += n;
                            }
                        }
                        catch (Exception e) { Debug.WriteLine(e.GetType().Name); }
                        finally { lock (gate) clients.Remove(client); }
                    });
                }
            } catch (SocketException) { if (Running) Stop(); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { if (Running) Stop(); }
        }
        static bool ReadHeaders(NetworkStream stream, out string method, out Dictionary<string, string> fields) {
            method = "";
            fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var data = new byte[HeaderLimit];
            int count = 0; bool ended = false;
            while (count < HeaderLimit) {
                int c = stream.ReadByte();
                if (c < 0 || c > 126 || (c < 32 && c != 13 && c != 10 && c != 9)) return false;
                data[count++] = (byte)c;
                if (count >= 4 && data[count-4] == 13 && data[count-3] == 10 && data[count-2] == 13 && data[count-1] == 10) { ended = true; break; }
            }
            if (!ended) return false;
            var lines = Encoding.ASCII.GetString(data, 0, count-4).Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length < 2 || lines.Length > 64) return false;
            switch (lines[0]) {
                case "POST /v2/pair HTTP/1.1": method = "pair"; break;
                case "POST /v2/hello HTTP/1.1": method = "hello"; break;
                case "POST /v2/scroll HTTP/1.1": method = "scroll"; break;
                case "POST /v2/wheel HTTP/1.1": method = "wheel"; break;
                case "POST /v2/stop HTTP/1.1": method = "stop"; break;
                default: return false;
            }
            for (int i = 1; i < lines.Length; i++) {
                string line = lines[i]; int colon = line.IndexOf(':');
                if (colon <= 0 || line.IndexOf('\r') >= 0 || line.IndexOf('\n') >= 0) return false;
                string name = line.Substring(0, colon);
                if (fields.ContainsKey(name) || !Regex.IsMatch(name, @"\A[0-9a-zA-Z_-]+\z")) return false;
                fields.Add(name, line.Substring(colon + 1).Trim(' ', '\t'));
            }
            return !fields.ContainsKey("Transfer-Encoding") && !fields.ContainsKey("Content-Encoding") && !fields.ContainsKey("Expect");
        }
        // The clipboard code is never sent to the listener. It authenticates a single ephemeral
        // RSA public key. A captured request can only wrap a credential for that same private key.
        void Pair(Stream stream, string origin, string body, Dictionary<string, string> fields) {
            string proof, code;
            const int modulusLength = 344; // 2048 bits, base64
            if (body.Length != 32 + modulusLength || !Settings.ValidKey(body.Substring(0, 32)) ||
                !fields.TryGetValue("X-Usugami-Proof", out proof) || proof.Length != 64) {
                Respond(stream, 400, null, null); return;
            }
            string input = "pair\n" + origin + "\n" + body;
            lock (gate) {
                code = PairingOpen && Proof.Equal(proof, Proof.Mac(pairing, "request\n" + input)) ? pairing : null;
                if (code != null) { pairing = null; pairingUntil = 0; }
            }
            if (code == null) {
                Interlocked.Exchange(ref lastRejectedTicks, DateTime.UtcNow.Ticks);
                Respond(stream, 403, null, null); return;
            }
            string wrapped;
            try {
                byte[] modulus = Convert.FromBase64String(body.Substring(32));
                if (modulus.Length != 256 || (modulus[0] & 128) == 0 || (modulus[255] & 1) == 0) throw new FormatException();
                using (var rsa = new RSACng()) {
                    rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = new byte[] { 1, 0, 1 } });
                    var clear = Encoding.ASCII.GetBytes(Proof.BrowserKey(master, origin, body.Substring(0, 32)));
                    try { wrapped = Convert.ToBase64String(rsa.Encrypt(clear, RSAEncryptionPadding.OaepSHA256)); }
                    finally { Array.Clear(clear, 0, clear.Length); }
                }
            } catch (FormatException) { Respond(stream, 400, null, null); return; }
            catch (CryptographicException) { Respond(stream, 400, null, null); return; }
            Respond(stream, 204, wrapped, Proof.Mac(code, "response\n" + input + "\n" + wrapped));
        }
        void Handle(TcpClient client) {
            client.ReceiveTimeout = 1500; client.SendTimeout = 1000; client.NoDelay = true;
            var stream = client.GetStream();
            Dictionary<string, string> fields;
            string method, host, origin, size, mime; int length;
            if (!ReadHeaders(stream, out method, out fields) ||
                !fields.TryGetValue("Host", out host) || host != "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) ||
                !fields.TryGetValue("Origin", out origin) || !OriginPattern.IsMatch(origin) ||
                !fields.TryGetValue("Content-Type", out mime) || mime != "application/json" ||
                !fields.TryGetValue("Content-Length", out size) || !int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out length) ||
                length < 2 || length > BodyLimit) { Respond(stream, 403, null, null); return; }
            var data = new byte[length];
            for (int offset = 0; offset < length; ) {
                int n = stream.Read(data, offset, length - offset); if (n <= 0) return; offset += n;
            }
            if (data.Any(b => b < 32 || b > 126)) { Respond(stream, 400, null, null); return; }
            var body = Encoding.ASCII.GetString(data);
            if (method == "pair") { Pair(stream, origin, body, fields); return; }
            if (method == "hello") {
                if (body.Length != 64 || !Settings.ValidKey(body.Substring(0, 32)) || !Settings.ValidKey(body.Substring(32))) { Respond(stream, 400, null, null); return; }
                var challenge = new Session { Id = Settings.NewKey(), Origin = origin, Expires = Now + 5000,
                    Key = Proof.BrowserKey(master, origin, body.Substring(0, 32)) };
                lock (gate) {
                    if (!Running) return;
                    challenges.RemoveAll(c => c.Expires <= Now);
                    if (challenges.Count >= 16) challenges.RemoveAt(0);
                    challenges.Add(challenge);
                }
                Respond(stream, 204, challenge.Id, Proof.Mac(challenge.Key, "hello\n" + body + "\n" + challenge.Id));
                return;
            }
            string id, sequence, mac; long seq;
            if (!fields.TryGetValue("X-Usugami-Session", out id) || !Settings.ValidKey(id) ||
                !fields.TryGetValue("X-Usugami-Sequence", out sequence) || !long.TryParse(sequence, NumberStyles.None, CultureInfo.InvariantCulture, out seq) || seq < 1 || seq > 9007199254740991L ||
                !fields.TryGetValue("X-Usugami-Proof", out mac) || mac.Length != 64) { Respond(stream, 403, null, null); return; }
            string key;
            lock (gate) {
                var candidate = current != null && current.Id == id ? current : challenges.FirstOrDefault(c => c.Id == id);
                key = candidate != null && candidate.Origin == origin && candidate.Expires > Now ? candidate.Key : null;
            }
            if (key == null) { Respond(stream, 403, null, null); return; }
            if (sequence.Length > 16 || sequence[0] == '0') { Respond(stream, 403, null, null); return; }
            var signed = method + "\n" + id + "\n" + sequence + "\n" + body;
            if (!Proof.Equal(Proof.Mac(key, "request\n" + signed), mac)) {
                Interlocked.Exchange(ref lastRejectedTicks, DateTime.UtcNow.Ticks);
                Respond(stream, 403, null, null); return;
            }
            ScrollMessage message = null;
            if (method == "scroll") {
                try {
                    message = ScrollMessage.Parse(body);
                    if (message == null) { Respond(stream, 400, null, null); return; }
                } catch (Exception) { Respond(stream, 400, null, null); return; }
            } else if (body != "{}") { Respond(stream, 400, null, null); return; }

            string reply = "ok";
            int code = 204;
            lock (gate) {
                if (!Running) return;
                var now = Now;
                if (current != null && current.Expires <= now) { current = null; wheelX = wheelY = 0; }
                if (method == "scroll" && message.Kind == "reset" && seq == 1) {
                    var first = challenges.FirstOrDefault(c => c.Id == id && c.Origin == origin && c.Expires > now);
                    if (first != null) {
                        if (current != null && (current.Page != message.Page || current.Key != first.Key)) code = 409;
                        else {
                            challenges.Remove(first); current = first; current.Page = message.Page;
                            wheelX = wheelY = 0; Monitor.PulseAll(gate);
                        }
                    }
                }
                if (code == 204 && (current == null || current.Id != id || current.Origin != origin)) code = 403;
                if (code == 204 && method == "wheel") {
                    var session = current;
                    if (seq <= session.WheelSeq) code = 403;
                    else {
                        session.WheelSeq = seq;
                        if (wheelX == 0 && wheelY == 0) Monitor.Wait(gate, 900);
                        if (session != current || !Running || session.WheelSeq != seq || !Connected) code = 403;
                        else {
                            if (Now > wheelUntil) wheelX = wheelY = 0;
                            reply = wheelX.ToString(CultureInfo.InvariantCulture) + "," + wheelY.ToString(CultureInfo.InvariantCulture);
                            wheelX = wheelY = 0;
                        }
                    }
                } else if (code == 204) {
                    if (seq <= current.ScrollSeq || (message != null && current.Page != message.Page)) code = 403;
                    else if (method == "stop") {
                        current = null; wheelX = wheelY = 0; Monitor.PulseAll(gate);
                    } else {
                        current.ScrollSeq = seq; current.Expires = now + 4000;
                        Interlocked.Exchange(ref lastSeenTicks, DateTime.UtcNow.Ticks);
                        receive(message);
                    }
                }
            }
            if (code != 204) { Respond(stream, code, null, null); return; }
            Respond(stream, 204, reply, Proof.Mac(key, "response\n" + signed + "\n" + reply));
        }
        static void Respond(Stream stream, int code, string result, string proof) {
            var status = code == 204 ? "204 No Content" : code == 409 ? "409 Conflict" : code == 400 ? "400 Bad Request" : "403 Forbidden";
            var headers = proof == null ? "" : "X-Usugami-Result: " + result + "\r\nX-Usugami-Proof: " + proof + "\r\n";
            var bytes = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\n" + headers + "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            stream.Write(bytes, 0, bytes.Length);
        }
    }
}
