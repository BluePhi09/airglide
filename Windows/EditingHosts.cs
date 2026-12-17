using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace Airglide;

// The Windows half of the editing hosts. The documents themselves are in Core/EditingHosts.cs.
// Here Windows imaging reads the photo formats Core does not read itself.

static class EditingHostsSetup
{
    [ModuleInitializer]
    internal static void Register() => PhotoDocument.Decoder = Decode;

    /// Any image Windows can open (JPEG, BMP, GIF, TIFF, HEIF with its codec, interlaced PNG), as plain pixels.
    internal static Raster? Decode(string url)
    {
        try
        {
            using var file = File.OpenRead(url);
            var frame = BitmapDecoder.Create(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            var picture = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            int width = picture.PixelWidth, height = picture.PixelHeight;
            if (width <= 0 || height <= 0) return null;
            var pixels = new byte[width * height * 4];
            picture.CopyPixels(pixels, width * 4, 0);
            for (int i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
            return new Raster(width, height, pixels);
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or IOException or ArgumentException
            or InvalidOperationException or UnauthorizedAccessException or OverflowException)
        {
            return null;
        }
    }
}

#if DEBUG
static class EditingHostsChecks
{
    [Check]
    static async Task DocumentsSaveFilesThatWindowsOpens()
    {
        string folder = Path.Combine(Path.GetTempPath(), "airglide-hosts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var display = SystemDisplays.Host();
        try
        {
            // A dim room saved as JPEG, which only Windows imaging reads: a wall, a window, a lamp and a floor.
            const int width = 480, height = 360;
            var dim = DimRoom(width, height);
            string photo = Path.Combine(folder, "Dim Room.jpg");
            var jpeg = new JpegBitmapEncoder { QualityLevel = 95 };
            jpeg.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, dim, width * 4)));
            using (var file = File.Create(photo)) jpeg.Save(file);

            var tools = new EditingTools(folder) { SecondsHandStepInterval = TimeSpan.FromMilliseconds(5) };
            var timer = Stopwatch.StartNew();
            string opened = await tools.Perform($"Edit this photo \"{photo}\"", display);
            var before = tools.Photo!.Render().Inspection;
            long editMs = timer.ElapsedMilliseconds;
            string saved = await tools.Perform("Save photo as Bright Room", display);
            string brighter = Path.Combine(folder, "Bright Room.png");
            var reopened = EditingHostsSetup.Decode(brighter);
            if (EditingHostsSetup.Decode(photo) is { } original) EditingPictures.Save(EditingPictures.FromRaster(original), "editing-image-before");
            if (reopened != null) EditingPictures.Save(EditingPictures.FromRaster(reopened), "editing-image-after");
            EditingPictures.Note($"Photo: {width}x{height} JPEG of {new FileInfo(photo).Length:N0} bytes opened and brightened in {editMs} ms, " +
                $"mean luminance {before.OriginalMeanLuminance:0.000} → {before.EditedMeanLuminance:0.000}, saved PNG {new FileInfo(brighter).Length:N0} bytes");
            Checks.Check(opened.StartsWith($"Photo {width}x{height} · layers 1/1 visible") && before.EditedMeanLuminance > before.OriginalMeanLuminance &&
                saved.StartsWith("Saved Bright Room.png") && reopened is { Width: width, Height: height } &&
                reopened.Pixels[0] > dim[2] + 20, "A JPEG photo is brightened without touching the original and reopens as PNG → " + saved);
            await tools.Perform("Go back", display);
            Checks.Check(tools.Photo.Layers.Count == 0 && File.ReadAllBytes(photo).Length > 0, "Undo removes the photo's adjustment layer");

            await tools.Perform("Open the shader tool", display);
            await tools.Perform("Make a two-by-two grid", display);
            string shader = await tools.Perform("Save shader as Stage Grid", display);
            var preview = EditingHostsSetup.Decode(Path.Combine(folder, "Stage Grid.png"));
            Checks.Check(shader.Contains("4/4 forms") && preview is { Width: 384, Height: 384 } &&
                File.ReadAllText(Path.Combine(folder, "Stage Grid.glsl")).Contains("vec2(2.0, 2.0)"),
                "The shader preview Windows opens shows the grid its code describes → " + shader);

            await tools.Perform("Make a new square document 675", display);
            await tools.Perform("Draw a clock", display);
            await tools.Perform("Set clock to 11:08", display);
            string moved = await tools.Perform("Move the seconds hand 3", display);
            string clock = await tools.Perform("Save clock as Station Clock", display);
            string vector = Path.Combine(folder, "Station Clock.svg");
            var svg = System.Xml.Linq.XDocument.Load(vector).Root!;
            var face = EditingPictures.Svg(svg);
            EditingPictures.Save(face, "editing-clock");
            EditingPictures.Note($"Clock: SVG of {new FileInfo(vector).Length:N0} bytes with {svg.Elements().Count()} objects, drawn at {face.PixelWidth}x{face.PixelHeight} px");
            var second = svg.Elements().First(node => (string?)node.Attribute("id") == "second-hand");
            Checks.Check(moved == "Moved the seconds hand 3 seconds" && svg.Name.LocalName == "svg" && svg.Elements().Count() == 17 &&
                (string?)second.Attribute("data-rotation") == "18.00" && (string?)svg.Attribute("width") == "675.00",
                "The clock is saved as SVG text with every hand an object of its own → " + clock);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// Bytes in BGRA order. The top left corner is the plain dim wall the check compares against.
    static byte[] DimRoom(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                double u = (double)x / width, v = (double)y / height;
                (int r, int g, int b) color = (36, 38, 43);
                if (v > .72) color = ((int)(62 - 20 * (v - .72)), 46, 36);
                else if (u is > .58 and < .86 && v is > .14 and < .56)
                    color = u is > .715 and < .725 || v is > .345 and < .355 ? (30, 30, 34) : ((int)(70 + 40 * v), (int)(88 + 40 * v), 128);
                else if (u > .1 || v > .1) color = ((int)(36 + 14 * u), (int)(38 + 10 * u), (int)(43 + 6 * u));
                double lamp = Math.Sqrt(Math.Pow((u - .24) * width, 2) + Math.Pow((v - .46) * height, 2));
                if (lamp < 34) color = (168, 132, 78);
                else if (lamp < 90 && v <= .72) { double glow = (90 - lamp) / 56 * 26; color = ((int)(color.r + glow), (int)(color.g + glow * .8), (int)(color.b + glow * .4)); }
                int i = (y * width + x) * 4;
                pixels[i] = (byte)color.b; pixels[i + 1] = (byte)color.g; pixels[i + 2] = (byte)color.r; pixels[i + 3] = 255;
            }
        return pixels;
    }
}

/// Pictures and numbers from the editing checks, written to artifacts so a person can look at them.
static class EditingPictures
{
    static string Folder
    {
        get
        {
            string folder = Path.Combine(Environment.CurrentDirectory, "artifacts");
            Directory.CreateDirectory(folder);
            return folder;
        }
    }

