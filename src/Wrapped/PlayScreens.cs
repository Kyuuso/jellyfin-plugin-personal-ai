using System.Globalization;
using System.Text;
using Jint;
using Jint.Native;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace Jellyfin.Plugin.PersonalAI.Wrapped;

internal sealed record PlayScreen(string Key, string Alt, byte[] Image);

// Draws the screens without a browser, for the videos that nobody asks for by hand. It runs the same wrapped.js as the profile,
// with this instead of the canvas of a browser, so that there is only one place that counts and draws a year.
internal static class PlayScreens
{
    // What wrapped.js takes from a browser to draw. The rest of it is only used to show the screens.
    private const string Browser = """
        var window = globalThis;
        var document = { activeElement: null, createElement: () => host.canvas() };
        var Image = function () { return host.picture(); };
        var FileReader = class { readAsDataURL(blob) { this.result = ',' + blob; this.onload(); } };
        // Written by hand, because the interpreter does not know how a date is said in Spanish.
        const months = 'enero febrero marzo abril mayo junio julio agosto septiembre octubre noviembre diciembre'.split(' ');
        const days = 'domingo lunes martes miércoles jueves viernes sábado'.split(' ');
        Date.prototype.toLocaleDateString = function (_, { weekday }) {
            const month = months[this.getMonth()];
            return weekday ? `${days[this.getDay()]}, ${this.getDate()} de ${month}` : month;
        };
        Date.prototype.toLocaleTimeString = function () { return this.getHours() + ':' + String(this.getMinutes()).padStart(2, '0'); };
        """;
    private const string Run = """
        var failed, made;
        PersonalAIWrapped.film(JSON.parse(data), { url: path => path, first }).then(film => { made = film; }, error => { failed = String(error); });
        """;

