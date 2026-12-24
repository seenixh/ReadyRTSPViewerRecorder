using System.Collections.Generic;
using System.Linq;

namespace RtspRecorder.Services;

/// <summary>One option of one overlay block to change in a running FFmpeg.</summary>
public readonly record struct OverlayCommand(string Block, string Option, string Value)
{
    /// <summary>The line to type into FFmpeg ("c" asks for a command: which filter, when (-1 = now), option, value).</summary>
    public string Line => $"cdrawtext@{Block} -1 {Option} {Value}\n";
}

/// <summary>
/// One drawtext filter. A block that isn't shown is there too, with no text in its file, so it can be turned on in a
/// running recording.
/// </summary>
/// <param name="Name">Names the filter in FFmpeg, for commands.</param>
/// <param name="Shown">There's something to draw.</param>
/// <param name="Options">Its options with their plain values (not escaped).</param>
public sealed record OverlayBlock(string Name, bool Shown, IReadOnlyList<(string Name, string Value)> Options)
{
    public string? this[string option] => Options.Where(o => o.Name == option).Select(o => o.Value).FirstOrDefault();
}

/// <summary>
/// How FFmpeg draws the overlay: as a filter to start it with, and as the commands that turn what a running FFmpeg
/// draws into this, so changes show in a recording without interrupting it.
/// </summary>
public sealed class OverlayDrawing(IReadOnlyList<OverlayBlock> blocks)
{
    /// <summary>
    /// What drawtext can change while it runs, in the order to change it (FFmpeg takes two or so a second): where it
    /// is first, and a background or an outline is only turned on once it has its look. Not the font, its file is
    /// only read at the start. FFmpeg reads the texts' files again by itself.
    /// </summary>
    private static readonly string[] Changeable =
        ["y", "x", "fontsize", "text_align", "fontcolor", "bordercolor", "borderw", "boxborderw", "boxcolor", "box"];

    /// <summary>FFmpeg cuts a command's value off after this many characters.</summary>
    private const int LongestValue = 255;

    public IReadOnlyList<OverlayBlock> Blocks { get; } = blocks;

    public bool ShowsAnything => Blocks.Any(b => b.Shown);

    /// <summary>The -vf filter.</summary>
    public string Filter { get; } = string.Join(",", blocks.Select(b =>
        $"drawtext@{b.Name}=" + string.Join(":", b.Options.Select(o => $"{o.Name}={Escape(o.Value)}"))));

    /// <summary>What an FFmpeg started with <see cref="Filter"/> draws, by "block.option" (to keep up to date).</summary>
    public Dictionary<string, string> Start() =>
        Blocks.SelectMany(b => b.Options.Select(o => (Key: Key(b.Name, o.Name), o.Value))).ToDictionary(o => o.Key, o => o.Value);

    public static string Key(string block, string option) => block + "." + option;

    public bool Same(OverlayDrawing? other) =>
        other != null && other.Filter == Filter && other.Blocks.Select(b => b.Shown).SequenceEqual(Blocks.Select(b => b.Shown));

    /// <summary>
    /// The commands that make an FFmpeg drawing <paramref name="running"/> (see <see cref="Start"/>) draw this
    /// instead; none when it does already. Null when it has to be started again: for another font, or when it was
    /// started without the overlay (<paramref name="running"/> null).
    /// </summary>
    public IReadOnlyList<OverlayCommand>? ChangesFrom(IReadOnlyDictionary<string, string>? running)
    {
        if (running == null) return ShowsAnything ? null : [];
        var changes = new List<OverlayCommand>();
        foreach (var block in Blocks)
        {
            var differ = block.Options.Where(o => Matters(block, o.Name)
                && (!running.TryGetValue(Key(block.Name, o.Name), out var now) || now != o.Value)).ToList();
            if (differ.Any(o => !Changeable.Contains(o.Name) || o.Value.Length > LongestValue || o.Value.Contains('\n'))) return null;
            changes.AddRange(differ.Select(o => new OverlayCommand(block.Name, o.Name, o.Value))
                .OrderBy(c => c is { Option: "box" or "borderw", Value: "0" } ? -1 : Array.IndexOf(Changeable, c.Option)));
        }
        return changes;
    }

    /// <summary>Whether an option can be seen: not a color of something that's off, nor anything but the box of an empty block.</summary>
    private static bool Matters(OverlayBlock block, string option) => option switch
    {
        "box" => true,
        _ when !block.Shown => false,
        "boxcolor" or "boxborderw" => block["box"] == "1",
        "bordercolor" => block["borderw"] != "0",
        _ => true,
    };

    /// <summary>
    /// Escapes an option value twice: for the option parser (\ ' :) and then, by quoting, for the filter-graph
    /// parser (, ; [ ]). A quote inside the value ends the quoted part, adds an escaped quote and reopens it.
    /// (Commands take values as they are.)
    /// </summary>
    private static string Escape(string value)
    {
        if (value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '@' or '.' or '|' or '-' or '_')) return value;
        var escaped = value.Replace("\\", "\\\\").Replace("'", "\\'").Replace(":", "\\:");
        return "'" + escaped.Replace("'", "'\\''") + "'";
    }
}