    internal static void Note(string line)
    {
        try { File.AppendAllText(Path.Combine(Folder, "editing-measurements.txt"), line + "\n"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Checks.Skip("Measurement note: " + e.Message); }
    }

    internal static void Save(BitmapSource picture, string name)
    {
        try
        {
            if (picture.PixelWidth > 1600)
            {
                double scale = 1600.0 / picture.PixelWidth;
                picture = new TransformedBitmap(picture, new ScaleTransform(scale, scale));
            }
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(picture));
            using var file = File.Create(Path.Combine(Folder, name + ".png"));
            png.Save(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            Checks.Skip($"Picture {name}: {e.Message}");
        }
    }

    /// The element as it is laid out now, on the given background, at the display's own pixels.
    internal static BitmapSource Render(FrameworkElement element, Brush? background)
    {
        double scale = VisualTreeHelper.GetDpi(element).DpiScaleX;
        double width = Math.Max(1, element.ActualWidth), height = Math.Max(1, element.ActualHeight);
        var area = new Rect(0, 0, width, height);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            if (background != null) context.DrawRectangle(background, null, area);
            context.DrawRectangle(new VisualBrush(element)
            {
                Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top,
                ViewboxUnits = BrushMappingMode.Absolute, Viewbox = area,
            }, null, area);
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    /// Core rasters are RGBA.
    internal static BitmapSource FromRaster(Raster raster)
    {
        var pixels = (byte[])raster.Pixels.Clone();
        for (int i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        return BitmapSource.Create(raster.Width, raster.Height, 96, 96, PixelFormats.Bgra32, null, pixels, raster.Width * 4);
    }

    /// Draws the circles, lines and text the vector document saves, read back from the file.
    internal static BitmapSource Svg(System.Xml.Linq.XElement svg)
    {
        static double Number(System.Xml.Linq.XElement node, string name) =>
            double.TryParse((string?)node.Attribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : 0;
        static Brush? Paint(string? color) =>
            string.IsNullOrEmpty(color) || color == "none" ? null : (Brush?)new BrushConverter().ConvertFromInvariantString(color);
        int width = (int)Math.Ceiling(Number(svg, "width")), height = (int)Math.Ceiling(Number(svg, "height"));
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            foreach (var node in svg.Elements())
            {
                var stroke = Paint((string?)node.Attribute("stroke")) is { } ink
                    ? new Pen(ink, Number(node, "stroke-width")) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }
                    : null;
                switch (node.Name.LocalName)
                {
                    case "circle":
                        double r = Number(node, "r");
                        context.DrawEllipse(Paint((string?)node.Attribute("fill")), stroke, new Point(Number(node, "cx"), Number(node, "cy")), r, r);
                        break;
                    case "line":
                        if (stroke != null)
                            context.DrawLine(stroke, new Point(Number(node, "x1"), Number(node, "y1")), new Point(Number(node, "x2"), Number(node, "y2")));
                        break;
                    case "text":
                        var text = new FormattedText(node.Value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                            new Typeface("Segoe UI"), Number(node, "font-size") is > 0 and var size ? size : 36,
                            Paint((string?)node.Attribute("fill")) ?? Brushes.Black, 1.0);
                        context.DrawText(text, new Point(Number(node, "x") - text.Width / 2, Number(node, "y") - text.Height / 2));
                        break;
                }
            }
        }
        var bitmap = new RenderTargetBitmap(Math.Max(1, width), Math.Max(1, height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
#endif
