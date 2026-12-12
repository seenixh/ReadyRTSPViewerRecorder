using System.Buffers.Binary;
using System.Text;

namespace RtspRecorder.Services.Web;

/// <summary>One media fragment (moof + mdat) of a fragmented MP4 stream.</summary>
internal sealed record Mp4Fragment(byte[] Bytes, bool StartsWithKeyframe);

/// <summary>
/// Reads a fragmented MP4 stream box by box, as FFmpeg writes it with
/// <c>-movflags frag_keyframe+empty_moov+default_base_moof</c>: first the initialization segment (ftyp + moov), then
/// one media fragment (moof + mdat) at a time. Browsers play these with Media Source Extensions.
/// </summary>
internal sealed class Mp4FragmentReader
{
    /// <summary>Largest box accepted (a fragment of a 4K stream is a few MB; anything this big is broken input).</summary>
    private const long MaxBoxSize = 256L * 1024 * 1024;

    private readonly Stream _stream;
    private readonly byte[] _header = new byte[16];
    private uint _videoTrack;
    private readonly Dictionary<uint, uint> _defaultSampleFlags = [];

    public Mp4FragmentReader(Stream stream) => _stream = stream;

    /// <summary>ftyp + moov, once <see cref="ReadInitAsync"/> has succeeded.</summary>
    public byte[]? Init { get; private set; }

    /// <summary>The RFC 6381 codecs of the tracks, e.g. "avc1.64001F,mp4a.40.2", for MediaSource.isTypeSupported.</summary>
    public string Codecs { get; private set; } = "";

    /// <summary>Reads the initialization segment. False if the stream ends first.</summary>
    public async Task<bool> ReadInitAsync(CancellationToken ct)
    {
        using var init = new MemoryStream();
        while (await ReadBoxAsync(ct).ConfigureAwait(false) is { } box)
        {
            init.Write(box.Bytes);
            if (box.Type != "moov") continue;
            ParseMoov(box.Bytes);
            Init = init.ToArray();
            return true;
        }
        return false;
    }

    /// <summary>The next media fragment, or null at the end of the stream.</summary>
    public async Task<Mp4Fragment?> ReadFragmentAsync(CancellationToken ct)
    {
        using var fragment = new MemoryStream();
        bool haveMoof = false, keyframe = false;
        while (await ReadBoxAsync(ct).ConfigureAwait(false) is { } box)
        {
            if (box.Type == "moof")
            {
                fragment.SetLength(0); // anything before a moof (styp, prft, ...) belongs to it
                haveMoof = true;
                keyframe = StartsWithKeyframe(box.Bytes);
            }
            fragment.Write(box.Bytes);
            if (box.Type == "mdat" && haveMoof) return new Mp4Fragment(fragment.ToArray(), keyframe);
        }
        return null;
    }

    private async Task<(string Type, byte[] Bytes)?> ReadBoxAsync(CancellationToken ct)
    {
        if (!await FillAsync(_header, 0, 8, ct).ConfigureAwait(false)) return null;
        long size = BinaryPrimitives.ReadUInt32BigEndian(_header);
        var type = Encoding.ASCII.GetString(_header, 4, 4);
        int headerLength = 8;
        if (size == 1)
        {
            if (!await FillAsync(_header, 8, 8, ct).ConfigureAwait(false)) return null;
            size = (long)BinaryPrimitives.ReadUInt64BigEndian(_header.AsSpan(8));
            headerLength = 16;
        }
        if (size < headerLength || size > MaxBoxSize) throw new InvalidDataException($"Unexpected MP4 box '{type}' of {size} bytes.");

        var bytes = new byte[size];
        Array.Copy(_header, bytes, headerLength);
        if (!await FillAsync(bytes, headerLength, (int)size - headerLength, ct).ConfigureAwait(false)) return null;
        return (type, bytes);
    }