    // "data" is what the profile gets for that year, and "cover" gives the file of the picture of a title, if there is one.
    internal static (PlayScreen[] Pages, Guid[] Tracks) Draw(string data, bool first, Func<Guid, string?> cover, TimeZoneInfo zone, CancellationToken ct)
    {
        using var host = new Host(cover, ct);
        using var engine = new Engine(options =>
        {
            options.TimeZone = zone;
            options.Culture = CultureInfo.GetCultureInfo("es");
            options.CancellationToken(ct);
        });
        host.Engine = engine;
        engine.SetValue("host", host);
        engine.SetValue("data", data);
        engine.SetValue("first", first);
        engine.Execute(Browser);
        using (var script = new StreamReader(Resource("Web.wrapped.js"))) engine.Execute(script.ReadToEnd());
        engine.Execute(Run);
        engine.Advanced.ProcessTasks();
        if (engine.GetValue("failed") is JsString failed) throw new InvalidOperationException(failed.ToString());
        if (engine.GetValue("made") is not Jint.Native.Object.ObjectInstance made) throw new InvalidOperationException("The screens were not finished");
        return ([.. made.Get("pages").AsArray().Select(p => new PlayScreen(p.Get("Key").AsString(), p.Get("Alt").AsString(), Convert.FromBase64String(p.Get("Image").AsString())))],
            [.. made.Get("tracks").AsArray().Select(t => Guid.TryParse(t.ToString(), out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty)]);
    }

    private static Stream Resource(string name) => typeof(PlayScreens).Assembly.GetManifestResourceStream("Jellyfin.Plugin.PersonalAI." + name)!;

    internal sealed class Host(Func<Guid, string?> cover, CancellationToken ct) : IDisposable
    {
        private readonly List<Canvas> _canvases = [];
        private readonly List<Picture> _pictures = [];
        internal Engine Engine = null!;
        internal readonly Letters Letters = new();

        public Canvas canvas()
        {
            ct.ThrowIfCancellationRequested();
            _canvases.Add(new(this));
            return _canvases[^1];
        }

        public Picture picture()
        {
            _pictures.Add(new(this, cover));
            return _pictures[^1];
        }

        // Each screen has eight megabytes, twice, and nothing uses them once there is a picture of it.
        internal void Finished()
        {
            foreach (var canvas in _canvases) canvas.Dispose();
            _canvases.Clear();
        }

        public void Dispose()
        {
            Finished();
            foreach (var picture in _pictures) picture.Dispose();
            Letters.Dispose();
        }
    }

    // The covers are asked for as in a browser, by their address.
    internal sealed class Picture(Host host, Func<Guid, string?> cover) : IDisposable
    {
        internal SKImage? Image;
        public JsValue? onload { get; set; }
        public JsValue? onerror { get; set; }
        public int width => Image?.Width ?? 0;
        public int height => Image?.Height ?? 0;

        public string src
        {
            set
            {
                if (value.Split('/') is ["Items", var item, ..] && Guid.TryParse(item, out var id)) Image = Read(cover(id));
                host.Engine.Invoke(Image != null ? onload! : onerror!);
            }
        }

        // As large as it is drawn at most, because there can be many at once.
        private static SKImage? Read(string? file)
        {
            if (file == null) return null;
            try
            {
                using var codec = SKCodec.Create(file);
                if (codec == null || (long)codec.Info.Width * codec.Info.Height > 50_000_000) return null;
                using var whole = SKBitmap.Decode(codec);
                if (whole == null) return null;
                if (whole.Height <= 960) return SKImage.FromBitmap(whole);
                using var small = whole.Resize(new SKSizeI(Math.Max(1, whole.Width * 960 / whole.Height), 960), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                return small == null ? null : SKImage.FromBitmap(small);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        public void Dispose() => Image?.Dispose();
    }

    internal sealed class Canvas(Host host) : IDisposable
    {
        private SKSurface? _surface;
        private Context? _context;
        private int _width = 300, _height = 150;
        internal SKSurface Surface => _surface ??= SKSurface.Create(new SKImageInfo(_width, _height, SKColorType.Rgba8888, SKAlphaType.Premul));
        internal Host Host => host;

        // In a browser, a new size also empties it.
        public int width { get => _width; set { _width = value; Dispose(); } }
        public int height { get => _height; set { _height = value; Dispose(); } }

        public Context getContext(string kind, JsValue? options = null) => _context ??= new(this);

        public void toBlob(JsValue done, string type, double quality)
        {
            string text;
            using (var image = Surface.Snapshot())
            using (var bytes = image.Encode(type == "image/jpeg" ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, (int)(quality * 100)))
                text = Convert.ToBase64String(bytes.AsSpan());
            host.Finished();
            host.Engine.Invoke(done, text);
        }

        public void Dispose()
        {
            _context?.Dispose();
            _context = null;
            _surface?.Dispose();
            _surface = null;
        }
    }

    // The part of a canvas that wrapped.js uses, with the names of a browser.
    internal sealed class Context(Canvas canvas) : IDisposable
    {
        private sealed record Look(string Fill, string Stroke, double Line, string Font, string Align, string Baseline);

        private readonly Stack<Look> _saved = [];
        private SKPath _path = new();
        private Look _look = new("#000", "#000", 1, "400 10px", "start", "alphabetic");
        private SKCanvas Skia => canvas.Surface.Canvas;

        public string fillStyle { get => _look.Fill; set => _look = _look with { Fill = value }; }
        public string strokeStyle { get => _look.Stroke; set => _look = _look with { Stroke = value }; }
        public double lineWidth { get => _look.Line; set => _look = _look with { Line = value }; }
        public string font { get => _look.Font; set => _look = _look with { Font = value }; }
        public string textAlign { get => _look.Align; set => _look = _look with { Align = value }; }
        public string textBaseline { get => _look.Baseline; set => _look = _look with { Baseline = value }; }
        public string imageSmoothingQuality { get; set; } = "low";

        public void save() { _saved.Push(_look); Skia.Save(); }
        public void restore() { if (_saved.TryPop(out var look)) { _look = look; Skia.Restore(); } }

        public void beginPath() { _path.Dispose(); _path = new(); }
        public void rect(double x, double y, double width, double height) => _path.AddRect(Area(x, y, width, height));
        public void roundRect(double x, double y, double width, double height, double radius)
        {
            var most = (float)Math.Min(radius, Math.Min(width, height) / 2);
            _path.AddRoundRect(Area(x, y, width, height), most, most);
        }
        // Only whole circles.
        public void arc(double x, double y, double radius, double from, double to) => _path.AddCircle((float)x, (float)y, (float)radius);

        public void fill() { using var paint = Paint(_look.Fill); Skia.DrawPath(_path, paint); }
        public void stroke()
        {
            using var paint = Paint(_look.Stroke);
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = (float)_look.Line;
            Skia.DrawPath(_path, paint);
        }

        public void clip(string rule = "nonzero")
        {
            _path.FillType = rule == "evenodd" ? SKPathFillType.EvenOdd : SKPathFillType.Winding;
            Skia.ClipPath(_path, SKClipOperation.Intersect, true);
        }

        public void fillRect(double x, double y, double width, double height) { using var paint = Paint(_look.Fill); Skia.DrawRect(Area(x, y, width, height), paint); }

        public Size measureText(string text) => new(canvas.Host.Letters.Width(text, Weight, Points));

        public void fillText(string text, double x, double y)
        {
            using var paint = Paint(_look.Fill);
            var letters = canvas.Host.Letters;
            if (_look.Align is "center" or "right") x -= letters.Width(text, Weight, Points) / (_look.Align == "center" ? 2 : 1);
            if (_look.Baseline == "middle") y += letters.Middle(Weight, Points);
            letters.Draw(Skia, text, Weight, Points, (float)x, (float)y, paint);
        }

        // With five numbers, all of the picture. With nine, a part of it.
        public void drawImage(object source, params double[] at)
        {
            using var whole = source is Canvas other ? other.Surface.Snapshot() : null;
            if ((whole ?? (source as Picture)?.Image) is not { } image) return;
            var from = at.Length == 8 ? Area(at[0], at[1], at[2], at[3]) : new SKRect(0, 0, image.Width, image.Height);
            var to = at.Length == 8 ? Area(at[4], at[5], at[6], at[7]) : Area(at[0], at[1], at[2], at[3]);
            Skia.DrawImage(image, from, to, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }

        public JsValue getImageData(int x, int y, int width, int height)
        {
            var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using var pixels = new SKBitmap(info);
            canvas.Surface.ReadPixels(info, pixels.GetPixels(), info.RowBytes, x, y);
            var engine = canvas.Host.Engine;
            var data = new JsObject(engine);
            data.Set("data", engine.Intrinsics.Uint8ClampedArray.Construct(pixels.GetPixelSpan()));
            return data;
        }

        public void Dispose() => _path.Dispose();

        private int Weight => int.Parse(_look.Font.AsSpan(0, 3), CultureInfo.InvariantCulture);
        private float Points => float.Parse(_look.Font.AsSpan(4, _look.Font.IndexOf("px", StringComparison.Ordinal) - 4), CultureInfo.InvariantCulture);

        private static SKRect Area(double x, double y, double width, double height) => SKRect.Create((float)x, (float)y, (float)width, (float)height);

        // "#rgb", "#rrggbb" or "rgba(r,g,b,a)".
        private static SKPaint Paint(string style)
        {
            if (!SKColor.TryParse(style, out var color))
            {
                double[] parts = [.. style[(style.IndexOf('(') + 1)..^1].Split(',').Select(p => double.Parse(p, CultureInfo.InvariantCulture))];
                color = new((byte)parts[0], (byte)parts[1], (byte)parts[2], (byte)Math.Round(parts[3] * 255));
            }
            return new() { Color = color, IsAntialias = true };
        }

        public sealed record Size(double width);
    }

    // The letters come with the plugin, because a server may have none. For the ones that are not there, those of the server.
    internal sealed class Letters : IDisposable
    {
        private static readonly int[] Weights = [500, 700, 800, 900];
        private readonly Dictionary<int, Face> _own = [];
        private readonly Dictionary<(int Letter, int Weight), Face?> _others = [];
        private readonly Dictionary<string, Face> _families = [];

        private sealed class Face(SKTypeface type) : IDisposable
        {
            internal SKTypeface Type => type;
            internal readonly SKShaper Shaper = new(type);
            public void Dispose() { Shaper.Dispose(); type.Dispose(); }
        }

        private Face Own(int weight)
        {
            weight = Weights.First(w => w >= weight);
            if (_own.TryGetValue(weight, out var face)) return face;
            using var file = Resource($"Fonts.NotoSans-{weight}.ttf");
            return _own[weight] = new(SKTypeface.FromStream(file));
        }

        private Face? Other(int letter, int weight)
        {
            if (_others.TryGetValue((letter, weight), out var face)) return face;
            if (SKFontManager.Default.MatchCharacter(null, new SKFontStyle(weight, 5, SKFontStyleSlant.Upright), [], letter) is { } type)
            {
                var name = type.FamilyName + '/' + type.FontStyle.Weight;
                if (_families.TryGetValue(name, out face)) type.Dispose(); else face = _families[name] = new(type);
            }
            return _others[(letter, weight)] = face;
        }

        // Each part with one face. A mark or a joiner goes with the letter before it.
        private List<(Face Face, string Text)> Parts(string text, int weight)
        {
            var own = Own(weight);
            var parts = new List<(Face Face, StringBuilder Text)>();
            foreach (var letter in text.EnumerateRunes())
            {
                var joined = parts.Count > 0 && (letter.Value is 0x200D or (>= 0xFE00 and <= 0xFE0F) || Rune.GetUnicodeCategory(letter) is UnicodeCategory.NonSpacingMark
                    or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark);
                var face = joined ? parts[^1].Face : own.Type.ContainsGlyph(letter.Value) ? own : Other(letter.Value, weight) ?? own;
                if (parts.Count == 0 || parts[^1].Face != face) parts.Add((face, new()));
                parts[^1].Text.Append(letter.ToString());
            }
            return [.. parts.Select(p => (p.Face, p.Text.ToString()))];
        }

        internal double Width(string text, int weight, float size)
        {
            var width = 0d;
            foreach (var (face, part) in Parts(text, weight))
            {
                using var font = new SKFont(face.Type, size) { Subpixel = true };
                width += face.Shaper.Shape(part, font).Width;
            }
            return width;
        }

        // From the line of the letters to half of their height, as a browser does.
        internal double Middle(int weight, float size)
        {
            using var font = new SKFont(Own(weight).Type, size);
            return -(font.Metrics.Ascent + font.Metrics.Descent) / 2;
        }

        internal void Draw(SKCanvas canvas, string text, int weight, float size, float x, float y, SKPaint paint)
        {
            foreach (var (face, part) in Parts(text, weight))
            {
                using var font = new SKFont(face.Type, size) { Subpixel = true, Edging = SKFontEdging.Antialias, Hinting = SKFontHinting.None };
                var shaped = face.Shaper.Shape(part, x, y, font);
                using var builder = new SKTextBlobBuilder();
                builder.AddPositionedRun([.. shaped.Codepoints.Select(c => (ushort)c)], font, shaped.Points);
                using var blob = builder.Build();
                if (blob != null) canvas.DrawText(blob, 0, 0, paint);
                x += shaped.Width;
            }
        }

        public void Dispose()
        {
            foreach (var face in _own.Values.Concat(_families.Values)) face.Dispose();
        }
    }
}
