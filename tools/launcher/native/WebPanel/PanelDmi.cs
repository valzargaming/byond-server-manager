using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace Civ13.Launcher.WebPanel;

// Pure-C# PNG + BYOND DMI decoder and LRU sprite slicer for the operator live map.
// Turns a game icon (.dmi or .png) and state name into the exact sprite JSON shape
// that the browser WebGL 2 painter draws: per-direction frame indices, animation delays,
// and base64 RGBA8 pixels. Whole icon files never leave the PC.
public sealed class PanelDmi {
    public static readonly int[] DirOrder = [2, 1, 4, 8, 6, 10, 5, 9]; // S, N, E, W, SE, SW, NE, NW
    private static readonly int[] AllDirs = [1, 2, 4, 8, 5, 6, 9, 10];
    private const int MovingBytesLimit = 1024 * 1024;
    private const int MaxImageDim = 8192;
    private const int MaxPixels = 16 * 1024 * 1024;

    public sealed record State(string Name, int Dirs, int Frames, double[]? Delay, int Loop, bool Rewind, bool Movement, int First);

    public int Width { get; }
    public int Height { get; }
    public int SheetWidth { get; }
    public int SheetHeight { get; }
    public int Columns { get; }
    public IReadOnlyList<State> States { get; }
    private readonly byte[] rgba;

    private PanelDmi(int width, int height, int sheetWidth, int sheetHeight, int columns, IReadOnlyList<State> states, byte[] rgba) {
        Width = width;
        Height = height;
        SheetWidth = sheetWidth;
        SheetHeight = sheetHeight;
        Columns = columns;
        States = states;
        this.rgba = rgba;
    }

    public int ByteSize => rgba.Length;

    public State? FindState(string name, bool movement = false) {
        foreach (var s in States)
            if (s.Name == name && s.Movement == movement) return s;
        return null;
    }

    public int FrameIndex(State state, int dir = 2, int frame = 1, bool display = true) {
        var d = -1;
        for (var i = 0; i < state.Dirs && i < DirOrder.Length; i++) {
            if (DirOrder[i] == dir) { d = i; break; }
        }
        if (d < 0 && display) {
            if (state.Dirs == 1) d = 0;
            else {
                var ew = dir & 12;
                d = ew != 0 ? Array.IndexOf(DirOrder, ew) : 0;
                if (d < 0 || d >= state.Dirs) d = 0;
            }
        }
        if (d < 0 || d >= state.Dirs) return -1;
        var f = frame;
        if (f < 1 || f > state.Frames) {
            if (!display) return -1;
            f = Math.Clamp(f, 1, state.Frames);
        }
        return state.First + (f - 1) * state.Dirs + d;
    }

    public byte[]? ExtractFrame(State state, int dir = 2, int frame = 1, bool display = true) {
        var index = FrameIndex(state, dir, frame, display);
        if (index < 0) return null;
        var ox = (index % Columns) * Width;
        var oy = (index / Columns) * Height;
        var output = new byte[Width * Height * 4];
        var stride = Width * 4;
        var sheetStride = SheetWidth * 4;
        for (var y = 0; y < Height; y++) {
            Buffer.BlockCopy(rgba, (oy + y) * sheetStride + ox * 4, output, y * stride, stride);
        }
        return output;
    }

