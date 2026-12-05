using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using FontFamily = System.Windows.Media.FontFamily;

namespace RtspRecorder.Services;

/// <summary>Installed fonts that FFmpeg can also use (it needs the font file itself).</summary>
public static class FontCatalog
{
    private static readonly object Lock = new();
    private static IReadOnlyList<string>? _families;
    private static readonly Dictionary<string, double> SpacingCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<(string, bool), (string?, bool)> FileCache = new();

    /// <summary>Font family names, sorted. The first call reads the installed fonts (a fraction of a second).</summary>
    public static IReadOnlyList<string> Families
    {
        get
        {
            var families = Volatile.Read(ref _families);
            if (families != null) return families;
            // Read outside the lock so drawing the overlay (which looks up font files) never waits for this.
            families = LoadFamilies();
            Interlocked.CompareExchange(ref _families, families, null);
            return _families!;
        }
    }

    private static List<string> LoadFamilies()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in Fonts.SystemFontFamilies)
        {
            try
            {
                var name = FamilyName(family);
                if (name.Length > 0 && FindFileCore(name, false).Path != null) names.Add(name);
            }
            catch
            {
                // A broken font: leave it out.
            }
        }
        return names.ToList();
    }

    private static string FamilyName(FontFamily family)
    {
        var source = family.Source ?? "";
        int hash = source.LastIndexOf('#');
        if (hash >= 0) source = source[(hash + 1)..]; // "file:///C:/Windows/Fonts/#Arial" style names
        if (source.Length > 0) return source;
        return family.FamilyNames.Values.FirstOrDefault() ?? "";
    }

    /// <summary>
    /// The font file for <paramref name="family"/>, and whether it is a real bold face. When the family has no
    /// bold face, the regular one is returned (FFmpeg can't make text bold itself, so the preview doesn't either).
    /// </summary>
    public static (string? Path, bool Bold) FindFile(string family, bool bold)
    {
        lock (Lock)
        {
            if (FileCache.TryGetValue((family, bold), out var cached)) return cached;
            var result = FindFileCore(family, bold);
            if (bold && result.Path == null) result = FindFileCore(family, false);
            FileCache[(family, bold)] = result;
            return result;
        }
    }

    private static (string? Path, bool Bold) FindFileCore(string family, bool bold)
    {
        try
        {
            var typeface = new Typeface(new FontFamily(family), FontStyles.Normal,
                bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
            if (!typeface.TryGetGlyphTypeface(out var glyphs)) return (null, false);
            if (bold && (glyphs.StyleSimulations & StyleSimulations.BoldSimulation) != 0) return (null, false);

            var uri = glyphs.FontUri;
            if (!uri.IsFile) return (null, false);
            var path = uri.LocalPath;
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is not (".ttf" or ".otf" or ".ttc") || !File.Exists(path)) return (null, false);
            return (path, bold);
        }
        catch
        {
            return (null, false);
        }
    }

    /// <summary>Distance between lines, as a multiple of the font size.</summary>
    public static double LineSpacing(string family)
    {
        lock (Lock)
        {
            if (SpacingCache.TryGetValue(family, out var cached)) return cached;
            double spacing;
            try { spacing = new FontFamily(family).LineSpacing; }
            catch { spacing = 1.2; }
            if (double.IsNaN(spacing) || spacing < 0.8 || spacing > 2.5) spacing = 1.2;
            SpacingCache[family] = spacing;
            return spacing;
        }
    }
}

public enum VerticalAnchor
{
    /// <summary>Top of the text at Y (+ offset).</summary>
    Top,
    /// <summary>Bottom of the text at Y (− offset).</summary>
    Bottom,
    /// <summary>Text centred on Y.</summary>
    Center,
    /// <summary>Top of the text at Y + offset (two blocks centred together on Y).</summary>
    MiddleTop,
}

/// <summary>
/// Where a block of text goes. <see cref="X"/> and <see cref="Y"/> are shares of the picture's width and height;
/// <see cref="Column"/> says which side of the text is placed at X (0 its left, 1 its middle, 2 its right) and
/// <see cref="Anchor"/> which side at Y. <see cref="Offset"/> (pixels at 1080p) stacks two blocks that share a spot.
/// </summary>
public readonly record struct Placement(int Column, VerticalAnchor Anchor, double X, double Y, double Offset);

