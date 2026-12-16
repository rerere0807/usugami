using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Xml;

namespace Usugami {
    partial class Scene {
        const int MaxPngBytes = 80 * 1024 * 1024;
        const int MaxStrokeChars = 6000000;
        public const double MaxWidth = 10000;

        // Keep the limits identical on save, recovery and load. Do not replace the open scene until
        // the complete input, including the closing element and trailing bytes, has been verified.
        public void WriteTo(Stream stream) {
            ValidateForSave();
            var options = new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true, NewLineHandling = NewLineHandling.Entitize, CloseOutput = false };
            using (var output = XmlWriter.Create(stream, options)) {
                output.WriteStartElement("usugami"); output.WriteAttributeString("version", "1");
                Attribute(output, "x", Offset.X); Attribute(output, "y", Offset.Y); Attribute(output, "zoom", Zoom);
                foreach (var item in Items) {
                    var stroke = item as StrokeItem;
                    var shape = item as ShapeItem;
                    var text = item as TextItem;
                    var image = item as ImageItem;
                    if (stroke != null) {
                        output.WriteStartElement("stroke"); output.WriteAttributeString("color", stroke.Color.ToString());
                        Attribute(output, "width", stroke.Width); output.WriteAttributeString("marker", XmlConvert.ToString(stroke.Marker));
                        int count = 0;
                        foreach (var mark in stroke.Points) {
                            var part = (count == 0 ? "" : " ") + F(mark.Position.X) + "," + F(mark.Position.Y) + "," + F(mark.Pressure);
                            count += part.Length;
                            if (count > MaxStrokeChars) throw new InvalidDataException("1本の線が長すぎます。");
                            output.WriteString(part);
                        }
                    } else if (shape != null) {
                        output.WriteStartElement("shape"); output.WriteAttributeString("kind", shape.Kind.ToString().ToLowerInvariant());
                        output.WriteAttributeString("color", shape.Color.ToString()); Attribute(output, "width", shape.Width);
                        Attribute(output, "x1", shape.Start.X); Attribute(output, "y1", shape.Start.Y);
                        Attribute(output, "x2", shape.End.X); Attribute(output, "y2", shape.End.Y);
                    } else if (text != null) {
                        output.WriteStartElement("text"); output.WriteAttributeString("color", text.Color.ToString());
                        Attribute(output, "size", text.FontSize); Attribute(output, "x", text.Origin.X); Attribute(output, "y", text.Origin.Y);
                        output.WriteString(text.Text);
                    } else if (image != null) {
                        output.WriteStartElement("image"); Attribute(output, "x", image.Rectangle.X); Attribute(output, "y", image.Rectangle.Y);
                        Attribute(output, "w", image.Rectangle.Width); Attribute(output, "h", image.Rectangle.Height);
                        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image.Bitmap));
                        using (var png = new MemoryStream()) {
                            encoder.Save(png);
                            if (png.Length > MaxPngBytes) throw new InvalidDataException("画像を縮小してから保存してください。PNGでは1枚80 MBまで保存できます。");
                            output.WriteBase64(png.GetBuffer(), 0, (int)png.Length);
                        }
                    } else throw new InvalidDataException("保存できない項目があります。");
                    output.WriteEndElement();
                    if (stream.Position > MaxDocumentBytes) throw TooLarge();
                }
                output.WriteEndElement();
            }
            if (stream.Length > MaxDocumentBytes) throw TooLarge();
        }

        static void Attribute(XmlWriter w, string name, double value) {
            if (double.IsNaN(value) || Math.Abs(value) > 1e9) throw new InvalidDataException("座標が範囲外です。");
            w.WriteAttributeString(name, F(value));
        }
        static InvalidDataException TooLarge() { return new InvalidDataException("ファイルが大きすぎます。書き込みを分けて保存してください（1ファイル150 MBまで）。"); }
        static InvalidDataException Malformed() { return new InvalidDataException("書き込みのデータが壊れているか、このバージョンでは開けない形式です。"); }
        static double CheckPositive(double n, double max) {
            if (!(n > 0 && n <= max)) throw new InvalidDataException("線の太さ、文字または画像のサイズが範囲外です。");
            return n;
        }
        void ValidateForSave() {
            if (Items.Count > MaxItems || Zoom < 0.15 || Zoom > 5) throw Malformed();
            int points = 0, characters = 0;
            Pictures.CheckTotal(Pictures.Total(Items));
            foreach (var item in Items) {
                var stroke = item as StrokeItem;
                var shape = item as ShapeItem;
                var text = item as TextItem;
                var image = item as ImageItem;
                if (stroke != null) {
                    CheckPositive(stroke.Width, MaxWidth);
                    points += stroke.Points.Count;
                    if (stroke.Points.Count == 0 || stroke.Points.Count > MaxStrokePoints || points > MaxPoints) throw new InvalidDataException("線の点の数が上限に達しました。");
                    foreach (var mark in stroke.Points) if (!(mark.Pressure >= 0 && mark.Pressure <= 1 && Math.Abs(mark.Position.X) <= 1e9 && Math.Abs(mark.Position.Y) <= 1e9)) throw Malformed();
                } else if (shape != null) CheckPositive(shape.Width, MaxWidth);
                else if (text != null) {
                    characters += text.Text.Length;
                    if (text.Text.Length == 0 || text.Text.Length > TextItem.MaxLength || characters > MaxText) throw new InvalidDataException("文字数が上限に達しました。");
                    CheckPositive(text.FontSize, 4000);
                } else if (image != null) {
                    Pictures.Check(image.Bitmap.PixelWidth, image.Bitmap.PixelHeight);
                    CheckPositive(image.Rectangle.Width, 1e6); CheckPositive(image.Rectangle.Height, 1e6);
                }
            }
        }
        static string Required(XmlReader reader, string name) {
            var value = reader.GetAttribute(name);
            if (value == null || value.Length > 64) throw Malformed();
            return value;
        }
        static double Num(XmlReader reader, string name) { return Number(Required(reader, name)); }
        static Point Position(XmlReader reader, string x, string y) { return new Point(Num(reader, x), Num(reader, y)); }
        static string ReadValue(XmlReader reader, int maximum) {
            if (reader.IsEmptyElement) throw Malformed();
            reader.ReadStartElement();
            var part = new char[4096];
            var value = new StringBuilder();
            while (reader.NodeType == XmlNodeType.Text || reader.NodeType == XmlNodeType.Whitespace || reader.NodeType == XmlNodeType.SignificantWhitespace || reader.NodeType == XmlNodeType.CDATA) {
                int n;
                while ((n = reader.ReadValueChunk(part, 0, part.Length)) != 0) {
                    if (value.Length + n > maximum) throw new InvalidDataException("1つの項目のデータが長すぎます。");
                    value.Append(part, 0, n);
                }
                reader.Read();
            }
            if (value.Length == 0) throw Malformed();
            reader.ReadEndElement();
            return value.ToString();
        }
        static byte[] EmbeddedImage(XmlReader reader) {
            using (var memory = new MemoryStream()) {
                var part = new byte[16384];
                int n;
                while ((n = reader.ReadElementContentAsBase64(part, 0, part.Length)) != 0) {
                    if (memory.Length + n > MaxPngBytes) throw new InvalidDataException("埋め込み画像は1枚80 MBまでです。");
                    memory.Write(part, 0, n);
                }
                return memory.ToArray();
            }
        }
        static void ReadPoints(string body, StrokeItem stroke, ref int total) {
            int begin = 0;
            while (begin < body.Length) {
                if (char.IsWhiteSpace(body[begin])) { begin++; continue; }
                int end = begin;
                while (end < body.Length && !char.IsWhiteSpace(body[end])) end++;
                if (end - begin > 96 || stroke.Points.Count >= MaxStrokePoints || ++total > MaxPoints) throw new InvalidDataException("線のデータが長すぎます。");
                var parts = body.Substring(begin, end - begin).Split(',');
                if (parts.Length != 3) throw Malformed();
                double pressure = Number(parts[2]);
                if (pressure < 0 || pressure > 1) throw Malformed();
                stroke.Add(new Mark(new Point(Number(parts[0]), Number(parts[1])), pressure));
                begin = end;
            }
            if (stroke.Points.Count == 0) throw Malformed();
        }
        public void LoadFrom(Stream input) {
            if (input.Length > MaxDocumentBytes) throw TooLarge();
            List<Item> next = new List<Item>(); Point offset; double zoom;
            try {
                var options = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxDocumentBytes, IgnoreComments = true, IgnoreProcessingInstructions = true };
                using (var r = XmlReader.Create(input, options)) {
                    if (r.MoveToContent() != XmlNodeType.Element || r.NamespaceURI != "" || (r.Name != "usugami" && r.Name != "layer") ||
                        r.AttributeCount > 8 || Required(r, "version") != "1") throw Malformed();
                    offset = Position(r, "x", "y"); zoom = Num(r, "zoom");
                    if (zoom < 0.15 || zoom > 5) throw new InvalidDataException("倍率が範囲外です。");
                    bool empty = r.IsEmptyElement;
                    r.ReadStartElement();
                    int points = 0, characters = 0;
                    long pixels = 0;
                    while (!empty && r.MoveToContent() == XmlNodeType.Element) {
                        if (r.Depth != 1 || r.NamespaceURI != "" || r.AttributeCount > 12) throw Malformed();
                        if (next.Count >= MaxItems) throw new InvalidDataException("項目数が多すぎます。");
                        switch (r.Name) {
                            case "stroke": {
                                var stroke = new StrokeItem { Color = ParseColor(Required(r, "color")), Width = CheckPositive(Num(r, "width"), MaxWidth), Marker = XmlConvert.ToBoolean(Required(r, "marker")) };
                                ReadPoints(ReadValue(r, MaxStrokeChars), stroke, ref points);
                                next.Add(stroke); break;
                            }
                            case "shape": {
                                var raw = Required(r, "kind");
                                ShapeKind kind;
                                if (!Enum.TryParse(raw, true, out kind) || !string.Equals(kind.ToString(), raw, StringComparison.OrdinalIgnoreCase) || !Enum.IsDefined(typeof(ShapeKind), kind)) throw Malformed();
                                var shape = new ShapeItem { Kind = kind, Color = ParseColor(Required(r, "color")), Width = CheckPositive(Num(r, "width"), MaxWidth), Start = Position(r, "x1", "y1"), End = Position(r, "x2", "y2") };
                                bool selfClosed = r.IsEmptyElement;
                                r.ReadStartElement();
                                if (!selfClosed) r.ReadEndElement();
                                next.Add(shape); break;
                            }
                            case "text": {
                                var text = new TextItem { Color = ParseColor(Required(r, "color")), FontSize = CheckPositive(Num(r, "size"), 4000), Origin = Position(r, "x", "y") };
                                text.Text = ReadValue(r, Math.Min(TextItem.MaxLength, MaxText - characters));
                                characters += text.Text.Length;
                                next.Add(text); break;
                            }
                            case "image": {
                                var area = new Rect(Position(r, "x", "y"), new Size(CheckPositive(Num(r, "w"), 1e6), CheckPositive(Num(r, "h"), 1e6)));
                                byte[] data = EmbeddedImage(r);
                                pixels += Pictures.PngPixels(data); Pictures.CheckTotal(pixels);
                                var bitmap = Pictures.Decode(data, true);
                                next.Add(new ImageItem { Bitmap = bitmap, EncodedBytes = data.LongLength, Rectangle = area }); break;
                            }
                            default: throw Malformed();
                        }
                    }
                    if (!empty) r.ReadEndElement();
                    if (r.MoveToContent() != XmlNodeType.None) throw Malformed();
                }
            } catch (InvalidDataException) { throw; }
            catch (Exception e) { throw new InvalidDataException("ファイルの内容を読み取れません。形式やサイズを確認してください。", e); }
            ClearHistory(); Items = next; Offset = offset; Zoom = zoom; Dirty = false;
        }
    }
}