    // Mirrors tools/discord_activity/sprites.mjs spriteOf().
    public JsonObject? SpriteOf(int iconNumber, string stateName) {
        var state = FindState(stateName) ?? FindState("");
        if (state == null) return null;
        var facing = AllDirs.Where(dir => FrameIndex(state, dir, 1, display: true) >= 0).ToArray();
        if (facing.Length == 0) return null;

        var steps = new List<(int Frame, int Ms)>();
        void AddStep(int f) {
            var d = state.Delay != null && f - 1 < state.Delay.Length && double.IsFinite(state.Delay[f - 1]) ? state.Delay[f - 1] : 1.0;
            steps.Add((f, Math.Max(10, (int)Math.Round(d * 100))));
        }
        for (var f = 1; f <= state.Frames; f++) AddStep(f);
        if (state.Rewind) for (var f = state.Frames - 1; f >= 2; f--) AddStep(f);
        if ((long)state.Frames * state.Dirs * Width * Height * 4 > MovingBytesLimit && steps.Count > 1)
            steps = [steps[0]];

        var seen = new Dictionary<int, int>();
        var pictures = new JsonArray();
        var dirs = new JsonObject();
        foreach (var dir in facing) {
            var dirFrames = new JsonArray();
            foreach (var (f, _) in steps) {
                var at = FrameIndex(state, dir, f, display: true);
                if (!seen.TryGetValue(at, out var picIdx)) {
                    var pixels = ExtractFrame(state, dir, f, display: true);
                    if (pixels == null) continue;
                    picIdx = pictures.Count;
                    seen[at] = picIdx;
                    pictures.Add(Convert.ToBase64String(pixels));
                }
                dirFrames.Add(picIdx);
            }
            dirs[dir.ToString()] = dirFrames;
        }
        var delays = new JsonArray();
        foreach (var (_, ms) in steps) delays.Add(ms);
        return new JsonObject {
            ["icon"] = iconNumber,
            ["state"] = stateName,
            ["width"] = Width,
            ["height"] = Height,
            ["dirs"] = dirs,
            ["delays"] = delays,
            ["loop"] = state.Loop,
            ["pictures"] = pictures,
        };
    }

    public static PanelDmi? TryDecode(byte[] bytes) {
        try { return Decode(bytes); }
        catch { return null; }
    }

    public static PanelDmi Decode(byte[] bytes) {
        var (sheetWidth, sheetHeight, rgba, description) = DecodePng(bytes);
        int width = sheetWidth, height = sheetHeight;
        var parsedStates = new List<State>();
        if (description == null) {
            parsedStates.Add(new State("", 1, 1, null, 0, false, false, 0));
        } else {
            (width, height, parsedStates) = ParseMetadata(description);
        }
        if (width < 1 || height < 1) throw new InvalidDataException("Invalid icon size.");
        var columns = sheetWidth / width;
        var rows = sheetHeight / height;
        if (columns < 1 || rows < 1) throw new InvalidDataException("Image smaller than one icon.");
        var total = parsedStates.Sum(s => s.Dirs * s.Frames);
        if (total > columns * rows) throw new InvalidDataException("Metadata exceeds image grid.");
        return new PanelDmi(width, height, sheetWidth, sheetHeight, columns, parsedStates, rgba);
    }

    private static (int Width, int Height, List<State> States) ParseMetadata(string text) {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "# BEGIN DMI")
            throw new InvalidDataException("Missing # BEGIN DMI.");
        int width = 32, height = 32;
        var states = new List<State>();
        string? name = null;
        int dirs = 1, frames = 1, loop = 0;
        double[]? delay = null;
        bool rewind = false, movement = false, sawEnd = false;
        var nextIndex = 0;

        void Flush() {
            if (name == null) return;
            states.Add(new State(name, dirs, frames, delay, loop, rewind, movement, nextIndex));
            nextIndex += dirs * frames;
            name = null; dirs = 1; frames = 1; loop = 0; delay = null; rewind = false; movement = false;
        }