/// <summary>
/// Where overlay blocks go. Shared by the live preview and the FFmpeg filter so both put the text in the same place.
/// Text is placed by its visible letters (as FFmpeg measures it), and is always kept inside the picture with its
/// outline, so 0 % and 100 % put it right against the edge.
/// </summary>
public static class OverlayLayout
{
    public static Placement Place(OverlayItem item, IReadOnlyList<OverlayItem> shown)
    {
        int column = (int)item.Position % 3;
        int row = (int)item.Position / 3;
        double x = item.EffectiveX, y = item.EffectiveY;

        // When the date/time and the text are in exactly the same spot, they're stacked: date/time above, text below.
        var sameSpot = shown.Where(i => i.Position == item.Position
                                        && Math.Abs(i.EffectiveX - x) < 1e-6 && Math.Abs(i.EffectiveY - y) < 1e-6).ToList();
        if (sameSpot.Count < 2)
            return new(column, row switch { 0 => VerticalAnchor.Top, 2 => VerticalAnchor.Bottom, _ => VerticalAnchor.Center }, x, y, 0);

        var first = sameSpot[0];
        var second = sameSpot[1];
        double h1 = EstimatedHeight(first), h2 = EstimatedHeight(second);
        double gap = 0.3 * Math.Max(first.Size, second.Size);
        bool isFirst = ReferenceEquals(item, first);

        return row switch
        {
            0 => new(column, VerticalAnchor.Top, x, y, isFirst ? 0 : h1 + gap),
            2 => new(column, VerticalAnchor.Bottom, x, y, isFirst ? h2 + gap : 0),
            _ => new(column, VerticalAnchor.MiddleTop, x, y, -(h1 + gap + h2) / 2 + (isFirst ? 0 : h1 + gap)),
        };
    }

    /// <summary>Height of a block's letters in pixels at 1080p (roughly: capitals of the first line to the last line's descenders).</summary>
    public static double EstimatedHeight(OverlayItem item)
    {
        int lines = Math.Max(1, item.PreviewLines(DateTime.Now).Count);
        return ((lines - 1) * FontCatalog.LineSpacing(item.FontFamily) + 0.95) * item.Size;
    }

    /// <summary>FFmpeg drawtext x and y expressions (w, h = picture size; tw, th = size of the text's letters).</summary>
    public static (string X, string Y) FfmpegPosition(OverlayItem item, IReadOnlyList<OverlayItem> shown)
    {
        var p = Place(item, shown);
        string ax = Num(p.X) + "*w";
        string x = p.Column switch
        {
            0 => ax,
            1 => $"{ax}-tw/2",
            _ => $"{ax}-tw",
        };
        string ay = Num(p.Y) + "*h";
        string off = Num(Math.Abs(p.Offset)) + "*h/1080";
        string y = p.Anchor switch
        {
            VerticalAnchor.Top => $"{ay}+{off}",
            VerticalAnchor.Bottom => $"{ay}-{off}-th",
            VerticalAnchor.Center => $"{ay}-th/2",
            _ => p.Offset < 0 ? $"{ay}-{off}" : $"{ay}+{off}",
        };
        // Keep the text and its outline inside the picture.
        string b = item.OutlineWidth.ToString(CultureInfo.InvariantCulture);
        return ($"max({b},min(w-tw-{b},{x}))", $"max({b},min(h-th-{b},{y}))");
    }

    public static string Num(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}

/// <summary>Builds the FFmpeg filter that draws the overlay onto recordings.</summary>
public static class OverlayFilter
{
    /// <summary>
    /// Returns the -vf filter for the overlay, or null when there's nothing to draw. The text goes into small files
    /// in <paramref name="textFolder"/> (FFmpeg reads them when recording starts), which keeps the escaping simple.
    /// </summary>
    public static string? Build(OverlaySettings settings, string textFolder)
    {
        var shown = settings.ShownItems;
        if (shown.Count == 0) return null;
        Directory.CreateDirectory(textFolder);

        var filters = new List<string>();
        foreach (var item in shown)
        {
            var textFile = Path.Combine(textFolder, item is TimestampOverlay ? "overlay-datetime.txt" : "overlay-text.txt");
            File.WriteAllText(textFile, string.Join("\n", item.FfmpegLines()), new UTF8Encoding(false));

            var font = FontCatalog.FindFile(item.FontFamily, item.Bold).Path
                       ?? FontCatalog.FindFile("Arial", item.Bold).Path
                       ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf");
            var (x, y) = OverlayLayout.FfmpegPosition(item, shown);

            filters.Add("drawtext=" + string.Join(":",
                "fontfile=" + Value(font.Replace('\\', '/')),
                "textfile=" + Value(textFile.Replace('\\', '/')),
                "fontsize=" + Value(OverlayLayout.Num(item.Size) + "*h/1080"),
                "fontcolor=0x" + item.Color.TrimStart('#'),
                "borderw=" + item.OutlineWidth.ToString(CultureInfo.InvariantCulture),
                "bordercolor=0x" + item.OutlineColor.TrimStart('#'),
                "text_align=" + item.Align switch { OverlayAlign.Center => "C", OverlayAlign.Right => "R", _ => "L" },
                "x=" + Value(x),
                "y=" + Value(y)));
        }
        return string.Join(",", filters);
    }

    /// <summary>
    /// Escapes an option value twice: for the option parser (\ ' :) and then, by quoting, for the filter-graph
    /// parser (, ; [ ]). A quote inside the value ends the quoted part, adds an escaped quote and reopens it.
    /// </summary>
    private static string Value(string value)
    {
        var escaped = value.Replace("\\", "\\\\").Replace("'", "\\'").Replace(":", "\\:");
        return "'" + escaped.Replace("'", "'\\''") + "'";
    }
}