    private async Task<bool> FillAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        while (count > 0)
        {
            int read = await _stream.ReadAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
            count -= read;
        }
        return true;
    }

    // ------------------------------------------------------------------ moov: tracks and codecs

    private void ParseMoov(byte[] moov)
    {
        var codecs = new List<string>();
        foreach (var trak in Children(moov, 8, moov.Length, "trak"))
        {
            uint trackId = 0;
            if (Child(moov, trak, "tkhd") is { } tkhd)
            {
                int version = moov[tkhd.Start];
                trackId = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(tkhd.Start + (version == 1 ? 20 : 12)));
            }

            if (Path(moov, trak, "mdia", "minf", "stbl", "stsd") is not { } stsd) continue;
            // stsd: version/flags (4), entry count (4), then the sample entries.
            foreach (var entry in Boxes(moov, stsd.Start + 8, stsd.End))
            {
                var name = entry.Type;
                switch (name)
                {
                    case "avc1" or "avc3":
                        _videoTrack = trackId;
                        // Visual sample entries have 78 bytes of fields before their child boxes.
                        if (FirstChild(moov, entry.Start + 78, entry.End, "avcC") is { } avcC && avcC.End - avcC.Start >= 4)
                            codecs.Add($"{name}.{moov[avcC.Start + 1]:X2}{moov[avcC.Start + 2]:X2}{moov[avcC.Start + 3]:X2}");
                        else
                            codecs.Add(name);
                        break;
                    case "hvc1" or "hev1":
                        _videoTrack = trackId;
                        codecs.Add(FirstChild(moov, entry.Start + 78, entry.End, "hvcC") is { } hvcC && hvcC.End - hvcC.Start >= 13
                            ? HevcCodec(name, moov.AsSpan(hvcC.Start, hvcC.End - hvcC.Start))
                            : name);
                        break;
                    case "mp4a":
                        codecs.Add("mp4a.40.2"); // FFmpeg's AAC encoder: AAC-LC
                        break;
                    default:
                        codecs.Add(name);
                        break;
                }
                break; // one sample entry per track
            }
        }

        // Sample flags a fragment uses when it doesn't give its own.
        if (Path(moov, (8, moov.Length), "mvex") is { } mvex)
        {
            foreach (var trex in Children(moov, mvex.Start, mvex.End, "trex"))
            {
                if (trex.End - trex.Start < 24) continue;
                var id = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(trex.Start + 4));
                _defaultSampleFlags[id] = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(trex.Start + 20));
            }
        }

        Codecs = string.Join(",", codecs);
    }

    /// <summary>"hvc1.1.6.L93.B0" from an HEVCDecoderConfigurationRecord (ISO/IEC 14496-15, annex E.3).</summary>
    private static string HevcCodec(string name, ReadOnlySpan<byte> hvcC)
    {
        int profileSpace = hvcC[1] >> 6;
        bool highTier = (hvcC[1] & 0x20) != 0;
        int profile = hvcC[1] & 0x1F;
        uint compatibility = BinaryPrimitives.ReadUInt32BigEndian(hvcC[2..]);
        uint reversed = 0;
        for (int i = 0; i < 32; i++)
            if ((compatibility & (1u << i)) != 0) reversed |= 1u << (31 - i);
        int level = hvcC[12];

        var sb = new StringBuilder(name).Append('.');
        if (profileSpace > 0) sb.Append((char)('A' + profileSpace - 1));
        sb.Append(profile).Append('.').Append(reversed.ToString("X")).Append('.').Append(highTier ? 'H' : 'L').Append(level);
        int last = 11;
        while (last >= 6 && hvcC[last] == 0) last--;
        for (int i = 6; i <= last; i++) sb.Append('.').Append(hvcC[i].ToString("X2"));
        return sb.ToString();
    }

    // ------------------------------------------------------------------ moof: does it start with a keyframe?

    private bool StartsWithKeyframe(byte[] moof)
    {
        foreach (var traf in Children(moof, 8, moof.Length, "traf"))
        {
            if (Child(moof, traf, "tfhd") is not { } tfhd) continue;
            uint tfhdFlags = BinaryPrimitives.ReadUInt32BigEndian(moof.AsSpan(tfhd.Start)) & 0xFFFFFF;
            uint trackId = BinaryPrimitives.ReadUInt32BigEndian(moof.AsSpan(tfhd.Start + 4));
            if (_videoTrack != 0 && trackId != _videoTrack) continue;

            uint? flags = null;
            int p = tfhd.Start + 8;
            if ((tfhdFlags & 0x01) != 0) p += 8; // base data offset
            if ((tfhdFlags & 0x02) != 0) p += 4; // sample description index
            if ((tfhdFlags & 0x08) != 0) p += 4; // default sample duration
            if ((tfhdFlags & 0x10) != 0) p += 4; // default sample size
            uint? defaultFlags = (tfhdFlags & 0x20) != 0 ? BinaryPrimitives.ReadUInt32BigEndian(moof.AsSpan(p)) : null;

            if (Child(moof, traf, "trun") is { } trun)
            {
                uint trunFlags = BinaryPrimitives.ReadUInt32BigEndian(moof.AsSpan(trun.Start)) & 0xFFFFFF;
                uint count = BinaryPrimitives.ReadUInt32BigEndian(moof.AsSpan(trun.Start + 4));
                int q = trun.Start + 8;
                if ((trunFlags & 0x001) != 0) q += 4; // data offset
                if ((trunFlags & 0x004) != 0)
                {
                    flags = BinaryPrimitives.ReadUInt32BigEndian(moof.AsSpan(q)); // first sample flags
                }
                else if ((trunFlags & 0x400) != 0 && count > 0)
                {
                    if ((trunFlags & 0x100) != 0) q += 4;
                    if ((trunFlags & 0x200) != 0) q += 4;
                    flags = BinaryPrimitives.ReadUInt32BigEndian(moof.AsSpan(q));
                }
            }
            flags ??= defaultFlags ?? (_defaultSampleFlags.TryGetValue(trackId, out var d) ? d : 0);
            // sample_is_non_sync_sample
            return (flags.Value & 0x10000) == 0;
        }
        return false;
    }

    // ------------------------------------------------------------------ box helpers (offsets are payload ranges)

    private static IEnumerable<(string Type, int Start, int End)> Boxes(byte[] data, int start, int end)
    {
        int offset = start;
        while (offset + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset));
            var type = Encoding.ASCII.GetString(data, offset + 4, 4);
            int header = 8;
            if (size == 1)
            {
                if (offset + 16 > end) yield break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(offset + 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = end - offset;
            }
            if (size < header || offset + size > end) yield break;
            yield return (type, offset + header, (int)(offset + size));
            offset += (int)size;
        }
    }

    private static IEnumerable<(int Start, int End)> Children(byte[] data, int start, int end, string type)
    {
        foreach (var box in Boxes(data, start, end))
            if (box.Type == type) yield return (box.Start, box.End);
    }

    private static (int Start, int End)? FirstChild(byte[] data, int start, int end, string type)
    {
        foreach (var box in Children(data, start, end, type)) return box;
        return null;
    }

    private static (int Start, int End)? Child(byte[] data, (int Start, int End) parent, string type) =>
        FirstChild(data, parent.Start, parent.End, type);

    private static (int Start, int End)? Path(byte[] data, (int Start, int End) parent, params string[] types)
    {
        (int Start, int End)? box = parent;
        foreach (var type in types)
        {
            box = Child(data, box.Value, type);
            if (box == null) return null;
        }
        return box;
    }
}