        for (var i = 1; i < lines.Length; i++) {
            var line = lines[i];
            if (line.Trim() == "# END DMI") { sawEnd = true; break; }
            if (string.IsNullOrWhiteSpace(line)) continue;
            var indented = line.StartsWith('\t');
            var body = indented ? line[1..] : line;
            var eq = body.IndexOf(" = ", StringComparison.Ordinal);
            if (eq <= 0) continue;
            var key = body[..eq];
            var raw = body[(eq + 3)..];
            if (!indented) {
                if (key == "state" && raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"') {
                    Flush();
                    name = Unescape(raw[1..^1]);
                }
            } else if (name == null) {
                if (key == "width" && int.TryParse(raw, out var w)) width = w;
                else if (key == "height" && int.TryParse(raw, out var h)) height = h;
            } else {
                switch (key) {
                    case "dirs" when int.TryParse(raw, out var d) && d is 1 or 4 or 8: dirs = d; break;
                    case "frames" when int.TryParse(raw, out var f) && f >= 1: frames = f; break;
                    case "loop" when int.TryParse(raw, out var l): loop = l; break;
                    case "rewind" when int.TryParse(raw, out var r): rewind = r == 1; break;
                    case "movement" when int.TryParse(raw, out var m): movement = m == 1; break;
                    case "delay":
                        delay = raw.Split(',').Select(s => double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 1.0).ToArray();
                        break;
                }
            }
        }
        Flush();
        if (!sawEnd) throw new InvalidDataException("Missing # END DMI.");
        return (width, height, states);
    }

    private static string Unescape(string raw) {
        if (!raw.Contains('\\')) return raw;
        var sb = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++) {
            if (raw[i] == '\\' && i + 1 < raw.Length) sb.Append(raw[++i]);
            else sb.Append(raw[i]);
        }
        return sb.ToString();
    }

    private static readonly byte[] PngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static (int Width, int Height, byte[] Rgba, string? Description) DecodePng(byte[] bytes) {
        if (bytes.Length < 33 || !bytes.AsSpan(0, 8).SequenceEqual(PngSig))
            throw new InvalidDataException("Not a PNG.");
        int width = 0, height = 0, bitDepth = 0, colorType = 0, interlace = 0;
        byte[]? palette = null;
        byte[]? trns = null;
        string? description = null;
        using var idat = new MemoryStream();
        var pos = 8;
        while (pos + 12 <= bytes.Length) {
            var len = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos, 4));
            if (len < 0 || pos + 12 + len > bytes.Length) throw new InvalidDataException("Truncated PNG chunk.");
            var type = Encoding.ASCII.GetString(bytes, pos + 4, 4);
            var data = bytes.AsSpan(pos + 8, len);
            pos += 12 + len;
            switch (type) {
                case "IHDR":
                    if (len != 13) throw new InvalidDataException("Bad IHDR.");
                    width = (int)BinaryPrimitives.ReadUInt32BigEndian(data[0..4]);
                    height = (int)BinaryPrimitives.ReadUInt32BigEndian(data[4..8]);
                    bitDepth = data[8];
                    colorType = data[9];
                    if (data[10] != 0 || data[11] != 0) throw new InvalidDataException("Unsupported PNG compression/filter.");
                    interlace = data[12];
                    if (width < 1 || height < 1 || width > MaxImageDim || height > MaxImageDim || (long)width * height > MaxPixels)
                        throw new InvalidDataException("PNG dimensions out of range.");
                    break;
                case "PLTE":
                    palette = data.ToArray();
                    break;
                case "tRNS":
                    trns = data.ToArray();
                    break;
                case "tEXt": {
                    var nul = data.IndexOf((byte)0);
                    if (nul > 0 && Encoding.Latin1.GetString(data[..nul]) == "Description")
                        description = Encoding.Latin1.GetString(data[(nul + 1)..]);
                    break;
                }
                case "zTXt": {
                    var nul = data.IndexOf((byte)0);
                    if (nul > 0 && nul + 2 <= data.Length && data[nul + 1] == 0
                            && Encoding.Latin1.GetString(data[..nul]) == "Description") {
                        using var z = new ZLibStream(new MemoryStream(data[(nul + 2)..].ToArray()), CompressionMode.Decompress);
                        using var raw = new MemoryStream();
                        z.CopyTo(raw);
                        description = Encoding.Latin1.GetString(raw.ToArray());
                    }
                    break;
                }
                case "IDAT":
                    idat.Write(data);
                    break;
                case "IEND":
                    pos = bytes.Length;
                    break;
            }
        }
        if (width == 0 || height == 0) throw new InvalidDataException("Missing IHDR.");
        var channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new InvalidDataException("Unsupported color type.") };
        var bpp = Math.Max(1, (channels * bitDepth + 7) / 8);

        idat.Position = 0;
        byte[] rawPixels;
        using (var z = new ZLibStream(idat, CompressionMode.Decompress))
        using (var outStream = new MemoryStream()) {
            z.CopyTo(outStream);
            rawPixels = outStream.ToArray();
        }

        var rgba = new byte[width * height * 4];
        if (interlace == 0) {
            DecodePass(rawPixels, 0, width, height, 0, 0, 1, 1, bitDepth, colorType, channels, bpp, palette, trns, rgba, width);
        } else if (interlace == 1) {
            ReadOnlySpan<int> x0 = [0, 4, 0, 2, 0, 1, 0], y0 = [0, 0, 4, 0, 2, 0, 1];
            ReadOnlySpan<int> dx = [8, 8, 4, 4, 2, 2, 1], dy = [8, 8, 8, 4, 4, 2, 2];
            var offset = 0;
            for (var p = 0; p < 7; p++) {
                var pw = (width - x0[p] + dx[p] - 1) / dx[p];
                var ph = (height - y0[p] + dy[p] - 1) / dy[p];
                if (pw <= 0 || ph <= 0) continue;
                offset = DecodePass(rawPixels, offset, pw, ph, x0[p], y0[p], dx[p], dy[p], bitDepth, colorType, channels, bpp, palette, trns, rgba, width);
            }
        } else {
            throw new InvalidDataException("Unsupported interlace.");
        }
        return (width, height, rgba, description);
    }

    private static int DecodePass(byte[] src, int offset, int pw, int ph, int x0, int y0, int dx, int dy,
            int bitDepth, int colorType, int channels, int bpp, byte[]? palette, byte[]? trns, byte[] dst, int fullWidth) {
        var rowBytes = (pw * channels * bitDepth + 7) / 8;
        var prev = new byte[rowBytes];
        var curr = new byte[rowBytes];
        var trnsGray = colorType == 0 && trns is { Length: >= 2 } ? BinaryPrimitives.ReadUInt16BigEndian(trns) : -1;
        var trnsR = colorType == 2 && trns is { Length: >= 6 } ? BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(0, 2)) : -1;
        var trnsG = colorType == 2 && trns is { Length: >= 6 } ? BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(2, 2)) : -1;
        var trnsB = colorType == 2 && trns is { Length: >= 6 } ? BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(4, 2)) : -1;

        for (var y = 0; y < ph; y++) {
            if (offset + 1 + rowBytes > src.Length) throw new InvalidDataException("Truncated PNG scanline.");
            var filter = src[offset++];
            Buffer.BlockCopy(src, offset, curr, 0, rowBytes);
            offset += rowBytes;
            Unfilter(filter, curr, prev, bpp);

            var dyPos = y0 + y * dy;
            for (var x = 0; x < pw; x++) {
                byte r, g, b, a = 255;
                switch (colorType) {
                    case 0: {
                        var v = Sample(curr, x, bitDepth);
                        var scaled = ScaleToByte(v, bitDepth);
                        r = g = b = scaled;
                        if (trnsGray >= 0 && v == trnsGray) a = 0;
                        break;
                    }
                    case 2: {
                        var rv = Sample(curr, x * 3, bitDepth);
                        var gv = Sample(curr, x * 3 + 1, bitDepth);
                        var bv = Sample(curr, x * 3 + 2, bitDepth);
                        r = ScaleToByte(rv, bitDepth);
                        g = ScaleToByte(gv, bitDepth);
                        b = ScaleToByte(bv, bitDepth);
                        if (trnsR >= 0 && rv == trnsR && gv == trnsG && bv == trnsB) a = 0;
                        break;
                    }
                    case 3: {
                        var idx = Sample(curr, x, bitDepth);
                        if (palette == null || idx * 3 + 2 >= palette.Length) { r = g = b = 0; a = 0; }
                        else {
                            r = palette[idx * 3]; g = palette[idx * 3 + 1]; b = palette[idx * 3 + 2];
                            a = trns != null && idx < trns.Length ? trns[idx] : (byte)255;
                        }
                        break;
                    }
                    case 4: {
                        var v = ScaleToByte(Sample(curr, x * 2, bitDepth), bitDepth);
                        r = g = b = v;
                        a = ScaleToByte(Sample(curr, x * 2 + 1, bitDepth), bitDepth);
                        break;
                    }
                    default: { // 6: RGBA
                        r = ScaleToByte(Sample(curr, x * 4, bitDepth), bitDepth);
                        g = ScaleToByte(Sample(curr, x * 4 + 1, bitDepth), bitDepth);
                        b = ScaleToByte(Sample(curr, x * 4 + 2, bitDepth), bitDepth);
                        a = ScaleToByte(Sample(curr, x * 4 + 3, bitDepth), bitDepth);
                        break;
                    }
                }
                var di = (dyPos * fullWidth + (x0 + x * dx)) * 4;
                dst[di] = r; dst[di + 1] = g; dst[di + 2] = b; dst[di + 3] = a;
            }
            (prev, curr) = (curr, prev);
        }
        return offset;
    }

    private static int Sample(byte[] row, int index, int bitDepth) => bitDepth switch {
        8 => row[index],
        16 => (row[index * 2] << 8) | row[index * 2 + 1],
        4 => (row[index >> 1] >> ((1 - (index & 1)) * 4)) & 0x0F,
        2 => (row[index >> 2] >> ((3 - (index & 3)) * 2)) & 0x03,
        1 => (row[index >> 3] >> (7 - (index & 7))) & 0x01,
        _ => throw new InvalidDataException("Unsupported bit depth."),
    };

    private static byte ScaleToByte(int v, int bitDepth) => bitDepth switch {
        8 => (byte)v,
        16 => (byte)(v >> 8),
        4 => (byte)(v * 17),
        2 => (byte)(v * 85),
        1 => (byte)(v * 255),
        _ => 0,
    };

    private static void Unfilter(byte filter, byte[] curr, byte[] prev, int bpp) {
        switch (filter) {
            case 0: return;
            case 1:
                for (var i = bpp; i < curr.Length; i++) curr[i] = (byte)(curr[i] + curr[i - bpp]);
                return;
            case 2:
                for (var i = 0; i < curr.Length; i++) curr[i] = (byte)(curr[i] + prev[i]);
                return;
            case 3:
                for (var i = 0; i < curr.Length; i++) {
                    var a = i >= bpp ? curr[i - bpp] : 0;
                    curr[i] = (byte)(curr[i] + ((a + prev[i]) >> 1));
                }
                return;
            case 4:
                for (var i = 0; i < curr.Length; i++) {
                    var a = i >= bpp ? curr[i - bpp] : 0;
                    var b = prev[i];
                    var c = i >= bpp ? prev[i - bpp] : 0;
                    curr[i] = (byte)(curr[i] + Paeth(a, b, c));
                }
                return;
            default:
                throw new InvalidDataException("Unsupported PNG filter.");
        }
    }

    private static int Paeth(int a, int b, int c) {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}

// Thread-safe LRU cache of decoded game .dmi/.png files, bounded to MaxBytes.
public sealed class PanelSpriteCache {
    public const long MaxBytes = 128L * 1024 * 1024;
    private readonly object gate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, PanelDmi Icon)>> map = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, PanelDmi Icon)> lru = new();
    private long bytes;

    // Resolves a game-relative icon path strictly inside <gameDirectory>/icons/.
    public static string? IconPath(string gameDirectory, string? source) {
        if (string.IsNullOrWhiteSpace(gameDirectory) || string.IsNullOrWhiteSpace(source)) return null;
        if (!source.EndsWith(".dmi", StringComparison.OrdinalIgnoreCase) && !source.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
        try {
            var iconsRoot = Path.GetFullPath(Path.Combine(gameDirectory, "icons"));
            var normalized = source.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            var full = Path.GetFullPath(Path.Combine(gameDirectory, normalized));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!full.StartsWith(iconsRoot + Path.DirectorySeparatorChar, comparison)) return null;
            return File.Exists(full) ? full : null;
        } catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) {
            return null;
        }
    }

    public PanelDmi? Load(string gameDirectory, JsonObject? iconRow) {
        if (iconRow == null) return null;
        if (iconRow["base64"] is JsonValue b64 && b64.TryGetValue<string>(out var raw) && raw.Length > 0) {
            try { return PanelDmi.TryDecode(Convert.FromBase64String(raw)); }
            catch (FormatException) { return null; }
        }
        if (iconRow["source"] is not JsonValue src || !src.TryGetValue<string>(out var source)) return null;
        var path = IconPath(gameDirectory, source);
        if (path == null) return null;
        lock (gate) {
            if (map.TryGetValue(path, out var node)) {
                lru.Remove(node);
                lru.AddFirst(node);
                return node.Value.Icon;
            }
        }
        PanelDmi? decoded;
        try { decoded = PanelDmi.TryDecode(File.ReadAllBytes(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        if (decoded == null) return null;
        lock (gate) {
            if (map.TryGetValue(path, out var existing)) {
                lru.Remove(existing);
                lru.AddFirst(existing);
                return existing.Value.Icon;
            }
            var node = lru.AddFirst((path, decoded));
            map[path] = node;
            bytes += decoded.ByteSize;
            while (bytes > MaxBytes && lru.Count > 1 && lru.Last is { } oldest) {
                lru.RemoveLast();
                map.Remove(oldest.Value.Key);
                bytes -= oldest.Value.Icon.ByteSize;
            }
            return decoded;
        }
    }
}
